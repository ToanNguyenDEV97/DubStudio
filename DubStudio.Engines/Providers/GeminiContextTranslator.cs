using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;

namespace DubStudio.Engines.Providers;

public class GeminiContextTranslator : IContextTranslator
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
    private readonly List<string> _apiKeys;
    private readonly List<string> _models;
    private readonly HashSet<string> _disabledModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _sendKeyframes;
    private readonly int _maxRetryCount;

    private int _activeKeyIndex;
    private int _activeModelIndex;

    public string ProviderName => $"Gemini API ({_models[_activeModelIndex]})";
    private static string BuildShortenInstruction(LanguageSpeechSpec spec) =>
        $"""
        Bạn là biên tập viên rút gọn kịch bản lồng tiếng {spec.DisplayNameVi}.
        Các câu sau khi tạo giọng AI đang bị dài hơn khung thời lượng cho phép.
        Nhiệm vụ bắt buộc:
        1. Viết lại từng câu bằng {spec.DisplayNameVi} sao cho số {spec.UnitNameVi} thực tế NHỎ HƠN HOẶC BẰNG target_units.
        2. Giữ nguyên ý chính, tông giọng và cách xưng hô theo ngữ cảnh; diễn đạt tự nhiên như văn nói, không cắt cụt mất nghĩa.
        3. Không dùng dấu ngoặc kép, không ghi chú thích, tối ưu để AI đọc mượt.
        4. Giữ chính xác và đầy đủ id của từng câu và trả về đúng JSON theo schema.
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
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return models;

        if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) continue;

                var cleanName = NormalizeModelName(nameProp.GetString());
                if (!cleanName.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool supportsGenerate = false;
                if (item.TryGetProperty("supportedGenerationMethods", out var methods) &&
                    methods.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in methods.EnumerateArray())
                    {
                        if (m.ValueKind == JsonValueKind.String &&
                            string.Equals(m.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase))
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
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null,
        string targetLang = "vi")
    {
        if (_apiKeys.Count == 0)
            throw new InvalidOperationException("Chưa nhập Gemini API Key. Hãy mở Cài đặt AI để điền ít nhất 1 khóa.");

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
                    inlineData = new
                    {
                        mimeType = "image/jpeg",
                        data = Convert.ToBase64String(bytes)
                    }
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

        var speakerMemory = new Dictionary<string, (string Gender, string SampleTranslated)>(StringComparer.OrdinalIgnoreCase);
        int totalBatches = (int)Math.Ceiling(segments.Count / (double)batchSize);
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

            var parts = new List<object>(imageParts) { new { text = promptText } };
            string serializedBody = BuildGeminiJsonRequest(systemPrompt, parts, includeGenderField: true);

            var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                serializedBody, batchNo, totalBatches, progress, ct);

            var allowedIds = batch.Select(s => s.Id).ToHashSet();
            var batchMap = new Dictionary<int, string>();
            ParseAndApplyGeminiItems(
                ExtractGeminiCandidateText(respText), allowedIds, segById, speakerMemory, resultMap, batchMap);

            // Bắt cả câu bị bỏ sót LẪN câu còn sót chữ Hán/Nhật/Hàn hoặc chép nguyên bản gốc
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
                    string retryBody = BuildGeminiJsonRequest(systemPrompt, new object[] { new { text = retryPrompt } }, includeGenderField: true);
                    var (retryResp, _) = await PostWithRotationAndFallbackAsync(
                        retryBody, batchNo, totalBatches, progress, ct);
                    ParseAndApplyGeminiItems(
                        ExtractGeminiCandidateText(retryResp), retryAllowed, segById, speakerMemory, resultMap, batchMap);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Giữ nguyên các câu đã dịch thành công trong lô
                }
            }

            if (batchMap.Count > 0)
            {
                TranslationBudgetHelper.PropagateSpeakerGenders(segments);
                onBatchCompleted?.Invoke(batchMap);
                progress?.Report($"Đã lưu lô {batchNo}/{totalBatches} ({batchMap.Count}/{batch.Count} câu · {usedModel}).");
            }

            if (batchNo < totalBatches)
                await Task.Delay(1000, ct);
        }

        TranslationBudgetHelper.PropagateSpeakerGenders(segments);
        return resultMap;
    }

    private static string BuildGeminiJsonRequest(string systemPrompt, IEnumerable<object> userParts, bool includeGenderField)
    {
        object itemSchema = includeGenderField
            ? new
            {
                type = "OBJECT",
                properties = new
                {
                    id = new { type = "INTEGER" },
                    translated_text = new { type = "STRING" },
                    gender = new { type = "STRING" }
                },
                required = new[] { "id", "translated_text" }
            }
            : new
            {
                type = "OBJECT",
                properties = new
                {
                    id = new { type = "INTEGER" },
                    translated_text = new { type = "STRING" }
                },
                required = new[] { "id", "translated_text" }
            };

        var requestBody = new
        {
            systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
            contents = new[] { new { role = "user", parts = userParts } },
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
                            items = itemSchema
                        }
                    },
                    required = new[] { "items" }
                }
            }
        };

        return JsonSerializer.Serialize(requestBody, RawUtf8Json);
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

    private static string? ExtractGeminiCandidateText(string respText)
    {
        if (string.IsNullOrWhiteSpace(respText)) return null;

        try
        {
            using var doc = JsonDocument.Parse(respText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

            if (!doc.RootElement.TryGetProperty("candidates", out var cands) ||
                cands.ValueKind != JsonValueKind.Array ||
                cands.GetArrayLength() == 0)
                return null;

            var first = cands[0];
            if (first.ValueKind != JsonValueKind.Object ||
                !first.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Object ||
                !content.TryGetProperty("parts", out var parts) ||
                parts.ValueKind != JsonValueKind.Array ||
                parts.GetArrayLength() == 0)
                return null;

            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("text", out var txt) &&
                    txt.ValueKind == JsonValueKind.String)
                {
                    var s = txt.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        return s;
                }
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ParseAndApplyGeminiItems(
        string? jsonOut,
        HashSet<int> allowedIds,
        IReadOnlyDictionary<int, SegmentItem> segById,
        Dictionary<string, (string Gender, string SampleTranslated)> speakerMemory,
        Dictionary<int, string> resultMap,
        Dictionary<int, string> batchMap)
    {
        var cleanJson = ExtractJsonObject(jsonOut);
        if (string.IsNullOrWhiteSpace(cleanJson)) return;

        BatchResponse? parsed;
        try { parsed = JsonSerializer.Deserialize<BatchResponse>(cleanJson, FlexibleReadJson); }
        catch { return; }

        if (parsed?.Items == null) return;
        foreach (var item in parsed.Items)
        {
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
                        lastError = $"Gemini API ({modelName}, Key #{keyIdx + 1}) lỗi {code}:\n{respText}";

                        var retryAfter = (int)Math.Ceiling(resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 0);
                        if (retryAfter > suggestedRetrySec) suggestedRetrySec = retryAfter;

                        if (code == 404)
                        {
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
        if (_apiKeys.Count == 0)
            return string.Empty;

        var langSpec = TranslationBudgetHelper.GetLanguageSpec(targetLang);
        string scriptDigest = StoryBibleHelper.BuildFullScriptDigest(allSegments);
        string genreHint = StoryBibleHelper.DetectGenreHint(allSegments, userContextNote);

        var parts = new List<object>();
        if (_sendKeyframes && keyframePaths.Count > 0)
        {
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
        }

        if (parts.Count == 0 && string.IsNullOrWhiteSpace(scriptDigest))
            return string.Empty;

        string textPrompt =
            $"Ghi chú ban đầu của người dùng: {(string.IsNullOrWhiteSpace(userContextNote) ? "(không có)" : userContextNote)}\n\n" +
            (string.IsNullOrWhiteSpace(scriptDigest)
                ? $"Hãy phân tích các khung hình này và lập Hồ sơ phim & Quy tắc xưng hô để dùng xuyên suốt quá trình dịch sang {langSpec.DisplayNameVi}."
                : $"[Trích đoạn kịch bản toàn tập để nhận diện bối cảnh, nhân vật & khóa cứng xưng hô]:\n{scriptDigest}\n\n" +
                  $"Hãy lập Hồ sơ phim & Bảng quy tắc xưng hô chuẩn cho toàn bộ bản dịch sang {langSpec.DisplayNameVi}.");

        parts.Add(new { text = textPrompt });

        var requestBody = new
        {
            systemInstruction = new { parts = new[] { new { text = StoryBibleHelper.BuildStoryBibleSystemPrompt(langSpec, genreHint) } } },
            contents = new[] { new { role = "user", parts } },
            generationConfig = new { temperature = 0.2 }
        };

        progress?.Report("Pha 1/2: AI đang đọc kịch bản toàn tập để lập Hồ sơ cốt truyện & khóa cứng xưng hô nhân vật...");
        var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
            JsonSerializer.Serialize(requestBody, RawUtf8Json), 1, 1, progress, ct);

        var profile = ExtractGeminiCandidateText(respText)?.Trim() ?? string.Empty;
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
        if (_apiKeys.Count == 0 || overflowSegments.Count == 0)
            return new Dictionary<int, string>();

        var langSpec = TranslationBudgetHelper.GetLanguageSpec(targetLang);
        string shortenPrompt = BuildShortenInstruction(langSpec);

        const int batchSize = 30;
        var resultMap = new Dictionary<int, string>();
        int totalBatches = (int)Math.Ceiling(overflowSegments.Count / (double)batchSize);

        for (int startIdx = 0, batchNo = 1; startIdx < overflowSegments.Count; startIdx += batchSize, batchNo++)
        {
            var batch = overflowSegments.Skip(startIdx).Take(batchSize).ToList();
                        var allowedIds = batch.Select(s => s.Id).ToHashSet();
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
                $"Danh sách các câu bị tràn thời lượng cần rút gọn ({langSpec.DisplayNameVi}):\n" +
                $"{JsonSerializer.Serialize(payload, RawUtf8Json)}";

            string serializedBody = BuildGeminiJsonRequest(shortenPrompt, new object[] { new { text = promptText } }, includeGenderField: false);

            progress?.Report($"Đang rút gọn câu tràn khung lô {batchNo}/{totalBatches}...");
            var (respText, _) = await PostWithRotationAndFallbackAsync(
                serializedBody, batchNo, totalBatches, progress, ct);

            var cleanJson = ExtractJsonObject(ExtractGeminiCandidateText(respText));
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
        if (_apiKeys.Count == 0 || targetSegments.Count == 0) return resultMap;

        var langSpec = TranslationBudgetHelper.GetLanguageSpec(targetLang);
        string genreHint = StoryBibleHelper.DetectGenreHint(allSegments, contextNote);
        string sysPrompt = StoryBibleHelper.BuildProofreadSystemPrompt(langSpec, contextNote, genreHint);

        var indexById = new Dictionary<int, int>(allSegments.Count);
        for (int i = 0; i < allSegments.Count; i++)
            indexById[allSegments[i].Id] = i;

        const int batchSize = 25;
        int totalBatches = (int)Math.Ceiling(targetSegments.Count / (double)batchSize);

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

            string serializedBody = BuildGeminiJsonRequest(sysPrompt, new object[] { new { text = promptText } }, includeGenderField: false);

            progress?.Report($"Đang rà soát & hiệu đính lô {batchNo}/{totalBatches}...");
            var (respText, usedModel) = await PostWithRotationAndFallbackAsync(
                serializedBody, batchNo, totalBatches, progress, ct);

            var cleanJson = ExtractJsonObject(ExtractGeminiCandidateText(respText));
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
                await Task.Delay(800, ct);
        }

        return resultMap;
    }
}
