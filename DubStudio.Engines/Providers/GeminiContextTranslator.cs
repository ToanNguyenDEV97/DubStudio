using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

public class GeminiContextTranslator : IContextTranslator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };

    private readonly string _apiKey;
    private readonly string _model;
    private readonly bool _sendKeyframes;
    private readonly int _maxRetryCount;

    public string ProviderName => $"Gemini API ({_model})";

    private const string SystemInstruction = """
        Bạn là biên dịch viên kịch bản lồng tiếng phim và video chuyên nghiệp sang tiếng Việt.
        Nguyên tắc bắt buộc:
        1. Dựa vào hình ảnh khung hình video (nếu có) và ghi chú ngữ cảnh để xác định đúng tông giọng, vai vế và giữ nhất quán đại từ xưng hô từ đầu đến cuối.
        2. Mỗi câu có giới hạn số âm tiết mục tiêu (target_syllables). Hãy diễn đạt gọn, tự nhiên như văn nói thực tế để khớp thời lượng nói, tuyệt đối không dịch dài dòng kiểu sách vở.
        3. Tối ưu văn bản cho AI đọc giọng (TTS): không dùng dấu ngoặc kép, không dùng dấu gạch ngang giữa câu, không ghi chú thích trong ngoặc đơn; viết rõ chữ số hoặc ký hiệu ngắn gọn để đọc mượt.
        4. Giữ chính xác id của từng câu và trả về đúng JSON theo schema.
        """;

    public GeminiContextTranslator(
        string apiKey,
        string model = "gemini-3.5-flash-lite",
        bool sendKeyframes = true,
        int maxRetryCount = 3)
    {
        _apiKey = apiKey.Trim();
        _model = NormalizeModelName(model);
        _sendKeyframes = sendKeyframes;
        _maxRetryCount = Math.Clamp(maxRetryCount, 0, 5);
    }

    private static string NormalizeModelName(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return "gemini-3.5-flash-lite";

        var cleaned = model.Trim();
        if (cleaned.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned["models/".Length..];

        return string.IsNullOrWhiteSpace(cleaned) ? "gemini-3.5-flash-lite" : cleaned;
    }

    /// <summary>
    /// Lấy danh sách các model Gemini hỗ trợ generateContent trực tiếp từ API Key.
    /// </summary>
    public static async Task<List<string>> FetchAvailableModelsAsync(
        string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Vui lòng nhập Gemini API Key trước khi tải danh sách model.");

        var url = $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(apiKey.Trim())}";
        using var resp = await Http.GetAsync(url, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Không lấy được danh sách model Gemini ({(int)resp.StatusCode}):\n{respText}");

        var models = new List<string>();
        using var doc = JsonDocument.Parse(respText);

        if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (!item.TryGetProperty("name", out var nameProp)) continue;
                var rawName = nameProp.GetString() ?? string.Empty;
                var cleanName = NormalizeModelName(rawName);

                if (!cleanName.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool supportsGenerate = false;
                if (item.TryGetProperty("supportedGenerationMethods", out var methods) &&
                    methods.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in methods.EnumerateArray())
                    {
                        if (string.Equals(m.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsGenerate = true;
                            break;
                        }
                    }
                }

                if (supportsGenerate)
                    models.Add(cleanName);
            }
        }

        // Ưu tiên nhóm flash/lite lên đầu cho dễ chọn
        return models
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(m => m.Contains("flash", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<Dictionary<int, string>> TranslateSegmentsAsync(
        IReadOnlyList<SegmentItem> segments,
        IReadOnlyList<string> keyframePaths,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("Chưa nhập Gemini API Key. Hãy mở nút Cài đặt AI để điền khóa.");

        var imageParts = new List<object>();
        if (_sendKeyframes)
        {
            foreach (var imgPath in keyframePaths)
            {
                if (!File.Exists(imgPath)) continue;
                var bytes = await File.ReadAllBytesAsync(imgPath, ct);
                imageParts.Add(new
                {
                    inlineData = new
                    {
                        mimeType = "image/jpeg",
                        data = Convert.ToBase64String(bytes)
                    }
                });
            }
        }

        const int batchSize = 35;
        const int overlap = 4;
        var resultMap = new Dictionary<int, string>();
        int totalBatches = (int)Math.Ceiling(segments.Count / (double)batchSize);
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{_model}:generateContent?key={Uri.EscapeDataString(_apiKey)}";

        for (int startIdx = 0, batchNo = 1; startIdx < segments.Count; startIdx += batchSize, batchNo++)
        {
            progress?.Report($"Đang dịch ngữ cảnh lô {batchNo}/{totalBatches} bằng {_model}...");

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

            var parts = new List<object>(imageParts) { new { text = promptText } };

            var requestBody = new
            {
                systemInstruction = new { parts = new[] { new { text = SystemInstruction } } },
                contents = new[] { new { role = "user", parts } },
                generationConfig = new
                {
                    temperature = 0.3,
                    responseMimeType = "application/json",
                    responseSchema = new
                    {
                        type = "OBJECT",
                        properties = new
                        {
                            items = new
                            {
                                type = "ARRAY",
                                items = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        id = new { type = "INTEGER" },
                                        translated_text = new { type = "STRING" }
                                    },
                                    required = new[] { "id", "translated_text" }
                                }
                            }
                        },
                        required = new[] { "items" }
                    }
                }
            };

            var serializedBody = JsonSerializer.Serialize(requestBody);
            var respText = await PostWithRetryAsync(url, serializedBody, batchNo, totalBatches, progress, ct);

            using var doc = JsonDocument.Parse(respText);
            var jsonOut = doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString();

            if (string.IsNullOrWhiteSpace(jsonOut)) continue;

            var parsed = JsonSerializer.Deserialize<BatchResponse>(jsonOut);
            if (parsed?.Items == null) continue;

            foreach (var item in parsed.Items)
                resultMap[item.Id] = item.TranslatedText.Trim();

            // Nghỉ nhẹ giữa các lô để tránh chạm hạn mức RPM của gói Free
            if (batchNo < totalBatches)
                await Task.Delay(1200, ct);
        }

        return resultMap;
    }

    private async Task<string> PostWithRetryAsync(
        string url,
        string serializedBody,
        int batchNo,
        int totalBatches,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt <= _maxRetryCount; attempt++)
        {
            using var content = new StringContent(serializedBody, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(url, content, ct);
            var respText = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
                return respText;

            int code = (int)resp.StatusCode;
            bool isTransient = code == 429 || code == 503 || code == 500;

            if (isTransient && attempt < _maxRetryCount)
            {
                int waitSec = (int)Math.Ceiling(resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 0);
                if (waitSec <= 0)
                    waitSec = 6 * (1 << attempt); // 6s, 12s, 24s

                waitSec = Math.Clamp(waitSec, 3, 45);
                progress?.Report(
                    $"Lô {batchNo}/{totalBatches} gặp giới hạn API ({code}), tự thử lại sau {waitSec}s (lần {attempt + 1}/{_maxRetryCount})...");
                await Task.Delay(TimeSpan.FromSeconds(waitSec), ct);
                continue;
            }

            throw new InvalidOperationException($"Gemini API lỗi ({code}):\n{respText}");
        }

        throw new InvalidOperationException("Gemini API thất bại sau khi đã thử lại tối đa.");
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