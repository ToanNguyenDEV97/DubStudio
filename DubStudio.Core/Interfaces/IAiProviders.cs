using DubStudio.Core.Models;

namespace DubStudio.Core.Interfaces;

public record VoiceOption(string Id, string DisplayName, string Gender);

public record TranscriptionResult(string DetectedLanguage, List<SegmentItem> Segments);

public record SeparatedAudioResult(string? VocalsPath, string? BgmPath);

/// <summary>
/// Interface nhận diện giọng nói (ASR) - dễ mở rộng sang Whisper API, Faster-Whisper Server...
/// </summary>
public interface IAudioTranscriber
{
    string ProviderName { get; }
    Task<TranscriptionResult> TranscribeAsync(
        string wav16kPath,
        string? language,
        IProgress<string>? progress = null,
        CancellationToken ct = default);
}

/// <summary>
/// Interface dịch ngữ cảnh đa phương thức - dễ mở rộng sang OpenAI, Claude, Ollama Local...
/// </summary>
public interface IContextTranslator
{
    string ProviderName { get; }

    Task<Dictionary<int, string>> TranslateSegmentsAsync(
        IReadOnlyList<SegmentItem> segments,
        IReadOnlyList<string> keyframePaths,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null);

    Task<string> AnalyzeContextFromKeyframesAsync(
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    Task<Dictionary<int, string>> ShortenOverflowSegmentsAsync(
        IReadOnlyList<SegmentItem> overflowSegments,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
        => Task.FromResult(new Dictionary<int, string>());
}

/// <summary>
/// Interface tạo giọng đọc (TTS) - dễ cắm Edge-TTS, Fish Speech, F5-TTS, ElevenLabs...
/// </summary>
public interface ITtsProvider
{
    string ProviderName { get; }
    IReadOnlyList<VoiceOption> GetAvailableVoices();
    Task SynthesizeToFileAsync(
        string text,
        string voiceId,
        string outputAudioPath,
        CancellationToken ct = default);
}

/// <summary>
/// Interface tách giọng & nhạc nền - Giai đoạn 1 dùng Ducking, sau mở rộng Demucs/UVR.
/// </summary>
public interface IAudioSeparator
{
    string ProviderName { get; }
    Task<SeparatedAudioResult> SeparateAsync(
        string inputAudioPath,
        string outputDir,
        IProgress<string>? progress = null,
        CancellationToken ct = default);
}
