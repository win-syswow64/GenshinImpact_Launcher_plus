using System;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service.Update;

/// <summary>
/// The published update channel. The launcher keeps reading its own channel, and the
/// feed is injectable so the complete check path can be exercised offline.
/// </summary>
public interface ILauncherUpdateFeed
{
    Task<string> GetAsync(string kind, CancellationToken cancellationToken = default);
}

public sealed class HtmlLauncherUpdateFeed : ILauncherUpdateFeed
{
    public Task<string> GetAsync(string kind, CancellationToken cancellationToken = default)
        => HtmlHelper.GetInfoFromHtmlAsync(kind, cancellationToken);
}

/// <summary>Fixed responses, used by checks and for an offline/self-hosted channel.</summary>
public sealed class StaticLauncherUpdateFeed : ILauncherUpdateFeed
{
    private readonly Func<string, string> _provider;

    public StaticLauncherUpdateFeed(Func<string, string> provider)
        => _provider = provider ?? throw new ArgumentNullException(nameof(provider));

    public StaticLauncherUpdateFeed(string json) : this(_ => json) { }

    public Task<string> GetAsync(string kind, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_provider(kind) ?? "");
    }
}
