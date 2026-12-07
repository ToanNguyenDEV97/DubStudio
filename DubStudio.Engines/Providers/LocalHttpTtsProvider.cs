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
        var voices = new List<VoiceOption>
        {
            new("default", "Giọng mặc định (Local Server)", "Neutral"),
            new("male_01", "Giọng Nam 01 (Custom)", "Male"),
            new("female_01", "Giọng Nữ 01 (Custom)", "Female")
        };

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