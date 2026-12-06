using System.Windows;
using System.Windows.Controls;
using DubStudio.Core.Models;
using DubStudio.Engines.Providers;

namespace DubStudio.App.Views;

public partial class SettingsWindow : Window
{
    public AppConfig Config { get; }

    public SettingsWindow(AppConfig currentConfig)
    {
        InitializeComponent();
        Config = currentConfig;

        CmbTranslatorProvider.SelectedIndex = Config.TranslatorProviderType == "OpenAiCompatible" ? 1 : 0;
        TxtGeminiKey.Text = Config.GeminiApiKey;
        TxtGeminiModel.Text = string.IsNullOrWhiteSpace(Config.GeminiModel) ? "gemini-3.5-flash-lite" : Config.GeminiModel;
        TxtGeminiFallbackModels.Text = Config.GeminiFallbackModels;

        TxtOpenAiBaseUrl.Text = Config.OpenAiBaseUrl;
        TxtOpenAiKey.Text = Config.OpenAiApiKey;
        TxtOpenAiModel.Text = Config.OpenAiModel;
        TxtOpenAiFallbackModels.Text = Config.OpenAiFallbackModels;

        ChkSendKeyframes.IsChecked = Config.SendKeyframesForContext;
        CmbMaxRetry.SelectedIndex = Config.MaxRetryCount switch
        {
            0 => 0,
            1 => 1,
            2 => 2,
            >= 5 => 4,
            _ => 3
        };

        CmbWhisperModel.SelectedIndex = Config.WhisperModel.ToLowerInvariant() switch
        {
            "base" => 0,
            "medium" => 2,
            _ => 1
        };

        CmbTtsProvider.SelectedIndex = Config.TtsProviderType == "LocalHttp" ? 1 : 0;
        TxtLocalTtsUrl.Text = Config.LocalTtsEndpoint;
        TxtLocalTtsKey.Text = Config.LocalTtsApiKey;
        TxtFfmpeg.Text = Config.FfmpegPath;
        TxtFfprobe.Text = Config.FfprobePath;

        UpdateTranslatorPanels();
    }

    private void UpdateTranslatorPanels()
    {
        if (!IsLoaded && PanelGemini == null) return;
        var selectedTag = (CmbTranslatorProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Gemini";
        bool isGemini = selectedTag == "Gemini";
        PanelGemini.Visibility = isGemini ? Visibility.Visible : Visibility.Collapsed;
        PanelOpenAi.Visibility = isGemini ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CmbTranslatorProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateTranslatorPanels();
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
    }

    private async void BtnFetchGeminiModels_Click(object sender, RoutedEventArgs e)
    {
        BtnFetchGeminiModels.IsEnabled = false;
        TxtFetchStatus.Text = "Đang kết nối Google AI lấy danh sách model Gemini...";
        try
        {
            var models = await GeminiContextTranslator.FetchAvailableModelsAsync(TxtGeminiKey.Text);
            if (models.Count == 0)
            {
                TxtFetchStatus.Text = "Không tìm thấy model Gemini nào khả dụng cho API Key này.";
                return;
            }

            CmbGeminiFetched.ItemsSource = models;
            CmbGeminiFetched.Visibility = Visibility.Visible;

            var currentIdx = models.FindIndex(m => string.Equals(m, TxtGeminiModel.Text.Trim(), StringComparison.OrdinalIgnoreCase));
            CmbGeminiFetched.SelectedIndex = currentIdx >= 0 ? currentIdx : 0;

            // Tự gợi ý tối đa 2 model dự phòng khác model chính nếu ô dự phòng đang trống
            if (string.IsNullOrWhiteSpace(TxtGeminiFallbackModels.Text) && models.Count > 1)
            {
                var primary = TxtGeminiModel.Text.Trim();
                var fallbacks = models
                    .Where(m => !string.Equals(m, primary, StringComparison.OrdinalIgnoreCase))
                    .Take(2);
                TxtGeminiFallbackModels.Text = string.Join(", ", fallbacks);
            }

            TxtFetchStatus.Text = $"Tìm thấy {models.Count} model Gemini đang hoạt động.";
        }
        catch (Exception ex)
        {
            TxtFetchStatus.Text = "Lỗi tải danh sách model Gemini.";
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
        TxtFetchStatus.Text = "Đang lấy danh sách model từ endpoint...";
        try
        {
            var models = await OpenAiCompatibleTranslator.FetchAvailableModelsAsync(TxtOpenAiBaseUrl.Text, TxtOpenAiKey.Text);
            if (models.Count == 0)
            {
                TxtFetchStatus.Text = "Endpoint không trả về model nào.";
                return;
            }

            CmbOpenAiFetched.ItemsSource = models;
            CmbOpenAiFetched.Visibility = Visibility.Visible;

            var currentIdx = models.FindIndex(m => string.Equals(m, TxtOpenAiModel.Text.Trim(), StringComparison.OrdinalIgnoreCase));
            CmbOpenAiFetched.SelectedIndex = currentIdx >= 0 ? currentIdx : 0;
            TxtFetchStatus.Text = $"Tìm thấy {models.Count} model khả dụng.";
        }
        catch (Exception ex)
        {
            TxtFetchStatus.Text = "Lỗi tải danh sách model.";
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

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        Config.TranslatorProviderType = (CmbTranslatorProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Gemini";
        Config.GeminiApiKey = TxtGeminiKey.Text.Trim();
        Config.GeminiModel = string.IsNullOrWhiteSpace(TxtGeminiModel.Text) ? "gemini-3.5-flash-lite" : TxtGeminiModel.Text.Trim();
        Config.GeminiFallbackModels = TxtGeminiFallbackModels.Text.Trim();

        Config.OpenAiBaseUrl = string.IsNullOrWhiteSpace(TxtOpenAiBaseUrl.Text) ? "https://api.openai.com/v1" : TxtOpenAiBaseUrl.Text.Trim();
        Config.OpenAiApiKey = TxtOpenAiKey.Text.Trim();
        Config.OpenAiModel = string.IsNullOrWhiteSpace(TxtOpenAiModel.Text) ? "gpt-4o-mini" : TxtOpenAiModel.Text.Trim();
        Config.OpenAiFallbackModels = TxtOpenAiFallbackModels.Text.Trim();

        Config.SendKeyframesForContext = ChkSendKeyframes.IsChecked == true;
        var retryStr = (CmbMaxRetry.SelectedItem as ComboBoxItem)?.Content?.ToString();
        Config.MaxRetryCount = int.TryParse(retryStr, out var r) ? r : 3;

        Config.WhisperModel = (CmbWhisperModel.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Small";
        Config.TtsProviderType = (CmbTtsProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "EdgeCli";
        Config.LocalTtsEndpoint = TxtLocalTtsUrl.Text.Trim();
        Config.LocalTtsApiKey = TxtLocalTtsKey.Text.Trim();
        Config.FfmpegPath = string.IsNullOrWhiteSpace(TxtFfmpeg.Text) ? "ffmpeg" : TxtFfmpeg.Text.Trim();
        Config.FfprobePath = string.IsNullOrWhiteSpace(TxtFfprobe.Text) ? "ffprobe" : TxtFfprobe.Text.Trim();

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}