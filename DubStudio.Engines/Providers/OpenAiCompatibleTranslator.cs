using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using System.Text.Encodings.Web;

namespace DubStudio.Engines.Providers;

public class OpenAiCompatibleTranslator : IContextTranslator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };
    private static readonly JsonSerializerOptions RawUtf8Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions FlexibleReadJson = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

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

                // ĐOẠN MỚI:
        var models = new List<string>();
        using var doc = JsonDocument.Parse(respText);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return models;

        if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dataArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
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

        // 1. Tự co lô nhỏ hơn cho Ollama cục bộ để không tràn ngữ cảnh & giữ chặt Hồ sơ phim
        int batchSize = IsLocalOllamaEndpoint ? 10 : 25;
        int lookBehind = IsLocalOllamaEndpoint ? 3 : 5;
        int lookAhead = IsLocalOllamaEndpoint ? 2 : 4;

        var resultMap = new Dictionary<int, string>();
        var segById = segments.ToDictionary(s => s.Id);
        var indexById = new Dictionary<int, int>(segments.Count);
        for (int idx = 0; idx < segments.Count; idx++)
            indexById[segments[idx].Id] = idx;

        var speakerMemory = new Dictionary<string, (string Gender, string SampleTranslated)>(StringComparer.OrdinalIgnoreCase);

        int totalBatches = (int)Math.Ceiling(segments.Count / (double)batchSize);
        var endpoint = $"{_baseUrl}/chat/completions";
        bool disallowCjk = !ResidualForeignScriptDetector.TargetUsesCjkScript(langSpec.Code);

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
                    // 2. Dự phòng lấy p.TranslatedText có sẵn khi chạy nút "Dịch thiếu"
                    string prevTranslated = resultMap.TryGetValue(p.Id, out var tr)
                        ? tr
                        : (p.TranslatedText ?? string.Empty);

                    prevContext.Add(new
                    {
                        id = p.Id,
                        speaker = string.IsNullOrWhiteSpace(p.Speaker) ? null : p.Speaker,
                        original = p.OriginalText,
                        translated = prevTranslated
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

            // 3. Gọn payload: bỏ trường trùng target_syllables, giữ target_units
            object BuildPayloadForSlice(IReadOnlyList<SegmentItem> slice) =>
            slice.Select(s =>
            {
                int globalIdx = indexById.GetValueOrDefault(s.Id, 0);
                var budget = TranslationBudgetHelper.ComputeLookAheadBudget(segments, globalIdx, langSpec);
                int expectedFloor = EstimateExpectedMinUnits(s.OriginalText, langSpec.Code);
                int minUnits = Math.Min(budget.TargetUnits, Math.Max(2, expectedFloor));
                return new
                {
                    id = s.Id,
                    speaker = string.IsNullOrWhiteSpace(s.Speaker) ? null : s.Speaker,
                    duration_sec = s.SlotDuration,
                    gap_after_sec = budget.GapAfterSec,
                    min_units = minUnits,
                    target_units = budget.TargetUnits,
                    original_text = s.OriginalText
                };
            }).ToList();
            // 4. Toàn bộ JsonSerializer.Serialize đều truyền RawUtf8Json để gửi thẳng tiếng Trung/Việt không bị \uXXXX
            var speakerNotes = speakerMemory.Count > 0
                ? $"\nBảng nhân vật đã xác lập ở các lô trước (giữ nhất quán xưng hô 100%): " +
                  $"{JsonSerializer.Serialize(speakerMemory.Select(kv => new { speaker = kv.Key, gender = kv.Value.Gender, sample = kv.Value.SampleTranslated }), RawUtf8Json)}\n"
                : string.Empty;

            var upcomingSection = upcomingPreview.Count > 0
                ? $"\nCác câu gốc sắp tới ngay sau lô này (upcoming_preview — chỉ để hiểu trọn mạch câu bị vắt dòng, KHÔNG dịch các id này):\n{JsonSerializer.Serialize(upcomingPreview, RawUtf8Json)}\n"
                : string.Empty;

            var promptText =
                $"Hồ sơ phim & Ghi chú ngữ cảnh:\n{contextNote}{speakerNotes}\n" +
                $"Các câu vừa dịch trước đó (prev_context — chỉ để nối mạch ngữ cảnh, KHÔNG dịch lại):\n" +
                $"{JsonSerializer.Serialize(prevContext, RawUtf8Json)}{upcomingSection}\n" +
                $"Danh sách {batch.Count} câu cần dịch sang {langSpec.DisplayNameVi} (BẮT BUỘC trả đủ đúng {batch.Count} id sau):\n" +
                $"{JsonSerializer.Serialize(BuildPayloadForSlice(batch), RawUtf8Json)}";

            object userContent = imageParts.Count > 0
                ? new List<object>(imageParts) { new { type = "text", text = promptText } }
                : promptText;

            var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                endpoint, userContent, batchNo, totalBatches, progress, ct, systemPrompt, forceJson: true);

            // 5. Khóa allowedIds để chặn AI dịch nhầm ID trong prev_context / upcoming_preview
            var allowedIds = batch.Select(s => s.Id).ToHashSet();
            var batchMap = new Dictionary<int, string>();
            ParseAndApplyTranslatedItems(
                ExtractResponseContent(respText), allowedIds, segById, speakerMemory, resultMap, batchMap);

            // 6. Tự phát hiện và dịch lại cả câu bị bỏ sót LẪN câu còn lẫn chữ Hán/Nhật/Hàn hoặc chép nguyên gốc
            var badOrMissingInBatch = batch
                .Where(s =>
                    !batchMap.TryGetValue(s.Id, out var val) ||
                    string.IsNullOrWhiteSpace(val) ||
                    IsSuspiciousTranslation(s.OriginalText, val, disallowCjk))
                .ToList();

            if (badOrMissingInBatch.Count > 0 && badOrMissingInBatch.Count <= batch.Count)
            {
                progress?.Report($"Phát hiện {badOrMissingInBatch.Count} câu sót/dịch chưa sạch ở lô {batchNo}/{totalBatches}, đang dịch lại...");
                var retryPrompt =
                    $"Hồ sơ phim & ngữ cảnh:\n{contextNote}{speakerNotes}\n" +
                    $"Các câu sau bị sót hoặc còn lẫn chữ ngoại ngữ chưa dịch. Hãy dịch lại thật chuẩn xác sang {langSpec.DisplayNameVi}, KHÔNG để sót chữ ngoại ngữ, trả đủ mọi id:\n" +
                    $"{JsonSerializer.Serialize(BuildPayloadForSlice(badOrMissingInBatch), RawUtf8Json)}";

                try
                {
                    var retryAllowed = badOrMissingInBatch.Select(s => s.Id).ToHashSet();
                    var (retryResp, _) = await PostWithRotationAndFallbackAsync(
                        endpoint, retryPrompt, batchNo, totalBatches, progress, ct, systemPrompt, forceJson: true);
                    ParseAndApplyTranslatedItems(
                        ExtractResponseContent(retryResp), retryAllowed, segById, speakerMemory, resultMap, batchMap);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Giữ nguyên các câu đã dịch thành công trong lô nếu lượt dịch bù bị gián đoạn
                }
            }

            if (batchMap.Count > 0)
            {
                TranslationBudgetHelper.PropagateSpeakerGenders(segments);
                onBatchCompleted?.Invoke(batchMap);
                progress?.Report($"Đã lưu lô {batchNo}/{totalBatches} ({batchMap.Count}/{batch.Count} câu · {usedModel}).");
            }

            if (batchNo < totalBatches)
                await Task.Delay(IsLocalOllamaEndpoint ? 150 : 800, ct);
        }

        TranslationBudgetHelper.PropagateSpeakerGenders(segments);
        return resultMap;
    }
        private static bool HasResidualCjk(string text)
    {
        foreach (char ch in text)
        {
            if ((ch >= '\u4E00' && ch <= '\u9FFF') || // Chữ Hán (CJK)
                (ch >= '\u3040' && ch <= '\u30FF') || // Tiếng Nhật (Hiragana / Katakana)
                (ch >= '\uAC00' && ch <= '\uD7AF'))   // Tiếng Hàn (Hangul)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSuspiciousTranslation(string original, string translated, bool disallowCjk)
    {
        if (string.IsNullOrWhiteSpace(translated)) return true;
        if (disallowCjk && HasResidualCjk(translated)) return true;

        string o = (original ?? string.Empty).Trim();
        string t = translated.Trim();
        // Bản dịch chép nguyên xi bản gốc dài (>= 8 ký tự)
        if (o.Length >= 8 && string.Equals(o, t, StringComparison.OrdinalIgnoreCase))
            return true;
        // Câu gốc dài nhưng AI tóm tắt lại quá cụt (< 45% lượng từ tối thiểu kỳ vọng)
        int expectedMin = EstimateExpectedMinUnits(o, disallowCjk ? "vi" : "zh");
        if (expectedMin >= 8)
        {
            int actualWords = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (actualWords < Math.Max(4, (int)(expectedMin * 0.48)))
                return true;
        }
        return false;
    }
    private static int EstimateExpectedMinUnits(string? original, string targetLang)
    {
        string o = (original ?? string.Empty).Trim();
        if (o.Length == 0) return 1;

        // Đếm chữ tượng hình (Trung/Nhật/Hàn)
        int cjkCount = o.Count(ch =>
            (ch >= '\u4E00' && ch <= '\u9FFF') ||
            (ch >= '\u3040' && ch <= '\u30FF') ||
            (ch >= '\uAC00' && ch <= '\uD7AF'));

        if (cjkCount >= 6)
            return (int)Math.Round(cjkCount * (targetLang == "vi" ? 0.85 : 0.70));

        int wordCount = o.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (wordCount >= 6)
            return (int)Math.Round(wordCount * 0.75);

        return 1;
    }
    private static string? ExtractResponseContent(string respText)
    {
        if (string.IsNullOrWhiteSpace(respText)) return null;

        try
        {
            using var doc = JsonDocument.Parse(respText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
                return null;

            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object) return null;

            if (!first.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
                return null;

            if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                return null;

            return content.GetString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ParseAndApplyTranslatedItems(
        string? rawContent,
        HashSet<int> allowedIds,
        IReadOnlyDictionary<int, SegmentItem> segById,
        Dictionary<string, (string Gender, string SampleTranslated)> speakerMemory,
        Dictionary<int, string> resultMap,
        Dictionary<int, string> batchMap)
    {
        var cleanJson = ExtractJsonObject(rawContent);
        if (string.IsNullOrWhiteSpace(cleanJson)) return;

        BatchResponse? parsed;
        try { parsed = JsonSerializer.Deserialize<BatchResponse>(cleanJson, FlexibleReadJson); }
        catch { return; }

        if (parsed?.Items == null) return;
        foreach (var item in parsed.Items)
        {
            // Chặn AI dịch nhầm ID trong prev_context / upcoming_preview làm ghi đè câu cũ
            if (!allowedIds.Contains(item.Id)) continue;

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

                                // ĐOẠN MỚI:
                var bodyDict = new Dictionary<string, object>
                {
                    ["model"] = modelName,
                    ["temperature"] = IsLocalOllamaEndpoint ? 0.15 : 0.25,
                    ["messages"] = new object[]
                    {
                        new { role = "system", content = systemPromptOverride },
                        new { role = "user", content = userContent }
                    }
                };
                if (forceJson)
                    bodyDict["response_format"] = new { type = "json_object" };

                var serialized = JsonSerializer.Serialize(bodyDict, RawUtf8Json);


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

        var profile = ExtractResponseContent(respText)?.Trim() ?? string.Empty;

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
                    original_text = s.OriginalText,
                    current_translated = s.TranslatedText
                };
            });

            var promptText =
                $"Hồ sơ phim & ngữ cảnh:\n{contextNote}\n\n" +
                $"Danh sách câu bị tràn thời lượng cần rút gọn ({langSpec.DisplayNameVi}):\n" +
                $"{JsonSerializer.Serialize(payload, RawUtf8Json)}";

            progress?.Report($"Đang rút gọn câu tràn khung lô {batchNo}/{totalBatches}...");
            var (respText, _) = await PostWithRotationAndFallbackAsync(
                endpoint, promptText, batchNo, totalBatches, progress, ct, shortenSystemPrompt, forceJson: true);

            var cleanJson = ExtractJsonObject(ExtractResponseContent(respText));
            if (!string.IsNullOrWhiteSpace(cleanJson))
            {
                try
                {
                    var allowedIds = batch.Select(s => s.Id).ToHashSet();
                    var parsed = JsonSerializer.Deserialize<BatchResponse>(cleanJson, FlexibleReadJson);
                    if (parsed?.Items != null)
                    {
                        foreach (var item in parsed.Items)
                        {
                            if (!allowedIds.Contains(item.Id)) continue;
                            var clean = (item.TranslatedText ?? string.Empty).Trim();
                            if (!string.IsNullOrWhiteSpace(clean))
                                resultMap[item.Id] = clean;
                        }
                    }
                }
                catch { }
            }

            if (batchNo < totalBatches)
                await Task.Delay(800, ct);
        }

        return resultMap;
    }
        public async Task<Dictionary<int, string>> ProofreadSegmentsAsync(
        IReadOnlyList<SegmentItem> allSegments,
        IReadOnlyList<SegmentItem> targetSegments,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null,
        string targetLang = "vi")
    {
        var resultMap = new Dictionary<int, string>();
        if (targetSegments.Count == 0) return resultMap;

        var langSpec = TranslationBudgetHelper.GetLanguageSpec(targetLang);
        string genreHint = StoryBibleHelper.DetectGenreHint(allSegments, contextNote);
        string sysPrompt = StoryBibleHelper.BuildProofreadSystemPrompt(langSpec, contextNote, genreHint);

        var indexById = new Dictionary<int, int>(allSegments.Count);
        for (int i = 0; i < allSegments.Count; i++)
            indexById[allSegments[i].Id] = i;

        int batchSize = IsLocalOllamaEndpoint ? 10 : 25;
        int totalBatches = (int)Math.Ceiling(targetSegments.Count / (double)batchSize);
        var endpoint = $"{_baseUrl}/chat/completions";

        for (int startIdx = 0, batchNo = 1; startIdx < targetSegments.Count; startIdx += batchSize, batchNo++)
        {
            var batch = targetSegments.Skip(startIdx).Take(batchSize).ToList();
            var allowedIds = batch.Select(s => s.Id).ToHashSet();

            var payload = batch.Select(s =>
            {
                int globalIdx = indexById.GetValueOrDefault(s.Id, 0);
                var budget = TranslationBudgetHelper.ComputeLookAheadBudget(allSegments, globalIdx, langSpec);
                return new
                {
                    id = s.Id,
                    speaker = string.IsNullOrWhiteSpace(s.Speaker) ? null : s.Speaker,
                    target_units = budget.TargetUnits,
                    original_text = s.OriginalText,
                    current_translated = s.TranslatedText
                };
            }).ToList();

            var promptText =
                $"Hồ sơ phim & Quy tắc xưng hô:\n{contextNote}\n\n" +
                $"Hãy rà soát và hiệu đính {batch.Count} câu sau (chỉ sửa câu sai nghĩa/cứng/lệch xưng hô, giữ nguyên câu đã tốt):\n" +
                $"{JsonSerializer.Serialize(payload, RawUtf8Json)}";

            progress?.Report($"Đang rà soát & hiệu đính lô {batchNo}/{totalBatches}...");
            var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                endpoint, promptText, batchNo, totalBatches, progress, ct, sysPrompt, forceJson: true);

            var cleanJson = ExtractJsonObject(ExtractResponseContent(respText));
            var batchMap = new Dictionary<int, string>();
            if (!string.IsNullOrWhiteSpace(cleanJson))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<BatchResponse>(cleanJson, FlexibleReadJson);
                    if (parsed?.Items != null)
                    {
                        foreach (var item in parsed.Items)
                        {
                            if (!allowedIds.Contains(item.Id)) continue;
                            var clean = (item.TranslatedText ?? string.Empty).Trim();
                            if (string.IsNullOrWhiteSpace(clean)) continue;
                            resultMap[item.Id] = clean;
                            batchMap[item.Id] = clean;
                        }
                    }
                }
                catch { }
            }

            if (batchMap.Count > 0)
            {
                onBatchCompleted?.Invoke(batchMap);
                progress?.Report($"Đã rà soát lô {batchNo}/{totalBatches} ({batchMap.Count}/{batch.Count} câu · {usedModel}).");
            }

            if (batchNo < totalBatches)
                await Task.Delay(700, ct);
        }

        return resultMap;
    }
}
