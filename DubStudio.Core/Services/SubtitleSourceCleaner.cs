using System.Text;
using System.Text.RegularExpressions;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

/// <summary>
/// Bộ lọc làm sạch phụ đề gốc (OCR / Whisper / SRT):
/// 1. Xóa Watermark tài khoản TikTok / Douyin (@TênKênh, 抖音号..., tên kênh "...动漫 / ...影视" dính ở rìa câu).
/// 2. Tách bỏ dòng phụ đề phụ bị lỗi OCR trong video song ngữ cứng (ví dụ: câu Tiếng Anh sạch kèm đuôi chữ Hán bị nhận diện sai).
/// 3. Lọc thẻ âm thanh sân khấu không phải lời thoại ([Music], [Laughs], [音乐]...) và gom các mảnh phụ đề nháy trùng lặp sát nhau.
/// </summary>
public static class SubtitleSourceCleaner
{
    // Thẻ âm thanh / tiếng động sân khấu không phải lời thoại
    private static readonly Regex NonSpeechStageTagRegex = new(
        @"^\s*[\[\(【（]\s*(?:music|âm nhạc|nhạc|bgm|instrumental|applause|vỗ tay|laughter|laughs|laughing|cười|tiếng cười|sigh|sighs|sighing|thở dài|gasp|gasps|cough|coughs|grunt|grunts|crying|sobs|sobbing|silence|im lặng|sfx|sound(?:\s+effect)?|tiếng động|音乐|背景音乐|纯音乐|笑声|掌声|叹气|喘息|哭声|音效)\s*[\]\)】）]\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Handle mạng xã hội (@梦泪动漫, @channel_id) và nhãn ID kênh
    private static readonly Regex SocialHandleRegex = new(
        @"@[\w\u4e00-\u9fff\-\.]{1,24}|(?:抖音号?|快手号?|微信号?|公众号|小红书|视频号|关注账号)[:：\s]*[\w\u4e00-\u9fff\-\.]{1,22}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Watermark tên xưởng/kênh Trung Quốc tách rời bằng khoảng trắng ở đầu hoặc cuối câu thoại (vd: "明天带你去东边那片林子 李泪动漫")
    private static readonly Regex LeadingCjkStudioWatermarkRegex = new(
        @"^\s*[\u4e00-\u9fffA-Za-z0-9]{1,8}(?:动漫|影视|剧场|短剧|解说|说剧|看剧|追剧|传媒|工作室|字幕组)\s+(?=[\u4e00-\u9fff]{3,})",
        RegexOptions.Compiled);

    private static readonly Regex TrailingCjkStudioWatermarkRegex = new(
        @"(?<=[\u4e00-\u9fff！？。…，]{3,})\s+[\u4e00-\u9fffA-Za-z0-9]{1,8}(?:动漫|影视|剧场|短剧|解说|说剧|看剧|追剧|传媒|工作室|字幕组)\s*$",
        RegexOptions.Compiled);

    // Câu Tiếng Anh / Latin đầy đủ ở phía trước nhưng bị dính đuôi chữ Hán OCR lỗi ở phía sau (vd: "The Chu family's wedding procession is coming. 五A 森家的汇", "Stop! Stop! 购")
    private static readonly Regex BilingualLatinWithTrailingCjkNoiseRegex = new(
        @"^(?<latin>[A-Za-z0-9][^\u3040-\u30ff\u3400-\u4dbf\u4e00-\u9fff\uac00-\ud7af]{5,}?)(?:\s+(?:[0-9A-Za-z\u4e00-\u9fff]{1,3}\s+)?[\u3040-\u30ff\u3400-\u4dbf\u4e00-\u9fff\uac00-\ud7af][\u3040-\u30ff\u3400-\u4dbf\u4e00-\u9fff\uac00-\ud7af0-9A-Za-z\s\.,!\?，。！？]*)$",
        RegexOptions.Compiled);

    // Chữ góc màn hình (HD, 4K, 1080P, hoặc chữ AI góc phải dính sau từ thường không dấu câu như "I get killed AI")
    private static readonly Regex TrailingCornerBadgeRegex = new(
        @"(?<=\b[a-z]{2,}[\.!\?]?)\s+(?:HD|4K|8K|1080P|720P|LOGO|WATERMARK)\s*$|(?<=\b(?:killed|dead|die|died|hurt|lost|done|gone|him|her|me|them))\s+AI\s*$",
        RegexOptions.Compiled);

    // Lỗi OCR nháy dấu phẩy kép ", ,why" hoặc dấu nháy thừa sau mạo từ "the' cheat"
    private static readonly Regex DoubleCommaGlitchRegex = new(@",\s*,+\s*", RegexOptions.Compiled);
    private static readonly Regex StrayArticleApostropheRegex = new(@"\b(the|a|an|to|of|in|on|for|with|all)'\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EdgeGarbageSymbolRegex = new(@"^[|_~^¬¦•·\s]+|[|_~^¬¦•·\s]+$", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);

    public static string CleanSingleText(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return string.Empty;

        string s = rawText.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        if (s.Length == 0)
            return string.Empty;

        if (NonSpeechStageTagRegex.IsMatch(s))
            return string.Empty;

        // Xóa ký hiệu nốt nhạc thuần túy
        if (s.All(c => c is '♪' or '♫' or '♬' or '♩' or ' ' or '.' or '-' or '~'))
            return string.Empty;

        s = SocialHandleRegex.Replace(s, " ");
        s = LeadingCjkStudioWatermarkRegex.Replace(s, "");
        s = TrailingCjkStudioWatermarkRegex.Replace(s, "");

        // Tách dòng song ngữ Anh-Trung bị OCR chập chung (chỉ tách khi phần Latin phía trước đã là câu/cụm có nghĩa rõ ràng)
        var biMatch = BilingualLatinWithTrailingCjkNoiseRegex.Match(s);
        if (biMatch.Success)
        {
            string latinPart = biMatch.Groups["latin"].Value.Trim();
            if (IsMeaningfulLatinClause(latinPart))
                s = latinPart;
        }

        s = TrailingCornerBadgeRegex.Replace(s, "");
        s = DoubleCommaGlitchRegex.Replace(s, ", ");
        s = StrayArticleApostropheRegex.Replace(s, "$1 ");
        s = EdgeGarbageSymbolRegex.Replace(s, "");
        s = MultiSpaceRegex.Replace(s, " ").Trim();

        // Chuyển thẻ địa danh trong ngoặc vuông [Qianyu Mansion] -> Qianyu Mansion gọn đẹp
        if (s.Length >= 4 && s.StartsWith('[') && s.EndsWith(']') && !s[1..^1].Contains('['))
            s = s[1..^1].Trim();

        return HasAnyLetterOrDigit(s) ? s : string.Empty;
    }

    /// <summary>
    /// Làm sạch toàn bộ danh sách câu gốc và tự động gom các mảnh nháy trùng lặp liên tiếp (do watermark ẩn/hiện hoặc hiệu ứng nháy chữ).
    /// </summary>
    public static (List<SegmentItem> Cleaned, int RemovedOrMergedDuplicates) CleanAndDeduplicateSegments(
        IReadOnlyList<SegmentItem> rawSegments)
    {
        if (rawSegments.Count == 0)
            return (new List<SegmentItem>(), 0);

        var cleanedList = new List<SegmentItem>(rawSegments.Count);
        int droppedOrDeduped = 0;

        foreach (var raw in rawSegments.OrderBy(x => x.Start).ThenBy(x => x.End))
        {
            string cleanText = CleanSingleText(raw.OriginalText);
            if (string.IsNullOrWhiteSpace(cleanText))
            {
                droppedOrDeduped++;
                continue;
            }

            double dur = raw.End - raw.Start;
            if (dur < 0.20 && cleanText.Length <= 2)
            {
                droppedOrDeduped++;
                continue;
            }

            if (cleanedList.Count > 0)
            {
                var prev = cleanedList[^1];
                double gap = raw.Start - prev.End;
                double combinedSpan = Math.Max(prev.End, raw.End) - prev.Start;

                if (gap <= 0.95 &&
                    combinedSpan <= 7.0 &&
                    AreNearDuplicateOrStutterRepeat(prev.OriginalText, cleanText))
                {
                    prev.End = Math.Round(Math.Max(prev.End, raw.End), 3);
                    if (PreferReplacementText(prev.OriginalText, cleanText))
                        prev.OriginalText = cleanText;

                    droppedOrDeduped++;
                    continue;
                }
            }

            cleanedList.Add(new SegmentItem
            {
                Id = cleanedList.Count + 1,
                Start = Math.Round(raw.Start, 3),
                End = Math.Round(Math.Max(raw.Start + 0.22, raw.End), 3),
                Speaker = raw.Speaker,
                SpeakerGender = raw.SpeakerGender,
                VoiceId = raw.VoiceId,
                OriginalText = cleanText,
                TranslatedText = raw.TranslatedText,
                AudioFile = raw.AudioFile,
                TtsCacheHash = raw.TtsCacheHash,
                TtsDuration = raw.TtsDuration,
                SpeedRatio = raw.SpeedRatio,
                Status = raw.Status
            });
        }

        return (cleanedList, droppedOrDeduped);
    }

    public static bool AreNearDuplicateOrStutterRepeat(string a, string b)
    {
        string fpA = BuildComparisonFingerprint(a, collapseRepeatedWords: false);
        string fpB = BuildComparisonFingerprint(b, collapseRepeatedWords: false);
        if (fpA.Length == 0 || fpB.Length == 0)
            return false;

        if (string.Equals(fpA, fpB, StringComparison.Ordinal))
            return true;

        // Gom chuỗi hô ngắn lặp lại liên tiếp (ví dụ: "Stop! Stop!" -> "Stop! Stop!" -> "Stop!")
        string rootA = BuildComparisonFingerprint(a, collapseRepeatedWords: true);
        string rootB = BuildComparisonFingerprint(b, collapseRepeatedWords: true);
        if (rootA.Length is >= 2 and <= 12 && string.Equals(rootA, rootB, StringComparison.Ordinal))
            return true;

        int maxLen = Math.Max(fpA.Length, fpB.Length);
        int minLen = Math.Min(fpA.Length, fpB.Length);
        if (maxLen >= 5 && minLen * 1.0 / maxLen >= 0.75)
        {
            int dist = ComputeLevenshtein(fpA, fpB);
            double sim = 1.0 - (dist / (double)maxLen);
            if (sim >= 0.82)
                return true;
        }

        return false;
    }

    private static bool PreferReplacementText(string current, string candidate)
    {
        // Ưu tiên câu đầy đủ dấu câu hơn hoặc dài hơn một chút (nhưng không lấy câu bị lặp rác)
        if (candidate.Length > current.Length && candidate.Length <= current.Length + 8)
            return true;
        bool curHasPunct = current.Length > 0 && ".?!。？！".Contains(current[^1]);
        bool candHasPunct = candidate.Length > 0 && ".?!。？！".Contains(candidate[^1]);
        return !curHasPunct && candHasPunct;
    }

    private static string BuildComparisonFingerprint(string text, bool collapseRepeatedWords)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        if (collapseRepeatedWords)
        {
            var tokens = Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+")
                .Select(m => m.Value)
                .ToList();
            if (tokens.Count > 1 && tokens.All(t => t == tokens[0]))
                return tokens[0];
        }

        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static bool IsMeaningfulLatinClause(string text)
    {
        int latinLetters = 0;
        int words = 0;
        bool inWord = false;

        foreach (char c in text)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                latinLetters++;
                if (!inWord)
                {
                    inWord = true;
                    words++;
                }
            }
            else if (c != '\'')
            {
                inWord = false;
            }
        }

        bool hasSentenceEnd = text.Length > 0 && ".?!".Contains(text[^1]);
        return (words >= 3 && latinLetters >= 10) || (words >= 1 && latinLetters >= 6 && hasSentenceEnd);
    }

    private static bool HasAnyLetterOrDigit(string text)
    {
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
                return true;
        }
        return false;
    }

    private static int ComputeLevenshtein(string s, string t)
    {
        int n = s.Length, m = t.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }
}
