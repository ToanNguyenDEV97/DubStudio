using System.Diagnostics;
using System.Globalization;
using System.Text;
using DubStudio.Core.Models;
using OpenCvSharp;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models;
using Sdcb.PaddleOCR.Models.Online;

namespace DubStudio.Engines.Providers;

public record OcrRegionConfig(
    double TopRatio = 0.72,      // Bắt đầu từ 72% chiều cao video
    double HeightRatio = 0.25,   // Cao 25% khung hình (vùng phụ đề dưới)
    double LeftRatio = 0.05,     // Lề trái 5%
    double WidthRatio = 0.90,    // Rộng 90%
    double Fps = 2.5,            // 2.5 khung/giây (mỗi 0.4s)
    string ModelLang = "ChineseV4"); // ChineseV4 đọc tốt cả Trung + Anh + số

public static class PaddleOcrSubtitleExtractor
{
    public static string GetOcrModelsDir(string modelsDir) =>
        Path.Combine(modelsDir, "paddleocr");

    public static bool IsModelInstalled(string modelsDir)
    {
        var dir = GetOcrModelsDir(modelsDir);
        return Directory.Exists(dir) &&
               Directory.EnumerateFiles(dir, "*.pdmodel", SearchOption.AllDirectories).Any();
    }

    public static long GetInstalledSizeBytes(string modelsDir)
    {
        var dir = GetOcrModelsDir(modelsDir);
        if (!Directory.Exists(dir)) return 0;
        return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Sum(f => new FileInfo(f).Length);
    }

    public static void DeleteModels(string modelsDir)
    {
        var dir = GetOcrModelsDir(modelsDir);
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    public static async Task<FullOcrModel> EnsureModelDownloadedAsync(
        string modelsDir,
        string modelLang = "ChineseV4",
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var dir = GetOcrModelsDir(modelsDir);
        Directory.CreateDirectory(dir);
        Settings.GlobalModelDirectory = dir;

        progress?.Report("Đang kiểm tra / tải mô hình PaddleOCR v4 (~18 MB)...");
        var onlineModel = modelLang.Equals("EnglishV4", StringComparison.OrdinalIgnoreCase)
            ? OnlineFullModels.EnglishV4
            : OnlineFullModels.ChineseV4;

        var model = await onlineModel.DownloadAsync(ct);
        progress?.Report("Mô hình PaddleOCR v4 đã sẵn sàng.");
        return model;
    }

    public static async Task<List<SegmentItem>> ExtractFromVideoAsync(
        string videoPath,
        string workspaceDir,
        string modelsDir,
        string? ffmpegPath = null,
        OcrRegionConfig? region = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(videoPath))
            throw new FileNotFoundException("Không tìm thấy file video để quét OCR.", videoPath);

        region ??= new OcrRegionConfig();
        var model = await EnsureModelDownloadedAsync(modelsDir, region.ModelLang, progress, ct);

        var tempFramesDir = Path.Combine(workspaceDir, "ocr_frames");
        if (Directory.Exists(tempFramesDir))
            Directory.Delete(tempFramesDir, recursive: true);
        Directory.CreateDirectory(tempFramesDir);

        try
        {
            progress?.Report($"Đang trích khung hình vùng phụ đề ({region.Fps:0.0} fps) bằng FFmpeg...");
            await ExtractCroppedFramesAsync(videoPath, tempFramesDir, region, ResolveFfmpegPath(ffmpegPath), ct);

            var frameFiles = Directory.GetFiles(tempFramesDir, "frame_*.jpg")
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToArray();

            if (frameFiles.Length == 0)
                return new List<SegmentItem>();

            return await Task.Run(() => RunOcrOnFrames(frameFiles, model, region.Fps, progress, ct), ct);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempFramesDir))
                    Directory.Delete(tempFramesDir, recursive: true);
            }
            catch { }
        }
    }

    private static List<SegmentItem> RunOcrOnFrames(
        string[] frameFiles,
        FullOcrModel model,
        double fps,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        using var ocr = new PaddleOcrAll(model, PaddleDevice.Mkldnn())
        {
            AllowRotateDetection = false,
            Enable180Classification = false
        };

        var rawEntries = new List<(double TimeSec, string Text)>();
        Mat? prevGray = null;
        string lastText = string.Empty;
        double frameStep = 1.0 / Math.Max(0.5, fps);

        try
        {
            for (int i = 0; i < frameFiles.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                double timeSec = i * frameStep;

                using var color = Cv2.ImRead(frameFiles[i], ImreadModes.Color);
                if (color.Empty()) continue;

                using var gray = new Mat();
                Cv2.CvtColor(color, gray, ColorConversionCodes.BGR2GRAY);

                // So sánh độ lệch pixel với khung trước: giống nhau > 97% thì tái sử dụng chữ cũ, bỏ qua OCR
                if (prevGray != null && prevGray.Size() == gray.Size())
                {
                    using var diff = new Mat();
                    Cv2.Absdiff(prevGray, gray, diff);
                    double meanDiff = Cv2.Mean(diff).Val0;
                    if (meanDiff < 3.2)
                    {
                        if (!string.IsNullOrWhiteSpace(lastText))
                            rawEntries.Add((timeSec, lastText));
                        continue;
                    }
                }

                prevGray?.Dispose();
                prevGray = gray.Clone();

                var result = ocr.Run(color);
                var lines = result.Regions
                    .Where(r => r.Score >= 0.65f && !string.IsNullOrWhiteSpace(r.Text))
                    .OrderBy(r => r.Rect.Center.Y)
                    .Select(r => r.Text.Trim());

                lastText = string.Join(" ", lines).Trim();
                if (!string.IsNullOrWhiteSpace(lastText))
                    rawEntries.Add((timeSec, lastText));

                if (i % 10 == 0 || i == frameFiles.Length - 1)
                    progress?.Report($"Đang quét OCR phụ đề cứng: {i + 1}/{frameFiles.Length} khung ({(i + 1) * 100 / frameFiles.Length}%)...");
            }
        }
        finally
        {
            prevGray?.Dispose();
        }

        return ConsolidateOcrEntries(rawEntries, frameStep);
    }

    /// <summary>
    /// Gom các khung liên tiếp có cùng nội dung (chấp nhận sai khác nhẹ <= 20% do nhiễu khung hình) thành SegmentItem.
    /// </summary>
    private static List<SegmentItem> ConsolidateOcrEntries(
        List<(double TimeSec, string Text)> entries,
        double frameStep)
    {
        var segments = new List<SegmentItem>();
        if (entries.Count == 0) return segments;

        double curStart = entries[0].TimeSec;
        double curEnd = entries[0].TimeSec + frameStep;
        string curText = entries[0].Text;

        for (int i = 1; i < entries.Count; i++)
        {
            var (t, txt) = entries[i];
            bool closeInTime = (t - curEnd) <= frameStep * 1.6;
            bool similar = IsSimilarText(curText, txt);

            if (closeInTime && similar)
            {
                curEnd = t + frameStep;
                // Ưu tiên giữ bản đọc đầy đủ ký tự hơn
                if (txt.Length > curText.Length)
                    curText = txt;
            }
            else
            {
                if ((curEnd - curStart) >= 0.3)
                {
                    segments.Add(new SegmentItem
                    {
                        Id = segments.Count + 1,
                        Start = Math.Round(curStart, 3),
                        End = Math.Round(curEnd, 3),
                        OriginalText = curText,
                        Status = "pending"
                    });
                }

                curStart = t;
                curEnd = t + frameStep;
                curText = txt;
            }
        }

        if ((curEnd - curStart) >= 0.3 && !string.IsNullOrWhiteSpace(curText))
        {
            segments.Add(new SegmentItem
            {
                Id = segments.Count + 1,
                Start = Math.Round(curStart, 3),
                End = Math.Round(curEnd, 3),
                OriginalText = curText,
                Status = "pending"
            });
        }

        return segments;
    }

    private static bool IsSimilarText(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return true;
        int dist = LevenshteinDistance(a, b);
        return (1.0 - (double)dist / maxLen) >= 0.80;
    }

    private static int LevenshteinDistance(string s, string t)
    {
        int n = s.Length, m = t.Length;
        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = char.ToLowerInvariant(s[i - 1]) == char.ToLowerInvariant(t[j - 1]) ? 0 : 1;
                d[i, j] = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + cost);
            }
        }
        return d[n, m];
    }

    private static async Task ExtractCroppedFramesAsync(
        string videoPath,
        string outputDir,
        OcrRegionConfig region,
        string ffmpegExe,
        CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        string w = Math.Clamp(region.WidthRatio, 0.1, 1.0).ToString("0.###", inv);
        string h = Math.Clamp(region.HeightRatio, 0.08, 1.0).ToString("0.###", inv);
        string x = Math.Clamp(region.LeftRatio, 0.0, 0.9).ToString("0.###", inv);
        string y = Math.Clamp(region.TopRatio, 0.0, 0.92).ToString("0.###", inv);
        string fps = Math.Clamp(region.Fps, 0.5, 10.0).ToString("0.##", inv);

        string vf = $"fps={fps},crop=iw*{w}:ih*{h}:iw*{x}:ih*{y}";

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add(vf);
        psi.ArgumentList.Add("-q:v");
        psi.ArgumentList.Add("4");
        psi.ArgumentList.Add(Path.Combine(outputDir, "frame_%06d.jpg"));

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var err = await errTask;

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg trích khung hình OCR thất bại:\n{err}");
    }

    private static string ResolveFfmpegPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;

        var localData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DubStudio", "ffmpeg", "bin", "ffmpeg.exe");
        if (File.Exists(localData)) return localData;

        return "ffmpeg";
    }
}