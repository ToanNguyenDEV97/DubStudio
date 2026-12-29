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
    /// <summary>"Dubbing" (Thuyết minh AI) | "AiSubtitles" (Chỉ làm Phụ đề AI / Song ngữ)</summary>
    public string WorkMode { get; set; } = "Dubbing";
    [JsonIgnore]
    public bool IsAiSubtitlesOnly => string.Equals(WorkMode, "AiSubtitles", StringComparison.OrdinalIgnoreCase);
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

    // Khung nền & Làm mờ vùng xung quanh để lấp đầy khung hình (9:16, 16:9, 1:1, viền mờ 4 cạnh)
    public VideoCanvasConfig Canvas { get; set; } = new();

    // Cấu hình chỉnh màu & ánh sáng video (Giai đoạn 3 - ToolColor)
    public VideoColorConfig ColorGrade { get; set; } = new();

    // Danh sách đa lớp phủ theo thời gian trên Track 2 (Mosaic Blur, Khối màu che chữ, Ảnh / Logo PNG, Chữ Tiêu đề Text)
    public List<VideoOverlayItem> Overlays { get; set; } = new();
    public bool OverlaysTrackVisible { get; set; } = true;

    // Nhạc nền tùy chỉnh chèn thêm bên ngoài (.mp3 / .wav / .m4a) có tự hạ nhỏ khi thuyết minh (Auto-Ducking)
    public string CustomBgmPath { get; set; } = string.Empty;
    public double CustomBgmVolume { get; set; } = 0.18;
    public bool CustomBgmAutoDuck { get; set; } = true;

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

    /// <summary>
    /// Kích thước khung hình đầu ra thực tế (sau khi Crop và áp Tỉ lệ khung nền / Nền mờ lấp đầy).
    /// </summary>
    public (int Width, int Height) GetOutputCanvasDimensions()
    {
        var (fgW, fgH) = GetEffectiveVideoDimensions();
        if (Canvas == null || !Canvas.HasCustomRatio)
            return (fgW, fgH);

        var targetRatio = VideoCropConfig.TryGetPresetRatio(Canvas.AspectRatio);
        if (!targetRatio.HasValue)
            return (fgW, fgH);

        int baseShort = Math.Max(32, Math.Min(fgW, fgH));
        int outW, outH;
        if (targetRatio.Value < 1.0)
        {
            outW = baseShort;
            outH = (int)Math.Round(baseShort / targetRatio.Value);
        }
        else
        {
            outH = baseShort;
            outW = (int)Math.Round(baseShort * targetRatio.Value);
        }

        outW = Math.Max(2, (outW / 2) * 2);
        outH = Math.Max(2, (outH / 2) * 2);
        return (outW, outH);
    }

    /// <summary>
    /// Vùng hình chữ nhật chuẩn hóa [0..1] của video chính nằm bên trong khung Canvas đầu ra.
    /// Phần nằm ngoài hình chữ nhật này chính là vùng xung quanh được làm mờ để lấp đầy khung hình.
    /// </summary>
    public (double X, double Y, double Width, double Height) GetForegroundRectInCanvas()
    {
        var (fgSrcW, fgSrcH) = GetEffectiveVideoDimensions();
        var (canvasW, canvasH) = GetOutputCanvasDimensions();
        if (canvasW <= 0 || canvasH <= 0 || fgSrcW <= 0 || fgSrcH <= 0)
            return (0, 0, 1, 1);

        double fgScale = Canvas != null && Canvas.HasEffectiveCanvas
            ? Math.Clamp(Canvas.ForegroundScale, 0.50, 1.35)
            : 1.0;

        double fitScale = Math.Min((double)canvasW / fgSrcW, (double)canvasH / fgSrcH) * fgScale;
        double normW = (fgSrcW * fitScale) / canvasW;
        double normH = (fgSrcH * fitScale) / canvasH;
        double normX = (1.0 - normW) * 0.5;
        double normY = (1.0 - normH) * 0.5;
        return (normX, normY, normW, normH);
    }

    public void EnsureOverlaysInitialized(double totalEditedDuration = 0)
    {
        double fallbackDur = totalEditedDuration > 0.1
            ? totalEditedDuration
            : (VideoClips.Count > 0 ? VideoClips.Max(c => c.TimelineEnd) : Math.Max(1.0, VideoDuration));

        if (Overlays.Count == 0 && BlurEnabled)
        {
            Overlays.Add(new VideoOverlayItem
            {
                Id = 1,
                Type = "Blur",
                Label = "Làm mờ sub gốc",
                IsEnabled = true,
                Start = 0.0,
                End = Math.Round(Math.Max(0.5, fallbackDur), 3),
                X = BlurX,
                Y = BlurY,
                W = BlurW,
                H = BlurH,
                Opacity = 1.0,
                BlurStrength = 14
            });
            OverlaysTrackVisible = true;
        }
    }

    public ObservableCollection<SegmentItem> Segments { get; set; } = new();

    /// <summary>Hồ sơ phim (~150-200 từ) do AI phân tích từ 5 keyframe ở đầu video, dùng lại cho toàn bộ lô dịch và các tập sau.</summary>
    public string FilmProfile { get; set; } = string.Empty;

    /// <summary>Từ điển phát âm (mỗi dòng 1 cặp: "từ gốc = cách đọc"), áp dụng trước khi gọi TTS.</summary>
    public string PronunciationDictionary { get; set; } = string.Empty;

    /// <summary>Danh sách hiệu ứng âm thanh nhấn nhá (Whoosh, Ding, Boom...) chèn trên Timeline.</summary>
    public List<SoundEffectCueItem> SfxCues { get; set; } = new();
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
    /// <summary>"Free" | "9:16" | "16:9" | "1:1" | "4:3" | "3:4" | "21:9"</summary>
    public string AspectPreset { get; set; } = "Free";

    [JsonIgnore]
    public bool HasEffectiveCrop =>
        IsEnabled && (X > 0.003 || Y > 0.003 || Width < 0.997 || Height < 0.997);

    public VideoCropConfig Clone() => new()
    {
        IsEnabled = IsEnabled,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        AspectPreset = AspectPreset
    };

    public static double? TryGetPresetRatio(string? preset) => preset switch
    {
        "9:16" => 9.0 / 16.0,
        "16:9" => 16.0 / 9.0,
        "1:1" => 1.0,
        "4:3" => 4.0 / 3.0,
        "3:4" => 3.0 / 4.0,
        "21:9" => 21.0 / 9.0,
        _ => null
    };
}

public class VideoCanvasConfig
{
    /// <summary>"Original" | "9:16" | "16:9" | "1:1" | "4:3" | "3:4" | "21:9"</summary>
    public string AspectRatio { get; set; } = "Original";
    /// <summary>Bật làm mờ bản sao video phóng đầy phía sau để lấp kín phần viền trống xung quanh.</summary>
    public bool IsBlurFillEnabled { get; set; }
    /// <summary>Độ nhòe Gaussian của nền xung quanh (8..60, mặc định 28).</summary>
    public int BlurStrength { get; set; } = 28;
    /// <summary>Tỉ lệ thu phóng khung video chính bên trong nền (0.60..1.25; &lt; 1.0 tạo viền mờ 4 cạnh ngay cả ở tỉ lệ Gốc).</summary>
    public double ForegroundScale { get; set; } = 1.0;
    /// <summary>Độ làm dịu tối nền mờ (0.0..0.55) giúp chủ thể và phụ đề nổi bật rõ ràng.</summary>
    public double BackgroundDim { get; set; } = 0.16;

    [JsonIgnore]
    public bool HasCustomRatio =>
        !string.IsNullOrWhiteSpace(AspectRatio) &&
        !string.Equals(AspectRatio, "Original", StringComparison.OrdinalIgnoreCase) &&
        VideoCropConfig.TryGetPresetRatio(AspectRatio).HasValue;

    [JsonIgnore]
    public bool HasEffectiveCanvas =>
        HasCustomRatio || (IsBlurFillEnabled && Math.Abs(ForegroundScale - 1.0) > 0.005);

    public VideoCanvasConfig Clone() => new()
    {
        AspectRatio = AspectRatio,
        IsBlurFillEnabled = IsBlurFillEnabled,
        BlurStrength = BlurStrength,
        ForegroundScale = ForegroundScale,
        BackgroundDim = BackgroundDim
    };
}

public class VideoColorConfig
{
    /// <summary>"Original" | "Vivid" | "WarmCinema" | "CoolCrisp" | "AntiIdFresh" | "BlackWhite" | "Custom"</summary>
    public string PresetId { get; set; } = "Original";
    /// <summary>Độ sáng: -0.30 .. +0.30 (mặc định 0.0).</summary>
    public double Brightness { get; set; } = 0.0;
    /// <summary>Độ tương phản: 0.50 .. 1.80 (mặc định 1.0).</summary>
    public double Contrast { get; set; } = 1.0;
    /// <summary>Độ bão hòa màu: 0.00 .. 2.00 (mặc định 1.0; 0.0 = Đen trắng).</summary>
    public double Saturation { get; set; } = 1.0;
    /// <summary>Gamma vùng trung tính: 0.60 .. 1.60 (mặc định 1.0).</summary>
    public double Gamma { get; set; } = 1.0;
    /// <summary>Nhiệt độ màu Ấm / Lạnh: -0.35 (Lạnh xanh) .. +0.35 (Ấm vàng), mặc định 0.0.</summary>
    public double Warmth { get; set; } = 0.0;

    [JsonIgnore]
    public bool HasEffectiveColorGrade =>
        Math.Abs(Brightness) > 0.004 ||
        Math.Abs(Contrast - 1.0) > 0.008 ||
        Math.Abs(Saturation - 1.0) > 0.008 ||
        Math.Abs(Gamma - 1.0) > 0.008 ||
        Math.Abs(Warmth) > 0.008;

    public VideoColorConfig Clone() => new()
    {
        PresetId = PresetId,
        Brightness = Brightness,
        Contrast = Contrast,
        Saturation = Saturation,
        Gamma = Gamma,
        Warmth = Warmth
    };

    public void ApplyPreset(string presetId)
    {
        PresetId = presetId;
        switch (presetId)
        {
            case "Vivid":
                Brightness = 0.02;
                Contrast = 1.12;
                Saturation = 1.28;
                Gamma = 1.02;
                Warmth = 0.03;
                break;
            case "WarmCinema":
                Brightness = 0.01;
                Contrast = 1.14;
                Saturation = 1.08;
                Gamma = 0.96;
                Warmth = 0.20;
                break;
            case "CoolCrisp":
                Brightness = 0.02;
                Contrast = 1.10;
                Saturation = 1.06;
                Gamma = 1.02;
                Warmth = -0.20;
                break;
            case "AntiIdFresh":
                Brightness = 0.03;
                Contrast = 1.08;
                Saturation = 1.14;
                Gamma = 1.05;
                Warmth = 0.08;
                break;
            case "BlackWhite":
                Brightness = 0.01;
                Contrast = 1.18;
                Saturation = 0.0;
                Gamma = 0.96;
                Warmth = 0.0;
                break;
            default:
                PresetId = "Original";
                Brightness = 0.0;
                Contrast = 1.0;
                Saturation = 1.0;
                Gamma = 1.0;
                Warmth = 0.0;
                break;
        }
    }

    public string GetDisplayLabel() => PresetId switch
    {
        "Vivid" => "Rực rỡ",
        "WarmCinema" => "Điện ảnh ấm",
        "CoolCrisp" => "Trong lạnh",
        "AntiIdFresh" => "Tươi mới",
        "BlackWhite" => "Đen trắng",
        "Custom" => "Tùy chỉnh",
        _ => "Gốc"
    };
}

public class VideoOverlayItem
{
    public int Id { get; set; }
    /// <summary>"Blur" | "SolidBox" | "Image" | "Text"</summary>
    public string Type { get; set; } = "Blur";
    public string Label { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public double Start { get; set; } = 0.0;
    public double End { get; set; } = 10.0;

    // Tọa độ chuẩn hóa [0..1] trên khung hình Canvas đầu ra
    public double X { get; set; } = 0.12;
    public double Y { get; set; } = 0.78;
    public double W { get; set; } = 0.76;
    public double H { get; set; } = 0.14;

    public double Opacity { get; set; } = 1.0;
    public string FillColorHex { get; set; } = "#121216";
    public int BlurStrength { get; set; } = 14;
    /// <summary>Làm mềm 4 mép khung mờ để hòa quyện tự nhiên vào cảnh phim, không để lại vệt cắt vuông.</summary>
    public bool FeatherEdges { get; set; } = true;
    /// <summary>Chỉ bật lớp che mờ đúng vào những giây có câu phụ đề / lời thoại xuất hiện.</summary>
    public bool SyncWithSubtitlesOnly { get; set; } = false;
    public string ImagePath { get; set; } = string.Empty;
    public bool LockAspect { get; set; } = true;
    public double NativeAspect { get; set; } = 1.0;

    // Thuộc tính riêng cho Lớp phủ Chữ Tiêu đề / Tên kênh (Type == "Text")
    public string TextContent { get; set; } = "Tiêu đề video";
    public string TextColorHex { get; set; } = "#F5D06B";
    public string TextFontFamily { get; set; } = "Segoe UI";
    public double TextFontSize { get; set; } = 26.0;
    public bool TextBold { get; set; } = true;
    public double BackgroundOpacity { get; set; } = 0.72;

    [JsonIgnore]
    public double Duration => Math.Max(0.1, End - Start);

    public VideoOverlayItem Clone() => new()
    {
        Id = Id,
        Type = Type,
        Label = Label,
        IsEnabled = IsEnabled,
        Start = Start,
        End = End,
        X = X,
        Y = Y,
        W = W,
        H = H,
        Opacity = Opacity,
        FillColorHex = FillColorHex,
        BlurStrength = BlurStrength,
        FeatherEdges = FeatherEdges,
        SyncWithSubtitlesOnly = SyncWithSubtitlesOnly,
        ImagePath = ImagePath,
        LockAspect = LockAspect,
        NativeAspect = NativeAspect,
        TextContent = TextContent,
        TextColorHex = TextColorHex,
        TextFontFamily = TextFontFamily,
        TextFontSize = TextFontSize,
        TextBold = TextBold,
        BackgroundOpacity = BackgroundOpacity
    };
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

public class SoundEffectCueItem
{
    public int Id { get; set; }
    public string SfxKey { get; set; } = "whoosh";
    public string Label { get; set; } = "Whoosh chuyển cảnh";
    public double TimelineStart { get; set; }
    public double Volume { get; set; } = 0.70;
    public string FilePath { get; set; } = string.Empty;
}
