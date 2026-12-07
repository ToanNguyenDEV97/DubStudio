using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

public class GeminiContextTranslator : IContextTranslator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };

    private readonly List<string> _apiKeys;
    private readonly List<string> _models;
    private readonly HashSet<string> _disabledModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _sendKeyframes;
    private readonly int _maxRetryCount;

    private int _activeKeyIndex;
    private int _activeModelIndex;

    public string ProviderName => $"Gemini API ({_models[_activeModelIndex]})";

    private const string SystemInstruction = """
        Bạn là biên dịch viên kịch bản lồng tiếng phim và video chuyên nghiệp sang tiếng Việt.
        Nguyên tắc bắt buộc:
        1. Dựa vào hình ảnh khung hình video (nếu có) và ghi chú ngữ cảnh để xác định đúng tông giọng, vai vế và giữ nhất quán đại từ xưng hô từ đầu đến cuối.
        2. Mỗi câu có giới hạn số âm tiết mục tiêu (target_syllables). Hãy diễn đạt gọn, tự nhiên như văn nói thực tế để khớp thời lượng nói, tuyệt đối không dịch dài dòng kiểu sách vở.
        3. Tối ưu văn bản cho AI đọc giọng (TTS): không dùng dấu ngoặc kép, không dùng dấu gạch ngang giữa câu, không ghi chú thích trong ngoặc đơn; viết rõ chữ số hoặc ký hiệu ngắn gọn để đọc mượt.
        4. Giữ chính xác id của từng câu và trả về đúng JSON theo schema.
        """;

    public GeminiContextTranslator(
        string apiKeysRaw,
        string primaryModel = "gemini-3.5-flash-lite",
        string? fallbackModelsRaw = null,
        bool sendKeyframes = true,
        int maxRetryCount = 3)
    {
        _apiKeys = ParseEntries(apiKeysRaw);

        var modelList = new List<string> { NormalizeModelName(primaryModel) };
        foreach (var fb in ParseEntries(fallbackModelsRaw))
        {
            var clean = NormalizeModelName(fb);
            if (!modelList.Contains(clean, StringComparer.OrdinalIgnoreCase))
                modelList.Add(clean);
        }
        _models = modelList;

        _sendKeyframes = sendKeyframes;
        _maxRetryCount = Math.Clamp(maxRetryCount, 0, 5);
    }

    private static List<string> ParseEntries(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        return raw
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();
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
    /// Lấy danh sách model Gemini khả dụng (tự lấy key đầu tiên nếu ô cài đặt có nhiều key).
    /// </summary>
    public static async Task<List<string>> FetchAvailableModelsAsync(
        string apiKeysRaw, CancellationToken ct = default)
    {
        var firstKey = ParseEntries(apiKeysRaw).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(firstKey))
            throw new InvalidOperationException("Vui lòng nhập ít nhất 1 Gemini API Key trước khi tải danh sách model.");

        var url = $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(firstKey)}";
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
                var cleanName = NormalizeModelName(nameProp.GetString());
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
        CancellationToken ct = default,
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null)
    {
        if (_apiKeys.Count == 0)
            throw new InvalidOperationException("Chưa nhập Gemini API Key. Hãy mở Cài đặt AI để điền ít nhất 1 khóa.");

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

        for (int startIdx = 0, batchNo = 1; startIdx < segments.Count; startIdx += batchSize, batchNo++)
        {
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
            var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                serializedBody, batchNo, totalBatches, progress, ct);

            using var doc = JsonDocument.Parse(respText);
            var jsonOut = doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString();

            if (!string.IsNullOrWhiteSpace(jsonOut))
            {
                var parsed = JsonSerializer.Deserialize<BatchResponse>(jsonOut);
                if (parsed?.Items != null && parsed.Items.Count > 0)
                {
                    var batchMap = new Dictionary<int, string>();
                    foreach (var item in parsed.Items)
                    {
                        var cleanText = item.TranslatedText.Trim();
                        resultMap[item.Id] = cleanText;
                        batchMap[item.Id] = cleanText;
                    }

                    // Lưu cuốn chiếu ngay sau khi xong lô này
                    onBatchCompleted?.Invoke(batchMap);
                    progress?.Report($"Đã lưu lô {batchNo}/{totalBatches} ({usedModel}).");
                }
            }

            if (batchNo < totalBatches)
                await Task.Delay(1000, ct);
        }

        return resultMap;
    }

    private async Task<(string ResponseBody, string UsedModel)> PostWithRotationAndFallbackAsync(
        string serializedBody,
        int batchNo,
        int totalBatches,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string lastError = "Không nhận được phản hồi từ Gemini API.";
        int suggestedRetrySec = 0;

        for (int round = 0; round <= _maxRetryCount; round++)
        {
            bool anyTransientFailure = false;

            for (int mOffset = 0; mOffset < _models.Count; mOffset++)
            {
                int modelIdx = (_activeModelIndex + mOffset) % _models.Count;
                string modelName = _models[modelIdx];
                if (_disabledModels.Contains(modelName))
                    continue;

                for (int kOffset = 0; kOffset < _apiKeys.Count; kOffset++)
                {
                    int keyIdx = (_activeKeyIndex + kOffset) % _apiKeys.Count;
                    string apiKey = _apiKeys[keyIdx];

                    progress?.Report(
                        $"Đang dịch lô {batchNo}/{totalBatches} [{modelName} · Key {keyIdx + 1}/{_apiKeys.Count}]...");

                    var url = $"https://generativelanguage.googleapis.com/v1beta/models/{modelName}:generateContent?key={Uri.EscapeDataString(apiKey)}";

                    HttpResponseMessage resp;
                    string respText;
                    try
                    {
                        using var content = new StringContent(serializedBody, Encoding.UTF8, "application/json");
                        resp = await Http.PostAsync(url, content, ct);
                        respText = await resp.Content.ReadAsStringAsync(ct);
                    }
                    catch (HttpRequestException ex)
                    {
                        anyTransientFailure = true;
                        lastError = $"Lỗi mạng khi gọi {modelName}: {ex.Message}";
                        break; // Thử model kế tiếp
                    }
                    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                    {
                        anyTransientFailure = true;
                        lastError = $"Hết thời gian chờ phản hồi từ {modelName}.";
                        break;
                    }

                    using (resp)
                    {
                        if (resp.IsSuccessStatusCode)
                        {
                            _activeModelIndex = modelIdx;
                            _activeKeyIndex = keyIdx;
                            return (respText, modelName);
                        }

                        int code = (int)resp.StatusCode;
                        lastError = $"Gemini API ({modelName}, Key #{keyIdx + 1}) lỗi {code}:\n{respText}";

                        var retryAfter = (int)Math.Ceiling(resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 0);
                        if (retryAfter > suggestedRetrySec) suggestedRetrySec = retryAfter;

                        if (code == 404)
                        {
                            // Model không tồn tại -> khóa luôn model này và nhảy sang model dự phòng
                            _disabledModels.Add(modelName);
                            progress?.Report($"Model {modelName} không khả dụng (404), chuyển model dự phòng...");
                            break;
                        }

                        if (code == 429)
                        {
                            anyTransientFailure = true;
                            if (kOffset + 1 < _apiKeys.Count)
                            {
                                progress?.Report($"Key #{keyIdx + 1} chạm hạn mức (429), xoay sang Key #{((keyIdx + 1) % _apiKeys.Count) + 1}...");
                                await Task.Delay(900, ct);
                                continue;
                            }
                            // Hết key trên model hiện tại -> chuyển sang model dự phòng
                            if (mOffset + 1 < _models.Count)
                                progress?.Report($"Hết hạn mức trên {modelName} (429), chuyển sang model dự phòng...");
                            break;
                        }

                        if (code == 401 || code == 403)
                        {
                            if (kOffset + 1 < _apiKeys.Count)
                            {
                                progress?.Report($"Key #{keyIdx + 1} lỗi xác thực ({code}), xoay sang key kế tiếp...");
                                continue;
                            }
                            throw new InvalidOperationException(lastError);
                        }

                        if (code == 503 || code == 500 || code == 502 || code == 504)
                        {
                            anyTransientFailure = true;
                            progress?.Report($"Model {modelName} đang quá tải ({code}), chuyển sang model dự phòng...");
                            break;
                        }

                        // Các lỗi 400 / cú pháp khác -> báo ngay để tránh retry vô ích
                        throw new InvalidOperationException(lastError);
                    }
                }
            }

            if (_disabledModels.Count >= _models.Count)
                throw new InvalidOperationException($"Tất cả model Gemini đã cấu hình đều không khả dụng (404).\n\n{lastError}");

            if (anyTransientFailure && round < _maxRetryCount)
            {
                int waitSec = suggestedRetrySec > 0
                    ? Math.Clamp(suggestedRetrySec, 4, 45)
                    : Math.Clamp(6 * (1 << round), 4, 45);
                suggestedRetrySec = 0;

                progress?.Report(
                    $"Các key/model đang bận ở lô {batchNo}/{totalBatches}, tự thử lại vòng {round + 2}/{_maxRetryCount + 1} sau {waitSec}s...");
                await Task.Delay(TimeSpan.FromSeconds(waitSec), ct);
                continue;
            }

            break;
        }

        throw new InvalidOperationException(
            $"Dịch lô {batchNo}/{totalBatches} thất bại sau khi đã xoay toàn bộ API Key và model dự phòng. " +
            $"Các lô trước đó đã được tự động lưu, bạn có thể bấm 'Dịch thiếu' để chạy tiếp.\n\nChi tiết:\n{lastError}");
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
    private const string ProfileSystemInstruction = """
        Bạn là trợ lý phân tích bối cảnh video phục vụ biên dịch lồng tiếng tiếng Việt.
        Dựa vào các khung hình mẫu và ghi chú của người dùng, hãy viết một bản HỒ SƠ PHIM thật ngắn gọn (tối đa 180 từ) gồm 4 gạch đầu dòng:
        - Bối cảnh & thể loại video.
        - Nhân vật xuất hiện (ước lượng giới tính, độ tuổi, vai vế).
        - Quy tắc xưng hô tiếng Việt đề xuất (ví dụ: tôi/bạn, anh/em, ta/ngươi...).
        - Tông giọng lồng tiếng phù hợp (hài hước, trang trọng, đời thường, kịch tính...).
        Chỉ trả về nội dung hồ sơ, không mở đầu hay kết luận dài dòng.
        """;

    private const string ShortenSystemInstruction = """
        Bạn là biên tập viên rút gọn kịch bản lồng tiếng tiếng Việt.
        Các câu sau khi tạo giọng AI đang bị dài hơn khung thời lượng cho phép.
        Nhiệm vụ bắt buộc:
        1. Viết lại từng câu sao cho số âm tiết thực tế NHỎ HƠN HOẶC BẰNG target_syllables.
        2. Giữ nguyên ý chính, tông giọng và cách xưng hô theo ngữ cảnh; diễn đạt tự nhiên như văn nói, không cắt cụt mất nghĩa.
        3. Không dùng dấu ngoặc kép, không ghi chú thích, tối ưu để AI đọc mượt.
        4. Giữ chính xác id của từng câu và trả về đúng JSON theo schema.
        """;

    public async Task<string> AnalyzeContextFromKeyframesAsync(
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!_sendKeyframes || _apiKeys.Count == 0 || keyframePaths.Count == 0)
            return string.Empty;

        var parts = new List<object>();
        foreach (var imgPath in keyframePaths.Take(5))
        {
            if (!File.Exists(imgPath)) continue;
            var bytes = await File.ReadAllBytesAsync(imgPath, ct);
            parts.Add(new
            {
                inlineData = new
                {
                    mimeType = "image/jpeg",
                    data = Convert.ToBase64String(bytes)
                }
            });
        }

        if (parts.Count == 0)
            return string.Empty;

        parts.Add(new
        {
            text = $"Ghi chú ban đầu của người dùng: {(string.IsNullOrWhiteSpace(userContextNote) ? "(không có)" : userContextNote)}\n" +
                   "Hãy phân tích các khung hình này và lập Hồ sơ phim ngắn gọn để dùng xuyên suốt quá trình dịch."
        });

        var requestBody = new
        {
            systemInstruction = new { parts = new[] { new { text = ProfileSystemInstruction } } },
            contents = new[] { new { role = "user", parts } },
            generationConfig = new { temperature = 0.2 }
        };

        progress?.Report("Đang phân tích 5 khung hình tạo Hồ sơ phim (1 lần duy nhất)...");
        var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
            JsonSerializer.Serialize(requestBody), 1, 1, progress, ct);

        using var doc = JsonDocument.Parse(respText);
        var profile = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()?.Trim() ?? string.Empty;

        progress?.Report($"Đã tạo xong Hồ sơ phim ({usedModel}).");
        return profile;
    }

    public async Task<Dictionary<int, string>> ShortenOverflowSegmentsAsync(
        IReadOnlyList<SegmentItem> overflowSegments,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (_apiKeys.Count == 0 || overflowSegments.Count == 0)
            return new Dictionary<int, string>();

        const int batchSize = 30;
        var resultMap = new Dictionary<int, string>();
        int totalBatches = (int)Math.Ceiling(overflowSegments.Count / (double)batchSize);

        for (int startIdx = 0, batchNo = 1; startIdx < overflowSegments.Count; startIdx += batchSize, batchNo++)
        {
            var batch = overflowSegments.Skip(startIdx).Take(batchSize).ToList();
            var payload = batch.Select(s => new
            {
                id = s.Id,
                slot_duration_sec = Math.Round(s.SlotDuration, 2),
                current_tts_sec = Math.Round(s.TtsDuration, 2),
                target_syllables = Math.Max(2, (int)Math.Floor(s.SlotDuration * 3.8)),
                original_text = s.OriginalText,
                current_vietnamese = s.TranslatedText
            });

            var promptText =
                $"Hồ sơ phim & ngữ cảnh:\n{contextNote}\n\n" +
                $"Danh sách các câu bị tràn thời lượng cần rút gọn:\n" +
                $"{JsonSerializer.Serialize(payload)}";

            var requestBody = new
            {
                systemInstruction = new { parts = new[] { new { text = ShortenSystemInstruction } } },
                contents = new[] { new { role = "user", parts = new object[] { new { text = promptText } } } },
                generationConfig = new
                {
                    temperature = 0.25,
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

            progress?.Report($"Đang rút gọn câu tràn khung lô {batchNo}/{totalBatches}...");
            var (respText, _) = await PostWithRotationAndFallbackAsync(
                JsonSerializer.Serialize(requestBody), batchNo, totalBatches, progress, ct);

            using var doc = JsonDocument.Parse(respText);
            var jsonOut = doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString();

            if (!string.IsNullOrWhiteSpace(jsonOut))
            {
                var parsed = JsonSerializer.Deserialize<BatchResponse>(jsonOut);
                if (parsed?.Items != null)
                {
                    foreach (var item in parsed.Items)
                    {
                        var clean = item.TranslatedText.Trim();
                        if (!string.IsNullOrWhiteSpace(clean))
                            resultMap[item.Id] = clean;
                    }
                }
            }

            if (batchNo < totalBatches)
                await Task.Delay(800, ct);
        }

        return resultMap;
    }
}