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
    private readonly List<string> _apiKeys;
    private readonly List<string> _models;
    private readonly HashSet<string> _disabledModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _sendKeyframes;
    private readonly int _maxRetryCount;

    private int _activeKeyIndex;
    private int _activeModelIndex;

    public string ProviderName => $"OpenAI-Compatible ({_models[_activeModelIndex]})";
    public bool IsLocalOllamaEndpoint => _baseUrl.Contains("11434", StringComparison.OrdinalIgnoreCase);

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
        string apiKeysRaw,
        string primaryModel = "gpt-4o-mini",
        string? fallbackModelsRaw = null,
        bool sendKeyframes = false,
        int maxRetryCount = 3)
    {
        _baseUrl = NormalizeBaseUrl(baseUrl);

        var parsedKeys = ParseEntries(apiKeysRaw);
        // Cho phép để trống key khi chạy Ollama / LM Studio cục bộ
        _apiKeys = parsedKeys.Count > 0 ? parsedKeys : new List<string> { string.Empty };

        var firstModel = string.IsNullOrWhiteSpace(primaryModel) ? "gpt-4o-mini" : primaryModel.Trim();
        var modelList = new List<string> { firstModel };
        foreach (var fb in ParseEntries(fallbackModelsRaw))
        {
            if (!modelList.Contains(fb, StringComparer.OrdinalIgnoreCase))
                modelList.Add(fb);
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

    private static string NormalizeBaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "https://api.openai.com/v1";
        return url.Trim().TrimEnd('/');
    }

    public static async Task<List<string>> FetchAvailableModelsAsync(
        string baseUrl, string apiKeysRaw, CancellationToken ct = default)
    {
        var firstKey = ParseEntries(apiKeysRaw).FirstOrDefault();
        var url = $"{NormalizeBaseUrl(baseUrl)}/models";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(firstKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", firstKey);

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
        CancellationToken ct = default,
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null)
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

            object userContent = imageParts.Count > 0
                ? new List<object>(imageParts) { new { type = "text", text = promptText } }
                : promptText;

            var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                endpoint, userContent, batchNo, totalBatches, progress, ct);

            using var doc = JsonDocument.Parse(respText);
            var rawContent = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            var cleanJson = ExtractJsonObject(rawContent);
            if (!string.IsNullOrWhiteSpace(cleanJson))
            {
                var parsed = JsonSerializer.Deserialize<BatchResponse>(cleanJson);
                if (parsed?.Items != null && parsed.Items.Count > 0)
                {
                    var batchMap = new Dictionary<int, string>();
                    foreach (var item in parsed.Items)
                    {
                        var cleanText = item.TranslatedText.Trim();
                        resultMap[item.Id] = cleanText;
                        batchMap[item.Id] = cleanText;
                    }

                    onBatchCompleted?.Invoke(batchMap);
                    progress?.Report($"Đã lưu lô {batchNo}/{totalBatches} ({usedModel}).");
                }
            }

            if (batchNo < totalBatches)
                await Task.Delay(800, ct);
        }

        return resultMap;
    }

    private async Task<(string ResponseBody, string UsedModel)> PostWithRotationAndFallbackAsync(
        string endpoint,
        object userContent,
        int batchNo,
        int totalBatches,
        IProgress<string>? progress,
        CancellationToken ct,
        string? systemPromptOverride = null,
        bool forceJson = true)
    {
        string lastError = "Không nhận được phản hồi từ OpenAI-Compatible API.";
        int suggestedRetrySec = 0;
        string activeSystemPrompt = systemPromptOverride ?? SystemInstruction;

        for (int round = 0; round <= _maxRetryCount; round++)
        {
            bool anyTransientFailure = false;

            for (int mOffset = 0; mOffset < _models.Count; mOffset++)
            {
                int modelIdx = (_activeModelIndex + mOffset) % _models.Count;
                string modelName = _models[modelIdx];
                if (_disabledModels.Contains(modelName))
                    continue;

                var bodyDict = new Dictionary<string, object>
                {
                    ["model"] = modelName,
                    ["temperature"] = 0.25,
                    ["messages"] = new object[]
                    {
                        new { role = "system", content = activeSystemPrompt },
                        new { role = "user", content = userContent }
                    }
                };
                if (forceJson)
                    bodyDict["response_format"] = new { type = "json_object" };

                var serialized = JsonSerializer.Serialize(bodyDict);

                for (int kOffset = 0; kOffset < _apiKeys.Count; kOffset++)
                {
                    int keyIdx = (_activeKeyIndex + kOffset) % _apiKeys.Count;
                    string apiKey = _apiKeys[keyIdx];

                    progress?.Report(
                        $"Đang dịch lô {batchNo}/{totalBatches} [{modelName} · Key {keyIdx + 1}/{_apiKeys.Count}]...");

                    HttpResponseMessage resp;
                    string respText;
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                        {
                            Content = new StringContent(serialized, Encoding.UTF8, "application/json")
                        };
                        if (!string.IsNullOrWhiteSpace(apiKey))
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                        resp = await Http.SendAsync(req, ct);
                        respText = await resp.Content.ReadAsStringAsync(ct);
                    }
                    catch (HttpRequestException ex)
                    {
                        anyTransientFailure = true;
                        lastError = $"Lỗi mạng khi gọi {modelName}: {ex.Message}";
                        break;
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
                        lastError = $"API ({modelName}, Key #{keyIdx + 1}) lỗi {code}:\n{respText}";

                        var retryAfter = (int)Math.Ceiling(resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 0);
                        if (retryAfter > suggestedRetrySec) suggestedRetrySec = retryAfter;

                        if (code == 404)
                        {
                            _disabledModels.Add(modelName);
                            progress?.Report($"Model {modelName} không tồn tại (404), chuyển model dự phòng...");
                            break;
                        }

                        if (code == 429)
                        {
                            anyTransientFailure = true;
                            if (kOffset + 1 < _apiKeys.Count)
                            {
                                progress?.Report($"Key #{keyIdx + 1} chạm hạn mức (429), xoay sang key kế tiếp...");
                                await Task.Delay(900, ct);
                                continue;
                            }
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
                            progress?.Report($"Model {modelName} đang quá tải ({code}), chuyển model dự phòng...");
                            break;
                        }

                        if (code == 400 && _sendKeyframes)
                        {
                            throw new InvalidOperationException(
                                $"API lỗi (400). Nếu model '{modelName}' không hỗ trợ ảnh, hãy bỏ tích 'Gửi 5 khung hình' trong Cài đặt AI.\n\nChi tiết:\n{respText}");
                        }

                        throw new InvalidOperationException(lastError);
                    }
                }
            }

            if (_disabledModels.Count >= _models.Count)
                throw new InvalidOperationException($"Tất cả model đã cấu hình đều không khả dụng (404).\n\n{lastError}");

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
            $"Dịch lô {batchNo}/{totalBatches} thất bại sau khi đã thử toàn bộ key và model dự phòng. " +
            $"Các lô trước đó đã được lưu tự động, bấm 'Dịch thiếu' để tiếp tục.\n\nChi tiết:\n{lastError}");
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
    private const string ProfileSystemInstruction = """
        Bạn là trợ lý phân tích bối cảnh video phục vụ biên dịch lồng tiếng tiếng Việt.
        Dựa vào các khung hình mẫu và ghi chú của người dùng, hãy viết một bản HỒ SƠ PHIM ngắn gọn (tối đa 180 từ) gồm 4 gạch đầu dòng:
        - Bối cảnh & thể loại video.
        - Nhân vật xuất hiện (giới tính, độ tuổi, vai vế).
        - Quy tắc xưng hô tiếng Việt đề xuất.
        - Tông giọng lồng tiếng phù hợp.
        Chỉ trả về nội dung hồ sơ.
        """;

    private const string ShortenSystemInstruction = """
        Bạn là biên tập viên rút gọn kịch bản lồng tiếng tiếng Việt.
        Các câu sau khi tạo giọng AI đang bị tràn khung thời lượng.
        1. Viết lại từng câu sao cho số âm tiết thực tế NHỎ HƠN HOẶC BẰNG target_syllables, giữ nguyên ý chính và xưng hô.
        2. Tối ưu văn nói cho AI đọc giọng mượt, không dùng dấu ngoặc kép hay chú thích.
        3. Chỉ trả về đúng 1 JSON object hợp lệ: {"items":[{"id":1,"translated_text":"Nội dung đã rút gọn"}]}
        """;

    public async Task<string> AnalyzeContextFromKeyframesAsync(
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!_sendKeyframes || keyframePaths.Count == 0)
            return string.Empty;

        var parts = new List<object>();
        foreach (var imgPath in keyframePaths.Take(5))
        {
            if (!File.Exists(imgPath)) continue;
            var bytes = await File.ReadAllBytesAsync(imgPath, ct);
            parts.Add(new
            {
                type = "image_url",
                image_url = new { url = $"data:image/jpeg;base64,{Convert.ToBase64String(bytes)}" }
            });
        }

        if (parts.Count == 0)
            return string.Empty;

        parts.Add(new
        {
            type = "text",
            text = $"Ghi chú người dùng: {(string.IsNullOrWhiteSpace(userContextNote) ? "(không có)" : userContextNote)}\n" +
                   "Hãy lập Hồ sơ phim ngắn gọn để làm chuẩn xưng hô cho toàn bộ bản dịch."
        });

        progress?.Report("Đang phân tích 5 khung hình tạo Hồ sơ phim (1 lần duy nhất)...");
        var endpoint = $"{_baseUrl}/chat/completions";
        var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
            endpoint, parts, 1, 1, progress, ct, ProfileSystemInstruction, forceJson: false);

        using var doc = JsonDocument.Parse(respText);
        var profile = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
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
        if (overflowSegments.Count == 0)
            return new Dictionary<int, string>();

        const int batchSize = 30;
        var resultMap = new Dictionary<int, string>();
        int totalBatches = (int)Math.Ceiling(overflowSegments.Count / (double)batchSize);
        var endpoint = $"{_baseUrl}/chat/completions";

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
                $"Danh sách câu bị tràn thời lượng cần rút gọn:\n" +
                $"{JsonSerializer.Serialize(payload)}";

            progress?.Report($"Đang rút gọn câu tràn khung lô {batchNo}/{totalBatches}...");
            var (respText, _) = await PostWithRotationAndFallbackAsync(
                endpoint, promptText, batchNo, totalBatches, progress, ct, ShortenSystemInstruction, forceJson: true);

            using var doc = JsonDocument.Parse(respText);
            var rawContent = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            var cleanJson = ExtractJsonObject(rawContent);
            if (!string.IsNullOrWhiteSpace(cleanJson))
            {
                var parsed = JsonSerializer.Deserialize<BatchResponse>(cleanJson);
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