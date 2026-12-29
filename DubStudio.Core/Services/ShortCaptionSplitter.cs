using System.Text.RegularExpressions;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

/// <summary>
/// Công cụ tách các câu phụ đề dài thành nhịp ngắn 4–7 từ chuẩn TikTok / Reels / Shorts,
/// đồng thời chia trọng số thời gian từng từ cho hiệu ứng Karaoke Highlight.
/// </summary>
public static class ShortCaptionSplitter
{
    private static readonly Regex ClauseBreakRegex = new(
        @"(?<=[,;:\.\!\?…—–])\s+",
        RegexOptions.Compiled);

    /// <summary>
    /// Chia một câu thành phần đã đọc (Highlighted) và phần sắp đọc (Upcoming) dựa trên tỉ lệ tiến trình [0..1]
    /// để hiển thị trực tiếp hiệu ứng Karaoke ngay trên khung Xem trước Video.
    /// </summary>
    public static (string HighlightedPart, string RemainingPart) SplitKaraokeProgress(string text, double progress01)
    {
        if (string.IsNullOrWhiteSpace(text))
            return (string.Empty, string.Empty);

        var words = TokenizeWordsOrChars(text.Trim());
        if (words.Count == 0)
            return (text, string.Empty);

        double clamped = Math.Clamp(progress01, 0.0, 1.0);
        if (clamped >= 0.995)
            return (string.Join("", words), string.Empty);

        var weights = words.Select(ComputeTokenWeight).ToArray();
        double totalWeight = Math.Max(1.0, weights.Sum());
        double targetWeight = clamped * totalWeight;

        double acc = 0.0;
        int activeWords = 0;
        for (int i = 0; i < words.Count; i++)
        {
            if (acc <= targetWeight)
                activeWords = i + 1;
            acc += weights[i];
            if (acc > targetWeight)
                break;
        }

        activeWords = Math.Clamp(activeWords, 1, words.Count);
        string left = string.Concat(words.Take(activeWords));
        string right = string.Concat(words.Skip(activeWords));
        return (left, right);
    }

    public static List<(string Token, int Weight)> BuildWeightedTokensForKaraoke(string text)
    {
        var list = new List<(string, int)>();
        if (string.IsNullOrWhiteSpace(text))
            return list;

        foreach (var tk in TokenizeWordsOrChars(text.Trim()))
        {
            list.Add((tk, Math.Max(1, (int)Math.Round(ComputeTokenWeight(tk) * 10.0))));
        }
        return list;
    }

    /// <summary>
    /// Tách các câu phụ đề dài (&gt; maxWordsPerChunk từ và dài &gt;= minDurationSec) thành các câu ngắn vừa mắt cho khung dọc 9:16.
    /// </summary>
    public static (List<SegmentItem> Result, int SplitSegmentsCount, int AddedChunksCount) SplitLongSegments(
        IEnumerable<SegmentItem> sourceSegments,
        int maxWordsPerChunk = 6,
        double minDurationSec = 1.5)
    {
        maxWordsPerChunk = Math.Clamp(maxWordsPerChunk, 3, 14);
        var output = new List<SegmentItem>();
        int splitCount = 0;
        int addedCount = 0;
        int nextId = 1;

        foreach (var seg in sourceSegments.OrderBy(s => s.Start))
        {
            string activeText = !string.IsNullOrWhiteSpace(seg.TranslatedText)
                ? seg.TranslatedText.Trim()
                : (seg.OriginalText ?? string.Empty).Trim();

            double dur = seg.End - seg.Start;
            var chunks = SplitTextIntoBalancedChunks(activeText, maxWordsPerChunk);

            if (chunks.Count <= 1 || dur < minDurationSec)
            {
                var copy = CloneSegmentWithId(seg, nextId++, keepAudio: true);
                output.Add(copy);
                continue;
            }

            splitCount++;
            addedCount += chunks.Count - 1;

            bool wasTranslated = !string.IsNullOrWhiteSpace(seg.TranslatedText);
            var origChunks = wasTranslated && !string.IsNullOrWhiteSpace(seg.OriginalText)
                ? SplitProportionalSecondary(seg.OriginalText.Trim(), chunks.Count)
                : null;

            double[] weights = chunks.Select(c => Math.Max(1.0, c.Length)).ToArray();
            double totalW = weights.Sum();
            double cursor = seg.Start;

            for (int i = 0; i < chunks.Count; i++)
            {
                double sliceDur = (i == chunks.Count - 1)
                    ? Math.Max(0.22, seg.End - cursor)
                    : Math.Max(0.25, Math.Round(dur * (weights[i] / totalW), 3));

                double subEnd = (i == chunks.Count - 1)
                    ? seg.End
                    : Math.Min(seg.End - 0.15, Math.Round(cursor + sliceDur, 3));

                if (subEnd <= cursor + 0.12)
                    subEnd = Math.Round(cursor + 0.20, 3);

                var subItem = new SegmentItem
                {
                    Id = nextId++,
                    Start = Math.Round(cursor, 3),
                    End = Math.Round(subEnd, 3),
                    Speaker = seg.Speaker,
                    SpeakerGender = seg.SpeakerGender,
                    VoiceId = seg.VoiceId,
                    OriginalText = wasTranslated
                        ? (origChunks != null && i < origChunks.Count ? origChunks[i] : string.Empty)
                        : chunks[i],
                    TranslatedText = wasTranslated ? chunks[i] : string.Empty,
                    Status = wasTranslated ? "translated" : "pending",
                    TtsCacheHash = string.Empty,
                    AudioFile = null,
                    TtsDuration = 0
                };
                output.Add(subItem);
                cursor = subEnd;
            }
        }

        return (output, splitCount, addedCount);
    }

    private static SegmentItem CloneSegmentWithId(SegmentItem src, int newId, bool keepAudio) => new()
    {
        Id = newId,
        Start = src.Start,
        End = src.End,
        Speaker = src.Speaker,
        SpeakerGender = src.SpeakerGender,
        VoiceId = src.VoiceId,
        OriginalText = src.OriginalText,
        TranslatedText = src.TranslatedText,
        AudioFile = keepAudio ? src.AudioFile : null,
        TtsDuration = keepAudio ? src.TtsDuration : 0,
        TtsCacheHash = keepAudio ? src.TtsCacheHash : string.Empty,
        SpeedRatio = src.SpeedRatio,
        Status = src.Status
    };

    private static List<string> SplitTextIntoBalancedChunks(string text, int maxWords)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return result;

        // Đầu tiên tách theo dấu ngắt vế tự nhiên (, ; . ! ?)
        var clauses = ClauseBreakRegex.Split(text)
            .Select(c => c.Trim())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();

        if (clauses.Count == 0)
            clauses.Add(text.Trim());

        foreach (var clause in clauses)
        {
            var spaceWords = clause.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (spaceWords.Length > 1)
            {
                if (spaceWords.Length <= maxWords + 1)
                {
                    result.Add(clause);
                }
                else
                {
                    int groupCount = (int)Math.Ceiling(spaceWords.Length / (double)maxWords);
                    int balancedSize = (int)Math.Ceiling(spaceWords.Length / (double)groupCount);
                    for (int i = 0; i < spaceWords.Length; i += balancedSize)
                    {
                        var slice = spaceWords.Skip(i).Take(balancedSize);
                        result.Add(string.Join(" ", slice));
                    }
                }
            }
            else
            {
                // Văn bản CJK không khoảng trắng (Trung / Nhật): tách theo số ký tự (~11 chữ/nhịp)
                int maxChars = maxWords * 2;
                if (clause.Length <= maxChars + 2)
                {
                    result.Add(clause);
                }
                else
                {
                    int groupCount = (int)Math.Ceiling(clause.Length / (double)maxChars);
                    int balancedChars = (int)Math.Ceiling(clause.Length / (double)groupCount);
                    for (int i = 0; i < clause.Length; i += balancedChars)
                    {
                        int len = Math.Min(balancedChars, clause.Length - i);
                        result.Add(clause.Substring(i, len));
                    }
                }
            }
        }

        // Gộp các mảnh quá ngắn (1 từ lẻ) vào mảnh liền trước để tránh nháy chữ
        for (int i = result.Count - 1; i > 0; i--)
        {
            var words = result[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 1 && result[i].Length <= 4)
            {
                result[i - 1] = $"{result[i - 1]} {result[i]}";
                result.RemoveAt(i);
            }
        }

        return result;
    }

    private static List<string> SplitProportionalSecondary(string text, int parts)
    {
        var res = new List<string>();
        if (parts <= 1 || string.IsNullOrWhiteSpace(text))
        {
            res.Add(text);
            return res;
        }

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= parts)
        {
            int per = (int)Math.Ceiling(words.Length / (double)parts);
            for (int i = 0; i < parts; i++)
            {
                var slice = words.Skip(i * per).Take(per).ToArray();
                res.Add(slice.Length > 0 ? string.Join(" ", slice) : string.Empty);
            }
            return res;
        }

        int charPer = Math.Max(1, (int)Math.Ceiling(text.Length / (double)parts));
        for (int i = 0; i < parts; i++)
        {
            int st = Math.Min(text.Length, i * charPer);
            int len = (i == parts - 1) ? (text.Length - st) : Math.Min(charPer, text.Length - st);
            res.Add(len > 0 ? text.Substring(st, len) : string.Empty);
        }
        return res;
    }

    private static List<string> TokenizeWordsOrChars(string text)
    {
        var tokens = new List<string>();
        if (text.Contains(' '))
        {
            var raw = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < raw.Length; i++)
            {
                tokens.Add(i < raw.Length - 1 ? raw[i] + " " : raw[i]);
            }
        }
        else
        {
            foreach (char ch in text)
                tokens.Add(ch.ToString());
        }
        return tokens;
    }

    private static double ComputeTokenWeight(string token)
    {
        string trimmed = token.Trim();
        double w = Math.Max(1.0, trimmed.Length);
        if (trimmed.EndsWith(',') || trimmed.EndsWith(';') || trimmed.EndsWith(':'))
            w += 2.2;
        else if (trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?') || trimmed.EndsWith('…'))
            w += 3.0;
        return w;
    }
}
