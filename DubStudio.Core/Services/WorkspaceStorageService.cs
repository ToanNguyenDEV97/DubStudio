using System.Globalization;
using System.Text.Json;

namespace DubStudio.Core.Services;

public record StorageStats(long TotalBytes, int FileCount, int ProjectCount);

public record RecentProjectSummary(
    string ProjectId,
    string WorkspaceDir,
    string SourceVideoPath,
    string VideoFileName,
    int SegmentCount,
    long SizeBytes,
    DateTime LastModifiedUtc)
{
    public string SizeDisplay => WorkspaceStorageService.FormatBytes(SizeBytes);
    public string LastModifiedDisplay => LastModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
}

public static class WorkspaceStorageService
{
    public static StorageStats GetDirectoryStats(string? rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            return new StorageStats(0, 0, 0);

        long totalBytes = 0;
        int fileCount = 0;
        int projectCount = 0;

        try
        {
            foreach (var file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(file);
                    totalBytes += fi.Length;
                    fileCount++;
                    if (fi.Name.Equals("project.json", StringComparison.OrdinalIgnoreCase))
                        projectCount++;
                }
                catch { /* bỏ qua file đang bị khóa */ }
            }
        }
        catch { /* bỏ qua thư mục không có quyền truy cập */ }

        return new StorageStats(totalBytes, fileCount, projectCount);
    }

    public static List<RecentProjectSummary> GetRecentProjects(string workspacesDir, int maxCount = 12)
    {
        var results = new List<RecentProjectSummary>();
        if (string.IsNullOrWhiteSpace(workspacesDir) || !Directory.Exists(workspacesDir))
            return results;

        foreach (var dir in Directory.EnumerateDirectories(workspacesDir))
        {
            var projectJson = Path.Combine(dir, "project.json");
            if (!File.Exists(projectJson))
                continue;

            try
            {
                var fi = new FileInfo(projectJson);
                using var stream = File.OpenRead(projectJson);
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;

                string projectId = root.TryGetProperty("ProjectId", out var idProp)
                    ? idProp.GetString() ?? Path.GetFileName(dir)
                    : Path.GetFileName(dir);

                string sourceVideo = root.TryGetProperty("SourceVideo", out var vidProp)
                    ? vidProp.GetString() ?? string.Empty
                    : string.Empty;

                int segCount = root.TryGetProperty("Segments", out var segProp) && segProp.ValueKind == JsonValueKind.Array
                    ? segProp.GetArrayLength()
                    : 0;

                long sizeBytes = GetDirectoryStats(dir).TotalBytes;
                string fileName = string.IsNullOrWhiteSpace(sourceVideo)
                    ? projectId
                    : Path.GetFileName(sourceVideo);

                results.Add(new RecentProjectSummary(
                    projectId,
                    dir,
                    sourceVideo,
                    fileName,
                    segCount,
                    sizeBytes,
                    fi.LastWriteTimeUtc));
            }
            catch { /* bỏ qua project.json lỗi định dạng */ }
        }

        return results
            .OrderByDescending(p => p.LastModifiedUtc)
            .Take(maxCount)
            .ToList();
    }

    /// <summary>
    /// Dọn dẹp file tạm (filmstrip, keyframes, *.tmp, filter script).
    /// Nếu deleteOldProjects = true sẽ xóa luôn các thư mục dự án cũ, trừ dự án đang mở.
    /// </summary>
    public static (long FreedBytes, int RemovedItems) CleanupWorkspaceCache(
        string workspacesDir,
        string? activeWorkspaceDir = null,
        bool deleteOldProjects = false)
    {
        if (string.IsNullOrWhiteSpace(workspacesDir) || !Directory.Exists(workspacesDir))
            return (0, 0);

        long freedBytes = 0;
        int removedItems = 0;
        var normalizedActive = string.IsNullOrWhiteSpace(activeWorkspaceDir)
            ? null
            : Path.GetFullPath(activeWorkspaceDir).TrimEnd(Path.DirectorySeparatorChar);

        foreach (var projectDir in Directory.EnumerateDirectories(workspacesDir))
        {
            var fullDir = Path.GetFullPath(projectDir).TrimEnd(Path.DirectorySeparatorChar);
            bool isActive = normalizedActive != null &&
                            string.Equals(fullDir, normalizedActive, StringComparison.OrdinalIgnoreCase);

            if (deleteOldProjects && !isActive)
            {
                var stats = GetDirectoryStats(fullDir);
                try
                {
                    Directory.Delete(fullDir, recursive: true);
                    freedBytes += stats.TotalBytes;
                    removedItems++;
                }
                catch { /* bỏ qua nếu file đang được phát */ }
                continue;
            }

            // Dọn các file tạm tái tạo được bên trong dự án
            foreach (var subName in new[] { "filmstrip", "keyframes" })
            {
                var subPath = Path.Combine(fullDir, subName);
                if (!Directory.Exists(subPath) || isActive) continue;

                var stats = GetDirectoryStats(subPath);
                try
                {
                    Directory.Delete(subPath, recursive: true);
                    freedBytes += stats.TotalBytes;
                    removedItems++;
                }
                catch { }
            }

            foreach (var pattern in new[] { "*.tmp", "build_dub_filter.txt" })
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(fullDir, pattern, SearchOption.AllDirectories))
                    {
                        try
                        {
                            long len = new FileInfo(file).Length;
                            File.Delete(file);
                            freedBytes += len;
                            removedItems++;
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        return (freedBytes, removedItems);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unitIdx = 0;
        while (value >= 1024 && unitIdx < units.Length - 1)
        {
            value /= 1024;
            unitIdx++;
        }
        return $"{value.ToString(unitIdx == 0 ? "0" : "0.##", CultureInfo.InvariantCulture)} {units[unitIdx]}";
    }
}