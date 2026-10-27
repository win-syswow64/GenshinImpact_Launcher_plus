using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Update;

namespace GenShin_Launcher_Plus.Core;

/// <summary>Enabled only by publishing with -p:TestBuild=true.</summary>
internal static class TestBuildSettings
{
    public static bool Enabled
    {
        get
        {
#if GLP_TEST_BUILD
            return true;
#else
            return false;
#endif
        }
    }

    public static void Initialize()
    {
        if (!Enabled) return;
        Logger.SetFileThreshold(LogLevel.Debug);
        Logger.Info("Test build: launcher version checks disabled; DEBUG file logging enabled.", "TestBuild");
    }

    // Runs before user-data access and WPF construction, against the actual published apphost.
    public static async Task<int> VerifyPackageAsync()
    {
        var feed = new ForbiddenFeed();
        var service = new UpdateService(feed: feed);
        var cn = await service.CheckAsync();
        var global = await service.CheckAsync(useGlobal: true);
        Logger.Debug("TEST_BUILD_DEBUG_PROBE authkey=test-secret-value", "TestBuild");
        Logger.Info("TEST_BUILD_INFO_PROBE", "TestBuild");
        string log = Path.Combine(Logger.DirectoryPath, DateTime.Now.ToString("yyyy-MM-dd") + ".log");
        string text = File.Exists(log) ? File.ReadAllText(log) : "";
        string runtime = Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory());
        bool bundledRuntime = runtime.TrimEnd(Path.DirectorySeparatorChar).Equals(
            Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll"));
        bool logging = text.Contains("TEST_BUILD_DEBUG_PROBE", StringComparison.Ordinal)
            && text.Contains("TEST_BUILD_INFO_PROBE", StringComparison.Ordinal);
        bool redacted = !text.Contains("test-secret-value", StringComparison.Ordinal);
        bool skipped = !cn.Available && !cn.Required && !global.Available && !global.Required
            && cn.LatestVersion is null && global.LatestVersion is null && feed.Requests == 0;
        bool passed = Enabled && bundledRuntime && logging && redacted && skipped;
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "test-build-diagnostics.json"), JsonSerializer.Serialize(new
        {
            passed,
            testBuild = Enabled,
            versionChecksDisabled = skipped,
            updateFeedRequests = feed.Requests,
            debugAndInfoLogsWritten = logging,
            logSecretRedacted = redacted,
            bundledRuntime,
            framework = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            currentVersion = typeof(TestBuildSettings).Assembly.GetName().Version?.ToString(),
        }, new JsonSerializerOptions { WriteIndented = true }));
        return passed ? 0 : 1;
    }

    private sealed class ForbiddenFeed : ILauncherUpdateFeed
    {
        public int Requests { get; private set; }
        public Task<string> GetAsync(string kind, CancellationToken cancellationToken = default)
        {
            Requests++;
            throw new InvalidOperationException("Test builds must not contact the launcher update feed.");
        }
    }
}
