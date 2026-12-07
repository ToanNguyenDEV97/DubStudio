using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public static class HardwareInfoService
{
    private static HardwareProfile? _cached;

    public static HardwareProfile Detect(bool forceRefresh = false)
    {
        if (!forceRefresh && _cached != null)
            return _cached;

        int cores = Math.Max(1, Environment.ProcessorCount);
        int ramGb = DetectTotalRamGb();
        string cpuName = DetectCpuShortName();
        var (hasNvidia, gpuName, vramGb) = DetectNvidiaGpu();

        var (tier, concurrency) = ComputeRecommendation(hasNvidia, vramGb, cores, ramGb);

        _cached = new HardwareProfile
        {
            CpuName = cpuName,
            LogicalCores = cores,
            TotalRamGb = ramGb,
            HasNvidiaGpu = hasNvidia,
            GpuName = gpuName,
            GpuVramGb = vramGb,
            RecommendedTier = tier,
            RecommendedTtsConcurrency = concurrency
        };

        return _cached;
    }

    private static (string Tier, int Concurrency) ComputeRecommendation(
        bool hasNvidia, int vramGb, int cores, int ramGb)
    {
        // Giới hạn tối đa 5 luồng cho Edge-TTS để tránh bị Microsoft siết kết nối WebSocket đồng thời
        if (hasNvidia && (vramGb >= 6 || ramGb >= 16) && cores >= 8)
            return ("Cao", 5);

        if ((hasNvidia || cores >= 8) && ramGb >= 16)
            return ("Cân bằng", 4);

        if (cores >= 6 && ramGb >= 8)
            return ("Nhẹ", 3);

        return ("Nhẹ", 2);
    }

    private static int DetectTotalRamGb()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref status) && status.ullTotalPhys > 0)
                    return Math.Max(1, (int)Math.Round(status.ullTotalPhys / (1024d * 1024 * 1024)));
            }
        }
        catch { /* fallback về GC */ }

        long bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return Math.Max(1, (int)Math.Round(bytes / (1024d * 1024 * 1024)));
    }

    private static string DetectCpuShortName()
    {
        var raw = RunProcessOutput("reg", @"query ""HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0"" /v ProcessorNameString", 2000);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var match = Regex.Match(raw, @"REG_SZ\s+(.+)$", RegexOptions.Multiline);
            if (match.Success)
                return ShortenCpuName(match.Groups[1].Value.Trim());
        }

        return $"CPU {Environment.ProcessorCount} luồng";
    }

    private static string ShortenCpuName(string fullName)
    {
        // Rút gọn "Intel(R) Core(TM) i5-8500 CPU @ 3.00GHz" -> "i5-8500" hoặc "Ryzen 5 5600H"
        var intel = Regex.Match(fullName, @"\b(i[3579]-\w+|Ultra\s+[579]\s+\w+|Xeon\s+\S+)", RegexOptions.IgnoreCase);
        if (intel.Success) return intel.Value.Trim();

        var amd = Regex.Match(fullName, @"\b(Ryzen\s+[3579]\s+\w+)", RegexOptions.IgnoreCase);
        if (amd.Success) return amd.Value.Trim();

        var cleaned = Regex.Replace(fullName, @"\(R\)|\(TM\)|CPU|@.*$", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ");
        return cleaned.Length > 26 ? cleaned[..26].Trim() : cleaned;
    }

    private static (bool HasNvidia, string Name, int VramGb) DetectNvidiaGpu()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe"),
            "nvidia-smi"
        };

        foreach (var exe in candidates)
        {
            if (exe != "nvidia-smi" && !File.Exists(exe))
                continue;

            var output = RunProcessOutput(exe, "--query-gpu=name,memory.total --format=csv,noheader,nounits", 2500);
            if (string.IsNullOrWhiteSpace(output))
                continue;

            var firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstLine))
                continue;

            var parts = firstLine.Split(',');
            var gpuName = parts[0].Trim()
                .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
                .Replace("NVIDIA ", "", StringComparison.OrdinalIgnoreCase);

            int vramGb = 0;
            if (parts.Length >= 2 && double.TryParse(parts[1].Trim(), out var vramMb))
                vramGb = Math.Max(1, (int)Math.Round(vramMb / 1024d));

            return (true, gpuName, vramGb);
        }

        return (false, "Không có GPU NVIDIA", 0);
    }

    private static string? RunProcessOutput(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            if (!proc.Start()) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            return proc.ExitCode == 0 ? stdout : null;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
}