using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace GenShin_Launcher_Plus.Service.Runtime;

/// <summary>Cooperative pause checkpoints shared by the launcher and its install workers.</summary>
internal static class ResourceWork
{
    private const int BufferSize = 256 * 1024;
    private static EventWaitHandle _ready = new(true, EventResetMode.ManualReset);
    private static readonly object PauseLock = new();
    private static CancellationTokenSource _onPause = new();

    private static string EventName(int ownerPid) => $"Local\\GenshinLauncherPlus.ResourceWork.{ownerPid}";

    public static void InitializeLauncher()
        => SetGate(new EventWaitHandle(true, EventResetMode.ManualReset, EventName(Environment.ProcessId)));

    public static void AttachWorker(int ownerPid)
    {
        if (EventWaitHandle.TryOpenExisting(EventName(ownerPid), out var gate)) SetGate(gate);
    }

    // Initialization happens before operations start in either process.
    private static void SetGate(EventWaitHandle gate) => Interlocked.Exchange(ref _ready, gate).Dispose();

    public static bool IsPaused => !_ready.WaitOne(0);
    public static CancellationToken PauseToken { get { lock (PauseLock) return _onPause.Token; } }

    public static void SetPaused(bool paused)
    {
        lock (PauseLock)
        {
            if (paused == IsPaused) return;
            if (paused)
            {
                _ready.Reset();
                _onPause.Cancel();
            }
            else
            {
                _onPause.Dispose();
                _onPause = new CancellationTokenSource();
                _ready.Set();
            }
        }
    }

    public static void Wait(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (IsPaused)
        {
            WaitHandle.WaitAny(new[] { _ready, ct.WaitHandle });
            ct.ThrowIfCancellationRequested();
        }
    }

    public static async ValueTask WaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (IsPaused)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = ThreadPool.RegisterWaitForSingleObject(_ready,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(), ready, Timeout.Infinite, true);
            try { await ready.Task.WaitAsync(ct).ConfigureAwait(false); }
            finally { registration.Unregister(null); }
        }
    }

    public static async Task<byte[]> HashAsync(Stream stream, HashAlgorithmName algorithm, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(algorithm);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                await WaitAsync(ct).ConfigureAwait(false);
                int count = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false);
                if (count == 0) return hash.GetHashAndReset();
                await WaitAsync(ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static async Task CopyAsync(Stream source, Stream destination, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                await WaitAsync(ct).ConfigureAwait(false);
                int count = await source.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false);
                if (count == 0) return;
                await WaitAsync(ct).ConfigureAwait(false);
                await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

// The native patcher uses synchronous random-access callbacks. Ownership stays with the caller.
internal sealed class ResourceWorkStream(Stream inner, CancellationToken token) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set { ResourceWork.Wait(token); inner.Position = value; } }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) { ResourceWork.Wait(token); return inner.Read(buffer); }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) { ResourceWork.Wait(token); inner.Write(buffer); }
    public override long Seek(long offset, SeekOrigin origin) { ResourceWork.Wait(token); return inner.Seek(offset, origin); }
    public override void SetLength(long value) { ResourceWork.Wait(token); inner.SetLength(value); }
    public override void Flush() => inner.Flush();
}
