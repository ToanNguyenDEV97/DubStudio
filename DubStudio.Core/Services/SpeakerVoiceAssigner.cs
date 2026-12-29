using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public static class SpeakerVoiceAssigner
{
    public static string ResolveDefaultVoiceForLanguage(
        string? requestedVoiceId,
        IReadOnlyList<VoiceOption> availableVoices,
        string? targetLang)
    {
        string fallback = !string.IsNullOrWhiteSpace(requestedVoiceId)
            ? requestedVoiceId.Trim()
            : (availableVoices.FirstOrDefault()?.Id ?? "vi-VN-NamMinhNeural");

        if (availableVoices.Count == 0)
            return fallback;

        string langCode = TranslationBudgetHelper.NormalizeLangCode(targetLang);
        if (langCode == "vi")
            return fallback;

        string expectedPrefix = GetVoiceLocalePrefix(langCode);
        // Nếu người dùng đã chủ động chọn đúng giọng ngoại ngữ hoặc giọng Đa ngôn ngữ thì giữ nguyên
        if (fallback.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase) ||
            fallback.Contains("Multilingual", StringComparison.OrdinalIgnoreCase) ||
            !fallback.StartsWith("vi-", StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        // Nếu đang để giọng tiếng Việt mặc định mà đổi ngôn ngữ đích sang Anh/Trung/Nhật/Hàn -> tự khớp giọng bản xứ tương ứng
        bool preferFemale = fallback.Contains("HoaiMy", StringComparison.OrdinalIgnoreCase);
        var langPool = FilterVoicesByTargetLanguage(availableVoices, langCode);
        var matchedGender = langPool.FirstOrDefault(v =>
            v.Gender.Equals(preferFemale ? "Female" : "Male", StringComparison.OrdinalIgnoreCase));

        return (matchedGender ?? langPool.FirstOrDefault() ?? availableVoices[0]).Id;
    }

    public static Dictionary<string, string> AssignVoices(
        IReadOnlyList<SegmentItem> segments,
        IReadOnlyList<VoiceOption> availableVoices,
        string defaultVoiceId,
        bool multiVoiceMode,
        string? targetLang = "vi")
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (segments.Count == 0) return map;

        string resolvedDefault = ResolveDefaultVoiceForLanguage(defaultVoiceId, availableVoices, targetLang);
        var langPool = FilterVoicesByTargetLanguage(availableVoices, TranslationBudgetHelper.NormalizeLangCode(targetLang));

        if (!multiVoiceMode || langPool.Count <= 1)
        {
            foreach (var seg in segments)
                seg.VoiceId = resolvedDefault;
            return map;
        }

        TranslationBudgetHelper.PropagateSpeakerGenders(segments);

        // Nếu dự án có sẵn quá nhiều nhãn SPEAKER nhiễu (ví dụ 10-12 vai ảo trên nền nhạc phim), tự động gom về tối đa 5 tuyến vai ổn định trước khi gán giọng
        if (segments.Select(s => s.Speaker).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 5)
        {
            ConsolidateOverFragmentedSpeakers(segments, maxDistinctRoles: 5);
            TranslationBudgetHelper.PropagateSpeakerGenders(segments);
        }

        var males = OrderVoicesForNaturalActing(
            langPool.Where(v => v.Gender.Equals("Male", StringComparison.OrdinalIgnoreCase)));
        var females = OrderVoicesForNaturalActing(
            langPool.Where(v => v.Gender.Equals("Female", StringComparison.OrdinalIgnoreCase)));
        var others = langPool.Except(males).Except(females).ToList();

        var interleaved = new List<VoiceOption>();
        int max = Math.Max(males.Count, females.Count);
        for (int i = 0; i < max; i++)
        {
            if (i < males.Count) interleaved.Add(males[i]);
            if (i < females.Count) interleaved.Add(females[i]);
        }
        interleaved.AddRange(others);
        if (interleaved.Count == 0)
            interleaved.AddRange(availableVoices);

        bool hasRealSpeakers = segments.Any(s => !string.IsNullOrWhiteSpace(s.Speaker));
        if (!hasRealSpeakers)
        {
            // Dự phòng khi chưa bật mô hình tách người nói: ước lượng đổi vai ở khoảng lặng dài >= 1.2s hoặc khi giới tính câu đổi
            int spkIdx = 0;
            string prevGender = string.Empty;
            for (int i = 0; i < segments.Count; i++)
            {
                string curGender = TranslationBudgetHelper.NormalizeGenderTag(segments[i].SpeakerGender);
                bool genderSwitched = !string.IsNullOrEmpty(prevGender) &&
                                      !string.IsNullOrEmpty(curGender) &&
                                      !string.Equals(prevGender, curGender, StringComparison.OrdinalIgnoreCase);
                bool longGap = i > 0 && (segments[i].Start - segments[i - 1].End) >= 1.2;

                if (i > 0 && (genderSwitched || longGap))
                    spkIdx = (spkIdx + 1) % Math.Min(4, Math.Max(2, interleaved.Count));

                segments[i].Speaker = $"SPEAKER_{spkIdx:D2}";
                if (!string.IsNullOrEmpty(curGender))
                    prevGender = curGender;
            }
            TranslationBudgetHelper.PropagateSpeakerGenders(segments);
        }

        // Tổng hợp giới tính đại diện cho từng mã Speaker
        var speakerGenderMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in segments.GroupBy(s => string.IsNullOrWhiteSpace(s.Speaker) ? "SPEAKER_00" : s.Speaker.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            int mVotes = grp.Count(s => string.Equals(s.SpeakerGender, "Male", StringComparison.OrdinalIgnoreCase));
            int fVotes = grp.Count(s => string.Equals(s.SpeakerGender, "Female", StringComparison.OrdinalIgnoreCase));
            if (mVotes > 0 || fVotes > 0)
                speakerGenderMap[grp.Key] = mVotes >= fVotes ? "Male" : "Female";
        }

        int maleCursor = 0;
        int femaleCursor = 0;
        int fallbackCursor = 0;
        var usedVoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string PickNextVoice(IReadOnlyList<VoiceOption> pool, ref int cursor, HashSet<string> used)
        {
            for (int offset = 0; offset < pool.Count; offset++)
            {
                var candidate = pool[(cursor + offset) % pool.Count].Id;
                if (!used.Contains(candidate))
                {
                    cursor = (cursor + offset + 1) % pool.Count;
                    used.Add(candidate);
                    return candidate;
                }
            }
            var cycled = pool[cursor % pool.Count].Id;
            cursor++;
            return cycled;
        }

        foreach (var seg in segments)
        {
            var spk = string.IsNullOrWhiteSpace(seg.Speaker) ? "SPEAKER_00" : seg.Speaker.Trim();
            if (!map.TryGetValue(spk, out var assignedVoice))
            {
                speakerGenderMap.TryGetValue(spk, out var gender);
                if (string.Equals(gender, "Male", StringComparison.OrdinalIgnoreCase) && males.Count > 0)
                {
                    assignedVoice = PickNextVoice(males, ref maleCursor, usedVoices);
                }
                else if (string.Equals(gender, "Female", StringComparison.OrdinalIgnoreCase) && females.Count > 0)
                {
                    assignedVoice = PickNextVoice(females, ref femaleCursor, usedVoices);
                }
                else
                {
                    assignedVoice = PickNextVoice(interleaved, ref fallbackCursor, usedVoices);
                }

                map[spk] = assignedVoice;
            }
            seg.VoiceId = assignedVoice;
        }

        return map;
    }

    private static List<VoiceOption> FilterVoicesByTargetLanguage(IReadOnlyList<VoiceOption> allVoices, string langCode)
    {
        if (allVoices.Count <= 1)
            return allVoices.ToList();

        string prefix = GetVoiceLocalePrefix(langCode);
        var matched = allVoices
            .Where(v => v.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        (langCode == "en" && v.Id.Contains("Multilingual", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        return matched.Count >= 1 ? matched : allVoices.ToList();
    }

    private static List<VoiceOption> OrderVoicesForNaturalActing(IEnumerable<VoiceOption> voices)
    {
        // Ưu tiên các giọng diễn xuất hội thoại tự nhiên (Chuẩn -> Trầm/Ấm -> Trẻ/Sáng -> Cổ trang) trước các giọng tốc độ đặc thù (#review / #story)
        static int GetActingPriority(string id)
        {
            int hash = id.IndexOf('#');
            if (hash < 0) return 0; // Chuẩn
            string tag = id[(hash + 1)..].ToLowerInvariant();
            return tag switch
            {
                "warm" or "deep" => 1,
                "bright" or "young" => 2,
                "drama" => 3,
                "review" => 4,
                "story" => 5,
                _ => 3
            };
        }

        return voices
            .OrderBy(v => GetActingPriority(v.Id))
            .ToList();
    }

    /// <summary>
    /// Chống hiện tượng Sherpa-ONNX chẻ vụn 1 video có nhạc nền thành 10–12 nhân vật ảo:
    /// Giữ lại các tuyến nhân vật chính có thời lượng/số câu thoại ổn định (tối đa maxDistinctRoles, mặc định 5),
    /// gộp các mảnh nhiễu 1 câu ngắn lẻ tẻ về nhân vật chính gần nhất cùng giới tính (hoặc gần tâm thời gian nhất),
    /// sau đó đánh số lại SPEAKER_00..SPEAKER_0K theo đúng thứ tự xuất hiện để hiển thị Vai 1, Vai 2... liền mạch.
    /// </summary>
    public static int ConsolidateOverFragmentedSpeakers(
        IEnumerable<SegmentItem> segments,
        int maxDistinctRoles = 5)
    {
        var labeled = segments
            .Where(s => !string.IsNullOrWhiteSpace(s.Speaker))
            .ToList();

        if (labeled.Count == 0)
            return 0;

        var stats = labeled
            .GroupBy(s => s.Speaker.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                double totalDur = g.Sum(x => Math.Max(0.2, x.End - x.Start));
                int count = g.Count();
                int mVotes = g.Count(x => string.Equals(x.SpeakerGender, "Male", StringComparison.OrdinalIgnoreCase));
                int fVotes = g.Count(x => string.Equals(x.SpeakerGender, "Female", StringComparison.OrdinalIgnoreCase));
                string gender = (mVotes == 0 && fVotes == 0) ? "" : (mVotes >= fVotes ? "Male" : "Female");
                return new
                {
                    Key = g.Key,
                    Count = count,
                    TotalDur = totalDur,
                    Score = totalDur + count * 0.95,
                    Gender = gender
                };
            })
            .OrderByDescending(x => x.Score)
            .ToList();

        if (stats.Count <= 2)
        {
            return ReindexSpeakersChronologically(labeled);
        }

        int cap = Math.Clamp(maxDistinctRoles, 2, 8);
        // Giữ tối đa 'cap' nhân vật chính; nếu có >= 3 nhân vật đa câu ổn định thì loại bỏ các nhãn nhiễu chỉ lóe lên đúng 1 mảnh ngắn < 1.8s
        int multiTurnCount = stats.Count(x => x.Count >= 2 || x.TotalDur >= 2.2);
        var dominantSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var st in stats)
        {
            if (dominantSet.Count >= cap)
                break;

            bool isSingleTinyNoiseBlip = multiTurnCount >= 3 && dominantSet.Count >= 2 && st.Count == 1 && st.TotalDur < 1.85;
            if (!isSingleTinyNoiseBlip)
                dominantSet.Add(st.Key);
        }

        if (dominantSet.Count == 0)
            dominantSet.Add(stats[0].Key);

        if (dominantSet.Count < stats.Count)
        {
            var dominantSegments = labeled
                .Where(s => dominantSet.Contains(s.Speaker.Trim()))
                .ToList();

            var genderByDominant = stats
                .Where(x => dominantSet.Contains(x.Key))
                .ToDictionary(x => x.Key, x => x.Gender, StringComparer.OrdinalIgnoreCase);

            foreach (var seg in labeled)
            {
                string curSpk = seg.Speaker.Trim();
                if (dominantSet.Contains(curSpk))
                    continue;

                string segGender = TranslationBudgetHelper.NormalizeGenderTag(seg.SpeakerGender);
                double mid = (seg.Start + seg.End) * 0.5;

                // Ưu tiên tìm câu của nhân vật chính cùng giới tính ở gần nhất trong phạm vi lân cận
                SegmentItem? bestNeighbor = null;
                if (!string.IsNullOrEmpty(segGender))
                {
                    bestNeighbor = dominantSegments
                        .Where(d =>
                        {
                            string dGen = !string.IsNullOrWhiteSpace(d.SpeakerGender)
                                ? TranslationBudgetHelper.NormalizeGenderTag(d.SpeakerGender)
                                : genderByDominant.GetValueOrDefault(d.Speaker.Trim(), "");
                            return string.Equals(dGen, segGender, StringComparison.OrdinalIgnoreCase);
                        })
                        .OrderBy(d => Math.Min(Math.Abs(d.Start - mid), Math.Abs(d.End - mid)))
                        .FirstOrDefault();
                }

                bestNeighbor ??= dominantSegments
                    .OrderBy(d => Math.Min(Math.Abs(d.Start - mid), Math.Abs(d.End - mid)))
                    .FirstOrDefault();

                seg.Speaker = bestNeighbor?.Speaker.Trim() ?? stats[0].Key;
            }
        }

        return ReindexSpeakersChronologically(labeled);
    }

    private static int ReindexSpeakersChronologically(IList<SegmentItem> labeledSegments)
    {
        var remap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int nextIdx = 0;

        foreach (var seg in labeledSegments.OrderBy(s => s.Start).ThenBy(s => s.Id))
        {
            string oldKey = seg.Speaker.Trim();
            if (!remap.TryGetValue(oldKey, out var newKey))
            {
                newKey = $"SPEAKER_{nextIdx:D2}";
                remap[oldKey] = newKey;
                nextIdx++;
            }
            seg.Speaker = newKey;
        }

        return remap.Count;
    }

    private static string GetVoiceLocalePrefix(string langCode) => langCode switch
    {
        "en" => "en-",
        "zh" => "zh-",
        "ja" => "ja-",
        "ko" => "ko-",
        "th" => "th-",
        "id" => "id-",
        "ms" => "ms-",
        "fil" => "fil-",
        "es" => "es-",
        "pt" => "pt-",
        "fr" => "fr-",
        "de" => "de-",
        "ru" => "ru-",
        "it" => "it-",
        "ar" => "ar-",
        "hi" => "hi-",
        "tr" => "tr-",
        _ => "vi-"
    };
}
