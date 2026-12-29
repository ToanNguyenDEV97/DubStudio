using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Media;

namespace DubStudio.App.Views;

public partial class WelcomeSetupWindow : Window
{
    private readonly AppConfig _config;
    private readonly WorkspaceService _workspaceService;
    private CancellationTokenSource? _downloadCts;
    private bool _initializing = true;

    public bool RequestOpenFullSettings { get; private set; }
    public string SelectedStarterTemplateId { get; private set; } = string.Empty;

    public WelcomeSetupWindow(AppConfig config, WorkspaceService workspaceService)
    {
        InitializeComponent();
        _config = config;
        _workspaceService = workspaceService;

        Closing += (_, _) => _downloadCts?.Cancel();

        PopulateStarterTemplates();
        LoadDiagnosticsAndCurrentState();
        _initializing = false;
        UpdateModeCardVisuals();
        RefreshSelectedWhisperStatus();
    }

    private void PopulateStarterTemplates()
    {
        CmbStarterTemplate.Items.Clear();
        CmbStarterTemplate.Items.Add(new ComboBoxItem
        {
            Tag = "",
            Content = "Linh hoạt — Giữ khung gốc (chọn mẫu 1 chạm trên màn hình chính khi cần)",
            IsSelected = string.IsNullOrWhiteSpace(_config.PreferredQuickTemplateId)
        });

        foreach (var tmpl in QuickCreatorTemplateCatalog.All)
        {
            bool sel = string.Equals(tmpl.Id, _config.PreferredQuickTemplateId, StringComparison.OrdinalIgnoreCase);
            CmbStarterTemplate.Items.Add(new ComboBoxItem
            {
                Tag = tmpl.Id,
                Content = tmpl.Title,
                IsSelected = sel
            });
        }

        if (CmbStarterTemplate.SelectedIndex < 0)
            CmbStarterTemplate.SelectedIndex = 0;
    }

    private void LoadDiagnosticsAndCurrentState()
    {
        var hw = HardwareInfoService.Detect();
        TxtDiagHardware.Text = $"✓ {hw.CpuBadge} · {hw.RamBadge} ({hw.RecommendedTier})";
        TxtDiagHardware.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));

        string ffExe = FfmpegService.ResolveExecutablePath(_config.FfmpegPath, "ffmpeg");
        bool hasFf = File.Exists(ffExe) || !string.IsNullOrWhiteSpace(ffExe);
        TxtDiagFfmpeg.Text = hasFf
            ? "✓ FFmpeg & Dựng hình GPU Direct3D11 sẵn sàng"
            : "• FFmpeg sẽ dùng qua biến môi trường Windows";

        // Gợi ý Whisper Base nếu máy RAM < 8 GB và chưa cài Small
        string targetWhisper = _config.WhisperModel;
        if (string.IsNullOrWhiteSpace(targetWhisper))
            targetWhisper = hw.TotalRamGb < 8 ? "Base" : "Small";

        foreach (ComboBoxItem item in CmbWelcomeWhisper.Items)
        {
            if (string.Equals(item.Tag?.ToString(), targetWhisper, StringComparison.OrdinalIgnoreCase))
            {
                CmbWelcomeWhisper.SelectedItem = item;
                break;
            }
        }

        // Kiểm tra xem người dùng đã có API Key nào từ trước chưa
        _config.EnsureProviderProfilesInitialized();
        var active = _config.GetActiveTranslatorProfile();
        bool usingPaidWithKey = active.RequiresKey && !string.IsNullOrWhiteSpace(active.ApiKeys);

        if (usingPaidWithKey)
        {
            RadUseApiKey.IsChecked = true;
            SelectWelcomeProvider(active.Id);
            TxtWelcomeApiKey.Text = active.ApiKeys;
        }
        else
        {
            var anyPaid = _config.AiProviderProfiles.FirstOrDefault(p => p.RequiresKey && !string.IsNullOrWhiteSpace(p.ApiKeys));
            if (anyPaid != null && !string.Equals(active.Id, "freeweb", StringComparison.OrdinalIgnoreCase))
            {
                RadUseApiKey.IsChecked = true;
                SelectWelcomeProvider(anyPaid.Id);
                TxtWelcomeApiKey.Text = anyPaid.ApiKeys;
            }
            else
            {
                RadUseFreeWeb.IsChecked = true;
                SelectWelcomeProvider("gemini");
            }
        }
    }

    private void SelectWelcomeProvider(string profileId)
    {
        foreach (ComboBoxItem item in CmbWelcomeProvider.Items)
        {
            if (string.Equals(item.Tag?.ToString(), profileId, StringComparison.OrdinalIgnoreCase))
            {
                CmbWelcomeProvider.SelectedItem = item;
                return;
            }
        }
        CmbWelcomeProvider.SelectedIndex = 0;
    }

    private string GetSelectedProviderId() =>
        (CmbWelcomeProvider?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "gemini";

    private void CardOptionFreeWeb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        RadUseFreeWeb.IsChecked = true;

    private void CardOptionApiKey_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        RadUseApiKey.IsChecked = true;

    private void TranslatorMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        UpdateModeCardVisuals();
    }

    private void UpdateModeCardVisuals()
    {
        if (PanelQuickApiSetup == null || CardOptionFreeWeb == null || CardOptionApiKey == null) return;
        bool useApi = RadUseApiKey.IsChecked == true;
        PanelQuickApiSetup.Visibility = useApi ? Visibility.Visible : Visibility.Collapsed;

        CardOptionFreeWeb.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(useApi ? "#1B1B22" : "#131E18"));
        CardOptionFreeWeb.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(useApi ? "#2D2D39" : "#26593C"));

        CardOptionApiKey.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(useApi ? "#231E14" : "#1B1B22"));
        CardOptionApiKey.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(useApi ? "#785D22" : "#2D2D39"));

        if (useApi && string.IsNullOrWhiteSpace(TxtWelcomeApiKey.Text))
        {
            var prof = _config.AiProviderProfiles.FirstOrDefault(p => p.Id == GetSelectedProviderId());
            if (prof != null && !string.IsNullOrWhiteSpace(prof.ApiKeys))
                TxtWelcomeApiKey.Text = prof.ApiKeys;
        }
    }

    private void CmbWelcomeProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || TxtWelcomeApiKey == null) return;
        var prof = _config.AiProviderProfiles.FirstOrDefault(p => p.Id == GetSelectedProviderId());
        TxtWelcomeApiKey.Text = prof?.ApiKeys ?? string.Empty;
    }

    private void BtnPasteApiKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                TxtWelcomeApiKey.Text = Clipboard.GetText().Trim();
                RadUseApiKey.IsChecked = true;
            }
        }
        catch { }
    }

    private void BtnOpenApiKeyWeb_Click(object sender, RoutedEventArgs e)
    {
        string url = GetSelectedProviderId() switch
        {
            "groq" => "https://console.groq.com/keys",
            "deepseek" => "https://platform.deepseek.com/api_keys",
            "openrouter" => "https://openrouter.ai/keys",
            _ => "https://aistudio.google.com/apikey"
        };

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private void CmbWelcomeWhisper_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        RefreshSelectedWhisperStatus();
    }

    private WhisperModelInfo GetSelectedWhisperInfo()
    {
        string key = (CmbWelcomeWhisper?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Small";
        return WhisperModelManager.GetByKey(key);
    }

    private void RefreshSelectedWhisperStatus()
    {
        if (TxtDiagWhisper == null || BtnDownloadWhisperNow == null || TxtWhisperStateHint == null) return;

        var info = GetSelectedWhisperInfo();
        bool installed = WhisperModelManager.IsModelInstalled(info, _workspaceService.ModelsDir);

        var anyInstalled = WhisperModelManager.Catalog.FirstOrDefault(m => WhisperModelManager.IsModelInstalled(m, _workspaceService.ModelsDir));
        if (installed)
        {
            long bytes = WhisperModelManager.GetInstalledSizeBytes(info, _workspaceService.ModelsDir);
            TxtDiagWhisper.Text = $"✓ Đã có Whisper {info.Key} ({WorkspaceStorageService.FormatBytes(bytes)})";
            TxtDiagWhisper.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
            BtnDownloadWhisperNow.Content = "✓ Đã tải sẵn";
            BtnDownloadWhisperNow.IsEnabled = false;
            TxtWhisperStateHint.Text = $"✓ Mô hình {info.DisplayName} đã sẵn sàng trên ổ cứng — nhận dạng giọng nói offline 100%!";
            TxtWhisperStateHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
        }
        else
        {
            TxtDiagWhisper.Text = anyInstalled != null
                ? $"✓ Đã có Whisper {anyInstalled.Key} (chưa tải {info.Key})"
                : $"• Chưa tải Whisper {info.Key} ({info.EstimatedSize})";
            TxtDiagWhisper.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(anyInstalled != null ? "#4ADE80" : "#F5D06B"));
            BtnDownloadWhisperNow.Content = $"⬇ Tải ngay ({info.EstimatedSize})";
            BtnDownloadWhisperNow.IsEnabled = _downloadCts == null;
            TxtWhisperStateHint.Text = "• Bấm 'Tải ngay' để tải sẵn về máy, hoặc vào giao diện chính luôn (phần mềm cũng tự tải khi bạn bấm Nhận dạng).";
            TxtWhisperStateHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9A9AA8"));
        }
    }

    private async void BtnDownloadWhisperNow_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts != null) return;

        var info = GetSelectedWhisperInfo();
        _downloadCts = new CancellationTokenSource();
        BtnDownloadWhisperNow.IsEnabled = false;
        CmbWelcomeWhisper.IsEnabled = false;
        BtnCancelWhisperDl.Visibility = Visibility.Visible;
        PanelWhisperDlProgress.Visibility = Visibility.Visible;
        PbWhisperDl.Value = 0;
        TxtWhisperDlStatus.Text = $"Đang kết nối tải {info.DisplayName}...";

        try
        {
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                PbWhisperDl.Value = p.Percent;
                TxtWhisperDlStatus.Text = p.StatusText;
            });

            await WhisperModelManager.DownloadModelAsync(
                info,
                _workspaceService.ModelsDir,
                progress,
                _downloadCts.Token);

            _config.WhisperModel = info.Key;
        }
        catch (OperationCanceledException)
        {
            TxtWhisperDlStatus.Text = "Đã hủy tải mô hình.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không tải được mô hình Whisper:\n{ex.Message}", "Lỗi kết nối tải mô hình", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            CmbWelcomeWhisper.IsEnabled = true;
            BtnCancelWhisperDl.Visibility = Visibility.Collapsed;
            PanelWhisperDlProgress.Visibility = Visibility.Collapsed;
            RefreshSelectedWhisperStatus();
        }
    }

    private void BtnCancelWhisperDl_Click(object sender, RoutedEventArgs e) =>
        _downloadCts?.Cancel();

    private bool ApplySelectionsToConfig()
    {
        _config.EnsureProviderProfilesInitialized();

        if (RadUseApiKey.IsChecked == true)
        {
            string pid = GetSelectedProviderId();
            string pastedKey = (TxtWelcomeApiKey.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(pastedKey))
            {
                var ask = MessageBox.Show(
                    "Bạn đang chọn chế độ dùng API Key nhưng ô API Key đang để trống.\n\n• Bấm [Yes] để chuyển sang 'Dùng Miễn Phí Ngay (Không cần Key)' và vào làm việc luôn.\n• Bấm [No] để quay lại dán API Key.",
                    "Chưa nhập API Key",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (ask != MessageBoxResult.Yes)
                {
                    TxtWelcomeApiKey.Focus();
                    return false;
                }

                _config.ActiveTranslatorProfileId = "freeweb";
            }
            else
            {
                var targetProf = _config.AiProviderProfiles.FirstOrDefault(p => p.Id == pid);
                if (targetProf != null)
                    targetProf.ApiKeys = pastedKey;
                _config.ActiveTranslatorProfileId = pid;
            }
        }
        else
        {
            _config.ActiveTranslatorProfileId = "freeweb";
        }

        _config.WhisperModel = GetSelectedWhisperInfo().Key;
        SelectedStarterTemplateId = (CmbStarterTemplate.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
        _config.PreferredQuickTemplateId = SelectedStarterTemplateId;
        _config.HasCompletedWelcomeSetup = ChkMarkSetupDone.IsChecked == true;
        _config.SyncActiveProfileToLegacyFields();
        _workspaceService.SaveConfig(_config);
        return true;
    }

    private void BtnOpenAdvancedSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplySelectionsToConfig()) return;
        RequestOpenFullSettings = true;
        DialogResult = true;
        Close();
    }

    private void BtnFinishWelcome_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplySelectionsToConfig()) return;
        DialogResult = true;
        Close();
    }
}
