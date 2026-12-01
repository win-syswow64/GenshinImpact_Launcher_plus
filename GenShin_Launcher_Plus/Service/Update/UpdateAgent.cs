using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service.Update;

public sealed record UpdateAgentOptions(
    string InstallRoot,
    string StagingDirectory,
    string Version,
    int ProcessId,
    bool Relaunch,
    string? UserDataRoot = null,
    string? ExecutableName = null)
{
    public const string SwitchName = "--apply-update";

    /// <summary>Folder inside the staging directory that holds the agent itself; it is
    /// never part of the staged file set, so it can not be copied into the installation.</summary>
    public const string AgentFolderName = ".agent";

    public string AgentDirectory => Path.Combine(StagingDirectory, AgentFolderName);

    public static string BuildCommandLine(UpdateAgentOptions options)
    {
        var parts = new List<string>
        {
            SwitchName,
            "--install", Quote(options.InstallRoot),
            "--staging", Quote(options.StagingDirectory),
            "--version", Quote(options.Version),
            "--pid", options.ProcessId.ToString(CultureInfo.InvariantCulture),
        };
        if (options.Relaunch) parts.Add("--relaunch");
        if (!string.IsNullOrWhiteSpace(options.UserDataRoot)) { parts.Add("--user-data"); parts.Add(Quote(options.UserDataRoot!)); }
        if (!string.IsNullOrWhiteSpace(options.ExecutableName)) { parts.Add("--executable"); parts.Add(Quote(options.ExecutableName!)); }
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Strict parsing: a missing or malformed argument stops the agent instead of
    /// guessing, because guessing here would mean writing into the wrong directory.
    /// </summary>
    public static bool TryParse(string[]? args, out UpdateAgentOptions? options, out string error)
    {
        options = null;
        error = "";
        if (args is null || args.Length == 0 || !string.Equals(args[0], SwitchName, StringComparison.OrdinalIgnoreCase))
        {
            error = "不是更新代理调用。";
            return false;
        }

        string? install = null, staging = null, version = null, userData = null, executable = null;
        int pid = 0;
        bool relaunch = false;

        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i].Trim().Trim('"');
            switch (name.ToLowerInvariant())
            {
                case "--install":
                case "--staging":
                case "--version":
                case "--pid":
                case "--user-data":
                case "--executable":
                    if (i + 1 >= args.Length) { error = $"{name} 缺少取值。"; return false; }
                    string value = args[++i].Trim().Trim('"');
                    if (name.Equals("--install", StringComparison.OrdinalIgnoreCase)) install = value;
                    else if (name.Equals("--staging", StringComparison.OrdinalIgnoreCase)) staging = value;
                    else if (name.Equals("--version", StringComparison.OrdinalIgnoreCase)) version = value;
                    else if (name.Equals("--user-data", StringComparison.OrdinalIgnoreCase)) userData = value;
                    else if (name.Equals("--executable", StringComparison.OrdinalIgnoreCase)) executable = value;
                    else if (!int.TryParse(value, out pid) || pid < 0) { error = "进程号无效。"; return false; }
                    break;
                case "--relaunch":
                    relaunch = true;
                    break;
                default:
                    error = $"不支持的参数：{name}。";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(install)) { error = "--install 不能为空。"; return false; }
        if (string.IsNullOrWhiteSpace(staging)) { error = "--staging 不能为空。"; return false; }
        if (string.IsNullOrWhiteSpace(version)) { error = "--version 不能为空。"; return false; }
        if (!Path.IsPathFullyQualified(install)) { error = "--install 必须是绝对路径。"; return false; }
        if (!Path.IsPathFullyQualified(staging)) { error = "--staging 必须是绝对路径。"; return false; }

        options = new UpdateAgentOptions(install, staging, version, pid, relaunch, userData, executable);
        return true;
    }

    public static string Quote(string value) => "\"" + value.Trim('"') + "\"";
}

/// <summary>
/// Applies a staged update after the launcher exited. It runs before WPF is created,
/// works only inside the installation directory, and always leaves either the new or
/// the previous version in place - never a mixture.
/// </summary>
public static class UpdateAgent
{
    public const int Success = 0;
    public const int Failed = 1;
    public const int InvalidArguments = 2;

    public static async Task<int> RunAsync(string[] args)
    {
        if (!UpdateAgentOptions.TryParse(args, out var options, out string error) || options is null)
        {
            Console.Error.WriteLine(error);
            return InvalidArguments;
        }

        try
        {
            var result = await ApplyAsync(options).ConfigureAwait(false);
            if (!result.Applied)
            {
                Console.Error.WriteLine(result.Message);
                return Failed;
            }
            Console.WriteLine(result.Message);
            return Success;
        }
        catch (Exception ex)
        {
            Logger.Error($"Update agent failed: {ex.GetType().Name}: {ex.Message}", "Update");
            Console.Error.WriteLine(ex.Message);
            return Failed;
        }
    }

    public static async Task<UpdateApplyResult> ApplyAsync(UpdateAgentOptions options, Action<string>? log = null)
    {
        await WaitForLauncherExitAsync(options.ProcessId, log).ConfigureAwait(false);

        string updateRoot = Path.Combine(options.InstallRoot, "Config", "Update");
        Directory.CreateDirectory(updateRoot);
        using var lease = new FileStream(Path.Combine(updateRoot, "prepare.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);

        string journalPath = UpdateJournal.PathFor(options.InstallRoot);
        var entry = UpdateJournal.Read(journalPath);
        if (entry is null)
            return UpdateApplyResult.Failure($"找不到更新记录（{UpdateJournal.FileName}），未做任何改动。");
        if (!string.Equals(entry.Version, options.Version, StringComparison.OrdinalIgnoreCase))
            return UpdateApplyResult.Failure($"更新记录版本（{entry.Version}）与请求（{options.Version}）不一致，已拒绝。");
        if (!string.Equals(Path.GetFullPath(entry.StagingDirectory), Path.GetFullPath(options.StagingDirectory), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFullPath(entry.InstallRoot), Path.GetFullPath(options.InstallRoot), StringComparison.OrdinalIgnoreCase))
            return UpdateApplyResult.Failure("更新记录与请求的目录不一致，已拒绝。");

        string userData = options.UserDataRoot ?? Path.Combine(options.InstallRoot, "UserData");
        var applier = new UpdateApplier(options.InstallRoot, userData);
        var result = await applier.ApplyAsync(entry).ConfigureAwait(false);
        log?.Invoke(result.Message);

        if (result.Applied && options.Relaunch)
            Relaunch(options);
        return result;
    }

    /// <summary>Waits for the launcher to release its files. A process that already
    /// exited counts as finished; the wait is bounded so a hung process cannot block
    /// the update forever.</summary>
    public static async Task WaitForLauncherExitAsync(int processId, Action<string>? log = null, TimeSpan? timeout = null)
    {
        if (processId <= 0) return;
        TimeSpan limit = timeout ?? TimeSpan.FromMinutes(2);
        try
        {
            using var process = Process.GetProcessById(processId);
            var completed = await Task.Run(() =>
            {
                try { return process.WaitForExit((int)limit.TotalMilliseconds); }
                catch { return true; }
            }).ConfigureAwait(false);
            if (!completed) throw new TimeoutException("启动器仍在运行，已停止安装更新。");
        }
        catch (ArgumentException)
        {
            // The process is already gone.
        }
        catch (InvalidOperationException)
        {
        }
        catch (TimeoutException) { throw; }
        catch (Exception ex)
        {
            Logger.Debug($"Waiting for the launcher failed: {ex.GetType().Name}", "Update");
        }
    }

    private static void Relaunch(UpdateAgentOptions options)
    {
        string name = string.IsNullOrWhiteSpace(options.ExecutableName)
            ? Path.GetFileName(Environment.ProcessPath) ?? ""
            : options.ExecutableName!;
        if (string.IsNullOrWhiteSpace(name)) return;
        string executable = Path.Combine(options.InstallRoot, name);
        if (!File.Exists(executable))
        {
            string? fallback = Directory.EnumerateFiles(options.InstallRoot, "*.exe", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(x => Path.GetFileName(x).StartsWith("GenshinLauncherPlus", StringComparison.OrdinalIgnoreCase));
            if (fallback is null) return;
            executable = fallback;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = options.InstallRoot,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Logger.Warn($"Relaunch after update failed: {ex.GetType().Name}", "Update");
        }
    }
}

/// <summary>Runs the current updater from a separate directory with its managed
/// runtime dependencies. The agent can replace every installed file after exit.</summary>
public static class UpdateHandoff
{
    public static string? ResolveAgentExecutable(UpdateAgentOptions options, string currentExecutable)
    {
        string name = string.IsNullOrWhiteSpace(options.ExecutableName)
            ? Path.GetFileName(currentExecutable)
            : options.ExecutableName!;
        try
        {
            Directory.CreateDirectory(options.AgentDirectory);
            string sourceRoot = Path.GetDirectoryName(Path.GetFullPath(currentExecutable))!;
            foreach (string source in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.TopDirectoryOnly))
            {
                string extension = Path.GetExtension(source);
                if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                    && !extension.Equals(".json", StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(source, Path.Combine(options.AgentDirectory, Path.GetFileName(source)), true);
            }
            string copy = Path.Combine(options.AgentDirectory, name);
            File.Copy(currentExecutable, copy, true);
            return copy;
        }
        catch (Exception ex)
        {
            Logger.Error($"Update agent could not be prepared: {ex.GetType().Name}", "Update");
            return null;
        }
    }

    public static Process? Start(UpdateAgentOptions options, string currentExecutable)
    {
        string? agent = ResolveAgentExecutable(options, currentExecutable);
        if (agent is null) return null;
        try
        {
            return Process.Start(new ProcessStartInfo
            {
                FileName = agent,
                Arguments = UpdateAgentOptions.BuildCommandLine(options),
                WorkingDirectory = options.InstallRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch (Exception ex)
        {
            Logger.Error($"Update agent could not be started: {ex.GetType().Name}", "Update");
            return null;
        }
    }
}
