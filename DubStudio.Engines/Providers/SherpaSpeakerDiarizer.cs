using System.Text;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using SherpaOnnx;

namespace DubStudio.Engines.Providers;

public static class SherpaSpeakerDiarizer
{
    /// <summary>
    /// Phân tích file audio 16 kHz mono và gắn nhãn SPEAKER_00, SPEAKER_01... cho từng SegmentItem theo mức chồng lấp thời gian lớn nhất.
    /// </summary>
    public static async Task<int> AssignSpeakersAsync(
        string wav16kPath,
        IList<SegmentItem> segments,
        string modelsDir,
        int expectedSpeakers = -1,
        float clusterThreshold = 0.64f,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (segments.Count == 0 || !File.Exists(wav16kPath))
            return 0;

        if (!SpeakerDiarizationModelManager.IsInstalled(modelsDir))
            throw new FileNotFoundException(
                "Chưa tải mô hình Phân biệt người nói. Hãy vào Cài đặt AI → tab Mô hình AI để tải.");

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report("Đang chạy Sherpa-ONNX phân tích giọng từng nhân vật...");

            var samples = ReadMono16BitWavAsFloat(wav16kPath);
            if (samples.Length == 0) return 0;

            var config = new OfflineSpeakerDiarizationConfig();
            config.Segmentation.Pyannote.Model = SpeakerDiarizationModelManager.GetSegmentationPath(modelsDir);
            config.Segmentation.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
            config.Embedding.Model = SpeakerDiarizationModelManager.GetEmbeddingPath(modelsDir);
            config.Embedding.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
            config.Clustering.NumClusters = expectedSpeakers > 0 ? expectedSpeakers : -1;
            config.Clustering.Threshold = Math.Clamp(clusterThreshold, 0.35f, 0.85f);
            config.MinDurationOn = 0.30f;
            config.MinDurationOff = 0.48f;

            using var diarizer = new OfflineSpeakerDiarization(config);
            var turns = diarizer.Process(samples);

            if (turns == null || turns.Length == 0)
                return 0;

            var distinctSpeakers = new HashSet<int>();

            foreach (var seg in segments)
            {
                ct.ThrowIfCancellationRequested();
                var overlapBySpeaker = new Dictionary<int, double>();

                foreach (var turn in turns)
                {
                    if (turn.End <= seg.Start) continue;
                    if (turn.Start >= seg.End) break;

                    double overlap = Math.Min(seg.End, turn.End) - Math.Max(seg.Start, turn.Start);
                    if (overlap > 0)
                    {
                        overlapBySpeaker[turn.Speaker] =
                            overlapBySpeaker.GetValueOrDefault(turn.Speaker) + overlap;
                    }
                }

                int chosenSpeaker;
                if (overlapBySpeaker.Count > 0)
                {
                    chosenSpeaker = overlapBySpeaker.OrderByDescending(kv => kv.Value).First().Key;
                }
                else
                {
                    // Nếu đoạn thoại không khớp trực tiếp, lấy lượt nói gần tâm đoạn nhất
                    double mid = (seg.Start + seg.End) * 0.5;
                    chosenSpeaker = turns
                        .OrderBy(t => Math.Min(Math.Abs(t.Start - mid), Math.Abs(t.End - mid)))
                        .First().Speaker;
                }

                distinctSpeakers.Add(chosenSpeaker);
                seg.Speaker = $"SPEAKER_{chosenSpeaker:D2}";
            }

            int rawRoleCount = distinctSpeakers.Count;
            int consolidatedCount = expectedSpeakers > 0
                ? rawRoleCount
                : SpeakerVoiceAssigner.ConsolidateOverFragmentedSpeakers(segments, maxDistinctRoles: 5);

            progress?.Report(consolidatedCount < rawRoleCount
                ? $"Đã phân biệt & gom ổn định {consolidatedCount} tuyến nhân vật chính (từ {rawRoleCount} cụm âm thô)."
                : $"Đã phân biệt được {consolidatedCount} nhân vật trong video.");
            return consolidatedCount;
        }, ct);
    }

    private static float[] ReadMono16BitWavAsFloat(string wavPath)
    {
        using var fs = File.OpenRead(wavPath);
        using var br = new BinaryReader(fs);

        fs.Seek(12, SeekOrigin.Begin);
        short channels = 1;

        while (fs.Position < fs.Length - 8)
        {
            var chunkId = new string(br.ReadChars(4));
            int chunkSize = br.ReadInt32();

            if (chunkId == "fmt ")
            {
                br.ReadInt16(); // audioFormat
                channels = Math.Max((short)1, br.ReadInt16());
                fs.Seek(chunkSize - 4, SeekOrigin.Current);
                continue;
            }

            if (chunkId == "data")
            {
                int frameBytes = channels * 2;
                int frames = chunkSize / frameBytes;
                var raw = br.ReadBytes(frames * frameBytes);
                var result = new float[frames];

                for (int i = 0; i < frames; i++)
                {
                    float sum = 0f;
                    int baseIdx = i * frameBytes;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        short sample = (short)(raw[baseIdx + ch * 2] | (raw[baseIdx + ch * 2 + 1] << 8));
                        sum += sample / 32768f;
                    }
                    result[i] = sum / channels;
                }

                return result;
            }

            fs.Seek(chunkSize + (chunkSize & 1), SeekOrigin.Current);
        }

        return Array.Empty<float>();
    }
}