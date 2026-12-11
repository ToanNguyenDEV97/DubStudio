namespace DubStudio.Core.Models;

public class AppConfig
{
    public bool EnableSpeakerDiarization { get; set; } = false;
    public double OcrFrameRate { get; set; } = 2.5;
    public bool EnableVocalSeparation { get; set; } = false;
    // --- Cấu hình Dịch thuật (LLM) ---
    /// <summary>Gemini | OpenAiCompatible</summary>
    public string TranslatorProviderType { get; set; } = "Gemini";

    /// <summary>Bật để gửi 5 khung hình video giúp AI nhận diện bối cảnh &amp; giới tính nhân vật.</summary>
    public bool SendKeyframesForContext { get; set; } = true;

    /// <summary>Số vòng tự động thử lại khi toàn bộ key/model cùng gặp lỗi tạm thời (429 / 503).</summary>
    public int MaxRetryCount { get; set; } = 3;

    // Gemini API (hỗ trợ nhiều API Key, mỗi dòng 1 key)
    public string GeminiApiKey { get; set; } = string.Empty;
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public string GeminiFallbackModels { get; set; } = "gemini-2.5-flash-lite, gemini-2.0-flash";

    // OpenAI-Compatible API (hỗ trợ nhiều API Key, mỗi dòng 1 key)
    public string OpenAiBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string OpenAiApiKey { get; set; } = string.Empty;
    public string OpenAiModel { get; set; } = "gpt-4o-mini";
    public string OpenAiFallbackModels { get; set; } = string.Empty;

    // --- Cấu hình Nhận dạng giọng nói (ASR) ---
    /// <summary>Base | Small | Medium</summary>
    public string WhisperModel { get; set; } = "Small";

    // --- Cấu hình Tạo giọng đọc (TTS) ---
    /// <summary>EdgeCli | LocalHttp</summary>
    public string TtsProviderType { get; set; } = "EdgeCli";
    public string LocalTtsEndpoint { get; set; } = "http://127.0.0.1:8000/v1/audio/speech";
    public string LocalTtsApiKey { get; set; } = string.Empty;

    /// <summary>OpenAiCompatible | FishSpeech | VieNeuGradio | F5Tts</summary>
    public string LocalTtsProtocol { get; set; } = "OpenAiCompatible";

    /// <summary>Tên model TTS (vd: tts-1, fish-speech-1.5) hoặc tên API Gradio (vd: /predict).</summary>
    public string LocalTtsModel { get; set; } = "tts-1";

    /// <summary>Voice ID / Reference ID dùng cho OpenAI, Fish Speech hoặc VieNeu-TTS.</summary>
    public string LocalTtsVoice { get; set; } = "alloy";

    /// <summary>Đường dẫn file âm thanh mẫu (.wav/.mp3) để clone giọng cho Fish Speech / VieNeu-TTS / F5-TTS.</summary>
    public string LocalTtsRefAudioPath { get; set; } = string.Empty;

    /// <summary>Nội dung lời thoại của file âm thanh mẫu (bắt buộc với F5-TTS, khuyên dùng với Fish Speech).</summary>
    public string LocalTtsRefText { get; set; } = string.Empty;
    /// <summary>
    /// Cấu hình VieNeu Sidecar: "v3turbo-fp32" (mặc định, an toàn mọi CPU),
    /// "v3turbo-int8" (nhanh hơn, cần CPU có VNNI), hoặc "v3nano" (24 kHz cho máy yếu).
    /// </summary>
    public string VieNeuProfile { get; set; } = "v3turbo-fp32";

    public int VieNeuSidecarPort { get; set; } = 18765;

    // --- Công cụ Media ---
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";

    /// <summary>Số câu tạo giọng song song (0 = tự động theo cấu hình máy, 1..6 = chỉnh tay).</summary>
    public int TtsConcurrency { get; set; } = 0;

    /// <summary>Tự động gọi AI rút gọn các câu tràn khung ngay sau khi chạy xong bước Tạo giọng.</summary>
    public bool AutoShortenOverflowAfterTts { get; set; } = false;

    /// <summary>Thư mục xuất video mặc định (để trống = lưu trong thư mục workspace của từng dự án).</summary>
    public string CustomExportDirectory { get; set; } = string.Empty;
}