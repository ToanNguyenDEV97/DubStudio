namespace DubStudio.Core.Models;

public class HardwareProfile
{
    public string CpuName { get; set; } = "CPU không xác định";
    public int LogicalCores { get; set; } = Environment.ProcessorCount;
    public int TotalRamGb { get; set; }
    public bool HasNvidiaGpu { get; set; }
    public string GpuName { get; set; } = "Không có GPU NVIDIA";
    public int GpuVramGb { get; set; }

    /// <summary>Nhẹ | Cân bằng | Cao</summary>
    public string RecommendedTier { get; set; } = "Nhẹ";

    /// <summary>Số câu tạo giọng song song khuyên dùng (1..6).</summary>
    public int RecommendedTtsConcurrency { get; set; } = 3;

    public string CpuBadge => $"{CpuName} · {LogicalCores} luồng";
    public string RamBadge => $"{TotalRamGb} GB RAM";
    public string GpuBadge => HasNvidiaGpu
        ? (GpuVramGb > 0 ? $"{GpuName} ({GpuVramGb} GB)" : GpuName)
        : "Không có GPU NVIDIA";
}