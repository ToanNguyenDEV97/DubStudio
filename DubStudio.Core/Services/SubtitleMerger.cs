using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public static class SubtitleMerger
{
    private static readonly char[] SentenceEnders = { '.', '?', '!', '。', '？', '！', '…' };

    public static List<SegmentItem> MergeShortSegments(
        IReadOnlyList<SegmentItem> rawSegments,
        double maxGapSeconds = 0.45,
        double maxDurationSeconds = 7.5,
        int maxCharacters = 110)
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
            double combinedDur = raw.End - current.Start;
            string combinedText = JoinText(current.OriginalText, text);

            bool sameSpeaker = string.Equals(current.Speaker, raw.Speaker, StringComparison.OrdinalIgnoreCase);
            bool prevEnded = EndsSentence(current.OriginalText);

            if (sameSpeaker
                && !prevEnded
                && gap >= -0.05 && gap <= maxGapSeconds
                && combinedDur <= maxDurationSeconds
                && combinedText.Length <= maxCharacters)
            {
                current.End = Math.Max(current.End, raw.End);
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
        Status = src.Status
    };

    private static bool EndsSentence(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        char last = text.TrimEnd()[^1];
        return SentenceEnders.Contains(last);
    }

    private static string JoinText(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b;
        if (string.IsNullOrWhiteSpace(b)) return a;
        char lastA = a[^1];
        char firstB = b[0];
        bool isCjk = (lastA >= '\u4E00' && lastA <= '\u9FFF') || (firstB >= '\u4E00' && firstB <= '\u9FFF');
        return isCjk ? $"{a}{b}" : $"{a} {b}";
    }
}