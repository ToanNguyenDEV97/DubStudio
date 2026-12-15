using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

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

    // Khung cắt tỉ lệ video (Crop tọa độ chuẩn hóa 0..1)
    public VideoCropConfig Crop { get; set; } = new();

    public (int Width, int Height) GetEffectiveVideoDimensions()
    {
        int baseW = Math.Max(2, VideoWidth);
        int baseH = Math.Max(2, VideoHeight);
        if (Crop == null || !Crop.HasEffectiveCrop)
            return (baseW, baseH);

        int cx = Math.Clamp((int)Math.Round(Crop.X * baseW), 0, Math.Max(0, baseW - 32));
        int cy = Math.Clamp((int)Math.Round(Crop.Y * baseH), 0, Math.Max(0, baseH - 32));
        int cw = Math.Clamp((int)Math.Round(Crop.Width * baseW), 32, baseW - cx);
        int ch = Math.Clamp((int)Math.Round(Crop.Height * baseH), 32, baseH - cy);
        cw = Math.Max(2, (cw / 2) * 2);
        ch = Math.Max(2, (ch / 2) * 2);
        return (cw, ch);
    }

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
public class VideoCropConfig
{
    public bool IsEnabled { get; set; }
    public double X { get; set; } = 0.0;
    public double Y { get; set; } = 0.0;
    public double Width { get; set; } = 1.0;
    public double Height { get; set; } = 1.0;
    /// <summary>"Free" | "16:9" | "9:16" | "1:1" | "4:3"</summary>
    public string AspectPreset { get; set; } = "Free";

    [JsonIgnore]
    public bool HasEffectiveCrop =>
        IsEnabled && (X > 0.003 || Y > 0.003 || Width < 0.997 || Height < 0.997);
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
    /// <summary>Hệ số âm lượng riêng của đoạn clip (0.0 .. 2.0, mặc định 1.0 = 100%).</summary>
    public double Volume { get; set; } = 1.0;
    /// <summary>Thời lượng rõ dần (Fade In) đầu clip tính bằng giây trên Timeline.</summary>
    public double FadeInSec { get; set; } = 0.0;
    /// <summary>Thời lượng mờ dần (Fade Out) cuối clip tính bằng giây trên Timeline.</summary>
    public double FadeOutSec { get; set; } = 0.0;

    public double Duration => Math.Max(0.1, (SourceEnd - SourceStart) / Math.Max(0.25, Speed));
    public double TimelineEnd => TimelineStart + Duration;
}
