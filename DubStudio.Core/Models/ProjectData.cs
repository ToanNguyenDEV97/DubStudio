using System.Collections.ObjectModel;

namespace DubStudio.Core.Models;

public class ProjectData
{
    public string ProjectId { get; set; } = string.Empty;
    public string WorkspaceDir { get; set; } = string.Empty;
    public string SourceVideo { get; set; } = string.Empty;
    public double VideoDuration { get; set; }
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }
    public double VideoFps { get; set; }

    public string? SourceLang { get; set; }
    public string TargetLang { get; set; } = "vi";
    public string ContextNote { get; set; } = "Dịch tự nhiên, mạch lạc, phù hợp văn nói thuyết minh video.";
    public string DefaultVoice { get; set; } = "vi-VN-NamMinhNeural";
    public SubtitleStyle SubtitleStyle { get; set; } = new();

    // Dữ liệu hiển thị Timeline giống studio dựng phim
    public List<string> FilmstripFiles { get; set; } = new();
    public List<float> WaveformPeaks { get; set; } = new();

    // Khung làm mờ xóa phụ đề cứng gốc (tọa độ chuẩn hóa 0..1)
    public bool BlurEnabled { get; set; }
    public double BlurX { get; set; } = 0.12;
    public double BlurY { get; set; } = 0.78;
    public double BlurW { get; set; } = 0.76;
    public double BlurH { get; set; } = 0.14;

    public ObservableCollection<SegmentItem> Segments { get; set; } = new();

    /// <summary>Hồ sơ phim (~150-200 từ) do AI phân tích từ 5 keyframe ở đầu video, dùng lại cho toàn bộ lô dịch và các tập sau.</summary>
    public string FilmProfile { get; set; } = string.Empty;

    /// <summary>Từ điển phát âm (mỗi dòng 1 cặp: "từ gốc = cách đọc"), áp dụng trước khi gọi TTS.</summary>
    public string PronunciationDictionary { get; set; } = string.Empty;
    /// <summary>Độ trễ (giây) để đồng bộ giọng lồng với video, có thể âm hoặc dương.</summary>
    public double TrimStart { get; set; } = 0;
    public double TrimEnd { get; set; } = 0; // <= 0 nghĩa là dùng hết VideoDuration
    public List<VideoClipItem> VideoClips { get; set; } = new();
    public void EnsureVideoClipsInitialized()
    {
        if (VideoClips.Count == 0 && VideoDuration > 0)
        {
            double start = Math.Clamp(TrimStart, 0, Math.Max(0, VideoDuration - 0.25));
            double end = TrimEnd > start + 0.25 && TrimEnd <= VideoDuration ? TrimEnd : VideoDuration;
            VideoClips.Add(new VideoClipItem
            {
                Id = 1,
                Label = "Main Video",
                SourceStart = start,
                SourceEnd = end,
                TimelineStart = 0
            });
        }
    }
}
public class VideoClipItem
{
    public int Id { get; set; }
    public string Label { get; set; } = "Main Video";
    public double SourceStart { get; set; }
    public double SourceEnd { get; set; }
    public double TimelineStart { get; set; }
    public double Speed { get; set; } = 1.0;
    public bool IsFlippedH { get; set; }
    public bool IsMuted { get; set; }

    public double Duration => Math.Max(0.1, (SourceEnd - SourceStart) / Math.Max(0.25, Speed));
    public double TimelineEnd => TimelineStart + Duration;
}
