using System.Net.Http;

namespace DubStudio.Core.Services;

public record WhisperModelInfo(
    string Key,
    string DisplayName,
    string FileName,
    string Description,
    string EstimatedSize,
    string DownloadUrl);

public record ModelDownloadProgress(
    double Percent,
    long DownloadedBytes,
    long TotalBytes,
    string StatusText);

public static class WhisperModelManager
{
    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromMinutes(30)
    };

    public static readonly IReadOnlyList<WhisperModelInfo> Catalog = new List<WhisperModelInfo>
    {
        new(
            Key: "Base",
            DisplayName: "Whisper Base (Nhẹ · Tốc độ nhanh)",
            FileName: "ggml-base.bin",
            Description: "Phù hợp máy RAM 8 GB, không GPU; nhận dạng nhanh video tiếng Anh/Việt rõ tiếng.",
            EstimatedSize: "~148 MB",
            DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin"),
        new(
            Key: "Small",
            DisplayName: "Whisper Small (Cân bằng)",
            FileName: "ggml-small.bin",
            Description: "Độ chính xác tốt cho phim, review đa ngôn ngữ (Trung, Anh, Nhật, Hàn, Việt).",
            EstimatedSize: "~488 MB",
            DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin"),
        new(
            Key: "LargeV3Turbo",
            DisplayName: "Whisper Large-v3-Turbo Q5 (Khuyên dùng · Nhanh & Rất chuẩn)",
            FileName: "ggml-large-v3-turbo-q5_0.bin",
            Description: "Tốc độ tiệm cận bản Small nhưng nhận dạng tiếng Trung, Anh, Nhật và tên riêng vượt trội hơn cả bản Medium.",
            EstimatedSize: "~574 MB",
            DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q5_0.bin"),
        new(
            Key: "Medium",
            DisplayName: "Whisper Medium (Chính xác cao · Nặng)",
            FileName: "ggml-medium.bin",
            Description: "Dành cho máy có GPU NVIDIA hoặc CPU mạnh, giảm sai sót tên riêng và tạp âm.",
            EstimatedSize: "~1.53 GB",
            DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-medium.bin")
    };

    public static WhisperModelInfo GetByKey(string? key)
    {
        var normalized = (key ?? "Small").Trim();
        return Catalog.FirstOrDefault(m =>
                   string.Equals(m.Key, normalized, StringComparison.OrdinalIgnoreCase))
               ?? Catalog[1]; // mặc định Small
    }

    public static string GetDefaultModelsDirectory()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DubStudio",
            "models");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetModelPath(WhisperModelInfo model, string? modelsDir = null)
    {
        var dir = string.IsNullOrWhiteSpace(modelsDir) ? GetDefaultModelsDirectory() : modelsDir;
        return Path.Combine(dir, model.FileName);
    }

    public static bool IsModelInstalled(WhisperModelInfo model, string? modelsDir = null)
    {
        var path = GetModelPath(model, modelsDir);
        return File.Exists(path) && new FileInfo(path).Length > 1_000_000;
    }

    public static long GetInstalledSizeBytes(WhisperModelInfo model, string? modelsDir = null)
    {
        var path = GetModelPath(model, modelsDir);
        return File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    public static async Task<string> DownloadModelAsync(
        WhisperModelInfo model,
        string? modelsDir = null,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var targetDir = string.IsNullOrWhiteSpace(modelsDir) ? GetDefaultModelsDirectory() : modelsDir;
        Directory.CreateDirectory(targetDir);

        var finalPath = Path.Combine(targetDir, model.FileName);
        var tempPath = finalPath + ".downloading";

        try
        {
            progress?.Report(new ModelDownloadProgress(0, 0, 0, $"Đang kết nối tải {model.DisplayName}..."));

            using var response = await SharedHttp.GetAsync(
                model.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct);
            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? -1;
            long downloaded = 0;

            await using (var netStream = await response.Content.ReadAsStreamAsync(ct))
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                int bytesRead;
                var lastReport = DateTime.UtcNow;

                while ((bytesRead = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                    downloaded += bytesRead;

                    var now = DateTime.UtcNow;
                    if ((now - lastReport).TotalMilliseconds >= 120 || (totalBytes > 0 && downloaded == totalBytes))
                    {
                        lastReport = now;
                        double pct = totalBytes > 0 ? Math.Clamp(downloaded * 100.0 / totalBytes, 0, 100) : 0;
                        string status = totalBytes > 0
                            ? $"Đang tải {model.FileName}: {WorkspaceStorageService.FormatBytes(downloaded)} / {WorkspaceStorageService.FormatBytes(totalBytes)} ({pct:0.0}%)"
                            : $"Đang tải {model.FileName}: {WorkspaceStorageService.FormatBytes(downloaded)}";
                        progress?.Report(new ModelDownloadProgress(pct, downloaded, totalBytes, status));
                    }
                }
            }

            File.Move(tempPath, finalPath, overwrite: true);
            progress?.Report(new ModelDownloadProgress(100, downloaded, downloaded, $"Đã tải xong {model.FileName}."));
            return finalPath;
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }

    public static bool DeleteModel(WhisperModelInfo model, string? modelsDir = null)
    {
        var path = GetModelPath(model, modelsDir);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }
}