using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Shell;

public sealed record SingleInstanceMessage(string Kind, string Payload)
{
    public const string KindActivate = "activate";
    public const string KindArguments = "args";
}

/// <summary>
/// One-way channel used to hand a second launch's arguments (a protocol link or a
/// route) to the instance that is already running. Keeping the payload out of the
/// registry and out of command lines means a malformed or hostile link can only
/// ever be rejected by the parser, never executed.
/// </summary>
public static class SingleInstanceChannel
{
    /// <summary>Upper bound for a forwarded payload; longer input is refused.</summary>
    public const int MaxPayloadLength = 4096;

    public static string BuildPipeName(string applicationId) => $"{applicationId}.ipc";

    public static string Encode(SingleInstanceMessage message)
        => JsonConvert.SerializeObject(message) + "\n";

    public static bool TryDecode(string? line, out SingleInstanceMessage? message)
    {
        message = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        string text = line.Trim();
        if (text.Length > MaxPayloadLength) return false;
        try
        {
            var parsed = JsonConvert.DeserializeObject<SingleInstanceMessage>(text);
            if (parsed is null) return false;
            if (parsed.Kind is not (SingleInstanceMessage.KindActivate or SingleInstanceMessage.KindArguments)) return false;
            if (parsed.Payload.Length > MaxPayloadLength) return false;
            message = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static async Task<bool> TrySendAsync(
        string pipeName,
        SingleInstanceMessage message,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            await client.ConnectAsync((int)timeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            byte[] payload = Encoding.UTF8.GetBytes(Encode(message));
            await client.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await client.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Debug($"Single instance hand-off failed: {ex.GetType().Name}", "SingleInstance");
            return false;
        }
    }

    /// <summary>Listens for forwarded arguments while the launcher owns the process.</summary>
    public sealed class Server : IDisposable
    {
        private readonly string _pipeName;
        private readonly Action<SingleInstanceMessage> _handler;
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;
        private bool _disposed;

        public Server(string pipeName, Action<SingleInstanceMessage> handler)
        {
            _pipeName = pipeName;
            _handler = handler;
        }

        public void Start()
        {
            if (_loop is not null || _disposed) return;
            _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                    string line = await ReadLineAsync(server, cancellationToken).ConfigureAwait(false);
                    if (!TryDecode(line, out var message) || message is null)
                    {
                        Logger.Debug("Discarded an invalid single instance message.", "SingleInstance");
                        continue;
                    }
                    try { _handler(message); }
                    catch (Exception ex) { Logger.Warn($"Single instance handler failed: {ex.Message}", "SingleInstance"); }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Debug($"Single instance listener restarted: {ex.GetType().Name}", "SingleInstance");
                    await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        private static async Task<string> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[MaxPayloadLength * 2];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total, 1), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer[total] == (byte)'\n') break;
                total += read;
            }
            return Encoding.UTF8.GetString(buffer, 0, total);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); }
            catch { }
            try { _loop?.Wait(TimeSpan.FromSeconds(1)); }
            catch { }
            _cts.Dispose();
        }
    }
}
