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
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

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
        private readonly ReleaseClient _manifestClient;
        private readonly SemaphoreSlim _stageGate = new(1, 1);
        private bool _showingUpdate;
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
            _manifestClient = manifestClient ?? new ReleaseClient(new HttpReleaseFeed(), "");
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
            cancellationToken.ThrowIfCancellationRequested();
            SetCheckPhase(UpdatePhase.Checking);
            string current = _currentVersion();
            if (Core.TestBuildSettings.Enabled)
            {
                LastMessage = "测试版本已暂停启动器版本校验与更新检查。";
                SetCheckPhase(UpdatePhase.Idle);
                Logger.Info(LastMessage, "Update");
                return new UpdateCheckResult(false, current, null, false, "", "", LastMessage);
            }
            string json;
            try
            {
                json = await _feed.GetAsync(useGlobal ? ChannelGlobal : ChannelCn, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                SetCheckPhase(UpdatePhase.Canceled);
                throw;
            }
            catch (Exception ex)
            {
                LastMessage = $"无法获取更新信息：{ex.Message}";
                SetCheckPhase(UpdatePhase.Failed);
                Logger.Warn($"Update check failed: {ex.GetType().Name}", "Update");
                return new UpdateCheckResult(false, current, null, false, "", "", LastMessage);
            }

            try
            {
                var document = JObject.Parse(json);
                LauncherReleaseDetail? detail;
                if (document.GetValue("releases", StringComparison.OrdinalIgnoreCase) is not null)
                {
                    var release = document.ToObject<LauncherReleaseInfo>()!;
                    if (!release.TryGet(RuntimeInformation.ProcessArchitecture, Installation.Type, out detail) || detail is null)
                        return CheckFailure(current, "更新源没有适用于当前架构与安装方式的版本。");
                    if (string.IsNullOrWhiteSpace(detail.Version)) detail.Version = release.Version;
                }
                else if (document.GetValue("manifest_url", StringComparison.OrdinalIgnoreCase) is not null
                    || document.GetValue("package_url", StringComparison.OrdinalIgnoreCase) is not null)
                {
                    detail = document.ToObject<LauncherReleaseDetail>()!;
                }
                else
                {
                    var model = document.ToObject<UpdateModel>()!;
                    detail = new LauncherReleaseDetail
                    {
                        Version = model.Version, Title = model.Title ?? "", Notes = model.Content ?? "",
                        Required = model.RequisiteUpdate, ManifestUrl = model.ManifestUrl ?? "",
                        PackageUrl = FirstNonEmpty(useGlobal ? model.GlobalDownloadUrl : model.DownloadUrl,
                            useGlobal ? model.DownloadUrl : model.GlobalDownloadUrl),
                        PackageHash = model.PackageHash ?? "",
                    };
                }
                if (LauncherVersion.TryParse(detail.Version) is null || LauncherVersion.TryParse(current) is null)
                    return CheckFailure(current, "更新源或当前程序的版本号无效，无法比较版本。");
                if ((!string.IsNullOrWhiteSpace(detail.Architecture)
                    && !detail.Architecture.Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(detail.InstallType)
                    && !detail.InstallType.Equals(Installation.Type.ToString(), StringComparison.OrdinalIgnoreCase)))
                    return CheckFailure(current, "更新版本与当前架构或安装方式不匹配。");

                bool available = LauncherVersion.IsNewer(detail.Version, current);
                LastMessage = available ? $"发现新版本 {detail.Version}（当前 {current}）。" : $"当前已是最新版本（{current}）。";
                // Checking must not reset the state of an in-flight staging operation.
                SetCheckPhase(available ? UpdatePhase.Ready : UpdatePhase.Idle);
                return new UpdateCheckResult(available, current, detail.Version, detail.Required,
                    detail.Title, detail.Notes, LastMessage, detail, detail.PackageUrl, detail.PackageHash);
            }
            catch (JsonException)
            {
                return CheckFailure(current, "更新源没有返回有效的版本信息。");
            }
        }

        private UpdateCheckResult CheckFailure(string current, string message)
        {
            LastMessage = message;
            SetCheckPhase(UpdatePhase.Failed);
            return new UpdateCheckResult(false, current, null, false, "", "", message);
        }

        private void SetCheckPhase(UpdatePhase phase)
        {
            if (_stageGate.CurrentCount != 0 && Phase != UpdatePhase.Applying) Phase = phase;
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
            if (!check.CanSelfUpdate) return new UpdateStageResult(false, UpdatePhase.Failed, "该版本无法自动更新，请使用完整安装包。");
            if (Phase == UpdatePhase.Applying) return new UpdateStageResult(false, UpdatePhase.Failed, "更新正在安装，请稍候。");
            string version = check.LatestVersion ?? "";
            if (LauncherVersion.TryParse(version) is null || version is "." or ".." || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return new UpdateStageResult(false, UpdatePhase.Failed, "更新版本号无效，已取消更新。");

            if (!await _stageGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                return new UpdateStageResult(false, UpdatePhase.Failed, "已有启动器更新任务正在运行。");
            Phase = UpdatePhase.Staging;
            try
            {
                string root = InstallRoot;
                string updateRoot = Path.Combine(root, "Config", "Update");
                Directory.CreateDirectory(updateRoot);
                // The exclusive handle also prevents two launcher processes from preparing the same installation.
                using var lease = new FileStream(Path.Combine(updateRoot, "prepare.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                string versionRoot = Path.Combine(updateRoot, version);
                string staging = Path.Combine(versionRoot, "staging");

                var result = check.Detail?.ManifestUrl is { Length: > 0 } manifestUrl
                    ? await StageFromManifestAsync(manifestUrl, root, version, versionRoot, staging, progress, cancellationToken)
                        .ConfigureAwait(false)
                    : await StageFromPackageAsync(check, root, version, versionRoot, staging, progress, cancellationToken)
                        .ConfigureAwait(false);

                Phase = result.Phase;
                LastMessage = result.Message;
                return result;
            }
            catch (OperationCanceledException)
            {
                Phase = UpdatePhase.Canceled;
                LastMessage = "更新已取消，可以重新下载。";
                return new UpdateStageResult(false, UpdatePhase.Canceled, LastMessage);
            }
            catch (Exception ex)
            {
                Phase = UpdatePhase.Failed;
                LastMessage = $"准备更新失败：{ex.Message}";
                Logger.Error($"Update staging failed: {ex.GetType().Name}: {ex.Message}", "Update");
                return new UpdateStageResult(false, UpdatePhase.Failed, LastMessage);
            }
            finally { _stageGate.Release(); }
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
            var (manifest, message) = await _manifestClient.GetManifestAsync(manifestUrl, cancellationToken).ConfigureAwait(false);
            if (manifest is null) return new UpdateStageResult(false, UpdatePhase.Failed, message);
            if (LauncherVersion.Compare(manifest.Version, version) != 0)
                return new UpdateStageResult(false, UpdatePhase.Failed, "发布清单版本与目标版本不一致。");

            var index = await LocalFileIndex.BuildAsync(root, _userDataRoot(), null, cancellationToken).ConfigureAwait(false);
            var plan = UpdatePlanner.Build(manifest, root, _userDataRoot(),
                RuntimeInformation.ProcessArchitecture, Installation.Type, index);
            if (!plan.CanApply) return new UpdateStageResult(false, UpdatePhase.Failed, plan.Message);

            var stagingService = new UpdateStagingService(_blobs, versionRoot) { ProgressChanged = progress };
            var staged = await stagingService.StageAsync(plan, staging, cancellationToken).ConfigureAwait(false);
            if (!staged.Success) return staged;
            cancellationToken.ThrowIfCancellationRequested();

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
            cancellationToken.ThrowIfCancellationRequested();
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
            if (Runtime.ResourceWork.IsPaused)
            {
                message = "游戏运行中，请退出游戏后再重启安装更新。";
                return false;
            }
            if (Phase == UpdatePhase.Applying || !_stageGate.Wait(0))
            {
                message = "已有启动器更新任务正在运行。";
                return false;
            }
            try
            {
                string updateRoot = Path.Combine(InstallRoot, "Config", "Update");
                Directory.CreateDirectory(updateRoot);
                using var lease = new FileStream(Path.Combine(updateRoot, "prepare.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                return ApplyPrepared(check, stagingDirectory, out message);
            }
            catch (Exception ex)
            {
                message = $"无法启动安装更新：{ex.Message}";
                LastMessage = message;
                Phase = UpdatePhase.Failed;
                return false;
            }
            finally { _stageGate.Release(); }
        }

        private bool ApplyPrepared(UpdateCheckResult check, string stagingDirectory, out string message)
        {
            string root = InstallRoot;
            var entry = UpdateJournal.Read(UpdateJournal.PathFor(root));
            if (entry is null || entry.Files.Count == 0)
            {
                message = "没有可应用的更新记录，当前版本未改动。";
                return false;
            }
            if (!check.CanSelfUpdate
                || entry.Phase != nameof(UpdateJournalPhase.Prepared)
                || !string.Equals(Path.GetFullPath(entry.StagingDirectory), Path.GetFullPath(stagingDirectory), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFullPath(entry.InstallRoot), root, StringComparison.OrdinalIgnoreCase))
            {
                message = "更新记录尚未准备完成或暂存目录不匹配，请重新下载更新。";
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
            process.Dispose();
            message = "更新程序已启动，启动器将退出以完成替换；失败会自动回滚。";
            LastMessage = message;
            Logger.Info(message, "Update");
            return true;
        }

        /// <summary>Finishes or rolls back an update that was interrupted by a crash.</summary>
        public Task<UpdateRecoveryReport> RecoverAsync(CancellationToken cancellationToken = default)
            => new UpdateRecoveryService(InstallRoot, _userDataRoot()).RecoverAsync(cancellationToken);

        /// <summary>Automatic startup and manual checks share one update surface.</summary>
        public async Task ShowUpdateAsync(MainWindow main, bool manual = false)
        {
            if (_showingUpdate || main.MainGrid.Children.OfType<Views.UpdatePage>().Any()) return;
            _showingUpdate = true;
            try
            {
                var check = await CheckAsync(UseGlobalSource);
                if (!check.Available)
                {
                    if (manual) DialogHelper.ShowInfo(check.Message, App.Current.Language.TipsStr);
                    return;
                }
                if (!manual && App.Current.DataModel.IsCloseUpdate && !check.Required) return;
                var page = new Views.UpdatePage(check);
                Grid.SetColumnSpan(page, 2);
                Grid.SetRowSpan(page, 2);
                Panel.SetZIndex(page, 999);
                main.MainGrid.Children.Add(page);
                App.Current.IsLoadUpdated = true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Update check failed: {ex.GetType().Name}: {ex.Message}", "Update");
                if (manual) DialogHelper.ShowError(ex.Message, App.Current.Language.Error);
            }
            finally { _showingUpdate = false; }
        }

        private static string FirstNonEmpty(params string?[] values)
            => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
    }
}
