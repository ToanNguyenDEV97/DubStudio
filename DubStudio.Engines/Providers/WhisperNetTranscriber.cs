using System.Diagnostics;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using Whisper.net;

namespace DubStudio.Engines.Providers;

public class WhisperNetTranscriber : IAudioTranscriber
{
    private static readonly SemaphoreSlim FactoryLock = new(1, 1);
    private static WhisperFactory? _cachedFactory;
    private static string? _cachedModelPath;

    private readonly WorkspaceService _workspaceService;
    private readonly string _modelSizeName;

    public string ProviderName => $"Whisper.net Local ({WhisperModelManager.GetByKey(_modelSizeName).Key})";

    public WhisperNetTranscriber(WorkspaceService workspaceService, string modelSizeName = "Small")
    {
        _workspaceService = workspaceService;
        _modelSizeName = modelSizeName;
    }

    /// <summary>
    /// Nạp sẵn model vào RAM chạy ngầm (gọi khi mở video để tới lúc bấm Bước 1 là chạy ngay).
    /// </summary>
    public static async Task WarmUpAsync(string modelsDir, string modelSizeName, CancellationToken ct = default)
    {
        var modelInfo = WhisperModelManager.GetByKey(modelSizeName);
        if (!WhisperModelManager.IsModelInstalled(modelInfo, modelsDir))
            return;

        var modelPath = WhisperModelManager.GetModelPath(modelInfo, modelsDir);
        await GetOrLoadFactoryAsync(modelPath, progress: null, ct);
    }

    /// <summary>
    /// Giải phóng bộ nhớ native của Whisper khi tắt ứng dụng.
    /// </summary>
    public static void ReleaseCachedModel()
    {
        FactoryLock.Wait();
        try
        {
            _cachedFactory?.Dispose();
            _cachedFactory = null;
            _cachedModelPath = null;
        }
        finally
        {
            FactoryLock.Release();
        }
    }

    private static async Task<WhisperFactory> GetOrLoadFactoryAsync(
        string modelPath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        await FactoryLock.WaitAsync(ct);
        try
        {
            if (_cachedFactory != null &&
                string.Equals(_cachedModelPath, modelPath, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedFactory;
            }

            _cachedFactory?.Dispose();
            _cachedFactory = null;
            _cachedModelPath = null;

            var sw = Stopwatch.StartNew();
            progress?.Report($"Đang nạp {Path.GetFileName(modelPath)} vào RAM (lần đầu)...");

            var factory = await Task.Run(() =>
                WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions
                {
                    UseGpu = true
                }), ct);

            sw.Stop();
            _cachedFactory = factory;
            _cachedModelPath = modelPath;
            progress?.Report($"Đã nạp model vào RAM ({sw.Elapsed.TotalSeconds:0.1}s) · Đang xử lý đoạn âm thanh đầu tiên...");
            return factory;
        }
        finally
        {
            FactoryLock.Release();
        }
    }

    private async Task<string> EnsureModelDownloadedAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var modelInfo = WhisperModelManager.GetByKey(_modelSizeName);
        var modelPath = WhisperModelManager.GetModelPath(modelInfo, _workspaceService.ModelsDir);

        if (WhisperModelManager.IsModelInstalled(modelInfo, _workspaceService.ModelsDir))
            return modelPath;

        progress?.Report($"Chưa có {modelInfo.FileName}, đang tự động tải {modelInfo.DisplayName} ({modelInfo.EstimatedSize})...");

        var dlProgress = new Progress<ModelDownloadProgress>(p =>
        {
            if (!string.IsNullOrWhiteSpace(p.StatusText))
                progress?.Report(p.StatusText);
        });

        return await WhisperModelManager.DownloadModelAsync(
            modelInfo,
            _workspaceService.ModelsDir,
            dlProgress,
            ct);
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        string wav16kPath,
        string? language,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var modelPath = await EnsureModelDownloadedAsync(progress, ct);
        var whisperFactory = await GetOrLoadFactoryAsync(modelPath, progress, ct);

        var langCode = string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();
        // Chừa lại 1 luồng cho giao diện WPF không bị khựng khi CPU chạy hết công suất
        int threads = Math.Clamp(Environment.ProcessorCount - 1, 2, 12);

        progress?.Report($"Đang chạy nhận diện lời thoại ({threads} luồng)...");

        using var processor = whisperFactory.CreateBuilder()
            .WithLanguage(langCode)
            .WithThreads(threads)
            .WithNoContext()
            .Build();

        var rawSegments = new List<SegmentItem>();
        string detectedLang = langCode;
        int id = 1;

        await using (var fileStream = File.OpenRead(wav16kPath))
        {
            await foreach (var result in processor.ProcessAsync(fileStream, ct))
            {
                var text = result.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text)) continue;

                if (!string.IsNullOrWhiteSpace(result.Language))
                    detectedLang = result.Language;

                rawSegments.Add(new SegmentItem
                {
                    Id = id++,
                    Start = Math.Round(result.Start.TotalSeconds, 3),
                    End = Math.Round(result.End.TotalSeconds, 3),
                    OriginalText = text,
                    Status = "pending"
                });

                progress?.Report($"Đang tách thoại: {rawSegments.Count} đoạn ({result.End:mm\\:ss})...");
            }
        }

        var (cleanSegments, removedHallucinations) = WhisperAntiHallucinationFilter.FilterSegments(rawSegments, wav16kPath);
        if (removedHallucinations > 0)
            progress?.Report($"Đã tự động lọc bỏ {removedHallucinations} đoạn ảo giác / khoảng lặng nhạc nền.");

        return new TranscriptionResult(detectedLang, cleanSegments);
    }
}