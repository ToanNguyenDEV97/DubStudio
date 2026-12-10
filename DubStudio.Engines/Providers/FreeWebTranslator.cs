using System.Net.Http;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

public class FreeWebTranslator : IContextTranslator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly string _targetLang;

    public string ProviderName => "Dịch nhanh miễn phí (Google Web · Không cần Key)";

    public FreeWebTranslator(string targetLang = "vi")
    {
        _targetLang = string.IsNullOrWhiteSpace(targetLang) ? "vi" : targetLang.Trim();
    }

    public Task<string> AnalyzeContextFromKeyframesAsync(
        IReadOnlyList<string> keyframePaths,
        string userContextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    public async Task<Dictionary<int, string>> TranslateSegmentsAsync(
        IReadOnlyList<SegmentItem> segments,
        IReadOnlyList<string> keyframePaths,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        Action<IReadOnlyDictionary<int, string>>? onBatchCompleted = null)
    {
        const int batchSize = 15;
        var result = new Dictionary<int, string>();
        int totalBatches = (int)Math.Ceiling(segments.Count / (double)batchSize);

        for (int start = 0, batchNo = 1; start < segments.Count; start += batchSize, batchNo++)
        {
            var batch = segments.Skip(start).Take(batchSize).ToList();
            progress?.Report($"Đang dịch nhanh miễn phí lô {batchNo}/{totalBatches}...");

            var cleanLines = batch
                .Select(s => (s.OriginalText ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim())
                .ToList();

            var batchMap = new Dictionary<int, string>();
            var joined = string.Join("\n", cleanLines);
            var translatedJoined = await TranslateSingleBlockAsync(joined, ct);
            var splitLines = translatedJoined.Split('\n').Select(x => x.Trim()).ToList();

            if (splitLines.Count == batch.Count)
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    var text = CleanForTts(splitLines[i]);
                    result[batch[i].Id] = text;
                    batchMap[batch[i].Id] = text;
                }
            }
            else
            {
                // Nếu số dòng bị lệch -> dịch riêng từng câu để khớp 100% ID
                for (int i = 0; i < batch.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(cleanLines[i])) continue;
                    var single = CleanForTts(await TranslateSingleBlockAsync(cleanLines[i], ct));
                    result[batch[i].Id] = single;
                    batchMap[batch[i].Id] = single;
                    await Task.Delay(120, ct);
                }
            }

            if (batchMap.Count > 0)
                onBatchCompleted?.Invoke(batchMap);

            if (batchNo < totalBatches)
                await Task.Delay(250, ct);
        }

        return result;
    }

    public Task<Dictionary<int, string>> ShortenOverflowSegmentsAsync(
        IReadOnlyList<SegmentItem> overflowSegments,
        string contextNote,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report("Chế độ Dịch miễn phí không hỗ trợ AI rút gọn câu; hãy dùng Gemini/DeepSeek hoặc sửa tay câu tràn.");
        return Task.FromResult(new Dictionary<int, string>());
    }

    private async Task<string> TranslateSingleBlockAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var url =
            $"https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={Uri.EscapeDataString(_targetLang)}&dt=t";

        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("q", text)
        });

        using var resp = await Http.PostAsync(url, content, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(json);
        var sb = new StringBuilder();
        if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
        {
            var outer = doc.RootElement[0];
            if (outer.ValueKind == JsonValueKind.Array)
            {
                foreach (var chunk in outer.EnumerateArray())
                {
                    if (chunk.ValueKind == JsonValueKind.Array && chunk.GetArrayLength() > 0)
                        sb.Append(chunk[0].GetString());
                }
            }
        }
        return sb.ToString().Trim();
    }

    private static string CleanForTts(string text) =>
        text.Replace("\"", "").Replace("“", "").Replace("”", "").Trim();
}