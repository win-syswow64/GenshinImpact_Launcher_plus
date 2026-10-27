using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Shell;
using GenShin_Launcher_Plus.Service.Update;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed class ToolVisibilityRow : ObservableObject
{
    public ToolVisibilityRow(string id, string title, string category, bool isVisible)
    {
        Id = id;
        Title = title;
        Category = category;
        _isVisible = isVisible;
    }

    public string Id { get; }
    public string Title { get; }
    public string Category { get; }

    private bool _isVisible;
    public bool IsVisible { get => _isVisible; set => SetProperty(ref _isVisible, value); }
}

public sealed class ToolParameterRow : ObservableObject
{
    public ToolParameterRow(string toolId, string key, string displayName, string text, string hint)
    {
        ToolId = toolId;
        Key = key;
        DisplayName = displayName;
        _text = text;
        Hint = hint;
    }

    public string ToolId { get; }
    public string Key { get; }
    public string DisplayName { get; }
    public string Hint { get; }

    private string _text;
    public string Text { get => _text; set => SetProperty(ref _text, value); }
}

/// <summary>
/// View-model for the shell tools page: tray/close behaviour, protocol
/// registration, user data migration, cache cleanup, tool visibility and
/// parameters, and the reference-setting map. Every action writes only after the
/// corresponding check passed and reports what actually happened.
/// </summary>
public sealed class ShellToolsPageViewModel : ObservableObject
{
    private readonly UserDataMigrationService _migration;
    private readonly CacheCleanupService _cleanup;
    private readonly ToolboxSettingsService _toolbox;
    private readonly UrlProtocolService _protocol;
    private readonly StartupHealthService _health;
    private readonly IShellPreferences _preferences;
    private readonly UpdateService _update;
    private readonly InstallService _install;
    private readonly UninstallService _uninstall;
    private readonly LogFeedbackService _logFeedback;
    private readonly string _auditRoot;

    public ShellToolsPageViewModel(
        string section,
        UserDataMigrationService migration,
        CacheCleanupService cleanup,
        ToolboxSettingsService toolbox,
        UrlProtocolService protocol,
        StartupHealthService health,
        IShellPreferences preferences,
        UpdateService? update = null,
        InstallService? install = null,
        UninstallService? uninstall = null,
        LogFeedbackService? logFeedback = null,
        string? auditRoot = null)
    {
        Section = string.IsNullOrWhiteSpace(section) ? "tray" : section.Trim().ToLowerInvariant();
        _auditRoot = string.IsNullOrWhiteSpace(auditRoot) ? preferences.BaseDirectory : Path.GetFullPath(auditRoot!);
        _migration = migration;
        _cleanup = cleanup;
        _toolbox = toolbox;
        _protocol = protocol;
        _health = health;
        _preferences = preferences;
        _update = update ?? new UpdateService(installRoot: () => preferences.BaseDirectory,
            userDataRoot: () => preferences.DataRoot);
        _install = install ?? new InstallService(
            new MemoryInstallRegistry(), new MemoryShortcutStore(),
            new[] { preferences.DataRoot }, Path.GetFileName(Environment.ProcessPath));
        _uninstall = uninstall ?? new UninstallService(
            new MemoryInstallRegistry(), new MemoryShortcutStore(),
            new[] { preferences.DataRoot });
        _logFeedback = logFeedback ?? new LogFeedbackService(
            Path.Combine(preferences.BaseDirectory, "Logs"),
            () => DescribeInstallation());

        // Tray section
        _showTrayIcon = preferences.ShowTrayIcon;
        _closeBehaviorIndex = Math.Clamp(preferences.CloseBehavior, 0, 2);
        _trayNotifications = preferences.TrayNotifications;

        // User data section
        _dataRoot = preferences.DataRoot;

        // Protocol section
        _testLink = ShellActionParser.ProtocolPrefix + "startgame/" + GameBiz.genshin_cn;
        RefreshProtocolState();

        // Toolbox
        foreach (var feature in LauncherFeatureCatalog.All)
            Tools.Add(new ToolVisibilityRow(feature.Id, feature.Title, feature.Category, toolbox.IsToolVisible(feature.Id)));
        Parameters.Add(new ToolParameterRow("protocol", ToolboxSettingsService.ProtocolEnabledKey, "注册快捷启动链接",
            (toolbox.GetParameter("protocol", ToolboxSettingsService.ProtocolEnabledKey) ?? "true"), "关闭后启动器不再注册协议。"));
        Parameters.Add(new ToolParameterRow("tray", ToolboxSettingsService.TrayNotificationKey, "隐藏到托盘时显示通知",
            (toolbox.GetParameter("tray", ToolboxSettingsService.TrayNotificationKey) ?? "true"), "布尔值，可留空使用默认。"));
        Parameters.Add(new ToolParameterRow("background", ToolboxSettingsService.BackgroundVolumeKey, "背景视频音量（0–100）",
            (toolbox.GetParameter("background", ToolboxSettingsService.BackgroundVolumeKey) ?? BackgroundPlaybackState.DefaultVolume.ToString()), "整数，超出范围时回退默认。"));
        Parameters.Add(new ToolParameterRow("background", ToolboxSettingsService.BackgroundMuteKey, "背景视频静音",
            (toolbox.GetParameter("background", ToolboxSettingsService.BackgroundMuteKey) ?? "true"), "布尔值。"));
        Parameters.Add(new ToolParameterRow("cleanup", ToolboxSettingsService.CleanupKeepLogsKey, "保留日志文件数（1–30）",
            (toolbox.GetParameter("cleanup", ToolboxSettingsService.CleanupKeepLogsKey) ?? "3"), "整数，非法值回退为 3。"));

        // Settings map
        foreach (var mapping in SettingCatalog.All) SettingRows.Add(mapping);

        ScanCache();
        CheckPlan();
        RunHealthCheck();
    }

    // === Update, installation and feedback ===

    public LauncherInstallation Installation => _update.Installation;

    public string InstallSummary => $"当前版本 {Installation.Version} · {Installation.Type}（{Installation.TypeReason}）";

    public string InstallPathText => Installation.Root;

    private string _updateStatusText = "尚未检查更新。";
    public string UpdateStatusText { get => _updateStatusText; private set => SetProperty(ref _updateStatusText, value); }

    public ObservableCollection<AuditEntry> PlatformRows { get; } = new();

    private string _platformSummary = "尚未复核平台矩阵。";
    public string PlatformSummary { get => _platformSummary; private set => SetProperty(ref _platformSummary, value); }

    public ObservableCollection<AuditEntry> PortRows { get; } = new();

    private string _portSummary = "尚未复核对等核销。";
    public string PortSummary { get => _portSummary; private set => SetProperty(ref _portSummary, value); }

    private string _feedbackSummary = "尚未生成预览。";
    public string FeedbackSummary { get => _feedbackSummary; private set => SetProperty(ref _feedbackSummary, value); }

    private string _feedbackPreview = "";
    public string FeedbackPreview { get => _feedbackPreview; private set => SetProperty(ref _feedbackPreview, value); }

    public string FeedbackTargetText => $"导出位置由你选择；内容会先脱敏。日志目录：{Path.Combine(_preferences.BaseDirectory, "Logs")}";

    private UpdateCheckResult? _stagedCheck;
    private string? _stagedDirectory;

    public bool HasStagedUpdate => _stagedCheck is not null && _stagedDirectory is not null;

    private string _installTargetRoot = "";
    public string InstallTargetRoot { get => _installTargetRoot; set => SetProperty(ref _installTargetRoot, value); }

    private bool _removeSourceAfterInstall;
    public bool RemoveSourceAfterInstall { get => _removeSourceAfterInstall; set => SetProperty(ref _removeSourceAfterInstall, value); }

    public async Task<bool> CheckForUpdatesAsync()
    {
        var check = await _update.CheckAsync(UseGlobalSource);
        UpdateStatusText = check.Message;
        return check.Available;
    }

    public bool UseGlobalSource { get; set; }

    /// <summary>Downloads and verifies the new version without touching the installation.</summary>
    public async Task<bool> StageUpdateAsync()
    {
        var check = await _update.CheckAsync(UseGlobalSource);
        if (!check.Available)
        {
            UpdateStatusText = check.Message;
            return false;
        }

        var staged = await _update.StageAsync(check);
        UpdateStatusText = staged.Message;
        if (!staged.Success) return false;

        _stagedCheck = check;
        _stagedDirectory = staged.StagingDirectory;
        OnPropertyChanged(nameof(HasStagedUpdate));
        return true;
    }

    /// <summary>Starts the update agent; the caller exits afterwards so files are released.</summary>
    public bool ApplyStagedUpdate(out string message)
    {
        if (_stagedCheck is null || _stagedDirectory is null)
        {
            message = "没有已暂存的更新。";
            return false;
        }
        bool applied = _update.Apply(_stagedCheck, _stagedDirectory, out message);
        UpdateStatusText = message;
        return applied;
    }

    public void RunPlatformAudit()
    {
        var report = PlatformMatrix.Audit(_auditRoot, _preferences.BaseDirectory);
        PlatformRows.Clear();
        foreach (var entry in report.Entries) PlatformRows.Add(entry);
        PlatformSummary = report.Summary;
    }

    public void RunPortAudit()
    {
        var report = PortEquivalenceAudit.Audit(_auditRoot);
        PortRows.Clear();
        foreach (var entry in report.Entries) PortRows.Add(entry);
        PortSummary = report.Summary;
    }

    public async Task<bool> InstallToAsync(string targetRoot, bool removeSourceAfterInstall)
    {
        var request = new InstallRequest(_preferences.BaseDirectory, targetRoot,
            LauncherInstallType.Setup, StartMenuShortcut: true, DesktopShortcut: false,
            RemoveSourceAfterInstall: removeSourceAfterInstall);
        var plan = _install.Plan(request, _preferences.DataRoot);
        if (!plan.CanInstall)
        {
            UpdateStatusText = plan.Message;
            return false;
        }

        var result = await _install.InstallAsync(plan, request);
        UpdateStatusText = result.Message;
        return result.Success;
    }

    /// <summary>Starts the uninstall agent; the caller exits so the files are released.</summary>
    public bool Uninstall(out string message)
    {
        var request = new UninstallRequest(Installation.Root, _preferences.DataRoot);
        var plan = _uninstall.Plan(request);
        if (!plan.CanUninstall)
        {
            message = plan.Message;
            UpdateStatusText = message;
            return false;
        }

        var options = new UninstallAgentOptions(Installation.Root, Environment.ProcessId,
            _preferences.DataRoot, RemoveUserData: false);
        var process = UninstallAgent.Start(options, Installation.ExecutablePath);
        if (process is null)
        {
            message = "无法启动卸载程序，未删除任何文件。";
            UpdateStatusText = message;
            return false;
        }

        message = $"{plan.Message} 卸载程序已启动，启动器即将退出。";
        UpdateStatusText = message;
        return true;
    }

    public void CollectFeedback()
    {
        var bundle = _logFeedback.Collect();
        FeedbackPreview = bundle.Preview;
        FeedbackSummary = bundle.Summary;
    }

    public bool ExportFeedback(string targetPath)
    {
        var bundle = _logFeedback.Collect();
        FeedbackPreview = bundle.Preview;
        var result = _logFeedback.Export(bundle, targetPath);
        FeedbackSummary = result.Message;
        return result.Success;
    }

    private string DescribeInstallation()
        => LogFeedbackService.DescribeEnvironment(
            Installation.Root, _preferences.DataRoot, Installation.Type.ToString());

    public string Section { get; }

    public string Title => Section switch
    {
        "protocol" => "快捷启动链接",
        "backup" => "用户数据目录迁移",
        "download-settings" => "下载与文件管理",
        "toolbox" => "工具与界面配置",
        "update" => "更新与发行",
        "feedback" => "日志与反馈",
        _ => "托盘与关闭行为",
    };

    public string Description => Section switch
    {
        "protocol" => "注册启动器自己的链接协议；链接只映射到已定义动作，参数会先校验再交给启动流程。",
        "backup" => "把用户数据整体迁移到其他磁盘：先检查空间与目标，再暂存复制、校验、原子切换，失败回滚并保留原目录。",
        "download-settings" => "显示各类缓存的实际占用；正在下载或正在使用的缓存会被标记并跳过，用户数据永不参与清理。",
        "toolbox" => "隐藏不使用的功能入口，并配置真被消费的参数；非法或空参数会回退默认值并说明原因。",
        "update" => "更新先暂存并逐文件校验，再退出重启完成替换；任一步失败都回滚到可运行的版本。安装与卸载不会触碰游戏目录，用户数据默认保留。",
        "feedback" => "把日志交给开发者之前先脱敏并预览；导出与提交都由你发起，启动器不会自动上传任何内容。",
        _ => "区分“隐藏到托盘”和“退出”：隐藏不会中断下载，退出会按既有语义停止安装任务。",
    };

    public Visibility TrayVisible => Visible("tray");
    public Visibility ProtocolVisible => Visible("protocol");
    public Visibility UserDataVisible => Visible("backup");
    public Visibility CleanupVisible => Visible("download-settings");
    public Visibility ToolboxVisible => Visible("toolbox");
    public Visibility UpdateVisible => Visible("update");
    public Visibility FeedbackVisible => Visible("feedback");
    public Visibility SettingsMapVisible => Visibility.Visible;
    public Visibility StartupVisible => Visibility.Visible;

    private Visibility Visible(string section)
        => Section == section ? Visibility.Visible : Visibility.Collapsed;

    private ICommand? _backCommand;
    public ICommand? BackCommand { get => _backCommand; set => SetProperty(ref _backCommand, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    // === Tray and close behaviour ===

    private bool _showTrayIcon;
    public bool ShowTrayIcon { get => _showTrayIcon; set => SetProperty(ref _showTrayIcon, value); }

    private int _closeBehaviorIndex;
    public int CloseBehaviorIndex { get => _closeBehaviorIndex; set => SetProperty(ref _closeBehaviorIndex, value); }

    public IReadOnlyList<string> CloseBehaviorOptions { get; } = new[] { "退出启动器", "隐藏到托盘", "最小化到任务栏" };

    private bool _trayNotifications;
    public bool TrayNotifications { get => _trayNotifications; set => SetProperty(ref _trayNotifications, value); }

    public string CloseBehaviorHint
        => CloseBehaviorPolicy.Decide((CloseBehavior)Math.Clamp(CloseBehaviorIndex, 0, 2), false, false).Action
           == WindowCloseAction.Exit
            ? "关闭窗口会退出启动器，正在进行的安装任务会被中止。"
            : CloseBehaviorPolicy.Describe(false, 0);

    public void SaveTraySettings()
    {
        _preferences.ShowTrayIcon = ShowTrayIcon;
        _preferences.CloseBehavior = Math.Clamp(CloseBehaviorIndex, 0, 2);
        _preferences.TrayNotifications = TrayNotifications;
        _preferences.ApplyTray();
        OnPropertyChanged(nameof(CloseBehaviorHint));
        StatusText = ShowTrayIcon ? "托盘设置已保存。" : "托盘设置已保存，托盘图标已关闭。";
    }

    // === Protocol ===

    private bool _protocolRegistered;
    public bool ProtocolRegistered { get => _protocolRegistered; private set => SetProperty(ref _protocolRegistered, value); }

    private string _testLink;
    public string TestLink { get => _testLink; set => SetProperty(ref _testLink, value); }

    public IReadOnlyList<string> SampleLinks => ShellActionParser.BuildSamples(GameBiz.genshin_cn);

    public void RefreshProtocolState()
    {
        bool registered = false;
        try { registered = _protocol.IsRegistered(); }
        catch { }
        ProtocolRegistered = registered;
    }

    public bool RegisterProtocol()
    {
        bool ok = _protocol.Register(out string message);
        StatusText = message;
        RefreshProtocolState();
        return ok;
    }

    public void UnregisterProtocol()
    {
        _protocol.Unregister();
        StatusText = "已取消协议注册。";
        RefreshProtocolState();
    }

    /// <summary>Parses the entered link with the real parser without launching anything.</summary>
    public bool TestProtocolLink()
    {
        var destinations = LauncherFeatureCatalog.All
            .Where(x => x.Destination is not null)
            .Select(x => x.Destination!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var result = ShellActionParser.Parse(TestLink, destinations);
        StatusText = result.Accepted && result.Action is not null
            ? $"链接有效：{result.Action.Description}。"
            : $"链接被拒绝：{result.Message}";
        return result.Accepted;
    }

    // === User data migration ===

    private string _dataRoot = "";
    public string DataRoot { get => _dataRoot; private set => SetProperty(ref _dataRoot, value); }

    private string _targetRoot = "";
    public string TargetRoot { get => _targetRoot; set => SetProperty(ref _targetRoot, value); }

    private string _planSummary = "请选择一个空的绝对路径作为新的用户数据目录。";
    public string PlanSummary { get => _planSummary; private set => SetProperty(ref _planSummary, value); }

    private bool _canMigrate;
    public bool CanMigrate { get => _canMigrate; private set => SetProperty(ref _canMigrate, value); }

    private bool _removeSourceAfterMigrate;
    public bool RemoveSourceAfterMigrate { get => _removeSourceAfterMigrate; set => SetProperty(ref _removeSourceAfterMigrate, value); }

    public void CheckPlan()
    {
        if (string.IsNullOrWhiteSpace(TargetRoot))
        {
            CanMigrate = false;
            PlanSummary = "请选择一个空的绝对路径作为新的用户数据目录。";
            return;
        }
        var plan = _migration.Plan(DataRoot, TargetRoot);
        CanMigrate = plan.CanMigrate;
        PlanSummary = plan.Summary;
    }

    public bool Migrate()
    {
        CheckPlan();
        if (!CanMigrate)
        {
            StatusText = PlanSummary;
            return false;
        }
        _migration.Schedule(DataRoot, TargetRoot, RemoveSourceAfterMigrate);
        StatusText = "已安排迁移。请关闭游戏及启动器后重新启动；所有计时和安装进程退出后才会迁移，当前仍使用原目录。";
        return true;
    }

    public void RecoverMigration()
    {
        StatusText = "迁移恢复将在下次启动、所有数据写入进程退出后自动执行。";
    }

    public void ResetToDefaultRoot()
    {
        TargetRoot = UserDataLocation.DefaultRoot;
        CheckPlan();
        if (CanMigrate) Migrate();
        else StatusText = PlanSummary;
    }

    // === Cache cleanup ===

    public ObservableCollection<CacheCategoryUsage> CacheRows { get; } = new();

    private string _cleanupStatusText = "";
    public string CleanupStatusText { get => _cleanupStatusText; set => SetProperty(ref _cleanupStatusText, value); }

    public string ReclaimableText
    {
        get
        {
            long free = CacheRows.Where(x => !x.IsInUse).Sum(x => x.Bytes);
            int blocked = CacheRows.Count(x => x.IsInUse);
            return blocked == 0
                ? $"可清理 {CacheCleanupResult.FormatSize(free)}"
                : $"可清理 {CacheCleanupResult.FormatSize(free)} · {blocked} 类正在使用已跳过";
        }
    }

    public void ScanCache()
    {
        CacheRows.Clear();
        foreach (var usage in _cleanup.Scan()) CacheRows.Add(usage);
        OnPropertyChanged(nameof(ReclaimableText));
    }

    public void CleanCache()
    {
        var result = _cleanup.Clean();
        CleanupStatusText = result.Summary;
        ScanCache();
    }

    public void CleanCategory(CacheCategoryUsage? usage)
    {
        if (usage is null) return;
        var result = _cleanup.Clean(new[] { usage.Category.Id });
        CleanupStatusText = result.Summary;
        ScanCache();
    }

    // === Toolbox ===

    public ObservableCollection<ToolVisibilityRow> Tools { get; } = new();
    public ObservableCollection<ToolParameterRow> Parameters { get; } = new();

    public string ToolboxSummary
        => $"{Tools.Count(x => x.IsVisible)} 个入口显示 · {Tools.Count(x => !x.IsVisible)} 个已隐藏";

    public void SaveToolbox()
    {
        int hidden = 0;
        foreach (var tool in Tools)
        {
            bool visible = tool.IsVisible;
            if (_toolbox.SetToolVisible(tool.Id, visible)) { if (!visible) hidden++; }
        }

        var warnings = new List<string>();
        ApplyBool("protocol", ToolboxSettingsService.ProtocolEnabledKey, "注册快捷启动链接", true, warnings);
        ApplyBool("tray", ToolboxSettingsService.TrayNotificationKey, "隐藏到托盘时显示通知", true, warnings);
        ApplyInt("background", ToolboxSettingsService.BackgroundVolumeKey, "背景视频音量", BackgroundPlaybackState.DefaultVolume, 0, 100, warnings);
        ApplyBool("background", ToolboxSettingsService.BackgroundMuteKey, "背景视频静音", true, warnings);
        ApplyInt("cleanup", ToolboxSettingsService.CleanupKeepLogsKey, "保留日志文件数", 3, 1, 30, warnings);

        OnPropertyChanged(nameof(ToolboxSummary));
        RefreshProtocolState();
        ScanCache();
        StatusText = warnings.Count == 0
            ? $"工具配置已保存（隐藏 {hidden} 项）。"
            : $"工具配置已保存；{string.Join(" ", warnings)}";
    }

    /// <summary>Empty clears the override; an invalid value is reported and never stored.</summary>
    private void ApplyBool(string toolId, string key, string label, bool fallback, List<string> warnings)
    {
        var row = Parameters.First(x => x.ToolId == toolId && x.Key == key);
        if (string.IsNullOrWhiteSpace(row.Text))
        {
            _toolbox.SetParameter(toolId, key, null);
            return;
        }
        if (!bool.TryParse(row.Text.Trim(), out bool value))
        {
            warnings.Add($"{label}“{row.Text}”不是布尔值，已回退默认（{(fallback ? "开" : "关")}）。");
            row.Text = fallback.ToString();
            _toolbox.SetParameter(toolId, key, null);
            return;
        }
        _toolbox.SetParameter(toolId, key, value.ToString());
    }

    private void ApplyInt(string toolId, string key, string label, int fallback, int min, int max, List<string> warnings)
    {
        var row = Parameters.First(x => x.ToolId == toolId && x.Key == key);
        if (string.IsNullOrWhiteSpace(row.Text))
        {
            _toolbox.SetParameter(toolId, key, null);
            return;
        }
        if (!int.TryParse(row.Text.Trim(), out int value) || value < min || value > max)
        {
            warnings.Add($"{label}“{row.Text}”无效，已回退默认 {fallback}（范围 {min}–{max}）。");
            row.Text = fallback.ToString();
            _toolbox.SetParameter(toolId, key, null);
            return;
        }
        _toolbox.SetParameter(toolId, key, value.ToString());
    }

    // === Settings map and startup checks ===

    public ObservableCollection<SettingMapping> SettingRows { get; } = new();

    public string SettingSummary
        => $"{SettingCatalog.ConsumedCount} 项已有消费端 · {SettingCatalog.PlannedCount} 项明确未移植";

    public ObservableCollection<HealthCheck> HealthRows { get; } = new();

    private string _healthSummary = "";
    public string HealthSummary { get => _healthSummary; private set => SetProperty(ref _healthSummary, value); }

    public void RunHealthCheck()
    {
        var report = _health.Evaluate();
        HealthRows.Clear();
        foreach (var check in report.Checks) HealthRows.Add(check);
        HealthSummary = report.Summary;
    }

    public void EnsureDefaults()
    {
        bool created = _health.EnsureDefaults();
        RunHealthCheck();
        StatusText = created ? "已创建默认配置目录。" : "默认配置目录已存在，未做改动。";
    }

    public Task LoadAsync() => Task.CompletedTask;
}
