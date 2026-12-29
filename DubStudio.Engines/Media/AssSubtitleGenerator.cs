using System.Globalization;
using System.Text;
using DubStudio.Core.Models;
using DubStudio.Core.Services;

namespace DubStudio.Engines.Media;

public record AssCue(double StartSeconds, double EndSeconds, string Text, string? SecondaryText = null);

public record AssPositionedTextBanner(
    int Id,
    double StartSeconds,
    double EndSeconds,
    string Text,
    int CenterX,
    int CenterY,
    string FontName = "Segoe UI",
    int FontSize = 48,
    bool Bold = true,
    string TextColorHex = "#F5D06B",
    string BoxColorHex = "#101014",
    double BoxOpacity = 0.72);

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
    int Alignment = 2,
    double OutlineWidth = 2.0,
    bool IsBilingual = false,
    bool OriginalOnTop = false,
    string SecondaryHex = "#CBD5E1",
    int SecondaryFontSize = 32,
    string AnimationMode = "None",
    string HighlightHex = "#FACC15");

public static class AssSubtitleGenerator
{
    public static async Task WriteAssFileAsync(
        IEnumerable<AssCue> cues,
        string outputPath,
        int videoWidth,
        int videoHeight,
        AssStyleOptions? style = null,
        CancellationToken ct = default,
        IReadOnlyList<AssPositionedTextBanner>? textBanners = null)
    {
        style ??= new AssStyleOptions();
        int playResX = videoWidth > 0 ? videoWidth : 1920;
        int playResY = videoHeight > 0 ? videoHeight : 1080;

        bool hasStroke = style.OutlineWidth > 0.05;
        bool useKaraoke = string.Equals(style.AnimationMode, "Karaoke", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(style.AnimationMode, "KaraokePop", StringComparison.OrdinalIgnoreCase);
        bool usePopIn = string.Equals(style.AnimationMode, "PopIn", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(style.AnimationMode, "KaraokePop", StringComparison.OrdinalIgnoreCase);

        // Trong chuẩn ASS/libass: khi có thẻ Karaoke (\k), PrimaryColour là màu chữ ĐÃ ĐỌC TỚI (Highlight),
        // còn SecondaryColour là màu chữ GỐC CHƯA ĐỌC TỚI!
        string primaryColor = useKaraoke
            ? HexToAssColor(style.HighlightHex, 1.0)
            : HexToAssColor(style.PrimaryHex, 1.0);
        string secondaryKaraokeColor = useKaraoke
            ? HexToAssColor(style.PrimaryHex, 1.0)
            : "&H000000FF";
        string outlineColor = style.UseOpaqueBox
            ? HexToAssColor(style.BackHex, style.BoxOpacity)
            : HexToAssColor(style.OutlineHex, hasStroke ? 1.0 : 0.0);
        string backColor = style.UseOpaqueBox
            ? HexToAssColor(style.BackHex, style.BoxOpacity)
            : HexToAssColor("#000000", hasStroke ? 0.50 : 0.0);

        int boldFlag = style.Bold ? -1 : 0;
        int borderStyle = style.UseOpaqueBox ? 3 : 1;
        string outlineSizeStr = style.UseOpaqueBox
            ? Math.Clamp((int)Math.Round(6 + style.OutlineWidth * 1.5), 4, 18).ToString(CultureInfo.InvariantCulture)
            : (hasStroke ? Math.Clamp(style.OutlineWidth, 0.2, 14.0).ToString("0.#", CultureInfo.InvariantCulture) : "0");
        int shadowSize = style.UseOpaqueBox ? 0 : (hasStroke ? 1 : 0);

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
            $"Style: Default,{style.FontName},{style.FontSize},{primaryColor},{secondaryKaraokeColor},{outlineColor},{backColor}," +
            $"{boldFlag},0,0,0,100,100,0,0,{borderStyle},{outlineSizeStr},{shadowSize},{style.Alignment},40,40,{style.MarginV},1");

        if (textBanners is { Count: > 0 })
        {
            foreach (var b in textBanners)
            {
                bool bUseBox = b.BoxOpacity > 0.03;
                string bPrimary = HexToAssColor(b.TextColorHex, 1.0);
                string bOutline = bUseBox ? HexToAssColor(b.BoxColorHex, b.BoxOpacity) : HexToAssColor("#000000", 1.0);
                string bBack = bUseBox ? HexToAssColor(b.BoxColorHex, b.BoxOpacity) : HexToAssColor("#000000", 0.55);
                int bBold = b.Bold ? -1 : 0;
                int bBorderStyle = bUseBox ? 3 : 1;
                int bOutlineWidth = bUseBox ? 12 : 3;
                int bShadow = bUseBox ? 0 : 1;
                string cleanFont = string.IsNullOrWhiteSpace(b.FontName) ? "Segoe UI" : b.FontName.Replace(',', ' ').Trim();
                int clampedFs = Math.Clamp(b.FontSize, 16, 180);

                sb.AppendLine(
                    $"Style: Banner_{b.Id},{cleanFont},{clampedFs},{bPrimary},&H000000FF,{bOutline},{bBack}," +
                    $"{bBold},0,0,0,100,100,0,0,{bBorderStyle},{bOutlineWidth},{bShadow},5,16,16,16,1");
            }
        }
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        string secondaryInlineBgr = HexToAssInlineBgr(style.SecondaryHex);
        int secFontSize = Math.Max(14, style.SecondaryFontSize > 0
            ? style.SecondaryFontSize
            : (int)Math.Round(style.FontSize * 0.74));

        foreach (var cue in cues)
        {
            if (string.IsNullOrWhiteSpace(cue.Text) || cue.EndSeconds <= cue.StartSeconds)
                continue;

            var start = FormatAssTime(cue.StartSeconds);
            var end = FormatAssTime(cue.EndSeconds);
            var primaryEscaped = EscapeAssText(cue.Text);
            string primaryFormatted = useKaraoke
                ? BuildAssKaraokeLine(cue.Text, cue.EndSeconds - cue.StartSeconds)
                : primaryEscaped;

            string animPrefix = usePopIn
                ? "{\\fad(65,45)\\fscx84\\fscy84\\t(0,125,\\fscx105\\fscy105)\\t(125,205,\\fscx100\\fscy100)}"
                : string.Empty;

            string text = primaryFormatted;

            if (style.IsBilingual && !string.IsNullOrWhiteSpace(cue.SecondaryText))
            {
                var secondary = EscapeAssText(cue.SecondaryText);
                if (!string.IsNullOrWhiteSpace(secondary) &&
                    !string.Equals(primaryEscaped, secondary, StringComparison.OrdinalIgnoreCase))
                {
                    string secTag = $"{{\\fs{secFontSize}\\b0\\1c{secondaryInlineBgr}\\2c{secondaryInlineBgr}}}{secondary}{{\\rDefault}}";
                    text = style.OriginalOnTop
                        ? $"{secTag}\\N{primaryFormatted}"
                        : $"{primaryFormatted}\\N{secTag}";
                }
            }

            sb.AppendLine($"Dialogue: 0,{start},{end},Default,,0,0,0,,{animPrefix}{text}");
        }

        if (textBanners is { Count: > 0 })
        {
            foreach (var b in textBanners)
            {
                if (string.IsNullOrWhiteSpace(b.Text) || b.EndSeconds <= b.StartSeconds)
                    continue;

                var start = FormatAssTime(b.StartSeconds);
                var end = FormatAssTime(b.EndSeconds);
                var cleanText = EscapeAssText(b.Text);
                if (string.IsNullOrWhiteSpace(cleanText))
                    continue;

                sb.AppendLine($"Dialogue: 1,{start},{end},Banner_{b.Id},,0,0,0,,{{\\an5\\pos({b.CenterX},{b.CenterY})}}{cleanText}");
            }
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

    private static string HexToAssInlineBgr(string? hex)
    {
        var clean = (hex ?? "#CBD5E1").Trim().TrimStart('#');
        if (clean.Length == 8)
            clean = clean[2..];
        if (clean.Length != 6)
            clean = "CBD5E1";

        string rr = clean[0..2].ToUpperInvariant();
        string gg = clean[2..4].ToUpperInvariant();
        string bb = clean[4..6].ToUpperInvariant();
        return $"&H{bb}{gg}{rr}&";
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
        double rawOutline = Math.Clamp(style.OutlineWidth, 0.0, 6.0);
        double scaledOutline = useBox
            ? rawOutline
            : Math.Round(rawOutline * Math.Clamp(fontScale * 0.65, 0.8, 2.4), 1);

        return new AssStyleOptions(
            FontName: string.IsNullOrWhiteSpace(style.FontFamilyName) ? "Segoe UI" : style.FontFamilyName.Trim(),
            FontSize: scaledFontSize,
            Bold: style.IsBold,
            PrimaryHex: style.TextColorHex,
            OutlineHex: string.IsNullOrWhiteSpace(style.OutlineColorHex) ? "#000000" : style.OutlineColorHex.Trim(),
            BackHex: style.BackgroundColorHex,
            BoxOpacity: style.BackgroundOpacity,
            UseOpaqueBox: useBox,
            MarginV: scaledMarginV,
            Alignment: 2,
            OutlineWidth: scaledOutline,
            IsBilingual: style.IsBilingual,
            OriginalOnTop: style.BilingualOriginalOnTop,
            SecondaryHex: string.IsNullOrWhiteSpace(style.SecondaryTextColorHex) ? "#CBD5E1" : style.SecondaryTextColorHex.Trim(),
            SecondaryFontSize: Math.Clamp((int)Math.Round(scaledFontSize * 0.74), 14, 96),
            AnimationMode: string.IsNullOrWhiteSpace(style.AnimationMode) ? "None" : style.AnimationMode.Trim(),
            HighlightHex: string.IsNullOrWhiteSpace(style.HighlightColorHex) ? "#FACC15" : style.HighlightColorHex.Trim());
    }

    private static string BuildAssKaraokeLine(string rawText, double durationSeconds)
    {
        var weighted = ShortCaptionSplitter.BuildWeightedTokensForKaraoke(rawText);
        if (weighted.Count == 0)
            return EscapeAssText(rawText);

        int totalCs = Math.Max(weighted.Count, (int)Math.Round(Math.Max(0.15, durationSeconds) * 100.0));
        long weightSum = Math.Max(1L, weighted.Sum(x => (long)x.Weight));
        var sb = new StringBuilder();
        int allocatedCs = 0;

        for (int i = 0; i < weighted.Count; i++)
        {
            int cs = (i == weighted.Count - 1)
                ? Math.Max(1, totalCs - allocatedCs)
                : Math.Max(1, (int)Math.Round(totalCs * (weighted[i].Weight / (double)weightSum)));

            allocatedCs += cs;
            string rawTok = weighted[i].Token;
            bool trailingSpace = rawTok.EndsWith(' ');
            string cleanTok = EscapeAssText(rawTok);
            if (trailingSpace)
                cleanTok += " ";

            sb.Append($"{{\\k{cs}}}{cleanTok}");
        }

        return sb.ToString();
    }

    public static Task WriteFromSegmentsAsync(
        IEnumerable<SegmentItem> segments,
        string outputPath,
        int videoWidth,
        int videoHeight,
        SubtitleStyle? style = null,
        CancellationToken ct = default,
        IReadOnlyList<AssPositionedTextBanner>? textBanners = null)
    {
        var cues = segments
            .Select(seg =>
            {
                string primary = string.IsNullOrWhiteSpace(seg.TranslatedText) ? seg.OriginalText : seg.TranslatedText;
                string? secondary = (!string.IsNullOrWhiteSpace(seg.TranslatedText) && !string.IsNullOrWhiteSpace(seg.OriginalText))
                    ? seg.OriginalText
                    : null;
                return new AssCue(seg.Start, seg.End, primary, secondary);
            })
            .Where(c => !string.IsNullOrWhiteSpace(c.Text) && c.EndSeconds > c.StartSeconds);

        var options = style != null
            ? FromSubtitleStyle(style, videoWidth, videoHeight)
            : new AssStyleOptions();

        return WriteAssFileAsync(cues, outputPath, videoWidth, videoHeight, options, ct, textBanners);
    }
}