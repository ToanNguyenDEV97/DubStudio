using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DubStudio.App.Audio;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Providers;
using Microsoft.Win32;

namespace DubStudio.App.Views;

public partial class SettingsWindow : Window
{
    public AppConfig Config { get; }

    private readonly WorkspaceService _workspaceService;
    private readonly string? _activeWorkspaceDir;
    private readonly ObservableCollection<WhisperModelRow> _modelRows = new();
    private CancellationTokenSource? _downloadCts;
    private readonly FlyleafAudioPlayer _ttsPreviewPlayer = new();

    public SettingsWindow(
        AppConfig currentConfig,
        WorkspaceService? workspaceService = null,
        string? activeWorkspaceDir = null)
    {
        InitializeComponent();
        Config = currentConfig;
        _workspaceService = workspaceService ?? new WorkspaceService();
        _activeWorkspaceDir = activeWorkspaceDir;

        Closing += (_, _) =>
        {
            _downloadCts?.Cancel();
            StopTtsPreview();
            _ttsPreviewPlayer.Dispose();
        };

        LoadGeneralTab();
        LoadApiKeysTab();
        LoadStorageTab();
        LoadModelsTab();
    }

    public void SelectInitialTab(string tabKey, string? focusProfileId = null)
    {
        TabGeneral.IsChecked = string.Equals(tabKey, "General", StringComparison.OrdinalIgnoreCase);
        TabApiKeys.IsChecked = string.Equals(tabKey, "ApiKeys", StringComparison.OrdinalIgnoreCase);
        TabStorage.IsChecked = string.Equals(tabKey, "Storage", StringComparison.OrdinalIgnoreCase);
        TabModels.IsChecked = string.Equals(tabKey, "Models", StringComparison.OrdinalIgnoreCase);

        PanelTabGeneral.Visibility = TabGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelTabApiKeys.Visibility = TabApiKeys.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelTabStorage.Visibility = TabStorage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelTabModels.Visibility = TabModels.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(focusProfileId))
            RefreshProfileList(selectId: focusProfileId);
        if (TabModels.IsChecked == true)
            RefreshModelList();
    }

    // =========================================================================
    // ĐIỀU HƯỚNG 4 TAB
    // =========================================================================
    private void SettingsTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        PanelTabGeneral.Visibility = TabGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelTabApiKeys.Visibility = TabApiKeys.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelTabStorage.Visibility = TabStorage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelTabModels.Visibility = TabModels.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (TabStorage.IsChecked == true)
            RefreshStorageStats();
        else if (TabModels.IsChecked == true)
            RefreshModelList();
    }

    // =========================================================================
    // TAB 1: CÀI ĐẶT CHUNG & PHẦN CỨNG
    // =========================================================================
    private void LoadGeneralTab()
    {
        var hw = HardwareInfoService.Detect();
        TxtHwCpu.Text = hw.CpuBadge;
        TxtHwRam.Text = hw.RamBadge;
        TxtHwGpu.Text = hw.GpuBadge;
        TxtHwTier.Text = $"Gợi ý: {hw.RecommendedTier} · {hw.RecommendedTtsConcurrency} luồng TTS";

        int concIndex = Math.Clamp(Config.TtsConcurrency, 0, 6);
        CmbTtsConcurrency.SelectedIndex = concIndex;

        CmbMaxRetry.SelectedIndex = Config.MaxRetryCount switch
        {
            0 => 0,
            1 => 1,
            2 => 2,
            >= 5 => 4,
            _ => 3
        };

        ChkSendKeyframes.IsChecked = Config.SendKeyframesForContext;
        ChkAutoShortenOverflow.IsChecked = Config.AutoShortenOverflowAfterTts;

        CmbTtsProvider.SelectedIndex = Config.TtsProviderType switch
        {
            "LocalHttp" => 1,
            "VieNeuSidecar" => 2,
            _ => 0
        };

        CmbVieNeuProfile.SelectedIndex = (Config.VieNeuProfile ?? "v3turbo-fp32").ToLowerInvariant() switch
        {
            "v3turbo-int8" => 1,
            "v3nano" => 2,
            _ => 0
        };

        TxtLocalTtsUrl.Text = Config.LocalTtsEndpoint;
        TxtLocalTtsKey.Text = Config.LocalTtsApiKey;
        SelectLocalTtsProtocol(Config.LocalTtsProtocol);
        TxtLocalTtsModel.Text = string.IsNullOrWhiteSpace(Config.LocalTtsModel) ? "tts-1" : Config.LocalTtsModel;
        TxtLocalTtsVoice.Text = string.IsNullOrWhiteSpace(Config.LocalTtsVoice) ? "alloy" : Config.LocalTtsVoice;
        TxtLocalTtsRefAudio.Text = Config.LocalTtsRefAudioPath;
        TxtLocalTtsRefText.Text = Config.LocalTtsRefText;

        TxtVieNeuRefAudio.Text = Config.LocalTtsRefAudioPath;
        TxtVieNeuRefText.Text = Config.LocalTtsRefText;

        UpdateTtsPanels();
        TxtFfmpegStatus.Text = DetectFfmpegSummary();
        ChkEnableVocalSep.IsChecked = Config.EnableVocalSeparation;
        ChkAutoExtendSlot.IsChecked = Config.AutoExtendSlotForTts;
    }

    private string DetectFfmpegSummary()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(bundled))
            return $"✓ FFmpeg tích hợp sẵn sàng ({bundled})";

        var sharedBundled = Path.Combine(AppContext.BaseDirectory, "FFmpeg", "ffmpeg.exe");
        if (File.Exists(sharedBundled))
            return $"✓ FFmpeg dùng chung sẵn sàng ({sharedBundled})";

        var localData = Path.Combine(_workspaceService.AppDataRoot, "ffmpeg", "bin", "ffmpeg.exe");
        if (File.Exists(localData))
            return $"✓ FFmpeg cục bộ sẵn sàng ({localData})";

        if (!string.IsNullOrWhiteSpace(Config.FfmpegPath) && File.Exists(Config.FfmpegPath))
            return $"✓ FFmpeg đang trỏ tới: {Config.FfmpegPath}";

        return "• FFmpeg đang tự nhận diện qua biến môi trường PATH của Windows.";
    }

    private void CmbTtsProvider_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateTtsPanels();

    private void UpdateTtsPanels()
    {
        if (PanelLocalTts == null || PanelVieNeuSidecar == null) return;
        var tag = (CmbTtsProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "EdgeCli";
        PanelLocalTts.Visibility = tag == "LocalHttp" ? Visibility.Visible : Visibility.Collapsed;
        PanelVieNeuSidecar.Visibility = tag == "VieNeuSidecar" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "VieNeuSidecar")
            RefreshVieNeuQuickStatus();
    }

    private void RefreshVieNeuQuickStatus()
    {
        if (TxtVieNeuQuickStatus == null) return;
        var st = VieNeuSidecarManager.GetStatus(_workspaceService.AppDataRoot);
        TxtVieNeuQuickStatus.Text = st.IsInstalled
            ? $"✓ Đã cài đặt ({WorkspaceStorageService.FormatBytes(st.TotalBytes)}) — sẵn sàng nghe thử!"
            : "• Chưa cài đặt — bấm 'Mở tab Mô hình AI' ở trên để cài 1 chạm.";
    }

    private void BtnGoToModelsTab_Click(object sender, RoutedEventArgs e)
    {
        TabModels.IsChecked = true;
    }

    private void SelectLocalTtsProtocol(string? protocolTag)
    {
        var target = (protocolTag ?? "OpenAiCompatible").Trim();
        for (int i = 0; i < CmbLocalTtsProtocol.Items.Count; i++)
        {
            var itemTag = (CmbLocalTtsProtocol.Items[i] as ComboBoxItem)?.Tag?.ToString();
            if (string.Equals(itemTag, target, StringComparison.OrdinalIgnoreCase))
            {
                CmbLocalTtsProtocol.SelectedIndex = i;
                return;
            }
        }
        CmbLocalTtsProtocol.SelectedIndex = 0;
    }

    private void BtnPresetLocalOpenAi_Click(object sender, RoutedEventArgs e)
    {
        SelectLocalTtsProtocol("OpenAiCompatible");
        TxtLocalTtsUrl.Text = "http://127.0.0.1:8000/v1/audio/speech";
        TxtLocalTtsModel.Text = "tts-1";
        TxtLocalTtsVoice.Text = "alloy";
        TxtLocalTtsTestStatus.Text = "Đã áp cấu hình mẫu OpenAI-Compatible.";
    }

    private void BtnPresetFishSpeech_Click(object sender, RoutedEventArgs e)
    {
        SelectLocalTtsProtocol("FishSpeech");
        TxtLocalTtsUrl.Text = "http://127.0.0.1:8080/v1/tts";
        TxtLocalTtsModel.Text = "fish-speech-1.5";
        TxtLocalTtsVoice.Text = string.Empty;
        TxtLocalTtsTestStatus.Text = "Đã áp cấu hình mẫu Fish Speech (chọn thêm file giọng mẫu hoặc điền Reference ID).";
    }

    private void BtnPresetVieNeu_Click(object sender, RoutedEventArgs e)
    {
        SelectLocalTtsProtocol("OpenAiCompatible");
        TxtLocalTtsUrl.Text = "http://127.0.0.1:8000/v1/audio/speech";
        TxtLocalTtsModel.Text = "vieneu-v3-turbo";
        TxtLocalTtsVoice.Text = "Phạm Tuyên";
        TxtLocalTtsTestStatus.Text =
            "Đã áp cấu hình VieNeu v3 chuẩn OpenAI (hoặc đổi URL thành https://api.vieneu.io/api/v1/audio/speech cho Cloud v4).";
    }

    private void BtnPresetF5Tts_Click(object sender, RoutedEventArgs e)
    {
        SelectLocalTtsProtocol("F5Tts");
        TxtLocalTtsUrl.Text = "http://127.0.0.1:8000/tts";
        TxtLocalTtsModel.Text = "f5-tts";
        TxtLocalTtsVoice.Text = string.Empty;
        TxtLocalTtsTestStatus.Text = "Đã áp cấu hình mẫu F5-TTS (cần chọn file giọng mẫu và lời thoại mẫu).";
    }

    private void BtnBrowseRefAudio_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn file âm thanh giọng mẫu (5–15 giây, rõ tiếng)",
            Filter = "Audio Files|*.wav;*.mp3;*.flac;*.m4a|All Files|*.*"
        };
        if (dlg.ShowDialog(this) == true)
            TxtLocalTtsRefAudio.Text = dlg.FileName;
    }

    private void BtnClearRefAudio_Click(object sender, RoutedEventArgs e)
    {
        TxtLocalTtsRefAudio.Text = string.Empty;
        TxtLocalTtsRefText.Text = string.Empty;
    }

    private void BtnBrowseVieNeuRefAudio_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn file giọng mẫu nhân bản cho VieNeu v3 (3–8 giây, rõ tiếng)",
            Filter = "Audio Files|*.wav;*.mp3;*.flac;*.m4a|All Files|*.*"
        };
        if (dlg.ShowDialog(this) == true)
            TxtVieNeuRefAudio.Text = dlg.FileName;
    }

    private void BtnClearVieNeuRefAudio_Click(object sender, RoutedEventArgs e)
    {
        TxtVieNeuRefAudio.Text = string.Empty;
        TxtVieNeuRefText.Text = string.Empty;
    }

    private void StopTtsPreview()
    {
        _ttsPreviewPlayer.Stop();
    }

    private void BtnStopTestTts_Click(object sender, RoutedEventArgs e)
    {
        StopTtsPreview();
        if (TxtLocalTtsTestStatus != null) TxtLocalTtsTestStatus.Text = "Đã dừng phát thử.";
        if (TxtVieNeuQuickStatus != null) TxtVieNeuQuickStatus.Text = "Đã dừng phát thử.";
    }

    private async void BtnTestLocalTts_Click(object sender, RoutedEventArgs e)
    {
        StopTtsPreview();
        BtnTestLocalTts.IsEnabled = false;
        TxtLocalTtsTestStatus.Text = "Đang gửi câu mẫu tới Local TTS server...";

        try
        {
            var probeConfig = new AppConfig
            {
                LocalTtsProtocol = (CmbLocalTtsProtocol.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "OpenAiCompatible",
                LocalTtsEndpoint = TxtLocalTtsUrl.Text.Trim(),
                LocalTtsApiKey = TxtLocalTtsKey.Text.Trim(),
                LocalTtsModel = TxtLocalTtsModel.Text.Trim(),
                LocalTtsVoice = TxtLocalTtsVoice.Text.Trim(),
                LocalTtsRefAudioPath = TxtLocalTtsRefAudio.Text.Trim(),
                LocalTtsRefText = TxtLocalTtsRefText.Text.Trim()
            };

            var tempAudio = Path.Combine(
                Path.GetTempPath(),
                $"dubstudio_local_tts_test_{DateTime.Now:HHmmssfff}.wav");

            const string sampleText = "Xin chào, đây là giọng đọc thử nghiệm từ máy chủ Local TTS trên DubStudio.";
            await LocalTtsClient.SynthesizeToFileAsync(probeConfig, sampleText, probeConfig.LocalTtsVoice, tempAudio);

            _ttsPreviewPlayer.PlayFile(tempAudio);

            var kb = Math.Round(new FileInfo(tempAudio).Length / 1024.0, 1);
            TxtLocalTtsTestStatus.Text = $"✓ Kết nối thành công ({kb} KB) — đang phát thử!";
            TxtStatusFooter.Text = "Local TTS phản hồi tốt và đã phát âm thanh mẫu.";
        }
        catch (Exception ex)
        {
            TxtLocalTtsTestStatus.Text = "✗ Không kết nối được Local TTS.";
            MessageBox.Show(ex.Message, "Lỗi kiểm tra Local TTS", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnTestLocalTts.IsEnabled = true;
        }
    }

    private async void BtnTestVieNeuSidecar_Click(object sender, RoutedEventArgs e)
    {
        StopTtsPreview();
        BtnTestVieNeuSidecar.IsEnabled = false;
        TxtVieNeuQuickStatus.Text = "Đang nạp mô hình VieNeu v3 và đọc thử (lần đầu mất vài giây)...";

        try
        {
            var profile = (CmbVieNeuProfile.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "v3turbo-fp32";
            var provider = new VieNeuSidecarTtsProvider(
                _workspaceService.AppDataRoot,
                profile,
                Config.VieNeuSidecarPort,
                TxtVieNeuRefAudio.Text.Trim(),
                TxtVieNeuRefText.Text.Trim());

            var tempWav = Path.Combine(
                Path.GetTempPath(),
                $"dubstudio_vieneu_test_{DateTime.Now:HHmmssfff}.wav");

            await provider.SynthesizeToFileAsync(
                "Xin chào! Đây là giọng đọc thử nghiệm từ VieNeu v3 chạy hoàn toàn trên máy tính của bạn.",
                "Phạm Tuyên",
                tempWav);

            _ttsPreviewPlayer.PlayFile(tempWav);

            var kb = Math.Round(new FileInfo(tempWav).Length / 1024.0, 1);
            TxtVieNeuQuickStatus.Text = $"✓ Thành công ({kb} KB) — đang phát thử!";
            TxtStatusFooter.Text = "VieNeu-TTS v3 Offline hoạt động tốt.";
        }
        catch (Exception ex)
        {
            TxtVieNeuQuickStatus.Text = "✗ Chưa chạy được VieNeu v3.";
            MessageBox.Show(ex.Message, "Lỗi chạy thử VieNeu-TTS v3", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnTestVieNeuSidecar.IsEnabled = true;
        }
    }
    // =========================================================================
    // TAB 3: THƯ MỤC & DỌN CACHE
    // =========================================================================
    private void LoadStorageTab()
    {
        TxtExportDir.Text = string.IsNullOrWhiteSpace(Config.CustomExportDirectory)
            ? "(Mặc định — lưu trong thư mục từng dự án)"
            : Config.CustomExportDirectory;

        TxtWorkspacesPath.Text = _workspaceService.WorkspacesDir;
        TxtModelsPath.Text = _workspaceService.ModelsDir;
        RefreshStorageStats();
    }

    private void RefreshStorageStats()
    {
        var wsStats = WorkspaceStorageService.GetDirectoryStats(_workspaceService.WorkspacesDir);
        TxtWorkspacesStats.Text = $"{wsStats.ProjectCount} dự án · {wsStats.FileCount} tệp · {WorkspaceStorageService.FormatBytes(wsStats.TotalBytes)}";

        var modelStats = WorkspaceStorageService.GetDirectoryStats(_workspaceService.ModelsDir);
        TxtModelsStats.Text = $"{modelStats.FileCount} tệp · {WorkspaceStorageService.FormatBytes(modelStats.TotalBytes)}";
    }

    private void BtnRefreshStorage_Click(object sender, RoutedEventArgs e)
    {
        RefreshStorageStats();
        TxtStatusFooter.Text = "Đã cập nhật lại dung lượng lưu trữ.";
    }

    private void BtnBrowseExportDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Chọn thư mục xuất video mặc định"
        };
        if (Directory.Exists(Config.CustomExportDirectory))
            dlg.InitialDirectory = Config.CustomExportDirectory;

        if (dlg.ShowDialog(this) == true)
        {
            Config.CustomExportDirectory = dlg.FolderName;
            TxtExportDir.Text = dlg.FolderName;
            TxtStatusFooter.Text = $"Đã chọn thư mục xuất: {dlg.FolderName}";
        }
    }

    private void BtnResetExportDir_Click(object sender, RoutedEventArgs e)
    {
        Config.CustomExportDirectory = string.Empty;
        TxtExportDir.Text = "(Mặc định — lưu trong thư mục từng dự án)";
    }

    private void BtnOpenWorkspacesDir_Click(object sender, RoutedEventArgs e) =>
        OpenInExplorer(_workspaceService.WorkspacesDir);

    private void BtnOpenModelsDir_Click(object sender, RoutedEventArgs e) =>
        OpenInExplorer(_workspaceService.ModelsDir);

    private static void OpenInExplorer(string dir)
    {
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private void BtnCleanTempCache_Click(object sender, RoutedEventArgs e)
    {
        var (freed, count) = WorkspaceStorageService.CleanupWorkspaceCache(
            _workspaceService.WorkspacesDir,
            _activeWorkspaceDir,
            deleteOldProjects: false);

        RefreshStorageStats();
        TxtStatusFooter.Text = count > 0
            ? $"Đã dọn {count} mục tạm, giải phóng {WorkspaceStorageService.FormatBytes(freed)}."
            : "Không có file tạm nào cần xóa.";
    }

    private void BtnCleanOldProjects_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Xóa toàn bộ các thư mục dự án cũ trong Workspaces (chỉ giữ lại dự án đang mở hiện tại)?\nThao tác này không thể hoàn tác.",
            "Xác nhận xóa dự án cũ",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var (freed, count) = WorkspaceStorageService.CleanupWorkspaceCache(
            _workspaceService.WorkspacesDir,
            _activeWorkspaceDir,
            deleteOldProjects: true);

        RefreshStorageStats();
        TxtStatusFooter.Text = count > 0
            ? $"Đã xóa {count} dự án cũ, giải phóng {WorkspaceStorageService.FormatBytes(freed)}."
            : "Không có dự án cũ nào để xóa.";
    }

    // =========================================================================
    // TAB 4: QUẢN LÝ & TẢI MÔ HÌNH AI (VIENEU-TTS V3 + WHISPER)
    // =========================================================================
    private void LoadModelsTab()
    {
        CmbWhisperModel.SelectedIndex = Config.WhisperModel.ToLowerInvariant() switch
        {
            "base" => 0,
            "medium" => 2,
            "largev3turbo" => 3,
            _ => 1
        };

        ListWhisperModels.ItemsSource = _modelRows;
        RefreshModelList();
    }

    private void RefreshModelList()
    {
        _modelRows.Clear();
        foreach (var info in WhisperModelManager.Catalog)
        {
            bool installed = WhisperModelManager.IsModelInstalled(info, _workspaceService.ModelsDir);
            long sizeBytes = WhisperModelManager.GetInstalledSizeBytes(info, _workspaceService.ModelsDir);
            _modelRows.Add(new WhisperModelRow(info, installed, sizeBytes));
        }

        RefreshVieNeuInstallStatus();
        RefreshVocalSepStatus();
        RefreshDiarizationStatus();
        RefreshOcrModelStatus();
        _ = RefreshOllamaStatusAsync();
    }

    private void RefreshVieNeuInstallStatus()
    {
        if (TxtVieNeuInstallStatus == null) return;
        var st = VieNeuSidecarManager.GetStatus(_workspaceService.AppDataRoot);

        TxtVieNeuInstallStatus.Text = st.IsInstalled
            ? $"✓ Đã cài trên máy ({WorkspaceStorageService.FormatBytes(st.TotalBytes)})" +
              (st.IsRunning ? $" · Đang chạy ({st.ActiveProfile})" : " · Sẵn sàng chạy offline")
            : "• Chưa cài đặt — bấm 'Cài đặt 1 chạm' để tự thiết lập môi trường + model";

        TxtVieNeuInstallStatus.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(st.IsInstalled ? "#4ADE80" : "#8E8E9B"));

        BtnInstallVieNeu.Visibility = st.IsInstalled ? Visibility.Collapsed : Visibility.Visible;
        BtnUninstallVieNeu.Visibility = st.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
        RefreshVieNeuQuickStatus();
    }

    private async void BtnInstallVieNeu_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts != null)
        {
            MessageBox.Show("Đang có một tiến trình tải/cài đặt khác, hãy chờ hoàn tất hoặc bấm Hủy tải.", "Đang xử lý");
            return;
        }

        var selectedProfile = (CmbVieNeuProfile.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "v3turbo-fp32";
        _downloadCts = new CancellationTokenSource();
        PanelDownloadProgress.Visibility = Visibility.Visible;
        PbModelDownload.Value = 0;
        TxtDownloadStatus.Text = "Đang khởi động cài đặt VieNeu-TTS v3...";

        try
        {
            var progress = new Progress<(double Percent, string Message)>(p =>
            {
                PbModelDownload.Value = p.Percent;
                TxtDownloadStatus.Text = p.Message;
            });

            await VieNeuSidecarManager.InstallAsync(
                _workspaceService.AppDataRoot,
                selectedProfile,
                progress,
                _downloadCts.Token);

            RefreshVieNeuInstallStatus();
            RefreshStorageStats();
            TxtStatusFooter.Text = "Đã cài xong VieNeu-TTS v3 Offline. Hãy chọn VieNeu ở Tab 1 rồi bấm Lưu.";
        }
        catch (OperationCanceledException)
        {
            TxtStatusFooter.Text = "Đã hủy cài đặt VieNeu-TTS v3.";
        }
        catch (Exception ex)
        {
            TxtStatusFooter.Text = "Lỗi cài đặt VieNeu-TTS v3.";
            MessageBox.Show(ex.Message, "Lỗi cài đặt VieNeu-TTS", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            PanelDownloadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnUninstallVieNeu_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Gỡ bỏ toàn bộ môi trường và mô hình VieNeu-TTS v3 khỏi ổ cứng?",
            "Gỡ cài đặt VieNeu-TTS",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        VieNeuSidecarManager.Uninstall(_workspaceService.AppDataRoot);
        RefreshVieNeuInstallStatus();
        RefreshStorageStats();
        TxtStatusFooter.Text = "Đã gỡ cài đặt VieNeu-TTS v3.";
    }
    private void RefreshVocalSepStatus()
    {
        if (TxtVocalSepStatus == null) return;
        bool installed = VocalSeparatorModelManager.IsInstalled(_workspaceService.ModelsDir);
        long bytes = VocalSeparatorModelManager.GetInstalledSizeBytes(_workspaceService.ModelsDir);

        TxtVocalSepStatus.Text = installed
            ? $"✓ Đã cài trên máy ({WorkspaceStorageService.FormatBytes(bytes)})"
            : "• Chưa tải — bấm Tải về để bật tách nhạc nền khi xuất video";
        TxtVocalSepStatus.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(installed ? "#4ADE80" : "#8E8E9B"));

        BtnDownloadVocalSep.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        BtnDeleteVocalSep.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnDownloadVocalSep_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts != null)
        {
            MessageBox.Show("Đang có một tiến trình tải khác, hãy chờ xong hoặc bấm Hủy tải.", "Đang tải");
            return;
        }

        _downloadCts = new CancellationTokenSource();
        PanelDownloadProgress.Visibility = Visibility.Visible;
        PbModelDownload.Value = 0;
        try
        {
            var progress = new Progress<(double Percent, string Message)>(p =>
            {
                PbModelDownload.Value = p.Percent;
                TxtDownloadStatus.Text = p.Message;
            });
            await VocalSeparatorModelManager.DownloadAsync(_workspaceService.ModelsDir, progress, _downloadCts.Token);
            RefreshVocalSepStatus();
            RefreshStorageStats();
            TxtStatusFooter.Text = "Đã tải xong Kim_Vocal_2.onnx. Hãy bật tích tách nhạc nền ở Tab 1 để dùng.";
        }
        catch (OperationCanceledException)
        {
            TxtStatusFooter.Text = "Đã hủy tải Kim_Vocal_2.onnx.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi tải mô hình tách nhạc nền", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            PanelDownloadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnDeleteVocalSep_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Xóa mô hình Kim_Vocal_2.onnx khỏi ổ cứng?", "Xóa mô hình",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        VocalSeparatorModelManager.DeleteModel(_workspaceService.ModelsDir);
        RefreshVocalSepStatus();
        RefreshStorageStats();
        TxtStatusFooter.Text = "Đã xóa mô hình Kim_Vocal_2.onnx.";
    }
    private void RefreshDiarizationStatus()
    {
        if (TxtDiarizationStatus == null) return;
        bool installed = SpeakerDiarizationModelManager.IsInstalled(_workspaceService.ModelsDir);
        long bytes = SpeakerDiarizationModelManager.GetInstalledSizeBytes(_workspaceService.ModelsDir);

        TxtDiarizationStatus.Text = installed
            ? $"✓ Đã cài trên máy ({WorkspaceStorageService.FormatBytes(bytes)})"
            : "• Chưa tải — bấm Tải về để bật phân vai theo nhân vật";
        TxtDiarizationStatus.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(installed ? "#4ADE80" : "#8E8E9B"));

        BtnDownloadDiarization.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        BtnDeleteDiarization.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnDownloadDiarization_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts != null)
        {
            MessageBox.Show("Đang có một tiến trình tải khác, hãy chờ xong hoặc bấm Hủy tải.", "Đang tải");
            return;
        }

        _downloadCts = new CancellationTokenSource();
        PanelDownloadProgress.Visibility = Visibility.Visible;
        PbModelDownload.Value = 0;
        try
        {
            var progress = new Progress<(double Percent, string Message)>(p =>
            {
                PbModelDownload.Value = p.Percent;
                TxtDownloadStatus.Text = p.Message;
            });
            await SpeakerDiarizationModelManager.DownloadAsync(_workspaceService.ModelsDir, progress, _downloadCts.Token);
            RefreshDiarizationStatus();
            RefreshStorageStats();
            TxtStatusFooter.Text = "Đã tải xong mô hình Phân biệt người nói (Sherpa-ONNX).";
        }
        catch (OperationCanceledException)
        {
            TxtStatusFooter.Text = "Đã hủy tải mô hình Phân biệt người nói.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi tải mô hình Phân biệt người nói", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            PanelDownloadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnDeleteDiarization_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Xóa bộ mô hình Phân biệt người nói khỏi ổ cứng?", "Xóa mô hình",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        SpeakerDiarizationModelManager.DeleteModels(_workspaceService.ModelsDir);
        RefreshDiarizationStatus();
        RefreshStorageStats();
        TxtStatusFooter.Text = "Đã xóa mô hình Phân biệt người nói.";
    }

    private void RefreshOcrModelStatus()
    {
        if (TxtOcrModelStatus == null) return;
        bool installed = PaddleOcrSubtitleExtractor.IsModelInstalled(_workspaceService.ModelsDir);
        long bytes = PaddleOcrSubtitleExtractor.GetInstalledSizeBytes(_workspaceService.ModelsDir);

        TxtOcrModelStatus.Text = installed
            ? $"✓ Đã cài trên máy ({WorkspaceStorageService.FormatBytes(bytes)})"
            : "• Chưa tải — bấm Tải về để quét phụ đề cứng trực tiếp trên video";
        TxtOcrModelStatus.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(installed ? "#4ADE80" : "#8E8E9B"));

        BtnDownloadOcr.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        BtnDeleteOcr.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnDownloadOcr_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts != null)
        {
            MessageBox.Show("Đang có một tiến trình tải khác, hãy chờ xong hoặc bấm Hủy tải.", "Đang tải");
            return;
        }

        _downloadCts = new CancellationTokenSource();
        PanelDownloadProgress.Visibility = Visibility.Visible;
        PbModelDownload.Value = 35;
        TxtDownloadStatus.Text = "Đang tải bộ mô hình PaddleOCR v4 (~18 MB)...";
        try
        {
            var progress = new Progress<string>(msg => TxtDownloadStatus.Text = msg);
            await PaddleOcrSubtitleExtractor.EnsureModelDownloadedAsync(
                _workspaceService.ModelsDir, "ChineseV5", progress, _downloadCts.Token);
            PbModelDownload.Value = 100;
            RefreshOcrModelStatus();
            RefreshStorageStats();
            TxtStatusFooter.Text = "Đã tải xong PaddleOCR v4.";
        }
        catch (OperationCanceledException)
        {
            TxtStatusFooter.Text = "Đã hủy tải PaddleOCR v4.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi tải PaddleOCR v4", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            PanelDownloadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnDeleteOcr_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Xóa bộ mô hình PaddleOCR v4 khỏi ổ cứng?", "Xóa mô hình",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        PaddleOcrSubtitleExtractor.DeleteModels(_workspaceService.ModelsDir);
        RefreshOcrModelStatus();
        RefreshStorageStats();
        TxtStatusFooter.Text = "Đã xóa mô hình PaddleOCR v4.";
    }
    private async Task RefreshOllamaStatusAsync()
    {
        if (TxtOllamaRuntimeStatus == null) return;
        var st = await OllamaLocalManager.GetStatusAsync();

        if (!st.IsInstalled)
        {
            TxtOllamaRuntimeStatus.Text = "• Chưa cài đặt — bấm 'Cài Ollama (1 chạm)' để cài tự động";
            TxtOllamaRuntimeStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E8E9B"));
            BtnInstallOllama.Visibility = Visibility.Visible;
            BtnStartOllama.Visibility = Visibility.Collapsed;
        }
        else if (st.IsServerRunning)
        {
            TxtOllamaRuntimeStatus.Text = "✓ Đã cài đặt · Dịch vụ đang chạy (127.0.0.1:11434)";
            TxtOllamaRuntimeStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
            BtnInstallOllama.Visibility = Visibility.Collapsed;
            BtnStartOllama.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtOllamaRuntimeStatus.Text = "✓ Đã cài trên máy · Dịch vụ đang tạm dừng (sẽ tự bật khi dịch)";
            TxtOllamaRuntimeStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"));
            BtnInstallOllama.Visibility = Visibility.Collapsed;
            BtnStartOllama.Visibility = Visibility.Visible;
        }

        if (st.InstalledModels.Count > 0)
        {
            TxtOllamaModelsList.Text = $"Model đã tải trên máy: {string.Join(", ", st.InstalledModels)}";
            TxtOllamaModelsList.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#67E8F9"));
        }
        else
        {
            TxtOllamaModelsList.Text = st.IsInstalled
                ? "Chưa tải model nào — chọn qwen2.5:3b rồi bấm 'Tải & Dùng ngay'."
                : "Hãy bấm 'Cài Ollama (1 chạm)' ở trên trước khi tải model.";
            TxtOllamaModelsList.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E8E9B"));
        }
    }

    private async void BtnInstallOllama_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts != null)
        {
            MessageBox.Show("Đang có một tiến trình tải/cài đặt khác, hãy chờ xong hoặc bấm Hủy tải.", "Đang xử lý");
            return;
        }

        _downloadCts = new CancellationTokenSource();
        PanelDownloadProgress.Visibility = Visibility.Visible;
        PbModelDownload.Value = 0;
        BtnInstallOllama.IsEnabled = false;
        try
        {
            var progress = new Progress<(double Percent, string Message)>(p =>
            {
                PbModelDownload.Value = p.Percent;
                TxtDownloadStatus.Text = p.Message;
            });

            await OllamaLocalManager.InstallOllamaAsync(progress, _downloadCts.Token);
            await RefreshOllamaStatusAsync();
            TxtStatusFooter.Text = "Đã cài xong Ollama! Giờ bạn có thể chọn model và bấm 'Tải & Dùng ngay'.";
        }
        catch (OperationCanceledException)
        {
            TxtStatusFooter.Text = "Đã hủy cài đặt Ollama.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi cài đặt Ollama", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnInstallOllama.IsEnabled = true;
            _downloadCts?.Dispose();
            _downloadCts = null;
            PanelDownloadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private async void BtnStartOllama_Click(object sender, RoutedEventArgs e)
    {
        BtnStartOllama.IsEnabled = false;
        try
        {
            await OllamaLocalManager.EnsureServerRunningAsync();
            await RefreshOllamaStatusAsync();
            TxtStatusFooter.Text = "Đã khởi chạy dịch vụ Ollama.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi khởi chạy Ollama", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnStartOllama.IsEnabled = true;
        }
    }

    private async void BtnPullOllamaModel_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts != null)
        {
            MessageBox.Show("Đang có một tiến trình tải khác, hãy chờ xong hoặc bấm Hủy tải.", "Đang tải");
            return;
        }

        var modelName = (CmbOllamaPullModel.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "qwen2.5:3b";
        _downloadCts = new CancellationTokenSource();
        PanelDownloadProgress.Visibility = Visibility.Visible;
        PbModelDownload.Value = 0;
        BtnPullOllamaModel.IsEnabled = false;

        try
        {
            var progress = new Progress<(double Percent, string Message)>(p =>
            {
                PbModelDownload.Value = p.Percent;
                TxtDownloadStatus.Text = p.Message;
            });

            // Nếu máy chưa cài Ollama thì tự cài luôn trước khi kéo model
            if (!OllamaLocalManager.IsInstalled)
                await OllamaLocalManager.InstallOllamaAsync(progress, _downloadCts.Token);

            await OllamaLocalManager.PullModelAsync(modelName, progress, _downloadCts.Token);

            // Tự động gán model vừa tải vào hồ sơ Ollama và đặt làm mặc định
            Config.EnsureProviderProfilesInitialized();
            var ollamaProfile = Config.AiProviderProfiles.FirstOrDefault(p => p.Id == "ollama");
            if (ollamaProfile != null)
            {
                ollamaProfile.Model = modelName;
                if (!ollamaProfile.CachedModels.Contains(modelName, StringComparer.OrdinalIgnoreCase))
                    ollamaProfile.CachedModels.Insert(0, modelName);
                Config.ActiveTranslatorProfileId = "ollama";
                Config.SyncActiveProfileToLegacyFields();
                RefreshProfileList(selectId: "ollama");
            }

            await RefreshOllamaStatusAsync();
            TxtStatusFooter.Text = $"Đã tải xong {modelName} và đặt Ollama làm nguồn dịch mặc định. Bấm 'Lưu cài đặt' để dùng!";
        }
        catch (OperationCanceledException)
        {
            TxtStatusFooter.Text = $"Đã hủy tải model {modelName}.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi tải model Ollama", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnPullOllamaModel.IsEnabled = true;
            _downloadCts?.Dispose();
            _downloadCts = null;
            PanelDownloadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private async void BtnDeleteOllamaModel_Click(object sender, RoutedEventArgs e)
    {
        var modelName = (CmbOllamaPullModel.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "qwen2.5:3b";
        if (MessageBox.Show($"Xóa model Ollama '{modelName}' khỏi ổ cứng?", "Xóa model",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        try
        {
            await OllamaLocalManager.DeleteModelAsync(modelName);
            await RefreshOllamaStatusAsync();
            TxtStatusFooter.Text = $"Đã xóa model {modelName}.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Không xóa được model", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnDownloadModel_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WhisperModelRow row) return;
        if (_downloadCts != null)
        {
            MessageBox.Show("Đang có một tiến trình tải mô hình khác, hãy chờ hoàn tất hoặc bấm Hủy tải.", "Đang tải");
            return;
        }

        _downloadCts = new CancellationTokenSource();
        PanelDownloadProgress.Visibility = Visibility.Visible;
        PbModelDownload.Value = 0;
        TxtDownloadStatus.Text = $"Đang bắt đầu tải {row.DisplayName}...";

        try
        {
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                PbModelDownload.Value = p.Percent;
                TxtDownloadStatus.Text = p.StatusText;
            });

            await WhisperModelManager.DownloadModelAsync(
                row.Info,
                _workspaceService.ModelsDir,
                progress,
                _downloadCts.Token);

            RefreshModelList();
            RefreshStorageStats();
            TxtStatusFooter.Text = $"Đã tải xong mô hình {row.Info.FileName}.";
        }
        catch (OperationCanceledException)
        {
            TxtStatusFooter.Text = "Đã hủy tải mô hình.";
        }
        catch (Exception ex)
        {
            TxtStatusFooter.Text = "Lỗi tải mô hình AI.";
            MessageBox.Show(ex.Message, "Lỗi tải mô hình", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            PanelDownloadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnCancelDownload_Click(object sender, RoutedEventArgs e) => _downloadCts?.Cancel();

    private void BtnDeleteModel_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WhisperModelRow row) return;
        var confirm = MessageBox.Show(
            $"Xóa mô hình {row.DisplayName} ({row.Info.FileName}) khỏi ổ cứng?",
            "Xóa mô hình",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        WhisperModelManager.DeleteModel(row.Info, _workspaceService.ModelsDir);
        RefreshModelList();
        RefreshStorageStats();
        TxtStatusFooter.Text = $"Đã xóa mô hình {row.Info.FileName}.";
    }

    // =========================================================================
    // LƯU & ĐÓNG CỬA SỔ
    // =========================================================================
    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentProfileDetailToMemory();
        Config.SyncActiveProfileToLegacyFields();
        Config.EnableVocalSeparation = ChkEnableVocalSep.IsChecked == true;

        var concTag = (CmbTtsConcurrency.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        Config.TtsConcurrency = int.TryParse(concTag, out var c) ? Math.Clamp(c, 0, 6) : 0;

        Config.SendKeyframesForContext = ChkSendKeyframes.IsChecked == true;
        Config.AutoShortenOverflowAfterTts = ChkAutoShortenOverflow.IsChecked == true;
        Config.AutoExtendSlotForTts = ChkAutoExtendSlot.IsChecked == true;

        var retryStr = (CmbMaxRetry.SelectedItem as ComboBoxItem)?.Content?.ToString();
        Config.MaxRetryCount = int.TryParse(retryStr, out var r) ? r : 3;

        Config.WhisperModel = (CmbWhisperModel.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Small";
        Config.TtsProviderType = (CmbTtsProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "EdgeCli";
        Config.VieNeuProfile = (CmbVieNeuProfile.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "v3turbo-fp32";

        Config.LocalTtsEndpoint = TxtLocalTtsUrl.Text.Trim();
        Config.LocalTtsApiKey = TxtLocalTtsKey.Text.Trim();
        Config.LocalTtsProtocol = (CmbLocalTtsProtocol.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "OpenAiCompatible";
        Config.LocalTtsModel = TxtLocalTtsModel.Text.Trim();
        Config.LocalTtsVoice = TxtLocalTtsVoice.Text.Trim();

        if (Config.TtsProviderType == "VieNeuSidecar")
        {
            Config.LocalTtsRefAudioPath = TxtVieNeuRefAudio.Text.Trim();
            Config.LocalTtsRefText = TxtVieNeuRefText.Text.Trim();
        }
        else
        {
            Config.LocalTtsRefAudioPath = TxtLocalTtsRefAudio.Text.Trim();
            Config.LocalTtsRefText = TxtLocalTtsRefText.Text.Trim();
        }

        StopTtsPreview();
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _downloadCts?.Cancel();
        DialogResult = false;
        Close();
    }

    private sealed class WhisperModelRow
    {
        public WhisperModelInfo Info { get; }
        public string DisplayName => Info.DisplayName;
        public string Description => Info.Description;
        public string SizeTag => $"({Info.EstimatedSize})";
        public bool IsInstalled { get; }
        public string StatusText { get; }
        public Brush StatusBrush { get; }
        public Visibility DownloadButtonVisibility => IsInstalled ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DeleteButtonVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;

        public WhisperModelRow(WhisperModelInfo info, bool installed, long sizeBytes)
        {
            Info = info;
            IsInstalled = installed;
            StatusText = installed
                ? $"✓ Đã cài trên máy ({WorkspaceStorageService.FormatBytes(sizeBytes)})"
                : "• Chưa tải — sẽ tải tự động khi chạy hoặc bấm Tải về ngay";
            StatusBrush = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString(installed ? "#4ADE80" : "#8E8E9B"));
        }
    }
    private sealed class AiProfileListItem
    {
        public AiProviderProfile Profile { get; init; } = null!;
        public string DisplayName => Profile.DisplayName;
        public string SubLabel { get; init; } = string.Empty;
        public Brush StatusDotBrush { get; init; } = Brushes.Gray;
        public Visibility ActiveBadgeVisibility { get; init; } = Visibility.Collapsed;
    }

    private AiProviderProfile? _selectedProfile;
    private bool _loadingProfileUi;

    private void LoadApiKeysTab()
    {
        Config.EnsureProviderProfilesInitialized();
        RefreshProfileList(selectId: Config.ActiveTranslatorProfileId);
    }

    private void RefreshProfileList(string? selectId = null)
    {
        string targetId = selectId ?? _selectedProfile?.Id ?? Config.ActiveTranslatorProfileId;
        var items = Config.AiProviderProfiles.Select(p =>
        {
            bool isActive = string.Equals(p.Id, Config.ActiveTranslatorProfileId, StringComparison.OrdinalIgnoreCase);
            bool ready = p.IsConfigured;
            string sub = !p.RequiresKey
                ? (p.Protocol == "FreeWeb" ? "Miễn phí · Không cần Key" : $"Offline · {p.Model}")
                : (ready ? $"✓ Đã nhập key · {p.Model}" : "Chưa nhập API Key");

            return new AiProfileListItem
            {
                Profile = p,
                SubLabel = sub,
                StatusDotBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ready ? "#4ADE80" : "#52525B")),
                ActiveBadgeVisibility = isActive ? Visibility.Visible : Visibility.Collapsed
            };
        }).ToList();

        _loadingProfileUi = true;
        ListAiProfiles.ItemsSource = items;
        var chosen = items.FirstOrDefault(x => string.Equals(x.Profile.Id, targetId, StringComparison.OrdinalIgnoreCase))
                     ?? items.FirstOrDefault();
        ListAiProfiles.SelectedItem = chosen;
        _loadingProfileUi = false;

        if (chosen != null)
            BindProfileDetail(chosen.Profile);
    }

    private void ListAiProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProfileUi) return;
        SaveCurrentProfileDetailToMemory();

        if (ListAiProfiles.SelectedItem is AiProfileListItem item)
            BindProfileDetail(item.Profile);
    }

    private void BindProfileDetail(AiProviderProfile profile)
    {
        _loadingProfileUi = true;
        _selectedProfile = profile;

        TxtProfileTitle.Text = profile.DisplayName;
        TxtProfileHelp.Text = profile.HelpNote;

        bool isActive = string.Equals(profile.Id, Config.ActiveTranslatorProfileId, StringComparison.OrdinalIgnoreCase);
        BtnSetActiveProfile.Content = isActive ? "✓ Đang dùng mặc định" : "★ Đặt làm mặc định";
        BtnSetActiveProfile.IsEnabled = !isActive;

        bool isFreeWeb = string.Equals(profile.Protocol, "FreeWeb", StringComparison.OrdinalIgnoreCase);
        PanelProfileKeySection.Visibility = isFreeWeb ? Visibility.Collapsed : Visibility.Visible;
        PanelProfileModelSection.Visibility = isFreeWeb ? Visibility.Collapsed : Visibility.Visible;

        TxtProfileApiKey.Text = profile.ApiKeys ?? string.Empty;
        TxtProfileFallbackModels.Text = profile.FallbackModels ?? string.Empty;
        TxtProfileBaseUrl.Text = profile.BaseUrl ?? string.Empty;
        TxtProfileBaseUrl.IsEnabled = !string.Equals(profile.Protocol, "Gemini", StringComparison.OrdinalIgnoreCase);
        ChkProfileVision.IsChecked = profile.SupportsVision;

        var models = new List<string>(profile.CachedModels ?? new List<string>());
        if (!string.IsNullOrWhiteSpace(profile.Model) &&
            !models.Contains(profile.Model, StringComparer.OrdinalIgnoreCase))
            models.Insert(0, profile.Model);

        CmbProfileModel.ItemsSource = models;
        CmbProfileModel.Text = profile.Model ?? string.Empty;

        ChkMaskProfileKey.IsChecked = !string.IsNullOrWhiteSpace(profile.ApiKeys);
        ApplyProfileKeyMaskUi();

        TxtProfileTestResult.Text = "Bấm Kiểm tra để xác nhận Key và Model hoạt động trước khi lưu.";
        TxtProfileTestResult.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A1A1AA"));

        _loadingProfileUi = false;
    }

    private void SaveCurrentProfileDetailToMemory()
    {
        if (_selectedProfile == null || _loadingProfileUi) return;
        _selectedProfile.ApiKeys = TxtProfileApiKey.Text.Trim();
        _selectedProfile.Model = CmbProfileModel.Text.Trim();
        _selectedProfile.FallbackModels = TxtProfileFallbackModels.Text.Trim();
        if (!string.Equals(_selectedProfile.Protocol, "Gemini", StringComparison.OrdinalIgnoreCase))
            _selectedProfile.BaseUrl = TxtProfileBaseUrl.Text.Trim();
        _selectedProfile.SupportsVision = ChkProfileVision.IsChecked == true;
    }

    private void ProfileField_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingProfileUi) return;
        SaveCurrentProfileDetailToMemory();
        UpdateMaskedKeyPreview();
    }

    private void CmbProfileModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProfileUi || _selectedProfile == null) return;
        if (CmbProfileModel.SelectedItem is string chosen && !string.IsNullOrWhiteSpace(chosen))
            _selectedProfile.Model = chosen.Trim();
    }

    private void CmbProfileModel_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingProfileUi || _selectedProfile == null) return;
        _selectedProfile.Model = CmbProfileModel.Text.Trim();
    }

    private void ChkMaskProfileKey_Click(object sender, RoutedEventArgs e) => ApplyProfileKeyMaskUi();

    private void BoxProfileKeyMasked_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        ChkMaskProfileKey.IsChecked = false;
        ApplyProfileKeyMaskUi();
        TxtProfileApiKey.Focus();
    }

    private void ApplyProfileKeyMaskUi()
    {
        bool masked = ChkMaskProfileKey.IsChecked == true;
        TxtProfileApiKey.Visibility = masked ? Visibility.Collapsed : Visibility.Visible;
        BoxProfileKeyMasked.Visibility = masked ? Visibility.Visible : Visibility.Collapsed;
        UpdateMaskedKeyPreview();
    }

    private void UpdateMaskedKeyPreview()
    {
        var lines = (TxtProfileApiKey.Text ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        if (lines.Count == 0)
        {
            TxtProfileKeyMasked.Text = _selectedProfile?.RequiresKey == false
                ? "(Không bắt buộc API Key — bấm vào đây nếu muốn nhập)"
                : "(Chưa nhập khóa API — bấm vào đây để dán)";
            return;
        }

        var maskedLines = lines.Select(k =>
            k.Length <= 10 ? new string('•', k.Length) : $"{k[..5]}••••••••{k[^4..]}");
        TxtProfileKeyMasked.Text = string.Join(Environment.NewLine, maskedLines);
    }

    private void BtnSetActiveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProfile == null) return;
        SaveCurrentProfileDetailToMemory();
        Config.ActiveTranslatorProfileId = _selectedProfile.Id;
        Config.SyncActiveProfileToLegacyFields();
        RefreshProfileList(selectId: _selectedProfile.Id);
        TxtStatusFooter.Text = $"Đã chọn {_selectedProfile.DisplayName} làm nhà cung cấp dịch mặc định.";
    }

    private async void BtnFetchProfileModels_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProfile == null) return;
        SaveCurrentProfileDetailToMemory();

        BtnFetchProfileModels.IsEnabled = false;
        TxtProfileTestResult.Text = "Đang tải danh sách model dịch thuật khả dụng...";
        TxtProfileTestResult.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#67E8F9"));
        try
        {
            var models = await AiProviderDiagnostics.FetchTranslationModelsAsync(_selectedProfile);
            if (models.Count == 0)
            {
                TxtProfileTestResult.Text = "Không tìm thấy model văn bản nào từ máy chủ này.";
                return;
            }

            _selectedProfile.CachedModels = models;
            CmbProfileModel.ItemsSource = models;
            if (!models.Contains(_selectedProfile.Model, StringComparer.OrdinalIgnoreCase))
            {
                _selectedProfile.Model = models[0];
                CmbProfileModel.Text = models[0];
            }

            CmbProfileModel.IsDropDownOpen = true;
            TxtProfileTestResult.Text = $"✓ Đã tải {models.Count} model dịch thuật (đã lọc bỏ Whisper/TTS/Guard).";
            TxtProfileTestResult.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
        }
        catch (Exception ex)
        {
            TxtProfileTestResult.Text = $"✗ {ex.Message}";
            TxtProfileTestResult.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FCA5A5"));
        }
        finally
        {
            BtnFetchProfileModels.IsEnabled = true;
        }
    }

    private async void BtnTestProfileConnection_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProfile == null) return;
        SaveCurrentProfileDetailToMemory();

        BtnTestProfileConnection.IsEnabled = false;
        TxtProfileTestResult.Text = "Đang gửi yêu cầu kiểm tra kết nối...";
        TxtProfileTestResult.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#67E8F9"));
        try
        {
            var res = await AiProviderDiagnostics.TestConnectionAsync(_selectedProfile);
            TxtProfileTestResult.Text = res.Message;
            TxtProfileTestResult.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                res.Success ? "#4ADE80" : "#FCA5A5"));

            if (res.Success)
                RefreshProfileList(selectId: _selectedProfile.Id);
        }
        finally
        {
            BtnTestProfileConnection.IsEnabled = true;
        }
    }
}