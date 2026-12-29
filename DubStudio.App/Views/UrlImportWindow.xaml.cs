using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DubStudio.Core.Models;
using DubStudio.Engines.Providers;

namespace DubStudio.App.Views;

public partial class UrlImportWindow : Window
{
    private readonly AppConfig? _config;
    private readonly string _appDataRoot;

    public string SelectedUrl { get; private set; } = string.Empty;
    public string MaxQualityTag { get; private set; } = "1080";
    public string CookieBrowserTag { get; private set; } = "none";
    public bool FetchSourceSubtitle { get; private set; } = true;

    public UrlImportWindow(AppConfig? config = null, string? appDataRoot = null, string? initialText = null)
    {
        InitializeComponent();
        _config = config;
        _appDataRoot = !string.IsNullOrWhiteSpace(appDataRoot)
            ? appDataRoot
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DubStudio");

        if (_config != null)
        {
            SelectComboByTag(CmbMaxQuality, _config.UrlMaxQualityTag);
            SelectComboByTag(CmbCookieBrowser, _config.UrlCookieBrowser);
        }

        Loaded += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(initialText))
                ApplyRawTextAndExtractUrl(initialText, silent: false);
            else
                TryPasteFromClipboard(silent: true);

            TxtVideoUrl.Focus();
            TxtVideoUrl.SelectAll();
        };
    }

    private static void SelectComboByTag(ComboBox cmb, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        foreach (ComboBoxItem item in cmb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cmb.SelectedItem = item;
                return;
            }
        }
    }

    private void TryPasteFromClipboard(bool silent)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                var clip = Clipboard.GetText().Trim();
                ApplyRawTextAndExtractUrl(clip, silent);
            }
        }
        catch { }
    }

    private void ApplyRawTextAndExtractUrl(string raw, bool silent)
    {
        var extracted = YtDlpVideoDownloader.ExtractFirstUrl(raw);
        if (!string.IsNullOrWhiteSpace(extracted))
        {
            TxtVideoUrl.Text = extracted;
            if (!string.Equals(raw.Trim(), extracted, StringComparison.Ordinal))
            {
                TxtExtractedUrlHint.Text = $"✓ Đã tự bóc sạch Link từ văn bản chia sẻ: {extracted}";
                TxtExtractedUrlHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
            }
            AutoSuggestCookieForDomain(extracted);
            return;
        }

        if (!silent)
            TxtVideoUrl.Text = raw;
    }

    private void AutoSuggestCookieForDomain(string url)
    {
        // Nếu người dùng dán link Douyin mà đang để "Không dùng Cookie", gợi ý nhẹ bên dưới để họ biết
        if (url.Contains("douyin.com", StringComparison.OrdinalIgnoreCase))
        {
            var curCookie = (CmbCookieBrowser.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "none";
            if (curCookie == "none")
            {
                TxtExtractedUrlHint.Text = "💡 Phát hiện Link Douyin: khuyên chọn 'Mượn Cookie trình duyệt' (Firefox / Edge) nếu bị chặn tải.";
                TxtExtractedUrlHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"));
            }
        }
    }

    private void TxtVideoUrl_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TxtExtractedUrlHint == null) return;
        string raw = TxtVideoUrl.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            TxtExtractedUrlHint.Text = "Mẹo: Sao chép liên kết trên TikTok / Douyin rồi bấm Ctrl+V hoặc nút Dán.";
            TxtExtractedUrlHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E8E9B"));
            return;
        }

        var url = YtDlpVideoDownloader.ExtractFirstUrl(raw);
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (!string.Equals(raw, url, StringComparison.Ordinal))
            {
                TxtExtractedUrlHint.Text = $"✓ Sẽ tải từ đường dẫn: {url}";
                TxtExtractedUrlHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
            }
            else if (!url.Contains("douyin.com", StringComparison.OrdinalIgnoreCase))
            {
                TxtExtractedUrlHint.Text = "✓ Đường dẫn URL hợp lệ — sẵn sàng tải video.";
                TxtExtractedUrlHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
            }
            AutoSuggestCookieForDomain(url);
        }
        else
        {
            TxtExtractedUrlHint.Text = "• Chưa tìm thấy đường dẫn bắt đầu bằng https:// hoặc http:// trong ô nhập.";
            TxtExtractedUrlHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FCA5A5"));
        }
    }

    private void BtnPasteClipboard_Click(object sender, RoutedEventArgs e) =>
        TryPasteFromClipboard(silent: false);

    private async void BtnUpdateYtDlp_Click(object sender, RoutedEventArgs e)
    {
        BtnUpdateYtDlp.IsEnabled = false;
        BtnConfirmDownload.IsEnabled = false;
        string oldLabel = BtnUpdateYtDlp.Content?.ToString() ?? "↻ Cập nhật nhân tải";
        BtnUpdateYtDlp.Content = "⏳ Đang cập nhật...";

        try
        {
            var prog = new Progress<string>(msg =>
            {
                TxtExtractedUrlHint.Text = msg;
                TxtExtractedUrlHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#67E8F9"));
            });
            string resultMsg = await YtDlpVideoDownloader.UpdateEngineAsync(_appDataRoot, prog);
            TxtExtractedUrlHint.Text = $"✓ {resultMsg}";
            TxtExtractedUrlHint.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
            MessageBox.Show(resultMsg, "Cập nhật công cụ tải Link", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không cập nhật được công cụ tải:\n{ex.Message}", "Lỗi cập nhật", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnUpdateYtDlp.Content = oldLabel;
            BtnUpdateYtDlp.IsEnabled = true;
            BtnConfirmDownload.IsEnabled = true;
        }
    }

    private void BtnConfirm_Click(object sender, RoutedEventArgs e)
    {
        var extracted = YtDlpVideoDownloader.ExtractFirstUrl(TxtVideoUrl.Text);
        if (string.IsNullOrWhiteSpace(extracted))
        {
            MessageBox.Show("Hãy dán đường dẫn video hoặc đoạn chia sẻ có chứa Link hợp lệ (https://...).", "Thiếu đường dẫn URL", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtVideoUrl.Focus();
            return;
        }

        SelectedUrl = extracted;
        MaxQualityTag = (CmbMaxQuality.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "1080";
        CookieBrowserTag = (CmbCookieBrowser.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "none";
        FetchSourceSubtitle = ChkFetchSourceSub.IsChecked == true;

        if (_config != null)
        {
            _config.UrlMaxQualityTag = MaxQualityTag;
            _config.UrlCookieBrowser = CookieBrowserTag;
        }

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
