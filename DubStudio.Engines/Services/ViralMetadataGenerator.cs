using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Models;
using DubStudio.Core.Services;

namespace DubStudio.Engines.Services;

public record ViralContentResult(
    List<string> Hooks,
    List<string> Titles,
    string Description,
    string Hashtags,
    bool UsedAiModel);

/// <summary>
/// Trợ lý sinh Câu Hook 3 giây mở đầu, Tiêu đề giật tít, Mô tả &amp; Bộ Hashtag chuẩn SEO cho TikTok / Reels / YouTube Shorts
/// dựa trực tiếp trên Hồ sơ phim và kịch bản đã dịch (hoạt động cả khi có API Key LLM lẫn chế độ miễn phí 0 Key).
/// </summary>
public static class ViralMetadataGenerator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    public static async Task<ViralContentResult> GenerateAsync(
        ProjectData project,
        AppConfig config,
        CancellationToken ct = default)
    {
        config.EnsureProviderProfilesInitialized();
        var active = config.GetActiveTranslatorProfile();

        string sampleScript = BuildScriptDigest(project);
        string langName = TranslationBudgetHelper.GetLanguageSpec(project.TargetLang).DisplayNameVi;

        string prompt =
            $"Dựa trên tóm tắt kịch bản video dưới đây, hãy viết bộ nội dung đăng kênh TikTok / YouTube Shorts / Facebook Reels bằng {langName} thật cuốn hút, kích thích tò mò giữ chân người xem ngay 3 giây đầu.\n\n" +
            $"[Hồ sơ & Ngữ cảnh]:\n{(string.IsNullOrWhiteSpace(project.FilmProfile) ? project.ContextNote : project.FilmProfile)}\n\n" +
            $"[Trích đoạn kịch bản]:\n{sampleScript}\n\n" +
            "Trả về ĐÚNG 1 JSON object hợp lệ (không giải thích ngoài JSON) theo cấu trúc:\n" +
            "{\"hooks\":[\"Câu hook 3s số 1 (12-22 chữ, không ngoặc kép)\",\"Câu hook 3s số 2\",\"Câu hook 3s số 3\"]," +
            "\"titles\":[\"Tiêu đề viral 1\",\"Tiêu đề viral 2\",\"Tiêu đề viral 3\"]," +
            "\"description\":\"Đoạn mô tả ngắn 2 câu hấp dẫn để đăng kèm video\"," +
            "\"hashtags\":\"#reviewphim #phimhay #tiktok ... (10-12 hashtag chuẩn xu hướng)\"}";

        try
        {
            if (string.Equals(active.Protocol, "Gemini", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(active.FirstApiKey))
            {
                var raw = await CallGeminiQuickJsonAsync(active, prompt, ct);
                var parsed = TryParseResult(raw);
                if (parsed != null) return parsed;
            }
            else if (string.Equals(active.Protocol, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase) &&
                     (!active.RequiresKey || !string.IsNullOrWhiteSpace(active.FirstApiKey)))
            {
                var raw = await CallOpenAiQuickJsonAsync(active, prompt, ct);
                var parsed = TryParseResult(raw);
                if (parsed != null) return parsed;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* Tự động chuyển mượt về bộ sinh kịch bản thông minh bên dưới */ }

        return BuildSmartHeuristicFallback(project);
    }

    private static string BuildScriptDigest(ProjectData project)
    {
        var lines = project.Segments
            .OrderBy(s => s.Start)
            .Select(s => !string.IsNullOrWhiteSpace(s.TranslatedText) ? s.TranslatedText.Trim() : (s.OriginalText ?? "").Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        if (lines.Count == 0)
            return Path.GetFileNameWithoutExtension(project.SourceVideo);

        var picked = new List<string>();
        picked.AddRange(lines.Take(12));
        if (lines.Count > 24)
        {
            int mid = lines.Count / 2;
            picked.AddRange(lines.Skip(mid).Take(6));
            picked.AddRange(lines.Skip(Math.Max(mid + 6, lines.Count - 6)));
        }
        else if (lines.Count > 12)
        {
            picked.AddRange(lines.Skip(12));
        }

        string joined = string.Join(" | ", picked);
        return joined.Length > 2400 ? joined[..2400] : joined;
    }

    private static async Task<string> CallGeminiQuickJsonAsync(AiProviderProfile profile, string prompt, CancellationToken ct)
    {
        string model = string.IsNullOrWhiteSpace(profile.Model) ? "gemini-3.5-flash-lite" : profile.Model.Trim();
        if (model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            model = model["models/".Length..];

        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={profile.FirstApiKey}";
        var payload = new
        {
            contents = new[]
            {
                new { parts = new[] { new { text = prompt } } }
            },
            generationConfig = new
            {
                temperature = 0.7,
                responseMimeType = "application/json"
            }
        };

        using var resp = await Http.PostAsync(
            url,
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? string.Empty;
    }

    private static async Task<string> CallOpenAiQuickJsonAsync(AiProviderProfile profile, string prompt, CancellationToken ct)
    {
        string baseUrl = string.IsNullOrWhiteSpace(profile.BaseUrl) ? "https://api.openai.com/v1" : profile.BaseUrl.Trim().TrimEnd('/');
        string model = string.IsNullOrWhiteSpace(profile.Model) ? "gpt-4o-mini" : profile.Model.Trim();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
        if (!string.IsNullOrWhiteSpace(profile.FirstApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.FirstApiKey);

        var payload = new
        {
            model,
            temperature = 0.7,
            messages = new[]
            {
                new { role = "system", content = "Bạn là chuyên gia sáng tạo nội dung ngắn viral TikTok/Shorts. Chỉ trả về đúng 1 JSON object hợp lệ." },
                new { role = "user", content = prompt }
            }
        };

        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;
    }

    private static ViralContentResult? TryParseResult(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        int firstBrace = raw.IndexOf('{');
        int lastBrace = raw.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace) return null;

        string slice = raw.Substring(firstBrace, lastBrace - firstBrace + 1);
        using var doc = JsonDocument.Parse(slice);
        var root = doc.RootElement;

        var hooks = new List<string>();
        if (root.TryGetProperty("hooks", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in hArr.EnumerateArray())
            {
                var s = x.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s)) hooks.Add(s);
            }
        }

        var titles = new List<string>();
        if (root.TryGetProperty("titles", out var tArr) && tArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in tArr.EnumerateArray())
            {
                var s = x.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s)) titles.Add(s);
            }
        }

        string desc = root.TryGetProperty("description", out var dProp) ? (dProp.GetString()?.Trim() ?? "") : "";
        string tags = root.TryGetProperty("hashtags", out var tagProp) ? (tagProp.GetString()?.Trim() ?? "") : "";

        if (hooks.Count == 0 && titles.Count == 0) return null;
        return new ViralContentResult(hooks, titles, desc, tags, UsedAiModel: true);
    }

    private static ViralContentResult BuildSmartHeuristicFallback(ProjectData project)
    {
        string firstLine = project.Segments
            .OrderBy(s => s.Start)
            .Select(s => !string.IsNullOrWhiteSpace(s.TranslatedText) ? s.TranslatedText.Trim() : (s.OriginalText ?? "").Trim())
            .FirstOrDefault(t => t.Length >= 8)
            ?? Path.GetFileNameWithoutExtension(project.SourceVideo);

        string climaxLine = project.Segments
            .OrderByDescending(s => (s.TranslatedText ?? s.OriginalText ?? "").Length)
            .Select(s => !string.IsNullOrWhiteSpace(s.TranslatedText) ? s.TranslatedText.Trim() : (s.OriginalText ?? "").Trim())
            .FirstOrDefault(t => t.Length >= 10)
            ?? firstLine;

        if (firstLine.Length > 68) firstLine = firstLine[..68].Trim() + "...";
        if (climaxLine.Length > 68) climaxLine = climaxLine[..68].Trim() + "...";

        string code = TranslationBudgetHelper.NormalizeLangCode(project.TargetLang);
        if (code == "en")
        {
            return new ViralContentResult(
                Hooks: new List<string>
                {
                    "Nobody expected what happened just seconds after this moment.",
                    $"One small mistake changed everything: {firstLine}",
                    "Watch until the end because the twist will leave you speechless."
                },
                Titles: new List<string>
                {
                    $"Unbelievable Twist You Won't See Coming! | {Path.GetFileNameWithoutExtension(project.SourceVideo)}",
                    "They Underestimated The Wrong Person — Full Recap",
                    "Wait For The Ending... Instant Karma Moment!"
                },
                Description: $"Full story highlight & recap: {climaxLine} Follow for daily movie recaps and viral stories!",
                Hashtags: "#movierecap #shorts #storytime #viral #drama #mustwatch #fyp #trending #cinema #recap",
                UsedAiModel: false);
        }

        return new ViralContentResult(
            Hooks: new List<string>
            {
                "Không ai ngờ chỉ một quyết định nhỏ này lại làm đảo lộn tất cả mọi thứ.",
                $"Đừng vội lướt qua nếu bạn chưa biết cái kết chấn động phía sau: {firstLine}",
                "Tưởng gặp được người hiền lành dễ bắt nạt, nào ngờ đụng trúng cao thủ giấu mặt."
            },
            Titles: new List<string>
            {
                $"Cái kết bất ngờ không ai đoán trước được! | Review {Path.GetFileNameWithoutExtension(project.SourceVideo)}",
                "Xem thường nhầm người và màn lật kèo cực gắt ở phút cuối",
                "Chi tiết nhỏ ngay đầu phim đã hé lộ toàn bộ bí mật động trời này"
            },
            Description: $"Tóm tắt diễn biến gay cấn nhất: {climaxLine} Đừng quên thả tim và theo dõi kênh để đón xem phần tiếp theo nhé!",
            Hashtags: "#reviewphim #tomtatphim #phimhay #phimngan #douyin #tiktokvietnam #xuhuong #fyp #kịch_tính #reup",
            UsedAiModel: false);
    }
}
