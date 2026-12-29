using System.Text.RegularExpressions;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

/// <summary>
/// Phát hiện và hỗ trợ vá tự động các câu bản dịch còn bị sót chữ tượng hình (Hán / Nhật / Hàn)
/// khi dịch sang tiếng Việt hoặc các ngôn ngữ hệ Latin, tránh làm giọng đọc TTS bị vấp hoặc bỏ chữ.
/// </summary>
public static class ResidualForeignScriptDetector
{
    // Khối chữ Hán CJK, Hiragana, Katakana và Hangul
    private static readonly Regex CjkScriptRegex = new(
        @"[\u3040-\u30ff\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff\uac00-\ud7af]+",
        RegexOptions.Compiled);

    private static readonly Regex FullWidthPunctRegex = new(
        @"[【】「」『』《》（）]",
        RegexOptions.Compiled);

    public static bool TargetUsesCjkScript(string? targetLang)
    {
        string code = TranslationBudgetHelper.NormalizeLangCode(targetLang);
        return code is "zh" or "ja" or "ko";
    }

    public static bool HasResidualCjk(string? translatedText, string? targetLang)
    {
        if (string.IsNullOrWhiteSpace(translatedText) || TargetUsesCjkScript(targetLang))
            return false;

        return CjkScriptRegex.IsMatch(translatedText);
    }

    public static List<SegmentItem> FindSegmentsWithResidualCjk(
        IEnumerable<SegmentItem> segments,
        string? targetLang)
    {
        if (TargetUsesCjkScript(targetLang))
            return new List<SegmentItem>();

        return segments
            .Where(s => !string.IsNullOrWhiteSpace(s.TranslatedText) && CjkScriptRegex.IsMatch(s.TranslatedText))
            .ToList();
    }

    /// <summary>
    /// Chuẩn hóa dấu ngoặc full-width và dọn ký tự tượng hình còn kẹt sau bước vá cuối (nếu dùng FreeWeb không hỗ trợ prompt).
    /// </summary>
    public static string CleanStubbornCjkArtifacts(string? text, string? targetLang)
    {
        if (string.IsNullOrWhiteSpace(text) || TargetUsesCjkScript(targetLang))
            return text ?? string.Empty;

        string normalized = text
            .Replace('，', ',')
            .Replace('。', '.')
            .Replace('！', '!')
            .Replace('？', '?')
            .Replace('：', ':')
            .Replace('；', ';');

        normalized = FullWidthPunctRegex.Replace(normalized, " ");
        normalized = CjkScriptRegex.Replace(normalized, " ");
        return Regex.Replace(normalized, @"\s{2,}", " ").Trim();
    }
}
