using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// A small process-wide token bucket.  Setting zero disables throttling and
/// changing the value affects the next read in every install task.
/// </summary>
public sealed class DownloadRateLimiter
{
    private readonly object _gate = new();
    private long _bytesPerSecond;
    private DateTimeOffset _nextAvailable = DateTimeOffset.UtcNow;

    public long BytesPerSecond
    {
        get { lock (_gate) return _bytesPerSecond; }
        set
        {
            lock (_gate)
            {
                _bytesPerSecond = Math.Max(0, value);
                if (_bytesPerSecond == 0) _nextAvailable = DateTimeOffset.UtcNow;
            }
        }
    }

    public async ValueTask WaitAsync(long bytes, CancellationToken ct = default)
    {
        if (bytes <= 0) return;
        TimeSpan delay;
        lock (_gate)
        {
            if (_bytesPerSecond <= 0) return;
            var now = DateTimeOffset.UtcNow;
            var start = _nextAvailable > now ? _nextAvailable : now;
            _nextAvailable = start + TimeSpan.FromSeconds((double)bytes / _bytesPerSecond);
            delay = start - now;
        }
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, ct).ConfigureAwait(false);
    }
}

public static class DownloadLimiter
{
    public static DownloadRateLimiter Shared { get; } = new();
}
