using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public readonly record struct LanguageSpeechSpec(
    string Code,
    string DisplayNameVi,
    string UnitNameVi,
    double UnitsPerSecond,
    double ShortenUnitsPerSecond);

public readonly record struct SegmentBudgetInfo(
    int TargetUnits,
    double GapAfterSec,
    double EffectiveBudgetSec);

public static class TranslationBudgetHelper
{
    public static LanguageSpeechSpec GetLanguageSpec(string? rawLang)
    {
        string code = NormalizeLangCode(rawLang);
        return code switch
        {
            "en" => new LanguageSpeechSpec("en", "tiếng Anh (English)", "từ (words)", 2.65, 2.35),
            "zh" => new LanguageSpeechSpec("zh", "tiếng Trung (简体中文)", "chữ Hán (汉字)", 4.30, 3.85),
            "ja" => new LanguageSpeechSpec("ja", "tiếng Nhật (日本語)", "ký tự (文字)", 5.30, 4.70),
            "ko" => new LanguageSpeechSpec("ko", "tiếng Hàn (한국어)", "âm tiết (음절)", 4.20, 3.75),
            "th" => new LanguageSpeechSpec("th", "tiếng Thái (ภาษาไทย)", "ký tự", 11.50, 10.00),
            "id" => new LanguageSpeechSpec("id", "tiếng Indonesia (Bahasa Indonesia)", "từ (words)", 2.40, 2.15),
            "ms" => new LanguageSpeechSpec("ms", "tiếng Mã Lai (Bahasa Melayu)", "từ (words)", 2.40, 2.15),
            "fil" => new LanguageSpeechSpec("fil", "tiếng Philippines (Filipino)", "từ (words)", 2.50, 2.20),
            "es" => new LanguageSpeechSpec("es", "tiếng Tây Ban Nha (Español)", "từ (words)", 2.75, 2.45),
            "pt" => new LanguageSpeechSpec("pt", "tiếng Bồ Đào Nha (Português)", "từ (words)", 2.65, 2.35),
            "fr" => new LanguageSpeechSpec("fr", "tiếng Pháp (Français)", "từ (words)", 2.70, 2.40),
            "de" => new LanguageSpeechSpec("de", "tiếng Đức (Deutsch)", "từ (words)", 2.35, 2.10),
            "ru" => new LanguageSpeechSpec("ru", "tiếng Nga (Русский)", "từ (words)", 2.30, 2.05),
            "it" => new LanguageSpeechSpec("it", "tiếng Ý (Italiano)", "từ (words)", 2.60, 2.30),
            "ar" => new LanguageSpeechSpec("ar", "tiếng Ả Rập (العربية)", "từ (words)", 2.30, 2.05),
            "hi" => new LanguageSpeechSpec("hi", "tiếng Ấn Độ (हिन्दी)", "từ (words)", 2.75, 2.45),
            "tr" => new LanguageSpeechSpec("tr", "tiếng Thổ Nhĩ Kỳ (Türkçe)", "từ (words)", 2.25, 2.00),
            // Ngưỡng vàng cho giọng Neural Tiếng Việt (Nam Minh / Hoài My) đọc điềm đạm ở 1.0x–1.12x không bị gấp
            _ => new LanguageSpeechSpec("vi", "tiếng Việt", "âm tiết", 3.85, 3.35)
        };
    }

    public static string NormalizeLangCode(string? rawLang)
    {
        if (string.IsNullOrWhiteSpace(rawLang))
            return "vi";

        string lower = rawLang.Trim().ToLowerInvariant();
        if (lower.StartsWith("en")) return "en";
        if (lower.StartsWith("zh") || lower.StartsWith("cn")) return "zh";
        if (lower.StartsWith("ja") || lower.StartsWith("jp")) return "ja";
        if (lower.StartsWith("ko") || lower.StartsWith("kr")) return "ko";
        if (lower.StartsWith("th")) return "th";
        if (lower.StartsWith("id")) return "id";
        if (lower.StartsWith("ms")) return "ms";
        if (lower.StartsWith("fil") || lower.StartsWith("tl")) return "fil";
        if (lower.StartsWith("es")) return "es";
        if (lower.StartsWith("pt")) return "pt";
        if (lower.StartsWith("fr")) return "fr";
        if (lower.StartsWith("de")) return "de";
        if (lower.StartsWith("ru")) return "ru";
        if (lower.StartsWith("it")) return "it";
        if (lower.StartsWith("ar")) return "ar";
        if (lower.StartsWith("hi")) return "hi";
        if (lower.StartsWith("tr")) return "tr";
        return "vi";
    }

    /// <summary>
    /// Tính ngân sách âm tiết / từ nhìn trước (Look-Ahead):
    /// - Khi câu liền kề sát nhau (gap &lt; 0.18s): siết nhẹ ngân sách để lời đọc không đè sang câu kế tiếp.
    /// - Khi phía sau có khoảng lặng rộng: mượn một phần hợp lý (tối đa ~0.70s) để câu dịch tự nhiên, tròn ý.
    /// </summary>
    public static SegmentBudgetInfo ComputeLookAheadBudget(
        IReadOnlyList<SegmentItem> allOrderedSegments,
        int indexInAll,
        LanguageSpeechSpec spec)
    {
        var seg = allOrderedSegments[indexInAll];
        double slot = seg.SlotDuration;
        double gapAfter = (indexInAll + 1 < allOrderedSegments.Count)
            ? Math.Max(0.0, allOrderedSegments[indexInAll + 1].Start - seg.End)
            : 1.0;

        double effectiveSec;
        if (gapAfter < 0.16)
        {
            effectiveSec = slot * 0.92;
        }
        else
        {
            double borrowableTail = Math.Clamp(gapAfter - 0.16, 0.0, 0.95);
            effectiveSec = slot + borrowableTail * 0.55;
        }

        int minUnits = spec.Code == "en" ? 2 : 2;
        int targetUnits = Math.Max(minUnits, (int)Math.Round(effectiveSec * spec.UnitsPerSecond));

        // Chống hiện tượng AI tự độn thêm chữ thừa vào câu cảm thán ngắn (vd: "Yes!" -> "Vâng, xin tuân lệnh ngài!" gây tràn 1.3x)
        int srcComplexity = EstimateSourceSemanticUnits(seg.OriginalText);
        if (srcComplexity > 0 && srcComplexity <= 3)
        {
            int sensibleCap = srcComplexity <= 1 ? 3 : (srcComplexity == 2 ? 5 : 7);
            if (spec.Code == "th") sensibleCap *= 3;
            targetUnits = Math.Min(targetUnits, Math.Max(minUnits, sensibleCap));
        }

        return new SegmentBudgetInfo(
            TargetUnits: targetUnits,
            GapAfterSec: Math.Round(gapAfter, 2),
            EffectiveBudgetSec: Math.Round(effectiveSec, 2));
    }

    private static int EstimateSourceSemanticUnits(string? srcText)
    {
        if (string.IsNullOrWhiteSpace(srcText))
            return 0;

        string s = srcText.Trim();
        int cjkChars = 0;
        foreach (char c in s)
        {
            if ((c >= '\u4E00' && c <= '\u9FFF') ||
                (c >= '\u3040' && c <= '\u30FF') ||
                (c >= '\uAC00' && c <= '\uD7AF'))
            {
                cjkChars++;
            }
        }

        if (cjkChars > 0)
            return cjkChars;

        return s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Count(tok => tok.Any(char.IsLetterOrDigit));
    }

    public static int ComputeShortenTargetUnits(SegmentItem seg, LanguageSpeechSpec spec)
    {
        int minUnits = spec.Code == "en" ? 2 : 2;
        int target = Math.Max(minUnits, (int)Math.Floor(seg.SlotDuration * spec.ShortenUnitsPerSecond));
        int currentCount = CountSpeechUnits(seg.TranslatedText, spec.Code);
        if (currentCount > minUnits && target >= currentCount)
            target = Math.Max(minUnits, currentCount - 1);
        return target;
    }

    public static int CountSpeechUnits(string? text, string? langCode)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0;

        string code = NormalizeLangCode(langCode);
        string trimmed = text.Trim();

        if (code is "zh" or "ja" or "ko" or "th")
        {
            int cjkCount = 0;
            foreach (char ch in trimmed)
            {
                if (!char.IsWhiteSpace(ch) && !char.IsPunctuation(ch) && !char.IsSymbol(ch))
                    cjkCount++;
            }
            return cjkCount;
        }

        return trimmed
            .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Count(tok => tok.Any(char.IsLetterOrDigit));
    }

    public static double EstimateNaturalDurationSec(string? text, string? langCode)
    {
        int units = CountSpeechUnits(text, langCode);
        if (units <= 0) return 0.0;
        var spec = GetLanguageSpec(langCode);
        return units / Math.Max(1.5, spec.UnitsPerSecond);
    }

    public static string NormalizeGenderTag(string? rawGender)
    {
        if (string.IsNullOrWhiteSpace(rawGender))
            return string.Empty;

        string g = rawGender.Trim().ToLowerInvariant();
        if (g is "m" or "male" or "nam")
            return "Male";
        if (g is "f" or "female" or "nu" or "nữ")
            return "Female";
        return string.Empty;
    }

    public static void PropagateSpeakerGenders(IEnumerable<SegmentItem> segments)
    {
        var list = segments as IList<SegmentItem> ?? segments.ToList();
        var votes = new Dictionary<string, (int Male, int Female)>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in list)
        {
            if (string.IsNullOrWhiteSpace(s.Speaker)) continue;
            string norm = NormalizeGenderTag(s.SpeakerGender);
            if (string.IsNullOrEmpty(norm)) continue;

            votes.TryGetValue(s.Speaker, out var cur);
            if (norm == "Male") cur.Male++;
            else if (norm == "Female") cur.Female++;
            votes[s.Speaker] = cur;
        }

        foreach (var s in list)
        {
            if (string.IsNullOrWhiteSpace(s.Speaker)) continue;
            if (!votes.TryGetValue(s.Speaker, out var tally)) continue;
            if (tally.Male == 0 && tally.Female == 0) continue;

            s.SpeakerGender = tally.Male >= tally.Female ? "Male" : "Female";
        }
    }
}
