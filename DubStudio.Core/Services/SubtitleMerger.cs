using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public static class SubtitleMerger
{
    private static readonly char[] SentenceEnders = { '.', '?', '!', '。', '？', '！', '…' };
    private static readonly char[] ContinuationEnders = { ',', '，', '、', ';', '；', ':', '：', '-' };
    public static List<SegmentItem> MergeShortSegments(
        IReadOnlyList<SegmentItem> rawSegments,
        double maxGapSeconds = 0.35,
        double maxDurationSeconds = 4.6,
        int maxCharacters = 78)
    {
        if (rawSegments.Count <= 1)
            return rawSegments.ToList();

        var merged = new List<SegmentItem>();
        SegmentItem? current = null;

        foreach (var raw in rawSegments.OrderBy(s => s.Start))
        {
            var text = (raw.OriginalText ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (current == null)
            {
                current = CloneSegment(raw, text);
                continue;
            }

            double gap = raw.Start - current.End;
            double currentDur = Math.Max(0, current.End - current.Start);
            double rawDur = Math.Max(0, raw.End - raw.Start);
            double combinedDur = Math.Max(current.End, raw.End) - current.Start;
            string combinedText = JoinText(current.OriginalText, text);

            bool sameSpeaker = string.Equals(current.Speaker, raw.Speaker, StringComparison.OrdinalIgnoreCase) ||
                               string.IsNullOrWhiteSpace(current.Speaker) ||
                               string.IsNullOrWhiteSpace(raw.Speaker);

            bool prevEnded = EndsSentence(current.OriginalText);
            bool prevEndsWithComma = EndsWithContinuationPunctuation(current.OriginalText);
            bool nextStartsLowercase = StartsWithLowercaseAsciiLetter(text);
            bool explicitGrammaticalContinuation = !prevEnded && (prevEndsWithComma || nextStartsLowercase);

            bool isCjk = IsPredominantlyCjk(combinedText);

            // Chỉ gộp khi có dấu hiệu nối vế rõ ràng, HOẶC ít nhất một trong hai đoạn là mảnh cụt
            bool currentIsShortFragment = isCjk
                ? (currentDur < 1.9 || current.OriginalText.Length <= 8)
                : (currentDur < 1.9 || current.OriginalText.Length <= 28);

            bool nextIsTinyFragment = isCjk
                ? (rawDur < 1.2 || text.Length <= 5)
                : (rawDur < 1.2 || text.Length <= 16);

            bool shouldMergeByFragment = explicitGrammaticalContinuation || currentIsShortFragment || nextIsTinyFragment;

            double allowedGap = explicitGrammaticalContinuation
                ? Math.Max(maxGapSeconds, 0.60)
                : maxGapSeconds;

            double allowedDur = explicitGrammaticalContinuation
                ? Math.Max(maxDurationSeconds, 5.2)
                : maxDurationSeconds;

            bool speakerCompatible = sameSpeaker || (explicitGrammaticalContinuation && gap <= 0.55 && combinedDur <= 4.8);
            int cjkLimit = explicitGrammaticalContinuation ? 26 : 22;
            bool withinCharLimit = isCjk
                ? combinedText.Length <= cjkLimit
                : combinedText.Length <= maxCharacters;

            if (speakerCompatible &&
                shouldMergeByFragment &&
                !prevEnded &&
                gap >= -0.08 &&
                gap <= allowedGap &&
                combinedDur <= allowedDur &&
                withinCharLimit)
            {
                current.End = Math.Round(Math.Max(current.End, raw.End), 3);
                current.OriginalText = combinedText;
            }
            else
            {
                merged.Add(current);
                current = CloneSegment(raw, text);
            }
        }

        if (current != null)
            merged.Add(current);

        for (int i = 0; i < merged.Count; i++)
            merged[i].Id = i + 1;

        return merged;
    }

    private static SegmentItem CloneSegment(SegmentItem src, string cleanText) => new()
    {
        Id = src.Id,
        Start = src.Start,
        End = src.End,
        OriginalText = cleanText,
        TranslatedText = src.TranslatedText,
        VoiceId = src.VoiceId,
        Speaker = src.Speaker,
        SpeakerGender = src.SpeakerGender,
        Status = src.Status
    };

    private static bool EndsSentence(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        char last = text.TrimEnd()[^1];
        return SentenceEnders.Contains(last);
    }

    private static bool EndsWithContinuationPunctuation(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        char last = text.TrimEnd()[^1];
        return ContinuationEnders.Contains(last);
    }

    private static bool StartsWithLowercaseAsciiLetter(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || c is '"' or '\'' or '(')
                continue;
            return c >= 'a' && c <= 'z';
        }
        return false;
    }

    private static bool IsCjkChar(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3040' && c <= '\u30FF') ||
        (c >= '\uAC00' && c <= '\uD7AF');

    private static bool IsPredominantlyCjk(string text)
    {
        int cjk = 0, latin = 0;
        foreach (char c in text)
        {
            if (IsCjkChar(c)) cjk++;
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) latin++;
        }
        return cjk > latin;
    }

    private static string JoinText(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b;
        if (string.IsNullOrWhiteSpace(b)) return a;

        a = a.Trim();
        b = b.Trim();
        char lastA = a[^1];
        char firstB = b[0];
        bool isCjk = IsCjkChar(lastA) || IsCjkChar(firstB);

        if (isCjk)
        {
            // Thêm dấu phẩy ngăn vế tự nhiên cho tiếng Trung/Nhật khi cả 2 mệnh đề nối tiếp không có dấu câu
            bool alreadyHasPunct = ContinuationEnders.Contains(lastA) || SentenceEnders.Contains(lastA);
            return alreadyHasPunct ? $"{a}{b}" : $"{a}，{b}";
        }

        return $"{a} {b}";
    }
}
