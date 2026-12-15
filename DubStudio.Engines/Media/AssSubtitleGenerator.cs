using System.Globalization;
using System.Text;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Media;

public record AssCue(double StartSeconds, double EndSeconds, string Text);

public record AssStyleOptions(
    string FontName = "Segoe UI",
    int FontSize = 44,
    bool Bold = true,
    string PrimaryHex = "#FFFFFF",
    string OutlineHex = "#000000",
    string BackHex = "#000000",
    double BoxOpacity = 0.55,
    bool UseOpaqueBox = true,
    int MarginV = 48,
    int Alignment = 2);

public static class AssSubtitleGenerator
{
    public static async Task WriteAssFileAsync(
        IEnumerable<AssCue> cues,
        string outputPath,
        int videoWidth,
        int videoHeight,
        AssStyleOptions? style = null,
        CancellationToken ct = default)
    {
        style ??= new AssStyleOptions();
        int playResX = videoWidth > 0 ? videoWidth : 1920;
        int playResY = videoHeight > 0 ? videoHeight : 1080;

        string primaryColor = HexToAssColor(style.PrimaryHex, 1.0);
        string outlineColor = style.UseOpaqueBox
            ? HexToAssColor(style.BackHex, style.BoxOpacity)
            : HexToAssColor(style.OutlineHex, 1.0);
        string backColor = HexToAssColor(style.BackHex, style.BoxOpacity);

        int boldFlag = style.Bold ? -1 : 0;
        int borderStyle = style.UseOpaqueBox ? 3 : 1;
        int outlineSize = style.UseOpaqueBox ? 10 : 2;
        int shadowSize = style.UseOpaqueBox ? 0 : 1;

        var sb = new StringBuilder();
        sb.AppendLine("[Script Info]");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine($"PlayResX: {playResX}");
        sb.AppendLine($"PlayResY: {playResY}");
        sb.AppendLine("WrapStyle: 0");
        sb.AppendLine("ScaledBorderAndShadow: yes");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        sb.AppendLine(
            $"Style: Default,{style.FontName},{style.FontSize},{primaryColor},&H000000FF,{outlineColor},{backColor}," +
            $"{boldFlag},0,0,0,100,100,0,0,{borderStyle},{outlineSize},{shadowSize},{style.Alignment},40,40,{style.MarginV},1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        foreach (var cue in cues)
        {
            if (string.IsNullOrWhiteSpace(cue.Text) || cue.EndSeconds <= cue.StartSeconds)
                continue;

            var start = FormatAssTime(cue.StartSeconds);
            var end = FormatAssTime(cue.EndSeconds);
            var text = EscapeAssText(cue.Text);
            sb.AppendLine($"Dialogue: 0,{start},{end},Default,,0,0,0,,{text}");
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(outputPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
    }

    /// <summary>
    /// Chuẩn hóa đường dẫn file .ass cho bộ lọc FFmpeg trên Windows (hỗ trợ cả dấu ':' ổ đĩa, '\', dấu nháy đơn và ký tự đặc biệt).
    /// </summary>
    public static string EscapePathForFfmpegFilter(string filePath)
    {
        return filePath
            .Replace("\\", "/")
            .Replace("'", "'\\\\\\''")
            .Replace(":", "\\:");
    }

    private static string FormatAssTime(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        int hours = (int)ts.TotalHours;
        int centiseconds = ts.Milliseconds / 10;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}:{1:D2}:{2:D2}.{3:D2}",
            hours, ts.Minutes, ts.Seconds, centiseconds);
    }

    private static string EscapeAssText(string text)
    {
        return text
            .Replace("\r\n", "\n")
            .Replace("\r", "\n")
            .Replace("{", "(")
            .Replace("}", ")")
            .Replace("\n", "\\N")
            .Trim();
    }

    private static string HexToAssColor(string hex, double opacity)
    {
        var clean = (hex ?? "#FFFFFF").Trim().TrimStart('#');
        if (clean.Length == 8)
            clean = clean[2..]; // bỏ alpha đầu nếu dạng #AARRGGBB

        if (clean.Length != 6)
            clean = "FFFFFF";

        string rr = clean[0..2].ToUpperInvariant();
        string gg = clean[2..4].ToUpperInvariant();
        string bb = clean[4..6].ToUpperInvariant();

        // Trong ASS: 00 = đục hoàn toàn, FF = trong suốt hoàn toàn
        int assAlpha = Math.Clamp((int)Math.Round((1.0 - Math.Clamp(opacity, 0.0, 1.0)) * 255), 0, 255);
        return $"&H{assAlpha:X2}{bb}{gg}{rr}";
    }
    /// <summary>
    /// Quy đổi trực tiếp kiểu chữ từ khung xem trước WPF (SubtitleStyle) sang độ phân giải thật của video.
    /// Tự cân chỉnh hợp lý cho cả video ngang (16:9) và video dọc (9:16 TikTok/Shorts).
    /// </summary>
    public static AssStyleOptions FromSubtitleStyle(SubtitleStyle style, int videoWidth, int videoHeight)
    {
        int playResX = videoWidth > 0 ? videoWidth : 1920;
        int playResY = videoHeight > 0 ? videoHeight : 1080;

        double heightScale = Math.Clamp(playResY / 450.0, 0.8, 4.5);
        double fontScale = Math.Min(heightScale, Math.Clamp(playResX / 360.0, 0.8, 4.5));

        int scaledFontSize = Math.Clamp((int)Math.Round(style.FontSize * fontScale), 18, 120);
        int scaledMarginV = Math.Clamp((int)Math.Round(style.BottomMargin * heightScale), 12, playResY / 3);
        bool useBox = style.BackgroundOpacity > 0.02;

        return new AssStyleOptions(
            FontName: string.IsNullOrWhiteSpace(style.FontFamilyName) ? "Segoe UI" : style.FontFamilyName.Trim(),
            FontSize: scaledFontSize,
            Bold: style.IsBold,
            PrimaryHex: style.TextColorHex,
            OutlineHex: "#000000",
            BackHex: style.BackgroundColorHex,
            BoxOpacity: style.BackgroundOpacity,
            UseOpaqueBox: useBox,
            MarginV: scaledMarginV,
            Alignment: 2);
    }

    public static Task WriteFromSegmentsAsync(
        IEnumerable<SegmentItem> segments,
        string outputPath,
        int videoWidth,
        int videoHeight,
        SubtitleStyle? style = null,
        CancellationToken ct = default)
    {
        var cues = segments
            .Select(seg => new AssCue(
                seg.Start,
                seg.End,
                string.IsNullOrWhiteSpace(seg.TranslatedText) ? seg.OriginalText : seg.TranslatedText))
            .Where(c => !string.IsNullOrWhiteSpace(c.Text) && c.EndSeconds > c.StartSeconds);

        var options = style != null
            ? FromSubtitleStyle(style, videoWidth, videoHeight)
            : new AssStyleOptions();

        return WriteAssFileAsync(cues, outputPath, videoWidth, videoHeight, options, ct);
    }
}