using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Interfaces;

namespace DubStudio.Engines.Providers;

/// <summary>
/// Cổng mở kết nối tới các server AI TTS chạy cục bộ chuẩn OpenAI (/v1/audio/speech)
/// như Fish Speech, F5-TTS, VieNeu-TTS, Kokoro-FastAPI...
/// </summary>
public class LocalHttpTtsProvider : ITtsProvider
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly string _endpointUrl;
    private readonly string _apiKey;

    public string ProviderName => $"Local AI TTS ({_endpointUrl})";

    public LocalHttpTtsProvider(string endpointUrl, string apiKey = "")
    {
        _endpointUrl = endpointUrl;
        _apiKey = apiKey;
    }

    public IReadOnlyList<VoiceOption> GetAvailableVoices() => new List<VoiceOption>
    {
        new("default", "Giọng mặc định (Local Server)", "Neutral"),
        new("male_01", "Giọng Nam 01 (Custom)", "Male"),
        new("female_01", "Giọng Nữ 01 (Custom)", "Female")
    };

    public async Task SynthesizeToFileAsync(
        string text, string voiceId, string outputAudioPath, CancellationToken ct = default)
    {
        var payload = new
        {
            model = "tts-1",
            input = text,
            voice = voiceId,
            response_format = "wav"
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, _endpointUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Local TTS Server lỗi ({(int)resp.StatusCode}):\n{err}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await using var file = File.Create(outputAudioPath);
        await stream.CopyToAsync(file, ct);
    }
}
