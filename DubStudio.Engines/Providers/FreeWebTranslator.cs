using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

public class FreeWebTranslator : IContextTranslator
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly SemaphoreSlim TokenLock = new(1, 1);
    private static string? _edgeToken;
    private static DateTime _edgeTokenExpiryUtc = DateTime.MinValue;

    private readonly string _targetLang;

    public string ProviderName => "Dịch nhanh miễn phí (Edge + Google Web · Không cần Key)";

    public FreeWebTranslator(string targetLang = "vi")
    {
        _targetLang = string.IsNullOrWhiteSpace(targetLang) ? "vi" : targetLang.Trim();
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("vi-VN,vi;q=0.9,en;q=0.8");
        return client;
    }

    public Task<string> AnalyzeContextFromKeyframesAsync(
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string targetLang = "vi")
        => Task.FromResult(string.Empty);

    public async Task<Dictionary<int, string>> TranslateSegmentsAsync(
        IReadOnlyList<SegmentItem> segments,
        IReadOnlyList<string> keyframePaths,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null,
        string targetLang = "vi")
    {
        string effectiveLang = string.IsNullOrWhiteSpace(targetLang) ? _targetLang : targetLang.Trim();
        if (string.Equals(effectiveLang, "zh", StringComparison.OrdinalIgnoreCase))
            effectiveLang = "zh-Hans";

        const int batchSize = 20;
        var result = new Dictionary<int, string>();
        int totalBatches = (int)Math.Ceiling(segments.Count / (double)batchSize);

        for (int start = 0, batchNo = 1; start < segments.Count; start += batchSize, batchNo++)
        {
            var batch = segments.Skip(start).Take(batchSize).ToList();
            var cleanLines = batch
                .Select(s => (s.OriginalText ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim())
                .ToList();

            progress?.Report($"Đang dịch miễn phí lô {batchNo}/{totalBatches} (Edge Translate → {effectiveLang})...");

            List<string>? translatedLines = null;
            try
            {
                translatedLines = await TranslateBatchWithEdgeAsync(cleanLines, effectiveLang, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Tự động chuyển sang Google dự phòng nếu Edge lỗi tạm thời
                progress?.Report($"Edge Translate tạm bận ở lô {batchNo}/{totalBatches}, chuyển sang Google dự phòng...");
                string googleLang = effectiveLang == "zh-Hans" ? "zh-CN" : effectiveLang;
                translatedLines = await TranslateBatchWithGoogleFallbackAsync(cleanLines, googleLang, ct);
            }

            var batchMap = new Dictionary<int, string>();
            for (int i = 0; i < batch.Count && i < translatedLines.Count; i++)
            {
                var clean = CleanForTts(translatedLines[i]);
                result[batch[i].Id] = clean;
                batchMap[batch[i].Id] = clean;
            }

            if (batchMap.Count > 0)
                onBatchCompleted?.Invoke(batchMap);

            if (batchNo < totalBatches)
                await Task.Delay(350, ct);
        }

        return result;
    }

    public Task<Dictionary<int, string>> ShortenOverflowSegmentsAsync(
        IReadOnlyList<SegmentItem> overflowSegments,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string targetLang = "vi")
    {
        progress?.Report("Chế độ Dịch miễn phí không hỗ trợ AI rút gọn câu; hãy dùng Gemini/Ollama hoặc sửa tay câu tràn.");
        return Task.FromResult(new Dictionary<int, string>());
    }

    // =========================================================================
    // NGUỒN CHÍNH: MICROSOFT EDGE TRANSLATE (JSON ARRAY 1-1, ÍT BỊ 429)
    // =========================================================================
    private async Task<List<string>> TranslateBatchWithEdgeAsync(IReadOnlyList<string> lines, string targetLang, CancellationToken ct)
    {
        const int maxRetries = 3;
        var url = $"https://api-edge.cognitive.microsofttranslator.com/translate?api-version=3.0&to={Uri.EscapeDataString(targetLang)}";
        var payloadJson = JsonSerializer.Serialize(lines.Select(t => new { Text = t }));

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var token = await GetEdgeAuthTokenAsync(forceRefresh: attempt > 0, ct);

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await Http.SendAsync(req, ct);
            int code = (int)resp.StatusCode;

            if (code == 401 && attempt < maxRetries)
            {
                await GetEdgeAuthTokenAsync(forceRefresh: true, ct);
                continue;
            }

            if ((code == 429 || code == 503 || code >= 500) && attempt < maxRetries)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct);
                continue;
            }

            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);

            using var doc = JsonDocument.Parse(json);
            var output = new List<string>(lines.Count);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var translated = item
                    .GetProperty("translations")[0]
                    .GetProperty("text")
                    .GetString() ?? string.Empty;
                output.Add(translated.Trim());
            }

            if (output.Count == lines.Count)
                return output;

            throw new InvalidOperationException("Số dòng Edge Translate trả về không khớp lô đầu vào.");
        }

        throw new InvalidOperationException("Edge Translate thất bại sau nhiều lần thử lại.");
    }

    private static async Task<string> GetEdgeAuthTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && !string.IsNullOrEmpty(_edgeToken) && DateTime.UtcNow < _edgeTokenExpiryUtc)
            return _edgeToken;

        await TokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_edgeToken) && DateTime.UtcNow < _edgeTokenExpiryUtc)
                return _edgeToken;

            using var resp = await Http.GetAsync("https://edge.microsoft.com/translate/auth", ct);
            resp.EnsureSuccessStatusCode();
            var token = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Không lấy được token từ Edge Translate.");

            _edgeToken = token;
            _edgeTokenExpiryUtc = DateTime.UtcNow.AddMinutes(8);
            return token;
        }
        finally
        {
            TokenLock.Release();
        }
    }

    // =========================================================================
    // NGUỒN DỰ PHÒNG: GOOGLE TRANSLATE (CLIENTS5 + DẤU TÁCH ĐẶC BIỆT)
    // =========================================================================
    private async Task<List<string>> TranslateBatchWithGoogleFallbackAsync(IReadOnlyList<string> lines, string targetLang, CancellationToken ct)
    {
        const string marker = "\n<<<DUB_SEP>>>\n";
        var joined = string.Join(marker, lines);
        var url =
            $"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl={Uri.EscapeDataString(targetLang)}";

        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("q", joined)
        });

        using var resp = await Http.PostAsync(url, content, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(json);
        string fullTranslated = ExtractGoogleClients5Text(doc.RootElement);

        var parts = fullTranslated
            .Split(new[] { "<<<DUB_SEP>>>", "<<< DUB_SEP >>>" }, StringSplitOptions.None)
            .Select(p => p.Trim())
            .ToList();

        if (parts.Count == lines.Count)
            return parts;

        // Dự phòng cuối: tách theo dòng nếu marker bị thay đổi khoảng trắng
        var byLine = fullTranslated.Split('\n').Select(p => p.Trim()).Where(p => p != "<<<DUB_SEP>>>").ToList();
        while (byLine.Count < lines.Count) byLine.Add(string.Empty);
        return byLine.Take(lines.Count).ToList();
    }

    private static string ExtractGoogleClients5Text(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
        {
            var first = root[0];
            if (first.ValueKind == JsonValueKind.String)
                return first.GetString() ?? string.Empty;
            if (first.ValueKind == JsonValueKind.Array && first.GetArrayLength() > 0)
                return first[0].GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static string CleanForTts(string text) =>
        text.Replace("\"", "").Replace("“", "").Replace("”", "").Trim();
}