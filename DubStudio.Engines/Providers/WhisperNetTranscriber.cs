using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using Whisper.net;

namespace DubStudio.Engines.Providers;

public class WhisperNetTranscriber : IAudioTranscriber
{
    private readonly WorkspaceService _workspaceService;
    private readonly string _modelSizeName;

    public string ProviderName => $"Whisper.net Local ({WhisperModelManager.GetByKey(_modelSizeName).Key})";

    public WhisperNetTranscriber(WorkspaceService workspaceService, string modelSizeName = "Small")
    {
        _workspaceService = workspaceService;
        _modelSizeName = modelSizeName;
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
        var modelInfo = WhisperModelManager.GetByKey(_modelSizeName);
        var modelPath = await EnsureModelDownloadedAsync(progress, ct);

        progress?.Report($"Đang nạp {modelInfo.DisplayName} và nhận diện lời thoại...");
        using var whisperFactory = WhisperFactory.FromPath(modelPath);
        var langCode = string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();

        using var processor = whisperFactory.CreateBuilder()
            .WithLanguage(langCode)
            .Build();

        var segments = new List<SegmentItem>();
        string detectedLang = langCode;
        int id = 1;

        await using var fileStream = File.OpenRead(wav16kPath);
        await foreach (var result in processor.ProcessAsync(fileStream, ct))
        {
            var text = result.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (!string.IsNullOrWhiteSpace(result.Language))
                detectedLang = result.Language;

            segments.Add(new SegmentItem
            {
                Id = id++,
                Start = Math.Round(result.Start.TotalSeconds, 3),
                End = Math.Round(result.End.TotalSeconds, 3),
                OriginalText = text,
                Status = "pending"
            });

            progress?.Report($"Đang tách thoại: {segments.Count} đoạn ({result.End:mm\\:ss})...");
        }

        // Việc gộp câu ngắn đã chuyển sang DubbingPipeline (SubtitleMerger) để tôn trọng ô tích 'Gộp câu' trên UI
        return new TranscriptionResult(detectedLang, segments);
    }
}