using System.Net.Http;

namespace DubStudio.Engines.Providers;

public static class SpeakerDiarizationModelManager
{
    public const string SegmentationFile = "pyannote-segmentation-3.0.int8.onnx";
    public const string EmbeddingFile = "3dspeaker_eres2net_base_16k.onnx";

    private const string SegmentationUrl =
        "https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/resolve/main/model.int8.onnx";

    private const string EmbeddingUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };

    static SpeakerDiarizationModelManager()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("DubStudio/1.0");
    }

    public static string GetDir(string modelsDir) => Path.Combine(modelsDir, "diarization");
    public static string GetSegmentationPath(string modelsDir) => Path.Combine(GetDir(modelsDir), SegmentationFile);
    public static string GetEmbeddingPath(string modelsDir) => Path.Combine(GetDir(modelsDir), EmbeddingFile);

    public static bool IsInstalled(string modelsDir)
    {
        var seg = GetSegmentationPath(modelsDir);
        var emb = GetEmbeddingPath(modelsDir);
        return File.Exists(seg) && new FileInfo(seg).Length > 500_000
            && File.Exists(emb) && new FileInfo(emb).Length > 10_000_000;
    }

    public static long GetInstalledSizeBytes(string modelsDir)
    {
        var dir = GetDir(modelsDir);
        if (!Directory.Exists(dir)) return 0;
        return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Sum(f => new FileInfo(f).Length);
    }

    public static void DeleteModels(string modelsDir)
    {
        var dir = GetDir(modelsDir);
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    public static async Task DownloadAsync(
        string modelsDir,
        IProgress<(double Percent, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(GetDir(modelsDir));

        await DownloadSingleAsync(
            SegmentationUrl,
            GetSegmentationPath(modelsDir),
            "Pyannote Segmentation 3.0",
            0, 15, progress, ct);

        await DownloadSingleAsync(
            EmbeddingUrl,
            GetEmbeddingPath(modelsDir),
            "3D-Speaker ERes2Net",
            15, 100, progress, ct);

        progress?.Report((100, "Đã tải xong bộ mô hình Phân biệt người nói (Sherpa-ONNX)."));
    }

    private static async Task DownloadSingleAsync(
        string url,
        string destPath,
        string label,
        double startPct,
        double endPct,
        IProgress<(double Percent, string Message)>? progress,
        CancellationToken ct)
    {
        var partPath = destPath + ".part";
        try
        {
            progress?.Report((startPct, $"Đang tải {label}..."));
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long total = resp.Content.Headers.ContentLength ?? -1;
            long downloaded = 0;

            await using (var net = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fs = File.Create(partPath))
            {
                var buf = new byte[81920];
                int read;
                while ((read = await net.ReadAsync(buf, ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read), ct);
                    downloaded += read;
                    if (total > 0)
                    {
                        double localRatio = Math.Clamp((double)downloaded / total, 0, 1);
                        double pct = startPct + (endPct - startPct) * localRatio;
                        progress?.Report((pct, $"Đang tải {label} · {localRatio * 100:0.0}%"));
                    }
                }
            }

            File.Move(partPath, destPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(partPath)) File.Delete(partPath);
            throw;
        }
    }
}