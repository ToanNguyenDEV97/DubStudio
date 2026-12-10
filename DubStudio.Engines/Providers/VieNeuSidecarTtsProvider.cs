using System.Net.Http;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Interfaces;

namespace DubStudio.Engines.Providers;

public class VieNeuSidecarTtsProvider : ITtsProvider
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly string _appDataRoot;
    private readonly string _profile;
    private readonly int _port;
    private readonly string? _refAudioPath;
    private readonly string? _refText;

    public string ProviderName => $"VieNeu-TTS v3 Offline ({_profile})";

    private static readonly (string Id, string Label, string Gender)[] TurboVoices =
    {
        ("Phạm Tuyên", "[VieNeu v3] Phạm Tuyên (Nam · Bắc)", "Male"),
        ("Minh Quân", "[VieNeu v3] Minh Quân (Nam · Bắc)", "Male"),
        ("Anh Khôi", "[VieNeu v3] Anh Khôi (Nam · Bắc)", "Male"),
        ("Minh Đức", "[VieNeu v3] Minh Đức (Nam · Bắc)", "Male"),
        ("Mạnh Dũng", "[VieNeu v3] Mạnh Dũng (Nam · Bắc)", "Male"),
        ("Thanh Bình", "[VieNeu v3] Thanh Bình (Nam · Bắc)", "Male"),
        ("Xuân Vĩnh", "[VieNeu v3] Xuân Vĩnh (Nam · Bắc)", "Male"),
        ("Hải Đăng", "[VieNeu v3] Hải Đăng (Nam · Bắc)", "Male"),
        ("Đoan Trang", "[VieNeu v3] Đoan Trang (Nữ · Bắc)", "Female"),
        ("Mai Anh", "[VieNeu v3] Mai Anh (Nữ · Bắc)", "Female"),
        ("Ngọc Huyền", "[VieNeu v3] Ngọc Huyền (Nữ · Bắc)", "Female"),
        ("Ngọc Linh", "[VieNeu v3] Ngọc Linh (Nữ · Bắc)", "Female"),
        ("Quỳnh Anh", "[VieNeu v3] Quỳnh Anh (Nữ · Bắc)", "Female"),
        ("Trúc Ly", "[VieNeu v3] Trúc Ly (Nữ · Bắc)", "Female"),
        ("Quang Sơn", "[VieNeu v3] Quang Sơn (Nam · Trung)", "Male"),
        ("Ngọc Trân", "[VieNeu v3] Ngọc Trân (Nữ · Trung)", "Female"),
        ("Minh Triết", "[VieNeu v3] Minh Triết (Nam · Nam)", "Male"),
        ("Thái Sơn", "[VieNeu v3] Thái Sơn (Nam · Nam)", "Male"),
        ("Đức Trí", "[VieNeu v3] Đức Trí (Nam · Nam)", "Male"),
        ("Adam", "[VieNeu v3] Adam (Nam · Song ngữ)", "Male"),
        ("Kim Thanh", "[VieNeu v3] Kim Thanh (Nữ · Nam)", "Female"),
        ("Mỹ Duyên", "[VieNeu v3] Mỹ Duyên (Nữ · Nam)", "Female"),
        ("Thùy Dung", "[VieNeu v3] Thùy Dung (Nữ · Nam)", "Female"),
        ("Thục Đoan", "[VieNeu v3] Thục Đoan (Nữ · Nam)", "Female")
    };

    public VieNeuSidecarTtsProvider(
        string appDataRoot,
        string profile = "v3turbo-fp32",
        int port = 18765,
        string? refAudioPath = null,
        string? refText = null)
    {
        _appDataRoot = appDataRoot;
        _profile = profile;
        _port = port;
        _refAudioPath = refAudioPath;
        _refText = refText;
    }

    public IReadOnlyList<VoiceOption> GetAvailableVoices()
    {
        try
        {
            var status = VieNeuSidecarManager.GetStatus(_appDataRoot);
            if (status.IsRunning)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                var json = Http.GetStringAsync($"{VieNeuSidecarManager.GetBaseUrl(_port)}/v1/voices", cts.Token)
                    .GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("voices", out var arr) && arr.GetArrayLength() > 0)
                {
                    var liveList = new List<VoiceOption>();
                    foreach (var v in arr.EnumerateArray())
                    {
                        var id = v.GetProperty("id").GetString() ?? "";
                        var lbl = v.GetProperty("label").GetString() ?? id;
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            var gender = lbl.Contains("Nữ", StringComparison.OrdinalIgnoreCase) ||
                                         lbl.Contains("Female", StringComparison.OrdinalIgnoreCase)
                                ? "Female"
                                : "Male";
                            liveList.Add(new VoiceOption(id, $"[VieNeu] {lbl}", gender));
                        }
                    }
                    if (liveList.Count > 0) return liveList;
                }
            }
        }
        catch { }

        return TurboVoices.Select(v => new VoiceOption(v.Id, v.Label, v.Gender)).ToList();
    }

    public async Task SynthesizeToFileAsync(
        string text,
        string voiceId,
        string outputPath,
        CancellationToken ct = default)
    {
        var baseUrl = await VieNeuSidecarManager.EnsureRunningAsync(_appDataRoot, _profile, _port, ct);

        var payload = new
        {
            model = _profile.StartsWith("v3nano", StringComparison.OrdinalIgnoreCase) ? "vieneu-v3-nano" : "vieneu-v3-turbo",
            input = text,
            voice = string.IsNullOrWhiteSpace(voiceId) ? "Phạm Tuyên" : voiceId.Trim(),
            ref_audio = !string.IsNullOrWhiteSpace(_refAudioPath) && File.Exists(_refAudioPath) ? _refAudioPath : "",
            ref_text = _refText ?? ""
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/audio/speech")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"VieNeu-TTS Sidecar lỗi ({(int)resp.StatusCode}): {err}");
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        await File.WriteAllBytesAsync(outputPath, bytes, ct);
    }
}