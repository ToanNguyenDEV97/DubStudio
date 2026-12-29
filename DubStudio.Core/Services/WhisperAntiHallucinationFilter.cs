using System.Text.RegularExpressions;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

/// <summary>
/// Bộ lọc chống "Ảo giác Whisper" (Anti-Hallucination &amp; PCM RMS Silence Guard):
/// Loại bỏ các câu rác do Whisper tự bịa trên đoạn nhạc dạo / tiếng ồn nền / khoảng lặng
/// và khử hiện tượng lặp từ dây chuyền (ví dụ: "không không không không...").
/// </summary>
public static class WhisperAntiHallucinationFilter
{
    private static readonly string[] ExactOrContainsHallucinations =
    {
        "amara.org",
        "subtitles by",
        "captioned by",
        "transcribed by",
        "hãy subscribe cho kênh",
        "hãy đăng ký kênh",
        "nhấn like và đăng ký",
        "cảm ơn các bạn đã theo dõi",
        "cảm ơn các bạn đã xem video",
        "ghiền mì gõ",
        "la la school",
        "字幕由",
        "请不吝点赞",
        "订阅我的频道",
        "优优独播剧场",
        "感谢观看",
        "ご視聴ありがとうございました",
        "チャンネル登録",
        "시청해 주셔서 감사합니다",
        "구독과 좋아요"
    };

    private static readonly Regex MusicOrNoiseTagRegex = new(
        @"^[\s♪♫♬♩\*\-\.~_]+$|^\[(?:music|âm nhạc|nhạc|applause|vỗ tay|silence|im lặng|tiếng động)\]$|^\((?:music|âm nhạc|nhạc|tiếng cười|vỗ tay)\)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Phát hiện cả câu 100% chỉ gồm 1 từ/cụm ngắn lặp đi lặp lại >= 5 lần (kẹt decoder loop trên nhạc nền lớn)
    private static readonly Regex PureWholeSegmentLoopRegex = new(
        @"^\s*(\S{1,15})(?:[\s,\.!\?…\-]+\1){4,}[\s,\.!\?…\-]*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Phát hiện 1 cụm ngắn (1-12 ký tự) lặp đi lặp lại liên tiếp >= 5 lần ở cuối/giữa câu
    private static readonly Regex WordLoopRegex = new(
        @"\b(\S{1,12})(?:\s+\1){4,}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CjkCharLoopRegex = new(
        @"([\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af]{1,4})\1{4,}",
        RegexOptions.Compiled);

    public static (List<SegmentItem> Filtered, int RemovedCount) FilterSegments(
        IReadOnlyList<SegmentItem> rawSegments,
        string? wav16kMonoPath = null,
        double hardSilenceDbfsThreshold = -53.0,
        double softHallucinationDbfsThreshold = -34.0)
    {
        var output = new List<SegmentItem>(rawSegments.Count);
        int removed = 0;
        bool canReadWav = !string.IsNullOrWhiteSpace(wav16kMonoPath) &&
                          File.Exists(wav16kMonoPath) &&
                          new FileInfo(wav16kMonoPath).Length > 64;

        FileStream? wavFs = null;
        try
        {
            if (canReadWav)
                wavFs = new FileStream(wav16kMonoPath!, FileMode.Open, FileAccess.Read, FileShare.Read);

            int nextId = 1;
            string? prevNorm = null;
            int consecutiveIdentical = 0;

            foreach (var seg in rawSegments)
            {
                string text = (seg.OriginalText ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(text))
                {
                    removed++;
                    continue;
                }

                // 1. Khử ký hiệu nhạc ♪♫ hoặc nhãn [Music]
                if (MusicOrNoiseTagRegex.IsMatch(text))
                {
                    removed++;
                    continue;
                }

                // 2. Đo năng lượng âm thanh thực tế (dBFS) trên đoạn [Start..End] của WAV 16kHz Mono PCM16
                double rmsDbfs = wavFs != null
                    ? ComputePcm16MonoRmsDbfs(wavFs, seg.Start, seg.End)
                    : -20.0;

                if (rmsDbfs < hardSilenceDbfsThreshold)
                {
                    removed++;
                    continue;
                }

                // 3. Chặn các mẫu câu ảo giác kinh điển của Whisper (YouTube/Amara outro/subscribe)
                if (ContainsKnownHallucinationPhrase(text))
                {
                    // Nếu âm lượng yếu hoặc câu ngắn thuần mẫu quảng cáo subscribe -> loại bỏ ngay
                    if (rmsDbfs < softHallucinationDbfsThreshold || text.Length <= 48)
                    {
                        removed++;
                        continue;
                    }
                }

                // 4. Thu gọn hoặc loại bỏ hoàn toàn câu bị kẹt vòng lặp decoder ("không không không không không...")
                string cleaned = CollapsePathologicalLoops(text, out bool wasPureLoop);
                if (wasPureLoop)
                {
                    removed++;
                    continue;
                }

                // 5. Chặn hiện tượng Whisper lặp y hệt 1 câu ngắn >= 4 lần liên tiếp trên đoạn nhạc nền
                string norm = cleaned.ToLowerInvariant();
                if (norm == prevNorm)
                {
                    consecutiveIdentical++;
                    if (consecutiveIdentical >= 3 && (cleaned.Length <= 18 || rmsDbfs < softHallucinationDbfsThreshold))
                    {
                        removed++;
                        continue;
                    }
                }
                else
                {
                    prevNorm = norm;
                    consecutiveIdentical = 0;
                }

                seg.Id = nextId++;
                seg.OriginalText = cleaned;
                output.Add(seg);
            }
        }
        finally
        {
            wavFs?.Dispose();
        }

        return (output, removed);
    }

    public static bool ContainsKnownHallucinationPhrase(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string lower = text.ToLowerInvariant();
        foreach (var pattern in ExactOrContainsHallucinations)
        {
            if (lower.Contains(pattern, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string CollapsePathologicalLoops(string text, out bool wasPureLoop)
    {
        if (PureWholeSegmentLoopRegex.IsMatch(text))
        {
            wasPureLoop = true;
            return string.Empty;
        }

        wasPureLoop = false;
        string collapsed = WordLoopRegex.Replace(text, "$1 $1");
        collapsed = CjkCharLoopRegex.Replace(collapsed, "$1$1");
        if (!string.Equals(collapsed, text, StringComparison.Ordinal))
        {
            if (collapsed.Trim().Length <= Math.Max(8, text.Length / 3))
                wasPureLoop = true;
        }
        return collapsed.Trim();
    }

    /// <summary>
    /// Tính nhanh mức năng lượng RMS (dBFS) của một lát cắt trên tệp WAV 16 kHz 16-bit Mono chuẩn.
    /// </summary>
    public static double ComputePcm16MonoRmsDbfs(Stream wavStream, double startSec, double endSec, int sampleRate = 16000)
    {
        const long HeaderOffset = 44;
        long totalLen = wavStream.Length;
        if (totalLen <= HeaderOffset + 4)
            return -20.0;

        long startSample = Math.Max(0L, (long)Math.Round(Math.Max(0, startSec) * sampleRate));
        long endSample = Math.Max(startSample + 160L, (long)Math.Round(Math.Max(startSec + 0.05, endSec) * sampleRate));

        long byteStart = Math.Min(totalLen - 2, HeaderOffset + startSample * 2L);
        long byteEnd = Math.Min(totalLen, HeaderOffset + endSample * 2L);
        long bytesToRead = byteEnd - byteStart;
        if (bytesToRead < 4)
            return -90.0;

        wavStream.Seek(byteStart, SeekOrigin.Begin);
        var buf = new byte[Math.Min(32768L, bytesToRead)];
        double sumSq = 0.0;
        long sampleCount = 0;
        long rem = bytesToRead;

        while (rem >= 2)
        {
            int chunk = (int)Math.Min(rem, buf.Length);
            chunk -= chunk % 2;
            int read = wavStream.Read(buf, 0, chunk);
            if (read < 2) break;

            for (int i = 0; i + 1 < read; i += 2)
            {
                short s = (short)(buf[i] | (buf[i + 1] << 8));
                double norm = s / 32768.0;
                sumSq += norm * norm;
                sampleCount++;
            }
            rem -= read;
        }

        if (sampleCount == 0 || sumSq <= 1e-14)
            return -96.0;

        double rms = Math.Sqrt(sumSq / sampleCount);
        return 20.0 * Math.Log10(Math.Max(1e-5, rms));
    }
}
