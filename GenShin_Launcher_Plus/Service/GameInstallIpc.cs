using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GenShin_Launcher_Plus.Service;

public sealed record GameInstallIpcRequest(
    string Command,
    Guid? TaskId = null,
    int? ParentProcessId = null,
    long? DownloadLimit = null);
public sealed record GameInstallIpcResponse(bool Success, string? Error, object? Payload);

/// <summary>
/// A small named-pipe status/control boundary for installer hosts.  The UI
/// can close without taking ownership of a task; the coordinator remains the
/// source of truth and a later process can query its state.
/// </summary>
public sealed class GameInstallIpcServer : IAsyncDisposable
{
    private readonly GameInstallCoordinator _coordinator;
    private readonly string _pipeName;
    private readonly int? _boundParentProcessId;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Task, byte> _clients = new();
    private Task? _loop;
    internal Func<GameInstallWorkerStatus>? WorkerStatus { get; init; }

    public GameInstallIpcServer(GameInstallCoordinator? coordinator = null, string? pipeName = null,
        int? boundParentProcessId = null)
    {
        _coordinator = coordinator ?? GameInstallCoordinator.Shared;
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? GetDefaultPipeName() : pipeName;
        _boundParentProcessId = boundParentProcessId;
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        _loop ??= Task.Run(() => RunAsync(_stop.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 16,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                // Keep the accept loop independent from a slow/broken client
                // even if its first read happens to complete synchronously.
                var client = Task.Factory.StartNew(
                    () => HandleClientAsync(pipe, ct),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default).Unwrap();
                _clients.TryAdd(client, 0);
                _ = client.ContinueWith(
                    completed => _clients.TryRemove(completed, out _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { if (pipe != null) await pipe.DisposeAsync(); break; }
            catch { if (pipe != null) await pipe.DisposeAsync(); /* one broken client must not stop the host */ }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                var line = await IpcPipeProtocol.ReadLineAsync(pipe, ct).ConfigureAwait(false);
                var response = line is null || line.Length > 64 * 1024
                    ? new GameInstallIpcResponse(false, "request_too_large_or_empty", null)
                    : await HandleAsync(line).ConfigureAwait(false);
                await IpcPipeProtocol.WriteLineAsync(pipe, JsonSerializer.Serialize(response), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch { /* one broken client must not stop the host */ }
        }
    }

    private async Task<GameInstallIpcResponse> HandleAsync(string? line)
    {
        try
        {
            var request = JsonSerializer.Deserialize<GameInstallIpcRequest>(line ?? "");
            if (request == null) return new(false, "invalid_request", null);
            if (_boundParentProcessId is int boundParent)
            {
                if (request.ParentProcessId != boundParent)
                    return new(false, "parent_identity_mismatch", null);
                if (!IsProcessAlive(boundParent)) return new(false, "parent_not_alive", null);
                _coordinator.WatchParentProcess(boundParent);
                if (request.DownloadLimit is long limit)
                    DownloadLimiter.Shared.BytesPerSecond = Math.Max(0, limit);
            }
            else if (request.ParentProcessId is not null)
            {
                return new(false, "parent_identity_not_bound", null);
            }
            return request.Command.ToLowerInvariant() switch
            {
                "details" when WorkerStatus != null => new(true, null, WorkerStatus()),
                "list" or "status" => new(true, null, _coordinator.Tasks),
                "pause" or "stop" or "continue" when request.TaskId is Guid taskId
                    => new(true, null, await _coordinator.ControlAsync(taskId, request.Command).ConfigureAwait(false)),
                _ => new(false, "unsupported_command_or_missing_task_id", null),
            };
        }
        catch (Exception ex) { return new(false, ex.Message, null); }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop != null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
        }
        foreach (var client in _clients.Keys)
        {
            try { await client.ConfigureAwait(false); } catch { }
        }
        _stop.Dispose();
    }

    public static string GetDefaultPipeName() => "GenShinLauncherPlus.Install." + Environment.UserName;

    private static bool IsProcessAlive(int processId)
    {
        try { using var process = Process.GetProcessById(processId); return !process.HasExited; }
        catch { return false; }
    }
}

public static class GameInstallIpcClient
{
    internal static async Task<GameInstallWorkerStatus?> GetWorkerStatusAsync(string pipeName, long downloadLimit, CancellationToken ct)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(1500, ct).ConfigureAwait(false);
        await IpcPipeProtocol.WriteLineAsync(pipe, JsonSerializer.Serialize(new GameInstallIpcRequest("details", ParentProcessId: Environment.ProcessId, DownloadLimit: downloadLimit)), ct);
        var text = await IpcPipeProtocol.ReadLineAsync(pipe, ct);
        var response = JsonSerializer.Deserialize<GameInstallIpcResponse>(text ?? "");
        return response?.Success == true ? JsonSerializer.Deserialize<GameInstallWorkerStatus>(JsonSerializer.Serialize(response.Payload)) : null;
    }
    public static async Task<GameInstallTaskSnapshot[]?> GetTasksAsync(
        string? pipeName = null, int? parentProcessId = null, CancellationToken ct = default)
    {
        pipeName ??= GameInstallIpcServer.GetDefaultPipeName();
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.Run(() => pipe.Connect(1500), ct).ConfigureAwait(false);
        await IpcPipeProtocol.WriteLineAsync(pipe,
            JsonSerializer.Serialize(new GameInstallIpcRequest("status", null, parentProcessId)), ct).ConfigureAwait(false);
        var responseText = await IpcPipeProtocol.ReadLineAsync(pipe, ct).ConfigureAwait(false);
        var response = JsonSerializer.Deserialize<GameInstallIpcResponse>(responseText ?? "");
        if (response?.Success != true || response.Payload == null) return null;
        return JsonSerializer.Deserialize<GameInstallTaskSnapshot[]>(
            JsonSerializer.Serialize(response.Payload));
    }

    public static async Task<GameInstallControlResult?> SendCommandAsync(
        Guid taskId, string command, string? pipeName = null,
        int? parentProcessId = null, CancellationToken ct = default)
    {
        pipeName ??= GameInstallIpcServer.GetDefaultPipeName();
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.Run(() => pipe.Connect(1500), ct).ConfigureAwait(false);
        await IpcPipeProtocol.WriteLineAsync(pipe,
            JsonSerializer.Serialize(new GameInstallIpcRequest(command, taskId, parentProcessId)), ct).ConfigureAwait(false);
        var responseText = await IpcPipeProtocol.ReadLineAsync(pipe, ct).ConfigureAwait(false);
        var response = JsonSerializer.Deserialize<GameInstallIpcResponse>(responseText ?? "");
        if (response?.Success != true || response.Payload == null) return null;
        return JsonSerializer.Deserialize<GameInstallControlResult>(JsonSerializer.Serialize(response.Payload));
    }
}

internal static class IpcPipeProtocol
{
    private const int MaxLineBytes = 64 * 1024;

    public static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var buffer = new byte[1024];
        while (bytes.Count <= MaxLineBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0) return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            if (newline >= 0)
            {
                bytes.AddRange(buffer.AsSpan(0, newline).ToArray());
                return Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
            }
            bytes.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        throw new InvalidDataException("IPC request exceeds the maximum line length.");
    }

    public static async Task WriteLineAsync(Stream stream, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\n");
        await stream.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
