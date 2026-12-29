using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

public static class LocalTtsClient
{
    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    public static async Task<string> SynthesizeToFileAsync(
        AppConfig config,
        string text,
        string? voiceOverride,
        string outputPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Nội dung văn bản đọc không được để trống.", nameof(text));

        var endpoint = config.LocalTtsEndpoint?.Trim();
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new InvalidOperationException("Chưa cấu hình Local TTS Endpoint URL trong Cài đặt.");

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var protocol = (config.LocalTtsProtocol ?? "OpenAiCompatible").Trim();
        var configuredVoice = string.IsNullOrWhiteSpace(config.LocalTtsVoice) ? "alloy" : config.LocalTtsVoice.Trim();
        var cleanOverride = voiceOverride?.Trim();

        // Nếu câu này chọn một Hồ sơ Giọng Clone đã lưu (clone:<id>) -> tạo bản sao config tạm dùng đúng file mẫu của hồ sơ đó
        var activeConfig = config;
        if (!string.IsNullOrWhiteSpace(cleanOverride) &&
            cleanOverride.StartsWith("clone:", StringComparison.OrdinalIgnoreCase) &&
            config.SavedClonedVoices is { Count: > 0 })
        {
            var cloneId = cleanOverride["clone:".Length..].Trim();
            var matchedClone = config.SavedClonedVoices.FirstOrDefault(c =>
                string.Equals(c.Id, cloneId, StringComparison.OrdinalIgnoreCase));
            if (matchedClone != null && File.Exists(matchedClone.SampleAudioPath))
            {
                activeConfig = new AppConfig
                {
                    LocalTtsEndpoint = config.LocalTtsEndpoint ?? string.Empty,
                    LocalTtsApiKey = config.LocalTtsApiKey ?? string.Empty,
                    LocalTtsProtocol = !string.IsNullOrWhiteSpace(matchedClone.EngineProtocol) &&
                                       !string.Equals(matchedClone.EngineProtocol, "VieNeuSidecar", StringComparison.OrdinalIgnoreCase)
                        ? matchedClone.EngineProtocol
                        : (config.LocalTtsProtocol ?? "OpenAiCompatible"),
                    LocalTtsModel = config.LocalTtsModel ?? "tts-1",
                    LocalTtsVoice = config.LocalTtsVoice ?? "alloy",
                    LocalTtsRefAudioPath = matchedClone.SampleAudioPath ?? string.Empty,
                    LocalTtsRefText = matchedClone.SampleTranscript ?? string.Empty
                };
                protocol = activeConfig.LocalTtsProtocol ?? "OpenAiCompatible";
                cleanOverride = "default";
            }
        }

        bool hasExplicitOverride =
            !string.IsNullOrWhiteSpace(cleanOverride) &&
            !string.Equals(cleanOverride, "default", StringComparison.OrdinalIgnoreCase) &&
            !cleanOverride.Contains("Neural", StringComparison.OrdinalIgnoreCase);

        var effectiveVoice = hasExplicitOverride ? cleanOverride! : configuredVoice;

        switch ((protocol ?? "OpenAiCompatible").ToLowerInvariant())
        {
            case "fishspeech":
                await SynthesizeFishSpeechAsync(activeConfig, endpoint, text, effectiveVoice, outputPath, ct);
                break;

            case "vieneugradio":
                await SynthesizeGradioOrHttpAsync(activeConfig, endpoint, text, effectiveVoice, outputPath, ct);
                break;

            case "f5tts":
                await SynthesizeF5TtsAsync(activeConfig, endpoint, text, outputPath, ct);
                break;

            default:
                await SynthesizeOpenAiCompatibleAsync(activeConfig, endpoint, text, effectiveVoice, outputPath, ct);
                break;
        }

        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length < 256)
            throw new InvalidOperationException("Server Local TTS trả về dữ liệu âm thanh rỗng hoặc không hợp lệ.");

        return outputPath;
    }

    // -------------------------------------------------------------------------
    // 1. OpenAI-Compatible (/v1/audio/speech)
    // -------------------------------------------------------------------------
    private static async Task SynthesizeOpenAiCompatibleAsync(
        AppConfig config,
        string endpoint,
        string text,
        string voice,
        string outputPath,
        CancellationToken ct)
    {
        var payload = new
        {
            model = string.IsNullOrWhiteSpace(config.LocalTtsModel) ? "tts-1" : config.LocalTtsModel.Trim(),
            input = text,
            voice,
            response_format = "wav"
        };

        using var req = CreateRequest(HttpMethod.Post, endpoint, config.LocalTtsApiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessWithBodyAsync(resp, "OpenAI-Compatible TTS", ct);

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        await File.WriteAllBytesAsync(outputPath, bytes, ct);
    }

    // -------------------------------------------------------------------------
    // 2. Fish Speech API Server (POST /v1/tts)
    // -------------------------------------------------------------------------
    private static async Task SynthesizeFishSpeechAsync(
        AppConfig config,
        string endpoint,
        string text,
        string voice,
        string outputPath,
        CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["text"] = text,
            ["format"] = "wav",
            ["normalize"] = true,
            ["chunk_length"] = 200
        };

        if (!string.IsNullOrWhiteSpace(config.LocalTtsRefAudioPath) && File.Exists(config.LocalTtsRefAudioPath))
        {
            var refBytes = await File.ReadAllBytesAsync(config.LocalTtsRefAudioPath, ct);
            body["references"] = new[]
            {
                new
                {
                    audio = Convert.ToBase64String(refBytes),
                    text = config.LocalTtsRefText?.Trim() ?? string.Empty
                }
            };
        }
        else if (!string.IsNullOrWhiteSpace(voice) &&
                 !string.Equals(voice, "alloy", StringComparison.OrdinalIgnoreCase))
        {
            body["reference_id"] = voice;
        }

        using var req = CreateRequest(HttpMethod.Post, endpoint, config.LocalTtsApiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessWithBodyAsync(resp, "Fish Speech", ct);

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        await File.WriteAllBytesAsync(outputPath, bytes, ct);
    }

    // -------------------------------------------------------------------------
    // 3. VieNeu-TTS / Gradio 4 & 5 API (tự xử lý cả /gradio_api/call lẫn Direct HTTP)
    // -------------------------------------------------------------------------
    private static async Task SynthesizeGradioOrHttpAsync(
        AppConfig config,
        string endpoint,
        string text,
        string voice,
        string outputPath,
        CancellationToken ct)
    {
        var normalized = endpoint.TrimEnd('/');
        var apiName = string.IsNullOrWhiteSpace(config.LocalTtsModel)
            ? "synthesize"
            : config.LocalTtsModel.Trim().TrimStart('/');

        // Nếu người dùng nhập sẵn URL chứa /call/ thì giữ nguyên, ngược lại tự ghép /gradio_api/call/{apiName}
        string rootUrl = normalized;
        string callUrl;
        if (normalized.Contains("/call/", StringComparison.OrdinalIgnoreCase))
        {
            callUrl = normalized;
            int idx = normalized.IndexOf("/gradio_api/call/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) idx = normalized.IndexOf("/call/", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) rootUrl = normalized[..idx];
        }
        else
        {
            callUrl = $"{normalized}/gradio_api/call/{apiName}";
        }

        object? uploadedRef = null;
        if (!string.IsNullOrWhiteSpace(config.LocalTtsRefAudioPath) && File.Exists(config.LocalTtsRefAudioPath))
        {
            uploadedRef = await UploadFileToGradioAsync(rootUrl, config.LocalTtsRefAudioPath, config.LocalTtsApiKey, ct);
        }

        // Xây mảng data cho Gradio: [text, ref_audio, ref_text] hoặc [text, voice]
        object[] gradioData = uploadedRef != null
            ? new object[] { text, uploadedRef, config.LocalTtsRefText?.Trim() ?? string.Empty }
            : new object[] { text, voice };

        var payloadJson = JsonSerializer.Serialize(new { data = gradioData });

        using var req = CreateRequest(HttpMethod.Post, callUrl, config.LocalTtsApiKey);
        req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        using var resp = await SharedHttp.SendAsync(req, ct);

        // Fallback cho Gradio 4 cũ dùng /call/{apiName} thay vì /gradio_api/call/{apiName}
        HttpResponseMessage activeResp = resp;
        string activeCallUrl = callUrl;
        if ((int)resp.StatusCode == 404 && callUrl.Contains("/gradio_api/call/", StringComparison.OrdinalIgnoreCase))
        {
            activeCallUrl = callUrl.Replace("/gradio_api/call/", "/call/", StringComparison.OrdinalIgnoreCase);
            using var fallbackReq = CreateRequest(HttpMethod.Post, activeCallUrl, config.LocalTtsApiKey);
            fallbackReq.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            activeResp = await SharedHttp.SendAsync(fallbackReq, ct);
        }

        await EnsureSuccessWithBodyAsync(activeResp, "VieNeu-TTS / Gradio", ct);

        // Trường hợp server trả trực tiếp file audio
        var mediaType = activeResp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            var directBytes = await activeResp.Content.ReadAsByteArrayAsync(ct);
            await File.WriteAllBytesAsync(outputPath, directBytes, ct);
            return;
        }

        var bodyText = await activeResp.Content.ReadAsStringAsync(ct);
        using var initDoc = JsonDocument.Parse(bodyText);
        if (!initDoc.RootElement.TryGetProperty("event_id", out var eventIdProp))
            throw new InvalidOperationException($"Gradio không trả về event_id. Phản hồi: {Truncate(bodyText, 240)}");

        var eventId = eventIdProp.GetString();
        if (string.IsNullOrWhiteSpace(eventId))
            throw new InvalidOperationException("Gradio trả về event_id rỗng.");

        // Bước 2 của Gradio: đọc SSE lấy URL/đường dẫn file audio đầu ra
        using var sseReq = CreateRequest(HttpMethod.Get, $"{activeCallUrl}/{eventId}", config.LocalTtsApiKey);
        using var sseResp = await SharedHttp.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessWithBodyAsync(sseResp, "VieNeu-TTS / Gradio SSE", ct);

        string? audioRef = null;
        string currentEvent = string.Empty;
        await using var stream = await sseResp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        while (!reader.EndOfStream)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;

            if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
            {
                currentEvent = line[6..].Trim();
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            var dataPayload = line[5..].Trim();
            if (string.Equals(currentEvent, "error", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Server Gradio báo lỗi: {Truncate(dataPayload, 260)}");

            if (string.Equals(currentEvent, "complete", StringComparison.OrdinalIgnoreCase))
            {
                audioRef = ExtractAudioRefFromGradioJson(dataPayload);
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(audioRef))
            throw new InvalidOperationException("Không tìm thấy đường dẫn file âm thanh trong kết quả Gradio.");

        if (Uri.TryCreate(audioRef, UriKind.Absolute, out var absUri) &&
            (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps))
        {
            await DownloadToFileAsync(audioRef, config.LocalTtsApiKey, outputPath, ct);
        }
        else if (File.Exists(audioRef))
        {
            File.Copy(audioRef, outputPath, overwrite: true);
        }
        else
        {
            var fileUrl = $"{rootUrl}/gradio_api/file={Uri.EscapeDataString(audioRef)}";
            await DownloadToFileAsync(fileUrl, config.LocalTtsApiKey, outputPath, ct);
        }
    }

    // -------------------------------------------------------------------------
    // 4. F5-TTS HTTP Server (multipart/form-data)
    // -------------------------------------------------------------------------
    private static async Task SynthesizeF5TtsAsync(
        AppConfig config,
        string endpoint,
        string text,
        string outputPath,
        CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(text, Encoding.UTF8), "gen_text");
        form.Add(new StringContent(text, Encoding.UTF8), "text");
        form.Add(new StringContent(config.LocalTtsRefText?.Trim() ?? string.Empty, Encoding.UTF8), "ref_text");

        if (!string.IsNullOrWhiteSpace(config.LocalTtsRefAudioPath) && File.Exists(config.LocalTtsRefAudioPath))
        {
            var fileBytes = await File.ReadAllBytesAsync(config.LocalTtsRefAudioPath, ct);
            var fileContent = new ByteArrayContent(fileBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(fileContent, "ref_audio", Path.GetFileName(config.LocalTtsRefAudioPath));
        }

        using var req = CreateRequest(HttpMethod.Post, endpoint, config.LocalTtsApiKey);
        req.Content = form;

        using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessWithBodyAsync(resp, "F5-TTS", ct);

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        await File.WriteAllBytesAsync(outputPath, bytes, ct);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? apiKey)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        return req;
    }

    private static async Task<object?> UploadFileToGradioAsync(
        string rootUrl, string filePath, string? apiKey, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var bytes = await File.ReadAllBytesAsync(filePath, ct);
        var content = new ByteArrayContent(bytes);
        form.Add(content, "files", Path.GetFileName(filePath));

        using var req = CreateRequest(HttpMethod.Post, $"{rootUrl}/gradio_api/upload", apiKey);
        req.Content = form;

        using var resp = await SharedHttp.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
        {
            var serverPath = doc.RootElement[0].GetString();
            if (!string.IsNullOrWhiteSpace(serverPath))
                return new { path = serverPath, meta = new { _type = "gradio.FileData" } };
        }
        return null;
    }

    private static string? ExtractAudioRefFromGradioJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return FindAudioString(doc.RootElement);
    }

    private static string? FindAudioString(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s) &&
                (s.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
                 s.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
                 s.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) ||
                 s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                return s;
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
                return urlProp.GetString();
            if (el.TryGetProperty("path", out var pathProp) && pathProp.ValueKind == JsonValueKind.String)
                return pathProp.GetString();

            foreach (var prop in el.EnumerateObject())
            {
                var found = FindAudioString(prop.Value);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                var found = FindAudioString(item);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        return null;
    }

    private static async Task DownloadToFileAsync(string url, string? apiKey, string outputPath, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, url, apiKey);
        using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessWithBodyAsync(resp, "Tải audio Local TTS", ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        await File.WriteAllBytesAsync(outputPath, bytes, ct);
    }

    private static async Task EnsureSuccessWithBodyAsync(HttpResponseMessage resp, string label, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = await resp.Content.ReadAsStringAsync(ct);
        throw new InvalidOperationException(
            $"Lỗi {label} (HTTP {(int)resp.StatusCode}): {Truncate(body, 260)}");
    }

    private static string Truncate(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(không có nội dung lỗi)";
        var clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "...";
    }
}