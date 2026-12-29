using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;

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

    private static string BuildSystemInstruction(LanguageSpeechSpec spec, string? contextNote = null)
    {
        bool isRecapMode = !string.IsNullOrWhiteSpace(contextNote) &&
                           (contextNote.Contains("[CHẾ ĐỘ KỂ CHUYỆN REVIEW]", StringComparison.OrdinalIgnoreCase) ||
                            contextNote.Contains("tóm tắt ngôi thứ 3", StringComparison.OrdinalIgnoreCase));

        string styleRule = isRecapMode
            ? "1. CHẾ ĐỘ KỂ CHUYỆN REVIEW PHIM NGÔI THỨ 3: Không dịch sát thoại xưng 'tôi - bạn' rời rạc; hãy biên tập và dẫn chuyện lại diễn biến ở ngôi thứ 3 cuốn hút, liền mạch như kênh Review phim triệu view (dùng tên nhân vật hoặc 'chàng trai', 'cô gái', 'hắn'...), kết nối mượt mà từ câu trước sang câu sau."
            : "1. Dựa vào hình ảnh khung hình video (nếu có), Hồ sơ phim, mã người nói (speaker) và ghi chú ngữ cảnh để xác định đúng tông giọng, giới tính, vai vế và giữ nhất quán đại từ xưng hô từ đầu đến cuối.";

        string noResidualCjkRule = ResidualForeignScriptDetector.TargetUsesCjkScript(spec.Code)
            ? ""
            : " TUYỆT ĐỐI KHÔNG để sót bất kỳ chữ Hán / Nhật / Hàn nào chưa dịch trong kết quả; mọi tên riêng phải phiên âm chuẩn sang chữ cái của ngôn ngữ đích.";

        return $"""
        Bạn là biên dịch viên và biên tập kịch bản lồng tiếng phim chuyên nghiệp sang {spec.DisplayNameVi}.
        Nguyên tắc bắt buộc:
        {styleRule}
        2. Mỗi câu có giới hạn độ dài mục tiêu (target_units tính bằng {spec.UnitNameVi}) dựa trên thời lượng slot và khoảng lặng kế tiếp (gap_after_sec). Khi gap_after_sec = 0 (thoại dồn dập), bắt buộc viết thật gọn không vượt target_units; khi có khoảng lặng rộng, diễn đạt tự nhiên như văn nói thực tế.
        3. Tối ưu văn bản cho AI đọc giọng (TTS): không dùng dấu ngoặc kép, không dùng dấu gạch ngang giữa câu, không ghi chú thích trong ngoặc đơn; viết rõ chữ số hoặc ký hiệu ngắn gọn để đọc mượt.{noResidualCjkRule}
        4. Nếu xác định được giới tính nhân vật nói câu đó từ khung hình hoặc ngữ cảnh xưng hô, trả thêm trường "gender": "M" (Nam) hoặc "F" (Nữ).
        5. BẮT BUỘC trả về đầy đủ MỌI id trong danh sách đầu vào, không bỏ sót bất kỳ id nào. Chỉ trả về duy nhất một JSON object hợp lệ đúng cấu trúc sau, không kèm lời giải thích hay markdown:
        {"{"}"items":[{"{"}"id":1,"translated_text":"Nội dung dịch","gender":"M"{"}"}]{"}"}
        """;
    }

    private static string BuildProfileInstruction(LanguageSpeechSpec spec) =>
        $"""
        Bạn là trợ lý phân tích bối cảnh video phục vụ biên dịch lồng tiếng {spec.DisplayNameVi}.
        Dựa vào các khung hình mẫu và ghi chú của người dùng, hãy viết một bản HỒ SƠ PHIM ngắn gọn (tối đa 180 từ) gồm 4 gạch đầu dòng:
        - Bối cảnh & thể loại video.
        - Nhân vật xuất hiện (giới tính Nam/Nữ, độ tuổi, vai vế).
        - Quy tắc xưng hô & thuật ngữ {spec.DisplayNameVi} thống nhất xuyên suốt.
        - Tông giọng lồng tiếng phù hợp.
        Chỉ trả về nội dung hồ sơ.
        """;

    private static string BuildShortenInstruction(LanguageSpeechSpec spec) =>
        $"""
        Bạn là biên tập viên rút gọn kịch bản lồng tiếng {spec.DisplayNameVi}.
        Các câu sau khi tạo giọng AI đang bị tràn khung thời lượng.
        1. Viết lại từng câu bằng {spec.DisplayNameVi} sao cho số {spec.UnitNameVi} thực tế NHỎ HƠN HOẶC BẰNG target_units, giữ nguyên ý chính và xưng hô.
        2. Tối ưu văn nói cho AI đọc giọng mượt, không dùng dấu ngoặc kép hay chú thích.
        3. Chỉ trả về đúng 1 JSON object hợp lệ cho đầy đủ các id: {"{"}"items":[{"{"}"id":1,"translated_text":"Nội dung đã rút gọn"{"}"}]{"}"}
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
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null,
        string targetLang = "vi")
    {
        var langSpec = TranslationBudgetHelper.GetLanguageSpec(targetLang);
        string genreHint = StoryBibleHelper.DetectGenreHint(segments, contextNote);
        string systemPrompt = StoryBibleHelper.BuildTranslationSystemPrompt(langSpec, contextNote, genreHint);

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

        const int batchSize = 25;
        const int lookBehind = 5;
        const int lookAhead = 4;
        var resultMap = new Dictionary<int, string>();
        var segById = segments.ToDictionary(s => s.Id);
        var indexById = new Dictionary<int, int>(segments.Count);
        for (int idx = 0; idx < segments.Count; idx++)
            indexById[segments[idx].Id] = idx;

        // Bộ nhớ xưng hô cuốn chiếu theo từng mã người nói xuyên suốt nhiều lô
        var speakerMemory = new Dictionary<string, (string Gender, string SampleTranslated)>(StringComparer.OrdinalIgnoreCase);

        int totalBatches = (int)Math.Ceiling(segments.Count / (double)batchSize);
        var endpoint = $"{_baseUrl}/chat/completions";

        for (int startIdx = 0, batchNo = 1; startIdx < segments.Count; startIdx += batchSize, batchNo++)
        {
            var batch = segments.Skip(startIdx).Take(batchSize).ToList();
            var prevContext = new List<object>();
            var upcomingPreview = new List<object>();

            if (startIdx > 0)
            {
                var prevSlice = segments.Skip(Math.Max(0, startIdx - lookBehind)).Take(Math.Min(lookBehind, startIdx));
                foreach (var p in prevSlice)
                {
                    prevContext.Add(new
                    {
                        id = p.Id,
                        speaker = string.IsNullOrWhiteSpace(p.Speaker) ? null : p.Speaker,
                        original = p.OriginalText,
                        translated = resultMap.GetValueOrDefault(p.Id, "")
                    });
                }
            }

            int afterIdx = startIdx + batch.Count;
            if (afterIdx < segments.Count)
            {
                foreach (var u in segments.Skip(afterIdx).Take(lookAhead))
                {
                    upcomingPreview.Add(new
                    {
                        id = u.Id,
                        speaker = string.IsNullOrWhiteSpace(u.Speaker) ? null : u.Speaker,
                        original = u.OriginalText
                    });
                }
            }

            object BuildPayloadForSlice(IReadOnlyList<SegmentItem> slice) =>
                slice.Select(s =>
                {
                    int globalIdx = indexById.GetValueOrDefault(s.Id, 0);
                    var budget = TranslationBudgetHelper.ComputeLookAheadBudget(segments, globalIdx, langSpec);
                    return new
                    {
                        id = s.Id,
                        speaker = string.IsNullOrWhiteSpace(s.Speaker) ? null : s.Speaker,
                        duration_sec = s.SlotDuration,
                        gap_after_sec = budget.GapAfterSec,
                        target_units = budget.TargetUnits,
                        target_syllables = budget.TargetUnits,
                        original_text = s.OriginalText
                    };
                }).ToList();

            var speakerNotes = speakerMemory.Count > 0
                ? $"\nBảng nhân vật đã xác lập ở các lô trước (giữ nhất quán xưng hô 100%): " +
                  $"{JsonSerializer.Serialize(speakerMemory.Select(kv => new { speaker = kv.Key, gender = kv.Value.Gender, sample = kv.Value.SampleTranslated }))}\n"
                : string.Empty;

            var upcomingSection = upcomingPreview.Count > 0
                ? $"\nCác câu gốc sắp tới ngay sau lô này (upcoming_preview — chỉ để hiểu trọn mạch câu bị vắt dòng, KHÔNG dịch các id này):\n{JsonSerializer.Serialize(upcomingPreview)}\n"
                : string.Empty;

            var promptText =
                $"Hồ sơ phim & Ghi chú ngữ cảnh:\n{contextNote}{speakerNotes}\n" +
                $"Các câu vừa dịch trước đó (prev_context — chỉ để nối mạch ngữ cảnh, KHÔNG dịch lại):\n" +
                $"{JsonSerializer.Serialize(prevContext)}{upcomingSection}\n" +
                $"Danh sách {batch.Count} câu cần dịch sang {langSpec.DisplayNameVi} (BẮT BUỘC trả đủ đúng {batch.Count} id sau):\n" +
                $"{JsonSerializer.Serialize(BuildPayloadForSlice(batch))}";

            object userContent = imageParts.Count > 0
                ? new List<object>(imageParts) { new { type = "text", text = promptText } }
                : promptText;

            var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                endpoint, userContent, batchNo, totalBatches, progress, ct, systemPrompt, forceJson: true);

            var batchMap = new Dictionary<int, string>();
            ParseAndApplyTranslatedItems(ExtractResponseContent(respText), segById, speakerMemory, resultMap, batchMap);

            // Tự động gọi bù ngay các câu bị LLM bỏ sót trong lô 35 câu (nếu có)
            var missingInBatch = batch
                .Where(s => !batchMap.TryGetValue(s.Id, out var val) || string.IsNullOrWhiteSpace(val))
                .ToList();

            if (missingInBatch.Count > 0 && missingInBatch.Count < batch.Count)
            {
                progress?.Report($"Phát hiện {missingInBatch.Count} câu bị sót ở lô {batchNo}/{totalBatches}, đang tự động dịch bù...");
                var retryPrompt =
                    $"Ghi chú ngữ cảnh: {contextNote}{speakerNotes}\n" +
                    $"Hãy dịch bổ sung chính xác {missingInBatch.Count} câu bị sót sau sang {langSpec.DisplayNameVi} (bắt buộc trả đủ mọi id):\n" +
                    $"{JsonSerializer.Serialize(BuildPayloadForSlice(missingInBatch))}";

                try
                {
                    var (retryResp, _) = await PostWithRotationAndFallbackAsync(
                        endpoint, retryPrompt, batchNo, totalBatches, progress, ct, systemPrompt, forceJson: true);
                    ParseAndApplyTranslatedItems(ExtractResponseContent(retryResp), segById, speakerMemory, resultMap, batchMap);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Giữ nguyên các câu đã dịch thành công trong lô nếu lượt gọi bù phụ bị gián đoạn
                }
            }

            if (batchMap.Count > 0)
            {
                TranslationBudgetHelper.PropagateSpeakerGenders(segments);
                onBatchCompleted?.Invoke(batchMap);
                progress?.Report($"Đã lưu lô {batchNo}/{totalBatches} ({batchMap.Count}/{batch.Count} câu · {usedModel}).");
            }

            if (batchNo < totalBatches)
                await Task.Delay(800, ct);
        }

        TranslationBudgetHelper.PropagateSpeakerGenders(segments);
        return resultMap;
    }

    private static string? ExtractResponseContent(string respText)
    {
        using var doc = JsonDocument.Parse(respText);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();
    }

    private static void ParseAndApplyTranslatedItems(
        string? rawContent,
        IReadOnlyDictionary<int, SegmentItem> segById,
        Dictionary<string, (string Gender, string SampleTranslated)> speakerMemory,
        Dictionary<int, string> resultMap,
        Dictionary<int, string> batchMap)
    {
        var cleanJson = ExtractJsonObject(rawContent);
        if (string.IsNullOrWhiteSpace(cleanJson)) return;

        BatchResponse? parsed;
        try { parsed = JsonSerializer.Deserialize<BatchResponse>(cleanJson); }
        catch { return; }

        if (parsed?.Items == null) return;
        foreach (var item in parsed.Items)
        {
            var cleanText = (item.TranslatedText ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanText)) continue;

            resultMap[item.Id] = cleanText;
            batchMap[item.Id] = cleanText;

            if (segById.TryGetValue(item.Id, out var seg))
            {
                string normGender = TranslationBudgetHelper.NormalizeGenderTag(item.Gender);
                if (!string.IsNullOrEmpty(normGender))
                    seg.SpeakerGender = normGender;

                if (!string.IsNullOrWhiteSpace(seg.Speaker))
                {
                    speakerMemory.TryGetValue(seg.Speaker, out var prevMem);
                    string memGender = !string.IsNullOrEmpty(normGender) ? normGender : prevMem.Gender;
                    string sample = cleanText.Length > 72 ? cleanText[..72] : cleanText;
                    speakerMemory[seg.Speaker] = (memGender ?? string.Empty, sample);
                }
            }
        }
    }

    private async Task<(string ResponseBody, string UsedModel)> PostWithRotationAndFallbackAsync(
        string endpoint,
        object userContent,
        int batchNo,
        int totalBatches,
        IProgress<string>? progress,
        CancellationToken ct,
        string systemPromptOverride,
        bool forceJson = true)
    {
        string lastError = "Không nhận được phản hồi từ OpenAI-Compatible API.";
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

                var bodyDict = new Dictionary<string, object>
                {
                    ["model"] = modelName,
                    ["temperature"] = 0.25,
                    ["messages"] = new object[]
                    {
                        new { role = "system", content = systemPromptOverride },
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

        [JsonPropertyName("gender")]
        public string? Gender { get; set; }
    }

    public Task<string> AnalyzeContextFromKeyframesAsync(
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string targetLang = "vi")
        => AnalyzeStoryBibleAsync(Array.Empty<SegmentItem>(), keyframePaths, userContextNote, progress, ct, targetLang);

    public async Task<string> AnalyzeStoryBibleAsync(
        IReadOnlyList<SegmentItem> allSegments,
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string targetLang = "vi")
    {
        var langSpec = TranslationBudgetHelper.GetLanguageSpec(targetLang);
        string scriptDigest = StoryBibleHelper.BuildFullScriptDigest(allSegments);
        string genreHint = StoryBibleHelper.DetectGenreHint(allSegments, userContextNote);

        var imageParts = new List<object>();
        if (_sendKeyframes && keyframePaths.Count > 0)
        {
            foreach (var imgPath in keyframePaths.Take(5))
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

        if (string.IsNullOrWhiteSpace(scriptDigest) && imageParts.Count == 0)
            return string.Empty;

        string textPrompt =
            $"Ghi chú của người dùng: {(string.IsNullOrWhiteSpace(userContextNote) ? "(không có)" : userContextNote)}\n\n" +
            (string.IsNullOrWhiteSpace(scriptDigest)
                ? $"Hãy phân tích các khung hình trên để lập Hồ sơ phim & Quy tắc xưng hô chuẩn cho bản dịch sang {langSpec.DisplayNameVi}."
                : $"[Trích đoạn kịch bản toàn tập để nhận diện bối cảnh, nhân vật & khóa cứng xưng hô]:\n{scriptDigest}\n\n" +
                  $"Hãy lập Hồ sơ phim & Bảng quy tắc xưng hô chuẩn cho toàn bộ bản dịch sang {langSpec.DisplayNameVi}.");

        string sysPrompt = StoryBibleHelper.BuildStoryBibleSystemPrompt(langSpec, genreHint);
        var endpoint = $"{_baseUrl}/chat/completions";

        progress?.Report("Pha 1/2: AI đang đọc kịch bản toàn tập để lập Hồ sơ cốt truyện & khóa cứng xưng hô nhân vật...");

        string respText;
        string usedModel;
        if (imageParts.Count > 0)
        {
            var multimodalContent = new List<object>(imageParts) { new { type = "text", text = textPrompt } };
            try
            {
                (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                    endpoint, multimodalContent, 1, 1, progress, ct, sysPrompt, forceJson: false);
            }
            catch (Exception) when (!ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(scriptDigest))
            {
                // Model thuần văn bản không nhận ảnh -> tự động chuyển mượt sang lập Hồ sơ từ kịch bản văn bản!
                (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                    endpoint, textPrompt, 1, 1, progress, ct, sysPrompt, forceJson: false);
            }
        }
        else
        {
            (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                endpoint, textPrompt, 1, 1, progress, ct, sysPrompt, forceJson: false);
        }

        using var doc = JsonDocument.Parse(respText);
        var profile = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString()?.Trim() ?? string.Empty;

        progress?.Report($"Đã lập xong Hồ sơ cốt truyện & xưng hô ({usedModel}).");
        return profile;
    }

    public async Task<Dictionary<int, string>> ShortenOverflowSegmentsAsync(
        IReadOnlyList<SegmentItem> overflowSegments,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string targetLang = "vi")
    {
        if (overflowSegments.Count == 0)
            return new Dictionary<int, string>();

        var langSpec = TranslationBudgetHelper.GetLanguageSpec(targetLang);
        string shortenSystemPrompt = BuildShortenInstruction(langSpec);

        const int batchSize = 30;
        var resultMap = new Dictionary<int, string>();
        int totalBatches = (int)Math.Ceiling(overflowSegments.Count / (double)batchSize);
        var endpoint = $"{_baseUrl}/chat/completions";

        for (int startIdx = 0, batchNo = 1; startIdx < overflowSegments.Count; startIdx += batchSize, batchNo++)
        {
            var batch = overflowSegments.Skip(startIdx).Take(batchSize).ToList();
            var payload = batch.Select(s =>
            {
                int targetU = TranslationBudgetHelper.ComputeShortenTargetUnits(s, langSpec);
                return new
                {
                    id = s.Id,
                    speaker = string.IsNullOrWhiteSpace(s.Speaker) ? null : s.Speaker,
                    slot_duration_sec = Math.Round(s.SlotDuration, 2),
                    current_tts_sec = Math.Round(s.TtsDuration, 2),
                    target_units = targetU,
                    target_syllables = targetU,
                    original_text = s.OriginalText,
                    current_translated = s.TranslatedText
                };
            });

            var promptText =
                $"Hồ sơ phim & ngữ cảnh:\n{contextNote}\n\n" +
                $"Danh sách câu bị tràn thời lượng cần rút gọn ({langSpec.DisplayNameVi}):\n" +
                $"{JsonSerializer.Serialize(payload)}";

            progress?.Report($"Đang rút gọn câu tràn khung lô {batchNo}/{totalBatches}...");
            var (respText, _) = await PostWithRotationAndFallbackAsync(
                endpoint, promptText, batchNo, totalBatches, progress, ct, shortenSystemPrompt, forceJson: true);

            var cleanJson = ExtractJsonObject(ExtractResponseContent(respText));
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
