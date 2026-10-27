using System;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Service.Shell;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class ShellToolsPage : UserControl
{
    private ShellToolsPageViewModel ViewModel => (ShellToolsPageViewModel)DataContext;

    public ShellToolsPage() : this("tray")
    {
    }

    public ShellToolsPage(string section)
    {
        InitializeComponent();
        var app = App.Current;
        var services = app.Services;
        var toolbox = services.GetRequiredService<ToolboxSettingsService>();
        DataContext = new ShellToolsPageViewModel(
            section,
            services.GetRequiredService<UserDataMigrationService>(),
            services.GetRequiredService<CacheCleanupService>(),
            toolbox,
            services.GetRequiredService<UrlProtocolService>(),
            services.GetRequiredService<StartupHealthService>(),
            new DataModelShellPreferences(app.DataModel, toolbox, app.ApplyShellPreferences),
            services.GetRequiredService<Service.UpdateService>(),
            services.GetRequiredService<Service.Update.InstallService>(),
            services.GetRequiredService<Service.Update.UninstallService>(),
            services.GetRequiredService<Service.Update.LogFeedbackService>());
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
    }

    private void SaveTray_Click(object sender, RoutedEventArgs e) => ViewModel.SaveTraySettings();

    private void RegisterProtocol_Click(object sender, RoutedEventArgs e) => ViewModel.RegisterProtocol();

    private void UnregisterProtocol_Click(object sender, RoutedEventArgs e) => ViewModel.UnregisterProtocol();

    private void TestLink_Click(object sender, RoutedEventArgs e) => ViewModel.TestProtocolLink();

    private void ChooseTarget_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择新的用户数据目录（需为空目录）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            ViewModel.TargetRoot = dialog.SelectedPath;
            ViewModel.CheckPlan();
        }
    }

    private void CheckPlan_Click(object sender, RoutedEventArgs e) => ViewModel.CheckPlan();

    private void Migrate_Click(object sender, RoutedEventArgs e) => ViewModel.Migrate();

    private void Recover_Click(object sender, RoutedEventArgs e) => ViewModel.RecoverMigration();

    private void ResetRoot_Click(object sender, RoutedEventArgs e) => ViewModel.ResetToDefaultRoot();

    private void ScanCache_Click(object sender, RoutedEventArgs e) => ViewModel.ScanCache();

    private void CleanCache_Click(object sender, RoutedEventArgs e) => ViewModel.CleanCache();

    private void CleanSelected_Click(object sender, RoutedEventArgs e)
    {
        if (CacheList.SelectedItem is CacheCategoryUsage usage) ViewModel.CleanCategory(usage);
    }

    private void SaveToolbox_Click(object sender, RoutedEventArgs e) => ViewModel.SaveToolbox();

    private void Health_Click(object sender, RoutedEventArgs e) => ViewModel.RunHealthCheck();

    private void EnsureDefaults_Click(object sender, RoutedEventArgs e) => ViewModel.EnsureDefaults();

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
        => await ViewModel.CheckForUpdatesAsync();

    private async void StageUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!await ViewModel.StageUpdateAsync()) return;
        RestartToApplyUpdate();
    }

    private void ApplyUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.HasStagedUpdate)
        {
            DialogHelper.ShowInfo("没有已暂存的更新，请先下载并暂存。");
            return;
        }
        RestartToApplyUpdate();
    }

    /// <summary>Confirms, starts the agent and exits so the files are released.</summary>
    private void RestartToApplyUpdate()
    {
        if (!DialogHelper.ShowYesNo("更新已下载并校验，是否立即重启完成安装？", App.Current.Language.TipsStr)) return;
        if (ViewModel.ApplyStagedUpdate(out string message))
        {
            App.Current.ExitLauncher();
            return;
        }
        DialogHelper.ShowError(message, App.Current.Language.Error);
    }

    private void ChooseInstallTarget_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择安装目录（可与当前目录不同，用户数据不会被复制或删除）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            ViewModel.InstallTargetRoot = dialog.SelectedPath;
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ViewModel.InstallTargetRoot))
        {
            DialogHelper.ShowInfo("请先选择安装目录。");
            return;
        }
        if (!DialogHelper.ShowYesNo($"安装到 {ViewModel.InstallTargetRoot}？", App.Current.Language.TipsStr)) return;
        await ViewModel.InstallToAsync(ViewModel.InstallTargetRoot, ViewModel.RemoveSourceAfterInstall);
    }

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (!DialogHelper.ShowYesNo(
                "将删除本启动器的程序文件、快捷方式与卸载登记。游戏目录不会被删除，用户数据默认保留。确认卸载？",
                App.Current.Language.TipsStr)) return;
        if (ViewModel.Uninstall(out string message))
        {
            App.Current.ExitLauncher();
            return;
        }
        DialogHelper.ShowError(message, App.Current.Language.Error);
    }

    private void PlatformAudit_Click(object sender, RoutedEventArgs e) => ViewModel.RunPlatformAudit();

    private void PortAudit_Click(object sender, RoutedEventArgs e) => ViewModel.RunPortAudit();

    private void CollectFeedback_Click(object sender, RoutedEventArgs e) => ViewModel.CollectFeedback();

    private void ExportFeedback_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出反馈包（内容已脱敏）",
            Filter = "反馈包 (*.zip)|*.zip|文本 (*.txt)|*.txt",
            FileName = $"GLP-feedback-{DateTime.Now:yyyyMMdd-HHmm}.zip",
        };
        if (dialog.ShowDialog() == true) ViewModel.ExportFeedback(dialog.FileName);
    }

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        App.Current.ThisMainWindow.NavigateBack();
    }
}
