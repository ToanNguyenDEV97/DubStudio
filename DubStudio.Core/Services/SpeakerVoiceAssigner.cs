using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public static class SpeakerVoiceAssigner
{
    public static Dictionary<string, string> AssignVoices(
        IReadOnlyList<SegmentItem> segments,
        IReadOnlyList<VoiceOption> availableVoices,
        string defaultVoiceId,
        bool multiVoiceMode)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (segments.Count == 0) return map;

        if (!multiVoiceMode || availableVoices.Count <= 1)
        {
            foreach (var seg in segments)
                seg.VoiceId = defaultVoiceId;
            return map;
        }

        // Sắp xếp danh sách giọng ưu tiên xen kẽ Nam / Nữ để phân biệt nhân vật rõ nhất
        var males = availableVoices.Where(v => v.Gender.Equals("Male", StringComparison.OrdinalIgnoreCase)).ToList();
        var females = availableVoices.Where(v => v.Gender.Equals("Female", StringComparison.OrdinalIgnoreCase)).ToList();
        var others = availableVoices.Except(males).Except(females).ToList();

        var interleaved = new List<VoiceOption>();
        int max = Math.Max(males.Count, females.Count);
        for (int i = 0; i < max; i++)
        {
            if (i < males.Count) interleaved.Add(males[i]);
            if (i < females.Count) interleaved.Add(females[i]);
        }
        interleaved.AddRange(others);

        bool hasRealSpeakers = segments.Any(s => !string.IsNullOrWhiteSpace(s.Speaker));
        if (!hasRealSpeakers)
        {
            // Dự phòng khi chưa bật mô hình tách người nói: ước lượng đổi vai ở khoảng lặng dài >= 1.2s
            int spkIdx = 0;
            for (int i = 0; i < segments.Count; i++)
            {
                if (i > 0 && (segments[i].Start - segments[i - 1].End) >= 1.2)
                    spkIdx = (spkIdx + 1) % Math.Min(3, interleaved.Count);
                segments[i].Speaker = $"SPEAKER_{spkIdx:D2}";
            }
        }

        int nextVoiceCursor = 0;
        foreach (var seg in segments)
        {
            var spk = string.IsNullOrWhiteSpace(seg.Speaker) ? "SPEAKER_00" : seg.Speaker.Trim();
            if (!map.TryGetValue(spk, out var assignedVoice))
            {
                assignedVoice = interleaved[nextVoiceCursor % interleaved.Count].Id;
                map[spk] = assignedVoice;
                nextVoiceCursor++;
            }
            seg.VoiceId = assignedVoice;
        }

        return map;
    }
}