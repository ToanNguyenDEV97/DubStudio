using System.Net.Http;

namespace DubStudio.Engines.Providers;

public static class VocalSeparatorModelManager
{
    public const string FileName = "Kim_Vocal_2.onnx";

    private static readonly string[] DownloadUrls =
    {
        "https://huggingface.co/Derur/UVR-models/resolve/main/Kim_Vocal_2.onnx",
        "https://huggingface.co/Blane187/all_public_uvr_models/resolve/main/Kim_Vocal_2.onnx"
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };

    static VocalSeparatorModelManager()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("DubStudio/1.0");
    }

    public static string GetModelPath(string modelsDir) => Path.Combine(modelsDir, FileName);

    public static bool IsInstalled(string modelsDir)
    {
        var path = GetModelPath(modelsDir);
        return File.Exists(path) && new FileInfo(path).Length > 50 * 1024 * 1024;
    }

    public static long GetInstalledSizeBytes(string modelsDir)
    {
        var path = GetModelPath(modelsDir);
        return File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    public static void DeleteModel(string modelsDir)
    {
        var path = GetModelPath(modelsDir);
        if (File.Exists(path))
            File.Delete(path);
    }

    public static async Task DownloadAsync(
        string modelsDir,
        IProgress<(double Percent, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(modelsDir);
        var destPath = GetModelPath(modelsDir);
        var partPath = destPath + ".part";
        Exception? lastErr = null;

        foreach (var url in DownloadUrls)
        {
            try
            {
                progress?.Report((1, "Đang kết nối tải Kim_Vocal_2.onnx (~67 MB)..."));
                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                long total = resp.Content.Headers.ContentLength ?? 66_800_000L;
                await using (var net = await resp.Content.ReadAsStreamAsync(ct))
                await using (var fs = File.Create(partPath))
                {
                    var buffer = new byte[81920];
                    long readTotal = 0;
                    int read;
                    while ((read = await net.ReadAsync(buffer, ct)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                        readTotal += read;
                        double pct = Math.Clamp(readTotal * 100.0 / total, 0, 99.5);
                        progress?.Report((pct, $"Đang tải Kim_Vocal_2.onnx · {pct:0.0}% ({readTotal / 1048576.0:0.1} MB)"));
                    }
                }

                File.Move(partPath, destPath, overwrite: true);
                progress?.Report((100, "Đã tải xong mô hình tách nhạc nền Kim_Vocal_2.onnx."));
                return;
            }
            catch (OperationCanceledException)
            {
                if (File.Exists(partPath)) File.Delete(partPath);
                throw;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                if (File.Exists(partPath)) File.Delete(partPath);
            }
        }

        throw lastErr ?? new InvalidOperationException("Không thể tải Kim_Vocal_2.onnx.");
    }
}