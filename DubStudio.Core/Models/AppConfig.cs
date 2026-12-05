namespace DubStudio.Core.Models;

public class AppConfig
{
    // --- Cấu hình Dịch thuật (LLM) ---
    /// <summary>Gemini | OpenAiCompatible</summary>
    public string TranslatorProviderType { get; set; } = "Gemini";

    /// <summary>Bật để gửi 5 khung hình video giúp AI nhận diện bối cảnh &amp; giới tính nhân vật.</summary>
    public bool SendKeyframesForContext { get; set; } = true;

    /// <summary>Số lần tự động thử lại khi dính giới hạn tốc độ API (HTTP 429 / 503).</summary>
    public int MaxRetryCount { get; set; } = 3;

    // Gemini API
    public string GeminiApiKey { get; set; } = string.Empty;
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";

    // OpenAI-Compatible API (OpenAI, DeepSeek, Groq, OpenRouter, Ollama Local...)
    public string OpenAiBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string OpenAiApiKey { get; set; } = string.Empty;
    public string OpenAiModel { get; set; } = "gpt-4o-mini";

    // --- Cấu hình Nhận dạng giọng nói (ASR) ---
    /// <summary>Base | Small | Medium</summary>
    public string WhisperModel { get; set; } = "Small";

    // --- Cấu hình Tạo giọng đọc (TTS) ---
    /// <summary>EdgeCli | LocalHttp</summary>
    public string TtsProviderType { get; set; } = "EdgeCli";
    public string LocalTtsEndpoint { get; set; } = "http://127.0.0.1:8000/v1/audio/speech";
    public string LocalTtsApiKey { get; set; } = string.Empty;

    // --- Công cụ Media ---
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
}