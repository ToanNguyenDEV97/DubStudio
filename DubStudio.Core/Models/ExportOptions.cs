namespace DubStudio.Core.Models;

public class ExportOptions
{
    public string OutputFileName { get; set; } = "output";
    public string OutputDirectory { get; set; } = string.Empty;
    public string ContainerFormat { get; set; } = "mp4"; // mp4, mov, mkv

    /// <summary>
    /// 0 = Giữ nguyên gốc; 480, 720, 1080, 1440, 2160 (tính theo cạnh ngắn để giữ đúng cả video ngang 16:9 lẫn dọc 9:16)
    /// </summary>
    public int TargetResolution { get; set; } = 0;

    /// <summary>
    /// 0 = Giữ nguyên FPS gốc; hoặc 24, 25, 30, 50, 60
    /// </summary>
    public int TargetFps { get; set; } = 0;

    /// <summary>
    /// libx264, libx265, h264_nvenc, h264_qsv, h264_amf
    /// </summary>
    public string VideoCodec { get; set; } = "libx264";

    /// <summary>
    /// CRF / CQ mục tiêu: 17 (Rất cao), 20 (Khuyên dùng), 23 (Cân bằng), 26 (Nhẹ dung lượng)
    /// </summary>
    public int CrfQuality { get; set; } = 20;

    /// <summary>
    /// ultrafast, fast, medium, slow
    /// </summary>
    public string EncodePreset { get; set; } = "fast";

    public int AudioBitrateKbps { get; set; } = 192;
    public int AudioSampleRate { get; set; } = 44100;

    public double OrigVolume { get; set; } = 0.20;
    public double DubVolume { get; set; } = 1.0;

    public bool BurnSubtitles { get; set; } = true;
    public bool ExportSrt { get; set; } = true;
    public bool ApplyBlurBox { get; set; } = true;
    public bool ApplyCrop { get; set; } = true;
    public bool OpenFolderAfterExport { get; set; } = true;

    public string GetFullVideoPath()
    {
        var ext = string.IsNullOrWhiteSpace(ContainerFormat) ? "mp4" : ContainerFormat.TrimStart('.').ToLowerInvariant();
        var safeName = SanitizeFileName(OutputFileName);
        return Path.Combine(OutputDirectory, $"{safeName}.{ext}");
    }

    public string GetFullSrtPath()
    {
        var safeName = SanitizeFileName(OutputFileName);
        return Path.Combine(OutputDirectory, $"{safeName}.srt");
    }

    private static string SanitizeFileName(string? raw)
    {
        var name = string.IsNullOrWhiteSpace(raw) ? "dubstudio_export" : raw.Trim();
        foreach (var ch in Path.GetInvalidFileNameChars())
            name = name.Replace(ch, '_');
        return name;
    }
}