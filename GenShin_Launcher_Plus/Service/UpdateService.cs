using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.IService;
using GenShin_Launcher_Plus.Service.Shell;
using GenShin_Launcher_Plus.Service.Update;
using GenShin_Launcher_Plus.ViewModels;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service
{
    /// <summary>
    /// The launcher's own update flow: read the published channel, stage and verify
    /// the new version, then hand the switch to the update agent. Nothing is written
    /// into the installation before it is verified, and a failed switch restores the
    /// previous files, so a runnable version is always left behind.
    /// </summary>
    public class UpdateService : IUpdateService
    {
        public const string ChannelCn = "UpdateCN";
        public const string ChannelGlobal = "UpdateGlobal";

        private readonly ILauncherUpdateFeed _feed;
        private readonly ReleaseClient? _manifestClient;
        private readonly IUpdateBlobSource _blobs;
        private readonly Func<string> _installRoot;
        private readonly Func<string> _userDataRoot;
        private readonly Func<string> _currentVersion;

        public UpdateService(
            ILauncherUpdateFeed? feed = null,
            ReleaseClient? manifestClient = null,
            IUpdateBlobSource? blobSource = null,
            Func<string>? installRoot = null,
            Func<string>? userDataRoot = null,
            Func<string>? currentVersion = null)
        {
            _feed = feed ?? new HtmlLauncherUpdateFeed();
            _manifestClient = manifestClient;
            _blobs = blobSource ?? new HttpBlobSource();
            _installRoot = installRoot ?? (() => AppContext.BaseDirectory);
            _userDataRoot = userDataRoot ?? (() => UserDataLocation.Resolve());
            _currentVersion = currentVersion
                              ?? (() => typeof(UpdateService).Assembly.GetName().Version?.ToString() ?? "");
        }

        public UpdatePhase Phase { get; private set; } = UpdatePhase.Idle;

        public string LastMessage { get; private set; } = "";

        public bool UseGlobalSource { get; set; }

        public string InstallRoot => Path.GetFullPath(_installRoot());

        public LauncherInstallation Installation => LauncherInstallLayout.Detect(InstallRoot, null, _currentVersion());

        /// <summary>Reads the published channel and decides whether a newer version exists.</summary>
        public async Task<UpdateCheckResult> CheckAsync(bool useGlobal = false, CancellationToken cancellationToken = default)
        {
            Phase = UpdatePhase.Checking;
            string current = _currentVersion();
            if (Core.TestBuildSettings.Enabled)
            {
                LastMessage = "测试版本已暂停启动器版本校验与更新检查。";
                Phase = UpdatePhase.Idle;
                Logger.Info(LastMessage, "Update");
                return new UpdateCheckResult(false, current, null, false, "", "", LastMessage);
            }
            string json;
            try
            {
                json = await _feed.GetAsync(useGlobal ? ChannelGlobal : ChannelCn, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LastMessage = $"无法获取更新信息：{ex.Message}";
                Phase = UpdatePhase.Failed;
                Logger.Warn($"Update check failed: {ex.GetType().Name}", "Update");
                return new UpdateCheckResult(false, current, null, false, "", "", LastMessage);
            }

            UpdateModel? model = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(json)) model = JsonConvert.DeserializeObject<UpdateModel>(json);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Update info could not be parsed: {ex.GetType().Name}", "Update");
            }

            if (model is null || string.IsNullOrWhiteSpace(model.Version))
            {
                LastMessage = "更新源没有返回有效的版本信息。";
                Phase = UpdatePhase.Idle;
                return new UpdateCheckResult(false, current, null, false, "", "", LastMessage);
            }

            // Only a strictly newer numeric version starts an update; an unparsable
            // version on either side is reported instead of guessing.
            bool available = LauncherVersion.IsNewer(model.Version, current);
            string packageUrl = FirstNonEmpty(useGlobal ? model.GlobalDownloadUrl : model.DownloadUrl,
                useGlobal ? model.DownloadUrl : model.GlobalDownloadUrl);

            LauncherReleaseDetail? detail = string.IsNullOrWhiteSpace(model.ManifestUrl)
                ? null
                : new LauncherReleaseDetail
                {
                    Version = model.Version,
                    ManifestUrl = model.ManifestUrl!,
                    Title = model.Title ?? "",
                    Notes = model.Content ?? "",
                    Required = model.RequisiteUpdate,
                    InstallType = Installation.Type.ToString(),
                };

            string message = available
                ? $"发现新版本 {model.Version}（当前 {current}）" + (model.RequisiteUpdate ? "，此为必须更新。" : "。")
                : $"当前已是最新版本（{current}）。";
            LastMessage = message;
            Phase = available ? UpdatePhase.Ready : UpdatePhase.Idle;
            Logger.Info($"Update check: {message} (channel={(useGlobal ? ChannelGlobal : ChannelCn)})", "Update");
            return new UpdateCheckResult(available, current, model.Version, model.RequisiteUpdate,
                model.Title ?? "", model.Content ?? "", message, detail, packageUrl, model.PackageHash);
        }

        /// <summary>
        /// Downloads and verifies the new version into a staging directory and records
        /// the plan. The installation is not modified here.
        /// </summary>
        public async Task<UpdateStageResult> StageAsync(
            UpdateCheckResult check,
            Action<long, long>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!check.Available) return new UpdateStageResult(false, UpdatePhase.Idle, "没有可安装的更新。");
            string version = check.LatestVersion ?? "";
            if (string.IsNullOrWhiteSpace(version) || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return new UpdateStageResult(false, UpdatePhase.Failed, "更新版本号无效，已取消更新。");

            Phase = UpdatePhase.Staging;
            try
            {
                string root = InstallRoot;
                string versionRoot = Path.Combine(root, "Config", "Update", version);
                string staging = Path.Combine(versionRoot, "staging");

                var result = check.Detail?.ManifestUrl is { Length: > 0 } manifestUrl && _manifestClient is not null
                    ? await StageFromManifestAsync(manifestUrl, root, version, versionRoot, staging, progress, cancellationToken)
                        .ConfigureAwait(false)
                    : await StageFromPackageAsync(check, root, version, versionRoot, staging, progress, cancellationToken)
                        .ConfigureAwait(false);

                Phase = result.Success ? UpdatePhase.Ready : UpdatePhase.Failed;
                LastMessage = result.Message;
                return result;
            }
            catch (OperationCanceledException)
            {
                Phase = UpdatePhase.Failed;
                LastMessage = "更新已取消，当前版本未改动。";
                return new UpdateStageResult(false, UpdatePhase.Failed, LastMessage);
            }
            catch (Exception ex)
            {
                Phase = UpdatePhase.Failed;
                LastMessage = $"准备更新失败：{ex.Message}";
                Logger.Error($"Update staging failed: {ex.GetType().Name}: {ex.Message}", "Update");
                return new UpdateStageResult(false, UpdatePhase.Failed, LastMessage);
            }
        }

        private async Task<UpdateStageResult> StageFromManifestAsync(
            string manifestUrl,
            string root,
            string version,
            string versionRoot,
            string staging,
            Action<long, long>? progress,
            CancellationToken cancellationToken)
        {
            var (manifest, message) = await _manifestClient!.GetManifestAsync(manifestUrl, cancellationToken).ConfigureAwait(false);
            if (manifest is null) return new UpdateStageResult(false, UpdatePhase.Failed, message);

            var index = await LocalFileIndex.BuildAsync(root, _userDataRoot(), null, cancellationToken).ConfigureAwait(false);
            var plan = UpdatePlanner.Build(manifest, root, _userDataRoot(),
                RuntimeInformation.ProcessArchitecture, Installation.Type, index);
            if (!plan.CanApply) return new UpdateStageResult(false, UpdatePhase.Failed, plan.Message);

            var stagingService = new UpdateStagingService(_blobs, versionRoot) { ProgressChanged = progress };
            var staged = await stagingService.StageAsync(plan, staging, cancellationToken).ConfigureAwait(false);
            if (!staged.Success) return staged;

            WriteJournal(root, version, staging, plan.Reuse.Concat(plan.Download)
                .Select(x => new UpdatePlanFileEntry { Path = x.RelativePath, Size = x.Size, Hash = x.Hash })
                .ToList(), plan.Deletions);

            return new UpdateStageResult(true, UpdatePhase.Ready, plan.Message, staging,
                staged.StagedFiles.ToArray());
        }

        private async Task<UpdateStageResult> StageFromPackageAsync(
            UpdateCheckResult check,
            string root,
            string version,
            string versionRoot,
            string staging,
            Action<long, long>? progress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(check.PackageUrl))
                return new UpdateStageResult(false, UpdatePhase.Failed, "更新源没有提供下载地址。");

            Directory.CreateDirectory(versionRoot);
            string package = Path.Combine(versionRoot, UpdatePackage.PackageFileName);
            if (File.Exists(package))
            {
                try { File.Delete(package); } catch { }
            }

            bool fetched = await _blobs.FetchAsync(check.PackageUrl!, package, progress, cancellationToken).ConfigureAwait(false);
            if (!fetched) return new UpdateStageResult(false, UpdatePhase.Failed, "无法下载更新包。");

            string hashNote;
            if (!string.IsNullOrWhiteSpace(check.PackageHash))
            {
                var (ok, _) = await UpdateHashes
                    .VerifyFileAsync(package, 0, check.PackageHash!, cancellationToken)
                    .ConfigureAwait(false);
                if (!ok)
                {
                    try { File.Delete(package); } catch { }
                    return new UpdateStageResult(false, UpdatePhase.Failed, "更新包校验失败，已删除下载内容并保留当前版本。");
                }
                hashNote = "更新包哈希已校验。";
            }
            else
            {
                string computed = await UpdateHashes.ComputeFileAsync(package, cancellationToken).ConfigureAwait(false);
                hashNote = $"更新源未提供校验值，本次下载的 SHA-256 为 {computed}。";
                Logger.Warn($"Update package was not signed by the channel: {computed}", "Update");
            }

            var extraction = await UpdatePackage
                .ExtractAsync(package, staging, _userDataRoot(), cancellationToken)
                .ConfigureAwait(false);
            if (!extraction.Success) return new UpdateStageResult(false, UpdatePhase.Failed, extraction.Message);

            WriteJournal(root, version, staging, extraction.Files.ToList(), Array.Empty<string>());
            return new UpdateStageResult(true, UpdatePhase.Ready,
                $"{extraction.Message} {hashNote}", staging,
                extraction.Files.Select(x => x.Path).ToArray());
        }

        private static void WriteJournal(
            string root,
            string version,
            string staging,
            System.Collections.Generic.List<UpdatePlanFileEntry> files,
            System.Collections.Generic.IReadOnlyList<string> deletions)
        {
            string backup = Path.Combine(root, "Config", "Update", "backup", version);
            var entry = new UpdateJournalEntry
            {
                Version = version,
                Phase = nameof(UpdateJournalPhase.Prepared),
                InstallRoot = root,
                StagingDirectory = staging,
                BackupDirectory = backup,
                Files = files,
                Deletions = deletions.ToList(),
                Message = "已暂存并校验，等待重启完成替换。",
            };
            UpdateJournal.Write(UpdateJournal.PathFor(root), entry);
        }

        /// <summary>
        /// Starts the agent that performs the switch after this process exits. The
        /// staged version is applied; a failure restores the previous files.
        /// </summary>
        public bool Apply(UpdateCheckResult check, string stagingDirectory, out string message)
        {
            string root = InstallRoot;
            var entry = UpdateJournal.Read(UpdateJournal.PathFor(root));
            if (entry is null || entry.Files.Count == 0)
            {
                message = "没有可应用的更新记录，当前版本未改动。";
                return false;
            }
            if (!string.Equals(entry.Version, check.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                message = $"更新记录版本（{entry.Version}）与目标版本（{check.LatestVersion}）不一致，已拒绝。";
                return false;
            }

            string executable = Path.Combine(root, Path.GetFileName(Environment.ProcessPath) ?? "GenshinLauncherPlus.exe");
            var options = new UpdateAgentOptions(
                root, stagingDirectory, entry.Version, Environment.ProcessId,
                Relaunch: true, _userDataRoot(), Path.GetFileName(executable));

            var process = UpdateHandoff.Start(options, executable);
            if (process is null)
            {
                message = "无法启动更新程序，当前版本保持可用。";
                Phase = UpdatePhase.Failed;
                LastMessage = message;
                return false;
            }

            Phase = UpdatePhase.Applying;
            message = "更新程序已启动，启动器将退出以完成替换；失败会自动回滚。";
            LastMessage = message;
            Logger.Info(message, "Update");
            return true;
        }

        /// <summary>Finishes or rolls back an update that was interrupted by a crash.</summary>
        public Task<UpdateRecoveryReport> RecoverAsync(CancellationToken cancellationToken = default)
            => new UpdateRecoveryService(InstallRoot, _userDataRoot()).RecoverAsync(cancellationToken);

        public async void CheckUpdate(MainWindow main)
        {
            try
            {
                var check = await CheckAsync(UseGlobalSource);
                if (!check.Available || App.Current.IsLoadUpdated) return;

                Logger.Info($"New version available: {check.CurrentVersion} -> {check.LatestVersion} (req={check.Required})", "Update");
                if (App.Current.DataModel.IsCloseUpdate && !check.Required) return;

                App.Current.UpdateObject = new UpdateModel
                {
                    Version = check.LatestVersion ?? "",
                    Title = check.Title,
                    Content = check.Notes,
                    RequisiteUpdate = check.Required,
                    DownloadUrl = check.PackageUrl ?? "",
                    GlobalDownloadUrl = check.PackageUrl ?? "",
                };

                var updatePage = new Views.UpdatePage();
                Grid.SetColumnSpan(updatePage, 2);
                Grid.SetRowSpan(updatePage, 2);
                Panel.SetZIndex(updatePage, 999);
                main.MainGrid.Children.Add(updatePage);
                App.Current.IsLoadUpdated = true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Update check failed: {ex.GetType().Name}: {ex.Message}", "Update");
            }
        }

        public async void UpdateRun(UpdatePageViewModel vm)
        {
            if (!vm.ButtonIsEnabled)
            {
                DialogHelper.ShowInfo(App.Current.Language.RepWarnStr, App.Current.Language.TipsStr);
                return;
            }

            vm.ButtonIsEnabled = false;
            vm.ViewControlVisibility = Visibility.Visible;
            try
            {
                UseGlobalSource = vm.UseGlobalUrlCheck;
                var check = await CheckAsync(vm.UseGlobalUrlCheck);
                if (!check.Available)
                {
                    DialogHelper.ShowError(check.Message, App.Current.Language.Error);
                    return;
                }
                if (!check.CanSelfUpdate)
                {
                    DialogHelper.ShowError("该版本要求使用安装包更新，已停止自动更新。", App.Current.Language.Error);
                    return;
                }

                var staged = await StageAsync(check, (done, total) =>
                {
                    if (total > 0) vm.DFC.DownloadBarMax = total;
                    vm.DFC.DownloadBarValue = done;
                    vm.DFC.SetProgressBar();
                });
                vm.ViewControlVisibility = Visibility.Collapsed;
                if (!staged.Success)
                {
                    DialogHelper.ShowError(staged.Message, App.Current.Language.Error);
                    return;
                }

                string question = $"{staged.Message} 是否立即重启完成安装？";
                if (!DialogHelper.ShowYesNo(question, App.Current.Language.TipsStr))
                {
                    vm.ButtonIsEnabled = true;
                    return;
                }

                if (Apply(check, staged.StagingDirectory!, out string message))
                {
                    Environment.Exit(0);
                    return;
                }
                DialogHelper.ShowError(message, App.Current.Language.Error);
            }
            catch (Exception ex)
            {
                Logger.Error($"Update failed: {ex.GetType().Name}: {ex.Message}", "Update");
                DialogHelper.ShowError(ex.Message, App.Current.Language.Error);
            }
            finally
            {
                vm.ViewControlVisibility = Visibility.Collapsed;
                vm.ButtonIsEnabled = true;
            }
        }

        private static string FirstNonEmpty(params string?[] values)
            => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
    }
}
