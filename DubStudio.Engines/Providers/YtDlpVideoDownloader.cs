using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DubStudio.Engines.Providers;

public record UrlDownloadResult(string VideoFilePath, string? SubtitleFilePath);

public record ExtractedUrlEntry(string Url, string? Title = null);

public static class YtDlpVideoDownloader
{
    private const string YtDlpReleaseUrl =
        "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    private static readonly Regex DownloadPercentRegex = new(
        @"\[download\]\s+(?<pct>\d{1,3}(?:\.\d+)?)%(?:.*?ETA\s+(?<eta>[\d:]+))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Tự động bóc sạch URL (giữ trọn vẹn query ?v=...&list=...) từ văn bản chia sẻ dài của app TikTok / Douyin / Bilibili / YouTube / Facebook
    private static readonly Regex EmbeddedUrlRegex = new(
        @"https?://[^\s""'<>【】「」『』（）()\[\]，。、；！？]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> SupportedCookieBrowsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "edge", "chrome", "brave", "firefox", "opera", "vivaldi"
    };

    /// <summary>
    /// Trích xuất danh sách URL sạch (đã khử trùng lặp &amp; cắt ký tự câu thừa ở cuối) từ đoạn văn bản bất kỳ.
    /// </summary>
    public static List<string> ExtractUrlsFromText(string? rawText)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(rawText))
            return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in EmbeddedUrlRegex.Matches(rawText))
        {
            string candidate = m.Value.Trim().TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '"', '\'');
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) &&
                uri.Host.Contains('.'))
            {
                if (seen.Add(candidate))
                    results.Add(candidate);
            }
        }
        return results;
    }

    public static string? ExtractFirstUrl(string? rawText) =>
        ExtractUrlsFromText(rawText).FirstOrDefault();

    public static bool LooksLikePlaylistUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        string lower = url.ToLowerInvariant();
        return lower.Contains("list=") ||
               lower.Contains("/playlist") ||
               lower.Contains("/collection/") ||
               lower.Contains("/series/");
    }

    public static string? NormalizeCookieBrowser(string? browserTag)
    {
        if (string.IsNullOrWhiteSpace(browserTag)) return null;
        string clean = browserTag.Trim().ToLowerInvariant();
        return SupportedCookieBrowsers.Contains(clean) ? clean : null;
    }

    public static string GetManagedBinaryPath(string appDataRoot) =>
        Path.Combine(appDataRoot, "tools", "yt-dlp.exe");

    public static string? FindExistingBinary(string appDataRoot)
    {
        var candidates = new[]
        {
            GetManagedBinaryPath(appDataRoot),
            Path.Combine(AppContext.BaseDirectory, "tools", "yt-dlp.exe"),
            Path.Combine(AppContext.BaseDirectory, "yt-dlp.exe")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 100_000)
                return path;
        }
        return null;
    }

    public static async Task<string> EnsureInstalledAsync(
        string appDataRoot,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        bool forceRedownload = false)
    {
        if (!forceRedownload)
        {
            var existing = FindExistingBinary(appDataRoot);
            if (!string.IsNullOrWhiteSpace(existing))
                return existing;
        }

        var destPath = GetManagedBinaryPath(appDataRoot);
        var dir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(dir);
        var tmpPath = destPath + ".tmp";

        progress?.Report(forceRedownload
            ? "Đang tải bản cập nhật yt-dlp mới nhất từ GitHub: 0%..."
            : "Đang cài đặt tự động công cụ tải video yt-dlp (1 lần duy nhất): 0%...");

        using var req = new HttpRequestMessage(HttpMethod.Get, YtDlpReleaseUrl);
        req.Headers.UserAgent.ParseAdd("DubStudio/2.0");
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? -1;
        long downloaded = 0;
        var sw = Stopwatch.StartNew();

        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buf = new byte[65536];
            while (true)
            {
                int read = await src.ReadAsync(buf, ct);
                if (read <= 0) break;
                await dst.WriteAsync(buf.AsMemory(0, read), ct);
                downloaded += read;

                if (totalBytes > 0 && sw.ElapsedMilliseconds >= 220)
                {
                    sw.Restart();
                    double pct = Math.Clamp(downloaded * 100.0 / totalBytes, 0, 99.5);
                    progress?.Report($"Đang tải công cụ yt-dlp: {pct:0}% ({downloaded / 1048576.0:0.1} / {totalBytes / 1048576.0:0.1} MB)");
                }
            }
        }

        File.Move(tmpPath, destPath, overwrite: true);
        progress?.Report("Đã sẵn sàng công cụ yt-dlp mới nhất!");
        return destPath;
    }

    /// <summary>
    /// Cập nhật nóng nhân tải yt-dlp (-U hoặc tải lại bản mới nhất từ GitHub Releases) khi TikTok/YouTube đổi thuật toán.
    /// </summary>
    public static async Task<string> UpdateEngineAsync(
        string appDataRoot,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var existing = FindExistingBinary(appDataRoot);
        if (string.IsNullOrWhiteSpace(existing))
        {
            var installed = await EnsureInstalledAsync(appDataRoot, progress, ct, forceRedownload: true);
            string ver = await GetVersionStringAsync(installed, ct);
            return $"Đã cài đặt mới thành công yt-dlp ({ver}).";
        }

        progress?.Report("Đang kiểm tra & cập nhật nhân tải yt-dlp...");
        var psi = new ProcessStartInfo
        {
            FileName = existing,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-U");

        try
        {
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
                var stderrTask = proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                var outText = (await stdoutTask).Trim();
                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(outText))
                {
                    var lastLine = outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? outText;
                    return lastLine;
                }
                _ = await stderrTask;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* Fallback tải trực tiếp bên dưới */ }

        var refreshed = await EnsureInstalledAsync(appDataRoot, progress, ct, forceRedownload: true);
        string newVer = await GetVersionStringAsync(refreshed, ct);
        return $"Đã tải và cập nhật thành công yt-dlp phiên bản {newVer}.";
    }

    private static async Task<string> GetVersionStringAsync(string exePath, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "latest";
            var ver = (await p.StandardOutput.ReadToEndAsync(ct)).Trim();
            await p.WaitForExitAsync(ct);
            return string.IsNullOrWhiteSpace(ver) ? "latest" : ver;
        }
        catch
        {
            return "latest";
        }
    }

    /// <summary>
    /// Phân tích danh sách URL (tự động tách Playlist thành từng tập lẻ nếu expandPlaylists = true).
    /// </summary>
    public static async Task<List<ExtractedUrlEntry>> ExpandUrlsAsync(
        IEnumerable<string> rawUrls,
        string appDataRoot,
        bool expandPlaylists = true,
        string? cookiesFromBrowser = null,
        int maxEntriesPerPlaylist = 80,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var cleanUrls = rawUrls
            .SelectMany(ExtractUrlsFromText)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var output = new List<ExtractedUrlEntry>();
        if (cleanUrls.Count == 0)
            return output;

        bool anyNeedsPlaylistProbe = expandPlaylists && cleanUrls.Any(LooksLikePlaylistUrl);
        if (!anyNeedsPlaylistProbe)
        {
            foreach (var u in cleanUrls)
                output.Add(new ExtractedUrlEntry(u));
            return output;
        }

        string ytDlpExe = await EnsureInstalledAsync(appDataRoot, progress, ct);
        string? browser = NormalizeCookieBrowser(cookiesFromBrowser);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var url in cleanUrls)
        {
            ct.ThrowIfCancellationRequested();
            if (!LooksLikePlaylistUrl(url))
            {
                if (seen.Add(url))
                    output.Add(new ExtractedUrlEntry(url));
                continue;
            }

            progress?.Report($"Đang quét danh sách tập trong Playlist: {url}...");
            var expanded = await TryProbePlaylistAsync(ytDlpExe, url, browser, maxEntriesPerPlaylist, ct);
            if (expanded.Count == 0 && browser != null)
            {
                // Thử lại không dùng cookie nếu trình duyệt đang khóa DB cookie
                expanded = await TryProbePlaylistAsync(ytDlpExe, url, null, maxEntriesPerPlaylist, ct);
            }

            if (expanded.Count > 0)
            {
                foreach (var item in expanded)
                {
                    if (seen.Add(item.Url))
                        output.Add(item);
                }
            }
            else if (seen.Add(url))
            {
                output.Add(new ExtractedUrlEntry(url));
            }
        }

        return output;
    }

    private static async Task<List<ExtractedUrlEntry>> TryProbePlaylistAsync(
        string ytDlpExe,
        string playlistUrl,
        string? cookieBrowser,
        int maxEntries,
        CancellationToken ct)
    {
        var items = new List<ExtractedUrlEntry>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ytDlpExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("--flat-playlist");
            psi.ArgumentList.Add("--dump-single-json");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--playlist-end");
            psi.ArgumentList.Add(Math.Clamp(maxEntries, 1, 200).ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(cookieBrowser))
            {
                psi.ArgumentList.Add("--cookies-from-browser");
                psi.ArgumentList.Add(cookieBrowser);
            }
            psi.ArgumentList.Add(playlistUrl);

            using var proc = Process.Start(psi);
            if (proc == null) return items;

            await using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            var jsonTask = proc.StandardOutput.ReadToEndAsync(ct);
            _ = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            await proc.WaitForExitAsync(ct);
            var json = await jsonTask;
            if (string.IsNullOrWhiteSpace(json)) return items;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var entry in entries.EnumerateArray())
                {
                    string? entryUrl = null;
                    if (entry.TryGetProperty("webpage_url", out var wp) && wp.ValueKind == JsonValueKind.String)
                        entryUrl = wp.GetString();
                    else if (entry.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                        entryUrl = u.GetString();

                    if (string.IsNullOrWhiteSpace(entryUrl)) continue;
                    if (!entryUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                        entry.TryGetProperty("id", out var idProp) &&
                        playlistUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
                    {
                        entryUrl = $"https://www.youtube.com/watch?v={idProp.GetString()}";
                    }

                    if (!entryUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string? title = entry.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
                        ? tProp.GetString()
                        : $"Tập {idx:D2}";
                    items.Add(new ExtractedUrlEntry(entryUrl, title));
                    idx++;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return items;
    }

    public static async Task<UrlDownloadResult> DownloadVideoAsync(
        string rawInputOrUrl,
        string appDataRoot,
        string? ffmpegExePath,
        string maxHeightTag = "1080",
        bool fetchSubtitles = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string? cookiesFromBrowser = null)
    {
        var extractedUrl = ExtractFirstUrl(rawInputOrUrl);
        if (string.IsNullOrWhiteSpace(extractedUrl))
            throw new ArgumentException("Không tìm thấy đường dẫn URL hợp lệ (https://...) trong nội dung đã nhập.");

        string ytDlpExe = await EnsureInstalledAsync(appDataRoot, progress, ct);
        string? browser = NormalizeCookieBrowser(cookiesFromBrowser);

        try
        {
            return await ExecuteSingleDownloadAsync(
                ytDlpExe, extractedUrl, appDataRoot, ffmpegExePath, maxHeightTag, fetchSubtitles, browser, progress, ct);
        }
        catch (InvalidOperationException ex) when (
            browser != null &&
            (ex.Message.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("DPAPI", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("Could not copy", StringComparison.OrdinalIgnoreCase)))
        {
            // Nếu trình duyệt Chromium (Chrome/Edge) đang mở và khóa cứng file Cookie DB:
            // Thử tải trực tiếp không cần Cookie trước (nhiều link TikTok/YouTube vẫn tải mượt 100%).
            progress?.Report($"Trình duyệt {browser} đang khóa Cookie — đang thử tải chế độ trực tiếp...");
            try
            {
                return await ExecuteSingleDownloadAsync(
                    ytDlpExe, extractedUrl, appDataRoot, ffmpegExePath, maxHeightTag, fetchSubtitles, null, progress, ct);
            }
            catch
            {
                throw new InvalidOperationException(
                    $"Không đọc được Cookie từ trình duyệt '{browser}' do trình duyệt đang mở và khóa cơ sở dữ liệu Cookie.\n\n" +
                    $"Cách khắc phục nhanh:\n" +
                    $"1. Đóng hoàn toàn các cửa sổ trình duyệt {browser.ToUpperInvariant()} rồi bấm Tải lại; HOẶC\n" +
                    $"2. Đăng nhập trang video trên Firefox và chọn 'Mượn Cookie: Mozilla Firefox' (không bị khóa khi đang mở).");
            }
        }
    }

    private static async Task<UrlDownloadResult> ExecuteSingleDownloadAsync(
        string ytDlpExe,
        string cleanUrl,
        string appDataRoot,
        string? ffmpegExePath,
        string maxHeightTag,
        bool fetchSubtitles,
        string? cookieBrowser,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string sessionDir = Path.Combine(appDataRoot, "Downloads", $"url_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(sessionDir);

        string formatSelector = maxHeightTag switch
        {
            "720" => "bestvideo[height<=720]+bestaudio/best[height<=720]/best",
            "best" => "bestvideo+bestaudio/best",
            _ => "bestvideo[height<=1080]+bestaudio/best[height<=1080]/best"
        };

        var psi = new ProcessStartInfo
        {
            FileName = ytDlpExe,
            WorkingDirectory = sessionDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--newline");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(formatSelector);
        psi.ArgumentList.Add("--merge-output-format");
        psi.ArgumentList.Add("mp4");
        psi.ArgumentList.Add("--restrict-filenames");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(Path.Combine(sessionDir, "%(title).80B.%(ext)s"));

        if (!string.IsNullOrWhiteSpace(cookieBrowser))
        {
            psi.ArgumentList.Add("--cookies-from-browser");
            psi.ArgumentList.Add(cookieBrowser);
        }

        if (!string.IsNullOrWhiteSpace(ffmpegExePath) && File.Exists(ffmpegExePath))
        {
            psi.ArgumentList.Add("--ffmpeg-location");
            psi.ArgumentList.Add(ffmpegExePath);
        }

        if (fetchSubtitles)
        {
            psi.ArgumentList.Add("--write-subs");
            psi.ArgumentList.Add("--sub-langs");
            psi.ArgumentList.Add("vi.*,zh.*,en.*,ja.*,ko.*,orig");
            psi.ArgumentList.Add("--convert-subs");
            psi.ArgumentList.Add("srt");
        }

        psi.ArgumentList.Add(cleanUrl);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"Không thể khởi chạy yt-dlp: {ex.Message}");
        }

        await using var killReg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        var throttleSw = Stopwatch.StartNew();

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line == null) break;

                var m = DownloadPercentRegex.Match(line);
                if (m.Success && throttleSw.ElapsedMilliseconds >= 180)
                {
                    throttleSw.Restart();
                    if (double.TryParse(m.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        var eta = m.Groups["eta"].Value;
                        string etaPart = !string.IsNullOrWhiteSpace(eta) ? $" · còn ~{eta}" : string.Empty;
                        progress?.Report($"Đang tải video từ Link: {pct:0}%{etaPart}");
                    }
                }
                else if (line.Contains("[Merger]", StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report("Đang ghép luồng hình & tiếng thành MP4: 98%...");
                }
            }

            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { Directory.Delete(sessionDir, true); } catch { }
            throw;
        }

        var stderr = await stderrTask;
        var videoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".mov" };
        var downloadedVideo = Directory.GetFiles(sessionDir)
            .Where(f => videoExts.Contains(Path.GetExtension(f)) && new FileInfo(f).Length > 10_000)
            .OrderByDescending(f => new FileInfo(f).Length)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(downloadedVideo))
        {
            try { Directory.Delete(sessionDir, true); } catch { }
            string errDetail = string.IsNullOrWhiteSpace(stderr) ? $"Mã thoát {proc.ExitCode}" : stderr.Trim();
            if (string.IsNullOrWhiteSpace(cookieBrowser) &&
                (cleanUrl.Contains("douyin.com", StringComparison.OrdinalIgnoreCase) ||
                 errDetail.Contains("Fresh cookies", StringComparison.OrdinalIgnoreCase) ||
                 errDetail.Contains("Sign in", StringComparison.OrdinalIgnoreCase) ||
                 errDetail.Contains("login", StringComparison.OrdinalIgnoreCase)))
            {
                errDetail += "\n\n💡 Gợi ý: Link Douyin / Video yêu cầu đăng nhập cần chọn mục 'Mượn Cookie trình duyệt' (Edge / Firefox / Chrome) ở cửa sổ Dán Link.";
            }
            throw new InvalidOperationException($"Không tải được video từ Link đã nhập.\n\nChi tiết:\n{errDetail}");
        }

        var subExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".srt", ".vtt", ".ass" };
        var downloadedSub = Directory.GetFiles(sessionDir)
            .Where(f => subExts.Contains(Path.GetExtension(f)) && new FileInfo(f).Length > 20)
            .OrderByDescending(f => f.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => new FileInfo(f).Length)
            .FirstOrDefault();

        progress?.Report($"Đã tải xong video: {Path.GetFileName(downloadedVideo)}");
        return new UrlDownloadResult(downloadedVideo, downloadedSub);
    }
}
