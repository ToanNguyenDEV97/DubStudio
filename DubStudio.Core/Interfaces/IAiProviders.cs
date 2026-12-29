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
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null,
        string targetLang = "vi");

    Task<string> AnalyzeContextFromKeyframesAsync(
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string targetLang = "vi")
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Phân tích toàn bộ kịch bản văn bản (kết hợp khung hình nếu bật) để lập Hồ sơ cốt truyện, thể loại, tên riêng &amp; quy tắc xưng hô.
    /// Hoạt động hiệu quả cả với các model thuần văn bản (DeepSeek, Groq Qwen, OpenRouter, Ollama, Gemini tắt gửi ảnh).
    /// </summary>
    Task<string> AnalyzeStoryBibleAsync(
        IReadOnlyList<SegmentItem> allSegments,
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string targetLang = "vi")
        => AnalyzeContextFromKeyframesAsync(keyframePaths, userContextNote, progress, ct, targetLang);

    Task<Dictionary<int, string>> ShortenOverflowSegmentsAsync(
        IReadOnlyList<SegmentItem> overflowSegments,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string targetLang = "vi")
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

    Task SynthesizeToFileAsync(
        string text,
        string voiceId,
        string outputAudioPath,
        double speedMultiplier,
        CancellationToken ct = default)
        => SynthesizeToFileAsync(text, voiceId, outputAudioPath, ct);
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
