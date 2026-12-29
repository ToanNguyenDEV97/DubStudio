using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

/// <summary>
/// Cổng mở kết nối tới các server AI TTS chạy cục bộ
/// (OpenAI-Compatible, Fish Speech, VieNeu-TTS / Gradio, F5-TTS...).
/// </summary>
public class LocalHttpTtsProvider : ITtsProvider
{
    private readonly AppConfig _config;

    public string ProviderName => $"Local AI TTS ({_config.LocalTtsProtocol} · {_config.LocalTtsEndpoint})";

    public LocalHttpTtsProvider(AppConfig config)
    {
        _config = config;
    }

    public LocalHttpTtsProvider(string endpoint, string? apiKey = null)
        : this(new AppConfig
        {
            LocalTtsEndpoint = endpoint,
            LocalTtsApiKey = apiKey ?? string.Empty
        })
    {
    }

    public IReadOnlyList<VoiceOption> GetAvailableVoices()
    {
        var voices = new List<VoiceOption>();

        // Bổ sung các Hồ sơ Giọng Clone đã lưu của Kênh lên đầu tiên
        if (_config.SavedClonedVoices is { Count: > 0 })
        {
            foreach (var cv in _config.SavedClonedVoices)
            {
                voices.Add(new VoiceOption($"clone:{cv.Id}", $"🧬 [Clone] {cv.DisplayName}", cv.Gender));
            }
        }

        string ep = (_config.LocalTtsEndpoint ?? string.Empty).ToLowerInvariant();
        if (ep.Contains("api.openai.com"))
        {
            voices.AddRange(new[]
            {
                new VoiceOption("alloy", "OpenAI · Alloy (Trung tính cân bằng)", "Neutral"),
                new VoiceOption("onyx", "OpenAI · Onyx (Nam trầm điện ảnh)", "Male"),
                new VoiceOption("nova", "OpenAI · Nova (Nữ sáng cuốn hút)", "Female"),
                new VoiceOption("echo", "OpenAI · Echo (Nam ấm áp)", "Male"),
                new VoiceOption("shimmer", "OpenAI · Shimmer (Nữ dịu dàng)", "Female"),
                new VoiceOption("fable", "OpenAI · Fable (Kể chuyện truyền cảm)", "Male"),
                new VoiceOption("coral", "OpenAI · Coral (Nữ tự nhiên)", "Female"),
                new VoiceOption("sage", "OpenAI · Sage (Điềm đạm)", "Female")
            });
        }
        else
        {
            voices.AddRange(new[]
            {
                new VoiceOption("default", "Giọng mặc định (Local / Cloud Server)", "Neutral"),
                new VoiceOption("male_01", "Giọng Nam 01 (Custom)", "Male"),
                new VoiceOption("female_01", "Giọng Nữ 01 (Custom)", "Female")
            });
        }

        var configuredVoice = _config.LocalTtsVoice?.Trim();
        if (!string.IsNullOrWhiteSpace(configuredVoice) &&
            !voices.Any(v => string.Equals(v.Id, configuredVoice, StringComparison.OrdinalIgnoreCase)))
        {
            voices.Insert(0, new VoiceOption(configuredVoice, $"{configuredVoice} (Đang cấu hình)", "Neutral"));
        }

        return voices;
    }

    public Task SynthesizeToFileAsync(
        string text, string voiceId, string outputPath, CancellationToken ct = default)
        => LocalTtsClient.SynthesizeToFileAsync(_config, text, voiceId, outputPath, ct);
}