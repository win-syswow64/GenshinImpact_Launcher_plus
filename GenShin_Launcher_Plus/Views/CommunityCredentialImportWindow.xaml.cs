using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.Views;

public partial class CommunityCredentialImportWindow : Window
{
    private readonly CommunityAuthService _auth;
    private readonly CommunityRegion _region;
    private readonly CancellationTokenSource _closed = new();
    public CommunityAccount? Account { get; private set; }

    public CommunityCredentialImportWindow(CommunityAuthService auth, CommunityRegion region)
    {
        _auth = auth; _region = region;
        InitializeComponent();
        RegionLabel.Text = region == CommunityRegion.China ? "米游社 · 战绩与便笺" : "HoYoLAB · 战绩与便笺（使用 Cookie 导入）";
        ((ComboBoxItem)CredentialTypeSelector.Items[1]).IsEnabled = region == CommunityRegion.China;
        CredentialTypeSelector.SelectedIndex = 0;
        Closed += (_, _) => { _closed.Cancel(); ClearInputs(); };
    }

    private void CredentialType_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CookiePanel == null || StokenPanel == null) return;
        ClearInputs();
        bool cookie = CredentialTypeSelector.SelectedIndex == 0;
        CookiePanel.Visibility = cookie ? Visibility.Visible : Visibility.Collapsed;
        StokenPanel.Visibility = cookie ? Visibility.Collapsed : Visibility.Visible;
        MessageText.Text = string.Empty;
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (!ImportButton.IsEnabled) return;
        ImportButton.IsEnabled = false; InputPanel.IsEnabled = false;
        MessageText.Text = "正在验证社区账号…";
        try
        {
            bool cookie = CredentialTypeSelector.SelectedIndex == 0;
            var account = await _auth.ImportCredentialsAsync(_region, cookie ? CookieInput.Password : "",
                cookie ? "" : StokenInput.Password, cookie ? "" : AccountIdInput.Text,
                cookie ? "" : MidInput.Password, _closed.Token);
            if (_closed.IsCancellationRequested) return;
            Account = account;
            DialogResult = true;
        }
        catch (OperationCanceledException) { }
        catch (CommunityCredentialExpiredException) { MessageText.Text = "凭据已失效，请重新获取后导入。"; }
        catch (CommunityRateLimitException) { MessageText.Text = "社区接口正在限流，请稍后重试。"; }
        catch (CommunityApiException) { MessageText.Text = "社区验证未通过，请检查凭据是否完整以及账号区域是否正确。"; }
        catch (InvalidDataException ex) { MessageText.Text = ex.Message; }
        catch (NotSupportedException ex) { MessageText.Text = ex.Message; }
        catch (Exception) { MessageText.Text = "导入失败，请检查网络或重新获取凭据。"; }
        finally
        {
            ClearInputs();
            if (!_closed.IsCancellationRequested) { ImportButton.IsEnabled = true; InputPanel.IsEnabled = true; }
        }
    }

    private void ClearInputs()
    {
        CookieInput?.Clear(); StokenInput?.Clear(); MidInput?.Clear();
        if (AccountIdInput != null) AccountIdInput.Clear();
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true; Close();
    }
}
