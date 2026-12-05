using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using Whisper.net;
using Whisper.net.Ggml;

namespace DubStudio.Engines.Providers;

public class WhisperNetTranscriber : IAudioTranscriber
{
    private readonly WorkspaceService _workspaceService;
    private readonly string _modelSizeName;

    public string ProviderName => $"Whisper.net Local ({_modelSizeName})";

    public WhisperNetTranscriber(WorkspaceService workspaceService, string modelSizeName = "Small")
    {
        _workspaceService = workspaceService;
        _modelSizeName = modelSizeName;
    }

    private static GgmlType ParseModelType(string name) => name.ToLowerInvariant() switch
    {
        "base" => GgmlType.Base,
        "medium" => GgmlType.Medium,
        _ => GgmlType.Small
    };

    private async Task<string> EnsureModelDownloadedAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var ggmlType = ParseModelType(_modelSizeName);
        var modelPath = Path.Combine(_workspaceService.ModelsDir, $"ggml-{ggmlType.ToString().ToLowerInvariant()}.bin");

        if (File.Exists(modelPath))
            return modelPath;

        progress?.Report($"Lần đầu sử dụng: đang tải model Whisper {ggmlType} (vài trăm MB)...");
        var tempPath = modelPath + ".downloading";

        await using (var modelStream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(ggmlType, cancellationToken: ct))
        await using (var fileWriter = File.OpenWrite(tempPath))
        {
            await modelStream.CopyToAsync(fileWriter, ct);
        }

        File.Move(tempPath, modelPath, overwrite: true);
        progress?.Report($"Đã tải xong model Whisper {ggmlType}.");
        return modelPath;
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        string wav16kPath,
        string? language,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var modelPath = await EnsureModelDownloadedAsync(progress, ct);

        progress?.Report("Đang nạp model Whisper và nhận diện lời thoại...");
        using var whisperFactory = WhisperFactory.FromPath(modelPath);
        var langCode = string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();

        using var processor = whisperFactory.CreateBuilder()
            .WithLanguage(langCode)
            .Build();

        var rawItems = new List<(double Start, double End, string Text)>();
        string detectedLang = langCode;

        await using var fileStream = File.OpenRead(wav16kPath);
        await foreach (var result in processor.ProcessAsync(fileStream, ct))
        {
            var text = result.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (!string.IsNullOrWhiteSpace(result.Language))
                detectedLang = result.Language;

            rawItems.Add((result.Start.TotalSeconds, result.End.TotalSeconds, text));
            progress?.Report($"Đang tách thoại: {rawItems.Count} đoạn ({result.End:mm\\:ss})...");
        }

        var merged = MergeShortSegments(rawItems);
        return new TranscriptionResult(detectedLang, merged);
    }

    private static List<SegmentItem> MergeShortSegments(
        List<(double Start, double End, string Text)> rawItems,
        double maxGap = 0.45,
        double maxDuration = 7.5)
    {
        if (rawItems.Count == 0)
            return new List<SegmentItem>();

        var endPuncts = new[] { '.', '!', '?', '。', '！', '？' };
        var merged = new List<(double Start, double End, string Text)> { rawItems[0] };

        for (int i = 1; i < rawItems.Count; i++)
        {
            var curr = rawItems[i];
            var prev = merged[^1];

            var gap = curr.Start - prev.End;
            var newDur = curr.End - prev.Start;
            var prevEnded = prev.Text.Length > 0 && endPuncts.Contains(prev.Text[^1]);

            if (!prevEnded && gap <= maxGap && newDur <= maxDuration)
            {
                merged[^1] = (prev.Start, curr.End, $"{prev.Text} {curr.Text}".Trim());
            }
            else
            {
                merged.Add(curr);
            }
        }

        var segments = new List<SegmentItem>(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            segments.Add(new SegmentItem
            {
                Id = i + 1,
                Start = Math.Round(merged[i].Start, 3),
                End = Math.Round(merged[i].End, 3),
                OriginalText = merged[i].Text,
                Status = "pending"
            });
        }

        return segments;
    }
}
