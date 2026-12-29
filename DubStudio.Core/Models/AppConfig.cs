using System.Text.Json.Serialization;
namespace DubStudio.Core.Models;

public class AppConfig
{
    public bool EnableSpeakerDiarization { get; set; } = false;
    public double OcrFrameRate { get; set; } = 2.5;
    public bool EnableVocalSeparation { get; set; } = false;
    public bool HasCompletedWelcomeSetup { get; set; } = false;
    public string PreferredQuickTemplateId { get; set; } = string.Empty;
    // --- Cấu hình Dịch thuật (LLM) ---
    /// <summary>FreeWeb | Gemini | OpenAiCompatible</summary>
    public string TranslatorProviderType { get; set; } = "FreeWeb";

    /// <summary>Bật để gửi 5 khung hình video giúp AI nhận diện bối cảnh &amp; giới tính nhân vật.</summary>
    public bool SendKeyframesForContext { get; set; } = true;

    /// <summary>Số vòng tự động thử lại khi toàn bộ key/model cùng gặp lỗi tạm thời (429 / 503).</summary>
    public int MaxRetryCount { get; set; } = 3;

    // Gemini API (hỗ trợ nhiều API Key, mỗi dòng 1 key)
    public string GeminiApiKey { get; set; } = string.Empty;
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public string GeminiFallbackModels { get; set; } = "gemini-3.8-flash, gemini-2.5-flash-lite";

    // OpenAI-Compatible API (hỗ trợ nhiều API Key, mỗi dòng 1 key)
    public string OpenAiBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string OpenAiApiKey { get; set; } = string.Empty;
    public string OpenAiModel { get; set; } = "gpt-4o-mini";
    public string OpenAiFallbackModels { get; set; } = string.Empty;

    // --- Cấu hình Nhận dạng giọng nói (ASR) ---
    /// <summary>Base | Small | Medium</summary>
    public string WhisperModel { get; set; } = "Small";

    // --- Cấu hình Tạo giọng đọc (TTS) ---
    /// <summary>EdgeCli | LocalHttp | VieNeuSidecar</summary>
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
    public bool AutoExtendSlotForTts { get; set; } = true;

    /// <summary>Trình duyệt mượn Cookie khi tải Link ("none" | "edge" | "chrome" | "brave" | "firefox").</summary>
    public string UrlCookieBrowser { get; set; } = "none";
    public string UrlMaxQualityTag { get; set; } = "1080";

    // --- Từ điển toàn cục & Thư viện Giọng Yêu thích / Giọng Clone Kênh ---
    public string GlobalFilmGlossary { get; set; } = string.Empty;
    public string GlobalPronunciationDictionary { get; set; } = string.Empty;
    public List<string> FavoriteVoiceIds { get; set; } = new();
    public List<SavedClonedVoiceProfile> SavedClonedVoices { get; set; } = new();
    // =========================================================================
    // HỒ SƠ API ĐỘC LẬP THEO TỪNG HÃNG (MASTER-DETAIL)
    // =========================================================================
    public string ActiveTranslatorProfileId { get; set; } = "freeweb";
    public List<AiProviderProfile> AiProviderProfiles { get; set; } = new();

    [JsonIgnore]
    public bool HasAnyConfiguredPaidKey =>
        AiProviderProfiles != null &&
        AiProviderProfiles.Any(p => p.RequiresKey && !string.IsNullOrWhiteSpace(p.ApiKeys));

    public void EnsureProviderProfilesInitialized()
    {
        var defaults = CreateDefaultProfiles();

        if (AiProviderProfiles == null || AiProviderProfiles.Count == 0)
        {
            AiProviderProfiles = defaults;
            MigrateLegacyConfigIntoProfiles();
            return;
        }

        // Bổ sung các hãng mới nếu file config.json cũ bị thiếu
        foreach (var def in defaults)
        {
            if (!AiProviderProfiles.Any(p => string.Equals(p.Id, def.Id, StringComparison.OrdinalIgnoreCase)))
                AiProviderProfiles.Add(def);
        }

        if (string.IsNullOrWhiteSpace(ActiveTranslatorProfileId) ||
            !AiProviderProfiles.Any(p => p.Id.Equals(ActiveTranslatorProfileId, StringComparison.OrdinalIgnoreCase)))
        {
            ActiveTranslatorProfileId = "freeweb";
        }
    }

    public AiProviderProfile GetActiveTranslatorProfile()
    {
        EnsureProviderProfilesInitialized();
        return AiProviderProfiles.FirstOrDefault(p =>
                   string.Equals(p.Id, ActiveTranslatorProfileId, StringComparison.OrdinalIgnoreCase))
               ?? AiProviderProfiles[0];
    }

    /// <summary>
    /// Đồng bộ hãng đang chọn ngược ra các trường cũ để giữ nguyên tương thích với AiProviderFactory & BatchQueueWindow.
    /// </summary>
    public void SyncActiveProfileToLegacyFields()
    {
        var active = GetActiveTranslatorProfile();
        TranslatorProviderType = active.Protocol;

        if (string.Equals(active.Protocol, "Gemini", StringComparison.OrdinalIgnoreCase))
        {
            GeminiApiKey = active.ApiKeys;
            if (!string.IsNullOrWhiteSpace(active.Model)) GeminiModel = active.Model;
            GeminiFallbackModels = active.FallbackModels;
        }
        else if (string.Equals(active.Protocol, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase))
        {
            OpenAiBaseUrl = active.BaseUrl;
            OpenAiApiKey = active.ApiKeys;
            if (!string.IsNullOrWhiteSpace(active.Model)) OpenAiModel = active.Model;
            OpenAiFallbackModels = active.FallbackModels;
        }
    }

    private void MigrateLegacyConfigIntoProfiles()
    {
        var gemini = AiProviderProfiles.FirstOrDefault(p => p.Id == "gemini");
        if (gemini != null && !string.IsNullOrWhiteSpace(GeminiApiKey))
        {
            gemini.ApiKeys = GeminiApiKey;
            if (!string.IsNullOrWhiteSpace(GeminiModel)) gemini.Model = GeminiModel;
            if (!string.IsNullOrWhiteSpace(GeminiFallbackModels)) gemini.FallbackModels = GeminiFallbackModels;
        }

        if (!string.IsNullOrWhiteSpace(OpenAiBaseUrl) || !string.IsNullOrWhiteSpace(OpenAiApiKey))
        {
            string url = (OpenAiBaseUrl ?? string.Empty).ToLowerInvariant();
            string targetId = url.Contains("deepseek") ? "deepseek"
                : url.Contains("groq") ? "groq"
                : url.Contains("openrouter") ? "openrouter"
                : url.Contains("nvidia") ? "nvidia"
                : url.Contains("11434") || url.Contains("localhost") || url.Contains("127.0.0.1") ? "ollama"
                : "custom";

            var matched = AiProviderProfiles.FirstOrDefault(p => p.Id == targetId);
            if (matched != null)
            {
                if (!string.IsNullOrWhiteSpace(OpenAiBaseUrl)) matched.BaseUrl = OpenAiBaseUrl;
                matched.ApiKeys = OpenAiApiKey;
                if (!string.IsNullOrWhiteSpace(OpenAiModel)) matched.Model = OpenAiModel;
                if (!string.IsNullOrWhiteSpace(OpenAiFallbackModels)) matched.FallbackModels = OpenAiFallbackModels;
            }

            if (string.Equals(TranslatorProviderType, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase))
                ActiveTranslatorProfileId = targetId;
        }

        if (string.Equals(TranslatorProviderType, "FreeWeb", StringComparison.OrdinalIgnoreCase))
            ActiveTranslatorProfileId = "freeweb";
        else if (string.Equals(TranslatorProviderType, "Gemini", StringComparison.OrdinalIgnoreCase))
            ActiveTranslatorProfileId = !string.IsNullOrWhiteSpace(GeminiApiKey) ? "gemini" : "freeweb";
    }

    private static List<AiProviderProfile> CreateDefaultProfiles() => new()
    {
        new()
        {
            Id = "freeweb",
            DisplayName = "Dịch miễn phí (Edge + Google)",
            Protocol = "FreeWeb",
            RequiresKey = false,
            SupportsVision = false,
            HelpNote = "Chạy ngay 0đ không cần API Key. Phù hợp tin tức, video ngắn không yêu cầu xưng hô phức tạp."
        },
        new()
        {
            Id = "gemini",
            DisplayName = "Google Gemini",
            Protocol = "Gemini",
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
            Model = "gemini-3.5-flash-lite",
            FallbackModels = "gemini-3.8-flash, gemini-2.5-flash-lite",
            SupportsVision = true,
            RequiresKey = true,
            HelpNote = "Hỗ trợ đọc 5 khung hình lập Hồ sơ phim. Dán nhiều key (mỗi dòng 1 key) để tự xoay vòng khi gặp 429.",
            CachedModels = new() { "gemini-3.5-flash-lite", "gemini-3.8-flash", "gemini-2.5-flash-lite" }
        },
        new()
        {
            Id = "groq",
            DisplayName = "Groq (Miễn phí · Siêu nhanh)",
            Protocol = "OpenAiCompatible",
            BaseUrl = "https://api.groq.com/openai/v1",
            Model = "qwen/qwen3.8-27b",
            FallbackModels = "openai/gpt-oss-120b, openai/gpt-oss-20b",
            SupportsVision = false,
            RequiresKey = true,
            HelpNote = "Đăng ký bằng Gmail tại console.groq.com (không cần SMS). Qwen dịch Trung/Anh sang Việt rất tự nhiên.",
            CachedModels = new() { "qwen/qwen3.8-27b", "openai/gpt-oss-120b", "openai/gpt-oss-20b" }
        },
        new()
        {
            Id = "deepseek",
            DisplayName = "DeepSeek (Siêu rẻ · Batch mượt)",
            Protocol = "OpenAiCompatible",
            BaseUrl = "https://api.deepseek.com/v1",
            Model = "deepseek-flash",
            FallbackModels = "deepseek-v4-pro",
            SupportsVision = true,
            RequiresKey = true,
            HelpNote = "Nạp tối thiểu $2 tại platform.deepseek.com để chạy hàng trăm video, gần như không gặp 429.",
            CachedModels = new() { "deepseek-flash", "deepseek-v4-pro" }
        },
        new()
        {
            Id = "openrouter",
            DisplayName = "OpenRouter (Nhiều model :free)",
            Protocol = "OpenAiCompatible",
            BaseUrl = "https://openrouter.ai/api/v1",
            Model = "qwen/qwen3-235b-a22b:free",
            FallbackModels = "deepseek/deepseek-r1:free",
            SupportsVision = false,
            RequiresKey = true,
            HelpNote = "Lấy key tại openrouter.ai. Bấm Tải model để lọc các model có đuôi :free.",
            CachedModels = new() { "qwen/qwen3-235b-a22b:free", "deepseek/deepseek-r1:free" }
        },
        new()
        {
            Id = "nvidia",
            DisplayName = "NVIDIA NIM (40 RPM)",
            Protocol = "OpenAiCompatible",
            BaseUrl = "https://integrate.api.nvidia.com/v1",
            Model = "deepseek-ai/deepseek-v3.2",
            FallbackModels = "qwen/qwen3-next-80b-a3b-instruct",
            SupportsVision = false,
            RequiresKey = true,
            HelpNote = "Lấy key nvapi-... miễn phí tại build.nvidia.com, bấm Tải model để chọn model đang mở.",
            CachedModels = new() { "deepseek-ai/deepseek-v3.2", "qwen/qwen3-next-80b-a3b-instruct" }
        },
        new()
        {
            Id = "ollama",
            DisplayName = "Ollama (Offline trên máy · 0đ)",
            Protocol = "OpenAiCompatible",
            BaseUrl = "http://127.0.0.1:11434/v1",
            Model = "qwen2.5:7b",
            FallbackModels = "",
            SupportsVision = false,
            RequiresKey = false,
            HelpNote = "Chạy hoàn toàn offline không cần API Key. Khởi động Ollama và chạy 'ollama pull qwen2.5:7b'.",
            CachedModels = new() { "qwen2.5:7b", "qwen3:8b", "qwen2.5:3b" }
        },
        new()
        {
            Id = "custom",
            DisplayName = "Custom API (Proxy tùy chỉnh)",
            Protocol = "OpenAiCompatible",
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-4o-mini",
            FallbackModels = "",
            SupportsVision = false,
            RequiresKey = true,
            HelpNote = "Dùng cho mọi endpoint tương thích chuẩn OpenAI (/v1/chat/completions).",
            CachedModels = new() { "gpt-4o-mini" }
        }
    };
}

public class AiProviderProfile
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>"FreeWeb" | "Gemini" | "OpenAiCompatible"</summary>
    public string Protocol { get; set; } = "OpenAiCompatible";
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKeys { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string FallbackModels { get; set; } = string.Empty;
    public bool SupportsVision { get; set; }
    public bool RequiresKey { get; set; } = true;
    public string HelpNote { get; set; } = string.Empty;
    public List<string> CachedModels { get; set; } = new();

    [JsonIgnore]
    public bool IsConfigured =>
        !RequiresKey || !string.IsNullOrWhiteSpace(ApiKeys);

    [JsonIgnore]
    public string FirstApiKey =>
        (ApiKeys ?? string.Empty)
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(k => k.Trim())
            .FirstOrDefault() ?? string.Empty;
}

public class SavedClonedVoiceProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string DisplayName { get; set; } = "Giọng Clone Của Kênh";
    /// <summary>"Male" | "Female"</summary>
    public string Gender { get; set; } = "Male";
    public string SampleAudioPath { get; set; } = string.Empty;
    public string SampleTranscript { get; set; } = string.Empty;
    /// <summary>"VieNeuSidecar" | "F5Tts" | "FishSpeech"</summary>
    public string EngineProtocol { get; set; } = "VieNeuSidecar";
}