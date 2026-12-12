using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

public record AiTestResult(bool Success, string Message, long LatencyMs);

public static class AiProviderDiagnostics
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    private static readonly string[] ExcludedModelKeywords =
    {
        "whisper", "tts", "orpheus", "guard", "safeguard", "embed", "embedding",
        "imagen", "lyria", "veo", "live", "audio", "transcribe", "moderation",
        "dall-e", "rerank", "aqa", "bison", "gecko", "vision-preview-only", "speech"
    };

    public static async Task<List<string>> FetchTranslationModelsAsync(
        AiProviderProfile profile,
        CancellationToken ct = default)
    {
        if (string.Equals(profile.Id, "ollama", StringComparison.OrdinalIgnoreCase) && OllamaLocalManager.IsInstalled)
            await OllamaLocalManager.EnsureServerRunningAsync(null, ct);
        if (string.Equals(profile.Protocol, "FreeWeb", StringComparison.OrdinalIgnoreCase))
            return new List<string>();

        if (string.Equals(profile.Protocol, "Gemini", StringComparison.OrdinalIgnoreCase))
            return await FetchGeminiModelsAsync(profile.FirstApiKey, ct);

        return await FetchOpenAiCompatibleModelsAsync(profile.BaseUrl, profile.FirstApiKey, profile.Id, ct);
    }

    public static async Task<AiTestResult> TestConnectionAsync(
        AiProviderProfile profile,
        CancellationToken ct = default)
    {
        if (string.Equals(profile.Id, "ollama", StringComparison.OrdinalIgnoreCase) && OllamaLocalManager.IsInstalled)
            await OllamaLocalManager.EnsureServerRunningAsync(null, ct);
        var sw = Stopwatch.StartNew();
        try
        {
            if (string.Equals(profile.Protocol, "FreeWeb", StringComparison.OrdinalIgnoreCase))
            {
                using var resp = await Http.GetAsync("https://edge.microsoft.com/translate/auth", ct);
                sw.Stop();
                return resp.IsSuccessStatusCode
                    ? new AiTestResult(true, $"✓ Edge Translate hoạt động bình thường ({sw.ElapsedMilliseconds} ms)", sw.ElapsedMilliseconds)
                    : new AiTestResult(false, $"✗ Edge Translate tạm lỗi HTTP {(int)resp.StatusCode}", sw.ElapsedMilliseconds);
            }

            if (profile.RequiresKey && string.IsNullOrWhiteSpace(profile.FirstApiKey))
                return new AiTestResult(false, "✗ Chưa nhập API Key cho nhà cung cấp này.", 0);

            if (string.IsNullOrWhiteSpace(profile.Model))
                return new AiTestResult(false, "✗ Chưa chọn Model chính.", 0);

            if (string.Equals(profile.Protocol, "Gemini", StringComparison.OrdinalIgnoreCase))
                return await TestGeminiAsync(profile.FirstApiKey, profile.Model, sw, ct);

            return await TestOpenAiCompatibleAsync(profile.BaseUrl, profile.FirstApiKey, profile.Model, sw, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new AiTestResult(false, "✗ Quá thời gian phản hồi (Timeout). Kiểm tra mạng hoặc Base URL.", sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            return new AiTestResult(false, $"✗ Không kết nối được máy chủ: {ex.Message}", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AiTestResult(false, $"✗ Lỗi kiểm tra: {ex.Message}", sw.ElapsedMilliseconds);
        }
    }

    private static async Task<List<string>> FetchGeminiModelsAsync(string apiKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Hãy dán ít nhất 1 Gemini API Key trước khi tải danh sách model.");

        var url = $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(apiKey)}";
        using var resp = await Http.GetAsync(url, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(FormatHttpError((int)resp.StatusCode, body));

        var list = new List<string>();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (name.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                    name = name["models/".Length..];

                bool supportsGen = item.TryGetProperty("supportedGenerationMethods", out var methods) &&
                                   methods.EnumerateArray().Any(m => m.GetString() == "generateContent");

                if (supportsGen && IsValidTranslationModel(name))
                    list.Add(name);
            }
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
    }

    private static async Task<List<string>> FetchOpenAiCompatibleModelsAsync(
        string baseUrl,
        string apiKey,
        string profileId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException("Chưa có Base URL.");

        var url = $"{baseUrl.TrimEnd('/')}/models";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(FormatHttpError((int)resp.StatusCode, body));

        var list = new List<string>();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
                if (IsValidTranslationModel(id))
                    list.Add(id);
            }
        }

        // OpenRouter: đẩy các model :free lên đầu danh sách để dễ chọn
        if (string.Equals(profileId, "openrouter", StringComparison.OrdinalIgnoreCase))
        {
            return list.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(m => m.EndsWith(":free", StringComparison.OrdinalIgnoreCase))
                .ThenBy(m => m)
                .ToList();
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
    }

    private static async Task<AiTestResult> TestGeminiAsync(
        string apiKey,
        string model,
        Stopwatch sw,
        CancellationToken ct)
    {
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model.Trim())}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        var payload = JsonSerializer.Serialize(new
        {
            contents = new[] { new { parts = new[] { new { text = "Reply with OK" } } } },
            generationConfig = new { maxOutputTokens = 8 }
        });

        using var resp = await Http.PostAsync(url, new StringContent(payload, Encoding.UTF8, "application/json"), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();

        return resp.IsSuccessStatusCode
            ? new AiTestResult(true, $"✓ Kết nối OK · {model} ({sw.ElapsedMilliseconds} ms)", sw.ElapsedMilliseconds)
            : new AiTestResult(false, $"✗ {FormatHttpError((int)resp.StatusCode, body)}", sw.ElapsedMilliseconds);
    }

    private static async Task<AiTestResult> TestOpenAiCompatibleAsync(
        string baseUrl,
        string apiKey,
        string model,
        Stopwatch sw,
        CancellationToken ct)
    {
        var url = $"{baseUrl.TrimEnd('/')}/chat/completions";
        var payload = JsonSerializer.Serialize(new
        {
            model = model.Trim(),
            messages = new[] { new { role = "user", content = "Reply with OK" } },
            max_tokens = 8
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();

        return resp.IsSuccessStatusCode
            ? new AiTestResult(true, $"✓ Kết nối OK · {model} ({sw.ElapsedMilliseconds} ms)", sw.ElapsedMilliseconds)
            : new AiTestResult(false, $"✗ {FormatHttpError((int)resp.StatusCode, body)}", sw.ElapsedMilliseconds);
    }

    private static bool IsValidTranslationModel(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return false;
        var lower = modelId.ToLowerInvariant();
        return !ExcludedModelKeywords.Any(lower.Contains);
    }

    private static string FormatHttpError(int statusCode, string rawBody) => statusCode switch
    {
        401 => "Lỗi 401: API Key không hợp lệ hoặc đã bị thu hồi.",
        402 => "Lỗi 402: Tài khoản hết số dư (Insufficient Balance).",
        403 => "Lỗi 403: Không có quyền truy cập model hoặc khu vực bị chặn.",
        404 => "Lỗi 404: Tên Model hoặc Base URL không tồn tại — hãy bấm Tải model để chọn lại.",
        429 => "Lỗi 429: Vượt giới hạn tần suất hoặc hết quota miễn phí.",
        _ => $"Lỗi HTTP {statusCode}: {(rawBody.Length > 140 ? rawBody[..140] + "..." : rawBody)}"
    };
}