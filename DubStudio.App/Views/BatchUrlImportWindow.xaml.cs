using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DubStudio.Core.Models;
using DubStudio.Engines.Providers;

namespace DubStudio.App.Views;

public partial class BatchUrlImportWindow : Window
{
    private readonly AppConfig _config;
    private readonly string _appDataRoot;
    private CancellationTokenSource? _probeCts;

    public List<ExtractedUrlEntry> ResultEntries { get; private set; } = new();
    public string MaxQualityTag { get; private set; } = "1080";
    public string CookieBrowserTag { get; private set; } = "none";
    public bool FetchSourceSubtitle { get; private set; } = true;

    public BatchUrlImportWindow(AppConfig config, string appDataRoot, string? initialText = null)
    {
        InitializeComponent();
        _config = config;
        _appDataRoot = appDataRoot;

        SelectComboByTag(CmbMaxQuality, _config.UrlMaxQualityTag);
        SelectComboByTag(CmbCookieBrowser, _config.UrlCookieBrowser);

        Closing += (_, _) => _probeCts?.Cancel();

        Loaded += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(initialText))
            {
                TxtBulkUrls.Text = initialText.Trim();
            }
            else
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        var clip = Clipboard.GetText();
                        if (YtDlpVideoDownloader.ExtractUrlsFromText(clip).Count > 0)
                            TxtBulkUrls.Text = clip.Trim();
                    }
                }
                catch { }
            }

            TxtBulkUrls.Focus();
            TxtBulkUrls.CaretIndex = TxtBulkUrls.Text.Length;
            RefreshCountLabel();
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

    private void TxtBulkUrls_TextChanged(object sender, TextChangedEventArgs e) =>
        RefreshCountLabel();

    private void RefreshCountLabel()
    {
        if (TxtDetectedUrlCount == null || TxtBulkUrls == null) return;
        var urls = YtDlpVideoDownloader.ExtractUrlsFromText(TxtBulkUrls.Text);
        if (urls.Count == 0)
        {
            TxtDetectedUrlCount.Text = "• Chưa có đường dẫn hợp lệ nào (dán link https://... vào ô bên dưới)";
            TxtDetectedUrlCount.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E8E9B"));
        }
        else
        {
            int playlistCount = urls.Count(YtDlpVideoDownloader.LooksLikePlaylistUrl);
            string plHint = playlistCount > 0 ? $" (có {playlistCount} link Playlist)" : string.Empty;
            TxtDetectedUrlCount.Text = $"✓ Đã lọc sạch {urls.Count} đường dẫn hợp lệ{plHint}";
            TxtDetectedUrlCount.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4ADE80"));
        }
    }

    private void BtnPasteClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            var clip = Clipboard.GetText().Trim();
            if (string.IsNullOrWhiteSpace(clip)) return;

            TxtBulkUrls.Text = string.IsNullOrWhiteSpace(TxtBulkUrls.Text)
                ? clip
                : TxtBulkUrls.Text.TrimEnd() + Environment.NewLine + clip;
            TxtBulkUrls.CaretIndex = TxtBulkUrls.Text.Length;
        }
        catch { }
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        TxtBulkUrls.Clear();
        TxtBulkUrls.Focus();
    }

    private async void BtnConfirmAdd_Click(object sender, RoutedEventArgs e)
    {
        var rawUrls = YtDlpVideoDownloader.ExtractUrlsFromText(TxtBulkUrls.Text);
        if (rawUrls.Count == 0)
        {
            MessageBox.Show("Chưa tìm thấy đường dẫn hợp lệ (https://...) nào trong ô nhập.", "Chưa có Link", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtBulkUrls.Focus();
            return;
        }

        MaxQualityTag = (CmbMaxQuality.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "1080";
        CookieBrowserTag = (CmbCookieBrowser.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "none";
        FetchSourceSubtitle = ChkFetchSourceSub.IsChecked == true;
        bool expandPl = ChkExpandPlaylists.IsChecked == true;

        _config.UrlMaxQualityTag = MaxQualityTag;
        _config.UrlCookieBrowser = CookieBrowserTag;

        _probeCts = new CancellationTokenSource();
        BtnConfirmAdd.IsEnabled = false;
        TxtBulkUrls.IsEnabled = false;
        BtnConfirmAdd.Content = "⏳ Đang phân tích Link...";

        try
        {
            var prog = new Progress<string>(msg => TxtProbeStatus.Text = msg);
            var expanded = await YtDlpVideoDownloader.ExpandUrlsAsync(
                rawUrls,
                _appDataRoot,
                expandPlaylists: expandPl,
                cookiesFromBrowser: CookieBrowserTag,
                maxEntriesPerPlaylist: 80,
                progress: prog,
                ct: _probeCts.Token);

            ResultEntries = expanded;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            TxtProbeStatus.Text = "Đã hủy phân tích.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không phân tích được danh sách Link:\n{ex.Message}", "Lỗi phân tích Link", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _probeCts?.Dispose();
            _probeCts = null;
            BtnConfirmAdd.IsEnabled = true;
            TxtBulkUrls.IsEnabled = true;
            BtnConfirmAdd.Content = "+ Đưa vào Hàng đợi Batch";
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _probeCts?.Cancel();
        DialogResult = false;
        Close();
    }
}
