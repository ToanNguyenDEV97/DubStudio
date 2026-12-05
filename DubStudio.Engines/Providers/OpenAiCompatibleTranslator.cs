using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

public class OpenAiCompatibleTranslator : IContextTranslator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };

    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly bool _sendKeyframes;
    private readonly int _maxRetryCount;

    public string ProviderName => $"OpenAI-Compatible ({_model})";

    private const string SystemInstruction = """
        Bạn là biên dịch viên kịch bản lồng tiếng phim và video chuyên nghiệp sang tiếng Việt.
        Nguyên tắc bắt buộc:
        1. Dựa vào hình ảnh khung hình video (nếu có) và ghi chú ngữ cảnh để xác định đúng tông giọng, vai vế và giữ nhất quán đại từ xưng hô từ đầu đến cuối.
        2. Mỗi câu có giới hạn số âm tiết mục tiêu (target_syllables). Hãy diễn đạt gọn, tự nhiên như văn nói thực tế để khớp thời lượng nói, tuyệt đối không dịch dài dòng kiểu sách vở.
        3. Tối ưu văn bản cho AI đọc giọng (TTS): không dùng dấu ngoặc kép, không dùng dấu gạch ngang giữa câu, không ghi chú thích trong ngoặc đơn; viết rõ chữ số hoặc ký hiệu ngắn gọn để đọc mượt.
        4. Chỉ trả về duy nhất một JSON object hợp lệ đúng cấu trúc sau, không kèm lời giải thích hay markdown:
        {"items":[{"id":1,"translated_text":"Nội dung dịch"}]}
        """;

    public OpenAiCompatibleTranslator(
        string baseUrl,
        string apiKey,
        string model = "gpt-4o-mini",
        bool sendKeyframes = false,
        int maxRetryCount = 3)
    {
        _baseUrl = NormalizeBaseUrl(baseUrl);
        _apiKey = apiKey.Trim();
        _model = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim();
        _sendKeyframes = sendKeyframes;
        _maxRetryCount = Math.Clamp(maxRetryCount, 0, 5);
    }

    private static string NormalizeBaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "https://api.openai.com/v1";
        return url.Trim().TrimEnd('/');
    }

    /// <summary>
    /// Lấy danh sách model từ mọi endpoint chuẩn OpenAI (/models).
    /// </summary>
    public static async Task<List<string>> FetchAvailableModelsAsync(
        string baseUrl, string apiKey, CancellationToken ct = default)
    {
        var url = $"{NormalizeBaseUrl(baseUrl)}/models";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        using var resp = await Http.SendAsync(req, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Không tải được danh sách model ({(int)resp.StatusCode}):\n{respText}");

        var models = new List<string>();
        using var doc = JsonDocument.Parse(respText);

        if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dataArr.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idProp))
                {
                    var id = idProp.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                        models.Add(id.Trim());
                }
            }
        }

        return models
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<Dictionary<int, string>> TranslateSegmentsAsync(
        IReadOnlyList<SegmentItem> segments,
        IReadOnlyList<string> keyframePaths,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var imageParts = new List<object>();
        if (_sendKeyframes)
        {
            foreach (var imgPath in keyframePaths)
            {
                if (!File.Exists(imgPath)) continue;
                var bytes = await File.ReadAllBytesAsync(imgPath, ct);
                imageParts.Add(new
                {
                    type = "image_url",
                    image_url = new { url = $"data:image/jpeg;base64,{Convert.ToBase64String(bytes)}" }
                });
            }
        }

        const int batchSize = 35;
        const int overlap = 4;
        var resultMap = new Dictionary<int, string>();
        int totalBatches = (int)Math.Ceiling(segments.Count / (double)batchSize);
        var endpoint = $"{_baseUrl}/chat/completions";

        for (int startIdx = 0, batchNo = 1; startIdx < segments.Count; startIdx += batchSize, batchNo++)
        {
            progress?.Report($"Đang dịch lô {batchNo}/{totalBatches} bằng {_model}...");

            var batch = segments.Skip(startIdx).Take(batchSize).ToList();
            var prevContext = new List<object>();

            if (startIdx > 0)
            {
                var prevSlice = segments.Skip(Math.Max(0, startIdx - overlap)).Take(Math.Min(overlap, startIdx));
                foreach (var p in prevSlice)
                {
                    prevContext.Add(new
                    {
                        id = p.Id,
                        original = p.OriginalText,
                        vietnamese = resultMap.GetValueOrDefault(p.Id, "")
                    });
                }
            }

            var payload = batch.Select(s => new
            {
                id = s.Id,
                duration_sec = s.SlotDuration,
                target_syllables = Math.Max(3, (int)(s.SlotDuration * 4.2)),
                original_text = s.OriginalText
            });

            var promptText =
                $"Ghi chú ngữ cảnh của người dùng: {contextNote}\n\n" +
                $"Các câu vừa dịch trước đó (chỉ để bám mạch ngữ cảnh, KHÔNG dịch lại):\n" +
                $"{JsonSerializer.Serialize(prevContext)}\n\n" +
                $"Danh sách các câu cần dịch sang tiếng Việt:\n" +
                $"{JsonSerializer.Serialize(payload)}";

            object userContent;
            if (imageParts.Count > 0)
            {
                var contentParts = new List<object>(imageParts)
                {
                    new { type = "text", text = promptText }
                };
                userContent = contentParts;
            }
            else
            {
                userContent = promptText;
            }

            var requestBody = new
            {
                model = _model,
                temperature = 0.3,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new { role = "system", content = SystemInstruction },
                    new { role = "user", content = userContent }
                }
            };

            var serialized = JsonSerializer.Serialize(requestBody);
            var respText = await PostWithRetryAsync(endpoint, serialized, batchNo, totalBatches, progress, ct);

            using var doc = JsonDocument.Parse(respText);
            var rawContent = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            var cleanJson = ExtractJsonObject(rawContent);
            if (string.IsNullOrWhiteSpace(cleanJson)) continue;

            var parsed = JsonSerializer.Deserialize<BatchResponse>(cleanJson);
            if (parsed?.Items == null) continue;

            foreach (var item in parsed.Items)
                resultMap[item.Id] = item.TranslatedText.Trim();

            if (batchNo < totalBatches)
                await Task.Delay(800, ct);
        }

        return resultMap;
    }

    private async Task<string> PostWithRetryAsync(
        string endpoint,
        string serializedBody,
        int batchNo,
        int totalBatches,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt <= _maxRetryCount; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(serializedBody, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(_apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

            using var resp = await Http.SendAsync(req, ct);
            var respText = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
                return respText;

            int code = (int)resp.StatusCode;
            bool isTransient = code == 429 || code == 503 || code == 500;

            if (isTransient && attempt < _maxRetryCount)
            {
                int waitSec = (int)Math.Ceiling(resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 0);
                if (waitSec <= 0)
                    waitSec = 6 * (1 << attempt);

                waitSec = Math.Clamp(waitSec, 3, 45);
                progress?.Report(
                    $"Lô {batchNo}/{totalBatches} gặp giới hạn API ({code}), tự thử lại sau {waitSec}s (lần {attempt + 1}/{_maxRetryCount})...");
                await Task.Delay(TimeSpan.FromSeconds(waitSec), ct);
                continue;
            }

            if (code == 400 && _sendKeyframes)
            {
                throw new InvalidOperationException(
                    $"API lỗi (400). Nếu model '{_model}' không hỗ trợ ảnh, hãy bỏ tích 'Gửi khung hình' trong Cài đặt AI.\n\nChi tiết:\n{respText}");
            }

            throw new InvalidOperationException($"OpenAI-Compatible API lỗi ({code}):\n{respText}");
        }

        throw new InvalidOperationException("API dịch thuật thất bại sau khi đã thử lại tối đa.");
    }

    private static string ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        int firstBrace = trimmed.IndexOf('{');
        int lastBrace = trimmed.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
            return trimmed[firstBrace..(lastBrace + 1)];
        return trimmed;
    }

    private class BatchResponse
    {
        [JsonPropertyName("items")]
        public List<TranslatedItem>? Items { get; set; }
    }

    private class TranslatedItem
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("translated_text")]
        public string TranslatedText { get; set; } = string.Empty;
    }
}