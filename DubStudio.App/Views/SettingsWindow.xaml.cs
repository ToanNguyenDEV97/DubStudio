using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
    private readonly MediaPlayer _ttsPreviewPlayer = new();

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
        };

        LoadGeneralTab();
        LoadApiKeysTab();
        LoadStorageTab();
        LoadModelsTab();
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
    }

    private string DetectFfmpegSummary()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(bundled))
            return $"✓ FFmpeg tích hợp sẵn sàng ({bundled})";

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
        try
        {
            _ttsPreviewPlayer.Stop();
            _ttsPreviewPlayer.Close();
        }
        catch { }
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

            _ttsPreviewPlayer.Open(new Uri(tempAudio));
            _ttsPreviewPlayer.Play();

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

            _ttsPreviewPlayer.Open(new Uri(tempWav));
            _ttsPreviewPlayer.Play();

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
    // TAB 2: KHÓA API (TÁCH TỪNG HÃNG + ẨN/HIỆN KEY)
    // =========================================================================
    private void LoadApiKeysTab()
    {
        CmbTranslatorProvider.SelectedIndex = Config.TranslatorProviderType switch
        {
            "OpenAiCompatible" => 1,
            "FreeWeb" => 2,
            _ => 0
        };

        TxtGeminiKey.Text = Config.GeminiApiKey;
        TxtGeminiModel.Text = string.IsNullOrWhiteSpace(Config.GeminiModel) ? "gemini-3.5-flash-lite" : Config.GeminiModel;
        TxtGeminiFallbackModels.Text = Config.GeminiFallbackModels;

        TxtOpenAiBaseUrl.Text = Config.OpenAiBaseUrl;
        TxtOpenAiKey.Text = Config.OpenAiApiKey;
        TxtOpenAiModel.Text = Config.OpenAiModel;
        TxtOpenAiFallbackModels.Text = Config.OpenAiFallbackModels;

        UpdateApiMaskVisuals();
        HighlightActiveTranslatorCard();
    }

    private void CmbTranslatorProvider_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HighlightActiveTranslatorCard();

    private void HighlightActiveTranslatorCard()
    {
        if (PanelGemini == null || PanelOpenAi == null) return;
        var tag = (CmbTranslatorProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Gemini";
        bool isGemini = tag == "Gemini";
        bool isOpenAi = tag == "OpenAiCompatible";

        PanelGemini.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isGemini ? "#7A5E22" : "#282832"));
        PanelOpenAi.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isOpenAi ? "#7A5E22" : "#282832"));
        PanelGemini.Opacity = isGemini ? 1.0 : 0.72;
        PanelOpenAi.Opacity = isOpenAi ? 1.0 : 0.72;
    }

    private void ToggleKeyMask_Click(object sender, RoutedEventArgs e) => UpdateApiMaskVisuals();

    private void UpdateApiMaskVisuals()
    {
        if (TxtGeminiKey == null || TxtOpenAiKey == null) return;

        bool maskGemini = ChkMaskGeminiKey.IsChecked == true;
        TxtGeminiKey.Visibility = maskGemini ? Visibility.Collapsed : Visibility.Visible;
        BoxGeminiKeyMasked.Visibility = maskGemini ? Visibility.Visible : Visibility.Collapsed;
        TxtGeminiKeyMasked.Text = BuildMaskedSummary(TxtGeminiKey.Text);

        bool maskOpenAi = ChkMaskOpenAiKey.IsChecked == true;
        TxtOpenAiKey.Visibility = maskOpenAi ? Visibility.Collapsed : Visibility.Visible;
        BoxOpenAiKeyMasked.Visibility = maskOpenAi ? Visibility.Visible : Visibility.Collapsed;
        TxtOpenAiKeyMasked.Text = BuildMaskedSummary(TxtOpenAiKey.Text);
    }

    private static string BuildMaskedSummary(string rawKeys)
    {
        var keys = rawKeys
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(k => k.Trim())
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .ToList();

        if (keys.Count == 0)
            return "(Chưa nhập khóa API — bỏ tick 'Ẩn khóa API' để dán key)";

        var preview = keys.Select(k =>
            k.Length <= 8
                ? new string('•', Math.Max(4, k.Length))
                : $"{k[..4]}••••••••{k[^4..]}");

        return $"{keys.Count} khóa API đã lưu:\n{string.Join("\n", preview)}";
    }

    private void BtnPresetDeepSeek_Click(object sender, RoutedEventArgs e)
    {
        TxtOpenAiBaseUrl.Text = "https://api.deepseek.com/v1";
        TxtOpenAiModel.Text = "deepseek-chat";
        TxtOpenAiFallbackModels.Text = string.Empty;
        ChkSendKeyframes.IsChecked = false;
    }

    private void BtnPresetGroq_Click(object sender, RoutedEventArgs e)
    {
        TxtOpenAiBaseUrl.Text = "https://api.groq.com/openai/v1";
        TxtOpenAiModel.Text = "llama-3.3-70b-versatile";
        TxtOpenAiFallbackModels.Text = "llama-3.1-8b-instant";
        ChkSendKeyframes.IsChecked = false;
    }

    private void BtnPresetOpenRouter_Click(object sender, RoutedEventArgs e)
    {
        TxtOpenAiBaseUrl.Text = "https://openrouter.ai/api/v1";
        TxtOpenAiModel.Text = "google/gemini-2.5-flash";
        TxtOpenAiFallbackModels.Text = "deepseek/deepseek-chat";
        ChkSendKeyframes.IsChecked = true;
    }

    private void BtnPresetOllama_Click(object sender, RoutedEventArgs e)
    {
        TxtOpenAiBaseUrl.Text = "http://127.0.0.1:11434/v1";
        TxtOpenAiKey.Text = string.Empty;
        TxtOpenAiModel.Text = "qwen2.5:7b";
        TxtOpenAiFallbackModels.Text = string.Empty;
        ChkSendKeyframes.IsChecked = false;
        UpdateApiMaskVisuals();
    }

    private async void BtnFetchGeminiModels_Click(object sender, RoutedEventArgs e)
    {
        BtnFetchGeminiModels.IsEnabled = false;
        TxtStatusFooter.Text = "Đang kết nối Google AI lấy danh sách model Gemini...";
        try
        {
            var models = await GeminiContextTranslator.FetchAvailableModelsAsync(TxtGeminiKey.Text);
            if (models.Count == 0)
            {
                TxtStatusFooter.Text = "Không tìm thấy model Gemini nào khả dụng cho API Key này.";
                return;
            }

            CmbGeminiFetched.ItemsSource = models;
            CmbGeminiFetched.Visibility = Visibility.Visible;

            var currentIdx = models.FindIndex(m => string.Equals(m, TxtGeminiModel.Text.Trim(), StringComparison.OrdinalIgnoreCase));
            CmbGeminiFetched.SelectedIndex = currentIdx >= 0 ? currentIdx : 0;

            if (string.IsNullOrWhiteSpace(TxtGeminiFallbackModels.Text) && models.Count > 1)
            {
                var primary = TxtGeminiModel.Text.Trim();
                var fallbacks = models
                    .Where(m => !string.Equals(m, primary, StringComparison.OrdinalIgnoreCase))
                    .Take(2);
                TxtGeminiFallbackModels.Text = string.Join(", ", fallbacks);
            }

            TxtStatusFooter.Text = $"Tìm thấy {models.Count} model Gemini đang hoạt động.";
        }
        catch (Exception ex)
        {
            TxtStatusFooter.Text = "Lỗi tải danh sách model Gemini.";
            MessageBox.Show(ex.Message, "Lỗi quét model Gemini", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnFetchGeminiModels.IsEnabled = true;
        }
    }

    private void CmbGeminiFetched_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbGeminiFetched.SelectedItem is string model && !string.IsNullOrWhiteSpace(model))
            TxtGeminiModel.Text = model;
    }

    private async void BtnFetchOpenAiModels_Click(object sender, RoutedEventArgs e)
    {
        BtnFetchOpenAiModels.IsEnabled = false;
        TxtStatusFooter.Text = "Đang lấy danh sách model từ endpoint...";
        try
        {
            var models = await OpenAiCompatibleTranslator.FetchAvailableModelsAsync(TxtOpenAiBaseUrl.Text, TxtOpenAiKey.Text);
            if (models.Count == 0)
            {
                TxtStatusFooter.Text = "Endpoint không trả về model nào.";
                return;
            }

            CmbOpenAiFetched.ItemsSource = models;
            CmbOpenAiFetched.Visibility = Visibility.Visible;

            var currentIdx = models.FindIndex(m => string.Equals(m, TxtOpenAiModel.Text.Trim(), StringComparison.OrdinalIgnoreCase));
            CmbOpenAiFetched.SelectedIndex = currentIdx >= 0 ? currentIdx : 0;
            TxtStatusFooter.Text = $"Tìm thấy {models.Count} model khả dụng.";
        }
        catch (Exception ex)
        {
            TxtStatusFooter.Text = "Lỗi tải danh sách model.";
            MessageBox.Show(ex.Message, "Lỗi quét model", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnFetchOpenAiModels.IsEnabled = true;
        }
    }

    private void CmbOpenAiFetched_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbOpenAiFetched.SelectedItem is string model && !string.IsNullOrWhiteSpace(model))
            TxtOpenAiModel.Text = model;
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
                _workspaceService.ModelsDir, "ChineseV4", progress, _downloadCts.Token);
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
        Config.EnableVocalSeparation = ChkEnableVocalSep.IsChecked == true;
        Config.TranslatorProviderType = (CmbTranslatorProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Gemini";
        Config.GeminiApiKey = TxtGeminiKey.Text.Trim();
        Config.GeminiModel = string.IsNullOrWhiteSpace(TxtGeminiModel.Text) ? "gemini-3.5-flash-lite" : TxtGeminiModel.Text.Trim();
        Config.GeminiFallbackModels = TxtGeminiFallbackModels.Text.Trim();

        Config.OpenAiBaseUrl = string.IsNullOrWhiteSpace(TxtOpenAiBaseUrl.Text) ? "https://api.openai.com/v1" : TxtOpenAiBaseUrl.Text.Trim();
        Config.OpenAiApiKey = TxtOpenAiKey.Text.Trim();
        Config.OpenAiModel = string.IsNullOrWhiteSpace(TxtOpenAiModel.Text) ? "gpt-4o-mini" : TxtOpenAiModel.Text.Trim();
        Config.OpenAiFallbackModels = TxtOpenAiFallbackModels.Text.Trim();

        var concTag = (CmbTtsConcurrency.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        Config.TtsConcurrency = int.TryParse(concTag, out var c) ? Math.Clamp(c, 0, 6) : 0;

        Config.SendKeyframesForContext = ChkSendKeyframes.IsChecked == true;
        Config.AutoShortenOverflowAfterTts = ChkAutoShortenOverflow.IsChecked == true;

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
}