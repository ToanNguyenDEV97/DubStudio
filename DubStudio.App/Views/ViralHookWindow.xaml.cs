using System.Windows;
using DubStudio.Core.Models;
using DubStudio.Engines.Services;

namespace DubStudio.App.Views;

public partial class ViralHookWindow : Window
{
    private readonly ProjectData _project;
    private readonly AppConfig _config;
    private readonly Action<string>? _onApplyHookToFirstSegment;
    private CancellationTokenSource? _cts;

    public ViralHookWindow(
        ProjectData project,
        AppConfig config,
        Action<string>? onApplyHookToFirstSegment = null)
    {
        InitializeComponent();
        _project = project;
        _config = config;
        _onApplyHookToFirstSegment = onApplyHookToFirstSegment;

        Loaded += async (_, _) => await GenerateViralPackAsync();
        Closed += (_, _) =>
        {
            try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
        };
    }

    private async Task GenerateViralPackAsync()
    {
        try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        BtnRegenerate.IsEnabled = false;
        TxtSourceBadge.Text = "⏳ Đang biên tập...";
        TxtStatus.Text = "•  Đang tóm tắt kịch bản & viết bộ Hook 3 giây / Hashtag...";

        try
        {
            var res = await ViralMetadataGenerator.GenerateAsync(_project, _config, ct);
            if (ct.IsCancellationRequested) return;

            TxtHook1.Text = res.Hooks.ElementAtOrDefault(0) ?? string.Empty;
            TxtHook2.Text = res.Hooks.ElementAtOrDefault(1) ?? string.Empty;
            TxtHook3.Text = res.Hooks.ElementAtOrDefault(2) ?? string.Empty;

            TxtTitle1.Text = res.Titles.ElementAtOrDefault(0) ?? string.Empty;
            TxtTitle2.Text = res.Titles.ElementAtOrDefault(1) ?? string.Empty;
            TxtTitle3.Text = res.Titles.ElementAtOrDefault(2) ?? string.Empty;

            TxtDescription.Text = res.Description ?? string.Empty;
            TxtHashtags.Text = res.Hashtags ?? string.Empty;

            TxtSourceBadge.Text = res.UsedAiModel ? "🤖 AI Ngữ Cảnh" : "⚡ Mẫu Viral Thông Minh";
            TxtStatus.Text = "•  Đã tạo xong! Bạn có thể sửa trực tiếp, gắn Hook vào Câu #1 hoặc Copy đăng kênh.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            TxtSourceBadge.Text = "Lỗi kết nối";
            TxtStatus.Text = $"•  Lỗi: {ex.Message}";
        }
        finally
        {
            BtnRegenerate.IsEnabled = true;
        }
    }

    private async void BtnRegenerate_Click(object sender, RoutedEventArgs e) =>
        await GenerateViralPackAsync();

    private string GetHookByTag(object? tag) => (tag?.ToString()) switch
    {
        "2" => TxtHook2.Text.Trim(),
        "3" => TxtHook3.Text.Trim(),
        _ => TxtHook1.Text.Trim()
    };

    private string GetTitleByTag(object? tag) => (tag?.ToString()) switch
    {
        "2" => TxtTitle2.Text.Trim(),
        "3" => TxtTitle3.Text.Trim(),
        _ => TxtTitle1.Text.Trim()
    };

    private void BtnCopyHook_Click(object sender, RoutedEventArgs e)
    {
        string text = GetHookByTag((sender as FrameworkElement)?.Tag);
        if (string.IsNullOrWhiteSpace(text)) return;
        Clipboard.SetText(text);
        TxtStatus.Text = "✓  Đã sao chép Câu Hook vào Clipboard!";
    }

    private void BtnApplyHook_Click(object sender, RoutedEventArgs e)
    {
        string hook = GetHookByTag((sender as FrameworkElement)?.Tag);
        if (string.IsNullOrWhiteSpace(hook)) return;

        _onApplyHookToFirstSegment?.Invoke(hook);
        TxtStatus.Text = "✓  Đã gắn Câu Hook vào Câu #1 của dự án (có thể bấm Ctrl+Z trên màn hình chính để hoàn tác)!";
    }

    private void BtnCopyTitle_Click(object sender, RoutedEventArgs e)
    {
        string text = GetTitleByTag((sender as FrameworkElement)?.Tag);
        if (string.IsNullOrWhiteSpace(text)) return;
        Clipboard.SetText(text);
        TxtStatus.Text = "✓  Đã sao chép Tiêu đề vào Clipboard!";
    }

    private void BtnCopyHashtags_Click(object sender, RoutedEventArgs e)
    {
        string tags = TxtHashtags.Text.Trim();
        if (string.IsNullOrWhiteSpace(tags)) return;
        Clipboard.SetText(tags);
        TxtStatus.Text = "✓  Đã sao chép bộ Hashtag vào Clipboard!";
    }

    private void BtnCopyFullPost_Click(object sender, RoutedEventArgs e)
    {
        string title = TxtTitle1.Text.Trim();
        string desc = TxtDescription.Text.Trim();
        string tags = TxtHashtags.Text.Trim();

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(title)) lines.Add(title);
        if (!string.IsNullOrWhiteSpace(desc)) lines.Add(desc);
        if (!string.IsNullOrWhiteSpace(tags)) lines.Add(tags);

        if (lines.Count == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine + Environment.NewLine, lines));
        TxtStatus.Text = "✓  Đã sao chép trọn bộ (Tiêu đề + Mô tả + Hashtag) sẵn sàng dán đăng TikTok / Shorts / Reels!";
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
