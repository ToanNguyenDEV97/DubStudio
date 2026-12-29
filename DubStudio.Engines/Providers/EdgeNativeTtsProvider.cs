using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Providers;

public class EdgeNativeTtsProvider : ITtsProvider
{
    private const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    private const string ChromiumFullVersion = "143.0.3650.75";
    private const string ChromiumMajorVersion = "143";
    private const string SecMsGecVersion = $"2-{ChromiumFullVersion}";

    private const string WssBaseUrl =
        "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";

    private static readonly Regex ControlCharRegex = new(
        @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]",
        RegexOptions.Compiled);

    // Bộ điều nhịp bắt tay WebSocket toàn cục: giãn cách tối thiểu 165ms giữa các lượt mở kết nối mới tránh bị Bing reset
    private static readonly SemaphoreSlim HandshakePacerLock = new(1, 1);
    private static long _lastHandshakeUtcTicks;

    private readonly EdgeDrmTokenGenerator _drm = new(TrustedClientToken);

    public string ProviderName => "Microsoft Edge TTS (C# Native)";

    /// <summary>
    /// Danh sách 370+ giọng Neural đa sắc thái trải rộng 28 ngôn ngữ &amp; quốc gia
    /// (hỗ trợ biến thể cao độ &amp; nhịp đọc SSML cho Review Phim, Phân vai đa nhân vật và Kênh Global).
    /// </summary>
    public IReadOnlyList<VoiceOption> GetAvailableVoices() => EdgeVoiceCatalog.GetAllVoiceOptions();

    public static (string BaseVoiceName, string PitchHz) ParseVoiceAndPitch(string? voiceId)
    {
        var (baseVoice, pitch, _) = ParseVoiceProsody(voiceId);
        return (baseVoice, pitch);
    }

    public static (string BaseVoiceName, string PitchHz, double RateFactor) ParseVoiceProsody(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
            return ("vi-VN-HoaiMyNeural", "+0Hz", 1.0);

        string trimmed = voiceId.Trim();
        int hashIdx = trimmed.IndexOf('#');
        if (hashIdx <= 0)
            return (trimmed, "+0Hz", 1.0);

        string baseVoice = trimmed[..hashIdx].Trim();
        string variant = trimmed[(hashIdx + 1)..].Trim().ToLowerInvariant();
        var (pitch, rateFactor) = variant switch
        {
            "deep" => ("-6Hz", 0.98),
            "bright" => ("+6Hz", 1.02),
            "young" => ("+5Hz", 1.04),
            "warm" => ("-4Hz", 0.97),
            "review" => ("-2Hz", 1.07),
            "drama" => ("-5Hz", 1.03),
            "story" => ("-3Hz", 0.94),
            _ when variant.EndsWith("hz", StringComparison.OrdinalIgnoreCase) => (
                variant.StartsWith('+') || variant.StartsWith('-')
                    ? trimmed[(hashIdx + 1)..].Trim()
                    : $"+{trimmed[(hashIdx + 1)..].Trim()}",
                1.0),
            _ => ("+0Hz", 1.0)
        };

        return (string.IsNullOrWhiteSpace(baseVoice) ? "vi-VN-HoaiMyNeural" : baseVoice, pitch, rateFactor);
    }

    public Task SynthesizeToFileAsync(
        string text,
        string voiceId,
        string outputPath,
        CancellationToken ct = default)
    {
        return SynthesizeAsync(text, voiceId, outputPath, speedMultiplier: 1.0, ct);
    }

    public Task SynthesizeToFileAsync(
        string text,
        string voiceId,
        string outputPath,
        double speedMultiplier,
        CancellationToken ct = default)
    {
        return SynthesizeAsync(text, voiceId, outputPath, speedMultiplier, ct);
    }

    public async Task SynthesizeAsync(
        string text,
        string voiceId,
        string outputPath,
        double speedMultiplier = 1.0,
        CancellationToken ct = default)
    {
        var cleanText = SanitizeForSsml(text);

        if (string.IsNullOrWhiteSpace(cleanText))
            throw new ArgumentException("Nội dung cần đọc đang trống.", nameof(text));

        var (targetVoice, pitchStr, personaRate) = ParseVoiceProsody(voiceId);
        var rateStr = FormatRate(speedMultiplier * personaRate);

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        const int maxAttempts = 2;
        Exception? lastTransientEx = null;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await PaceWebSocketHandshakeAsync(ct);

            using var ws = new ClientWebSocket();
            ws.Options.CollectHttpResponseDetails = true;
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            ApplyEdgeHeaders(ws.Options);

            var connectionId = Guid.NewGuid().ToString("N");
            var gecToken = _drm.GenerateSecMsGecV2();
            var uri = new Uri(
                $"{WssBaseUrl}?TrustedClientToken={TrustedClientToken}" +
                $"&Sec-MS-GEC={gecToken}" +
                $"&Sec-MS-GEC-Version={SecMsGecVersion}" +
                $"&ConnectionId={connectionId}");

            // Watchdog 7.5s cho gói âm thanh đầu tiên (cắt ngay các socket bị Bing treo ngầm thay vì chờ 22s)
            using var attemptTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptTimeoutCts.CancelAfter(TimeSpan.FromSeconds(7.5));
            var attemptToken = attemptTimeoutCts.Token;

            try
            {
                await ws.ConnectAsync(uri, attemptToken);
                await SendConfigAndSsmlAsync(ws, targetVoice, rateStr, pitchStr, cleanText, attemptToken);
                await ReceiveAudioToFileAsync(ws, outputPath, attemptTimeoutCts, attemptToken);
                return;
            }
            catch (WebSocketException ex) when (attempt == 0 && ws.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                if (TryAdjustClockSkew(ws.HttpResponseHeaders))
                    continue;

                throw new InvalidOperationException(
                    "Microsoft Edge TTS từ chối kết nối (HTTP 403). " +
                    "Kiểm tra lại hằng số Sec-MS-GEC v2 trong EdgeDrmTokenGenerator hoặc đồng bộ giờ Windows.", ex);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (
                !ct.IsCancellationRequested &&
                (ex is WebSocketException or IOException or InvalidOperationException or OperationCanceledException or TimeoutException))
            {
                lastTransientEx = ex is OperationCanceledException
                    ? new TimeoutException("Kết nối Microsoft Edge TTS không phản hồi sau 7.5 giây, tự động mở lại kênh mới.", ex)
                    : ex;

                if (attempt < maxAttempts - 1)
                    await Task.Delay(550 + Random.Shared.Next(40, 220), ct);
            }
        }

        if (lastTransientEx != null)
            throw lastTransientEx;
    }

    private static async Task PaceWebSocketHandshakeAsync(CancellationToken ct)
    {
        await HandshakePacerLock.WaitAsync(ct);
        try
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long elapsedMs = (nowTicks - _lastHandshakeUtcTicks) / TimeSpan.TicksPerMillisecond;
            if (elapsedMs < 280)
            {
                int waitMs = (int)(280 - Math.Max(0, elapsedMs));
                await Task.Delay(waitMs, ct);
            }
            _lastHandshakeUtcTicks = DateTime.UtcNow.Ticks;
        }
        finally
        {
            HandshakePacerLock.Release();
        }
    }

    private static void ApplyEdgeHeaders(ClientWebSocketOptions options)
    {
        var muid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
        options.SetRequestHeader(
            "User-Agent",
            $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            $"(KHTML, like Gecko) Chrome/{ChromiumMajorVersion}.0.0.0 Safari/537.36 Edg/{ChromiumMajorVersion}.0.0.0");
        options.SetRequestHeader("Pragma", "no-cache");
        options.SetRequestHeader("Cache-Control", "no-cache");
        options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        options.SetRequestHeader("Cookie", $"muid={muid};");
    }

    private bool TryAdjustClockSkew(IReadOnlyDictionary<string, IEnumerable<string>>? headers)
    {
        if (headers == null) return false;
        foreach (var kv in headers)
        {
            if (!string.Equals(kv.Key, "Date", StringComparison.OrdinalIgnoreCase)) continue;
            var rawDate = kv.Value.FirstOrDefault();
            if (DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var serverTime))
            {
                _drm.AdjustClockSkew(serverTime);
                return true;
            }
        }
        return false;
    }

    private static async Task SendConfigAndSsmlAsync(
        ClientWebSocket ws,
        string voiceId,
        string rateStr,
        string pitchStr,
        string cleanText,
        CancellationToken ct)
    {
        var timestamp = DateTime.UtcNow.ToString(
            "ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'",
            CultureInfo.InvariantCulture);

        var configMsg =
            $"X-Timestamp:{timestamp}\r\n" +
            "Content-Type:application/json; charset=utf-8\r\n" +
            "Path:speech.config\r\n\r\n" +
            """{"context":{"synthesis":{"audio":{"metadataoptions":{"sentenceBoundaryEnabled":"false","wordBoundaryEnabled":"false"},"outputFormat":"audio-24khz-48kbitrate-mono-mp3"}}}}""" +
            "\r\n";

        await SendTextAsync(ws, configMsg, ct);

        var requestId = Guid.NewGuid().ToString("N");
        var escaped = SecurityElement.Escape(cleanText) ?? cleanText;
        var xmlLang = ExtractXmlLangFromVoiceId(voiceId);
        var ssml =
            $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='{xmlLang}'>" +
            $"<voice name='{voiceId}'>" +
            $"<prosody pitch='{pitchStr}' rate='{rateStr}' volume='+0%'>{escaped}</prosody>" +
            "</voice></speak>";

        var ssmlMsg =
            $"X-RequestId:{requestId}\r\n" +
            "Content-Type:application/ssml+xml\r\n" +
            $"X-Timestamp:{timestamp}\r\n" +
            "Path:ssml\r\n\r\n" +
            ssml;

        await SendTextAsync(ws, ssmlMsg, ct);
    }

    private static string ExtractXmlLangFromVoiceId(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
            return "vi-VN";

        var parts = voiceId.Trim().Split('-');
        if (parts.Length >= 2 && parts[0].Length is >= 2 and <= 3 && parts[1].Length is >= 2 and <= 4)
            return $"{parts[0]}-{parts[1]}";

        return "en-US";
    }

    private static async Task ReceiveAudioToFileAsync(
        ClientWebSocket ws,
        string outputPath,
        CancellationTokenSource watchdogCts,
        CancellationToken ct)
    {
        var tempPath = outputPath + ".tmp";
        long totalAudioBytes = 0;
        bool moveSucceeded = false;
        bool extendedStreamingDeadline = false;

        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var chunkBuffer = new byte[16 * 1024];
                using var messageStream = new MemoryStream();

                while (ws.State == WebSocketState.Open)
                {
                    messageStream.SetLength(0);
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await ws.ReceiveAsync(chunkBuffer, ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;

                        messageStream.Write(chunkBuffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                        break;

                    var data = messageStream.GetBuffer();
                    int len = (int)messageStream.Length;

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        var textPayload = Encoding.UTF8.GetString(data, 0, len);
                        if (textPayload.Contains("Path:turn.end", StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                    else if (result.MessageType == WebSocketMessageType.Binary && len >= 2)
                    {
                        int headerLen = (data[0] << 8) | data[1];
                        int audioOffset = 2 + headerLen;
                        if (audioOffset <= len)
                        {
                            var headerText = Encoding.UTF8.GetString(data, 2, headerLen);
                            if (headerText.Contains("Path:audio", StringComparison.OrdinalIgnoreCase))
                            {
                                int audioLen = len - audioOffset;
                                if (audioLen > 0)
                                {
                                    // Ngay khi nhận được byte âm thanh đầu tiên -> nới thời hạn nhận luồng lên 20s cho các câu dài
                                    if (!extendedStreamingDeadline)
                                    {
                                        extendedStreamingDeadline = true;
                                        try { watchdogCts.CancelAfter(TimeSpan.FromSeconds(20)); } catch { }
                                    }

                                    await fs.WriteAsync(data.AsMemory(audioOffset, audioLen), ct);
                                    totalAudioBytes += audioLen;
                                }
                            }
                        }
                    }
                }
            }

            if (ws.State == WebSocketState.Open)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None); }
                catch { /* bỏ qua lỗi đóng kết nối */ }
            }

            if (totalAudioBytes == 0)
                throw new InvalidOperationException("Không nhận được dữ liệu âm thanh nào từ Microsoft Edge TTS.");

            File.Move(tempPath, outputPath, overwrite: true);
            moveSucceeded = true;
        }
        finally
        {
            // Tuyệt đối không bao giờ để lại file .tmp 0 byte trên ổ đĩa khi kết nối bị đứt giữa chừng
            if (!moveSucceeded)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }

    private static Task SendTextAsync(ClientWebSocket ws, string message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static string SanitizeForSsml(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return ControlCharRegex.Replace(text, " ").Trim();
    }

    private static string FormatRate(double speedMultiplier)
    {
        int pct = (int)Math.Round((speedMultiplier - 1.0) * 100);
        pct = Math.Clamp(pct, -50, 100);
        return pct >= 0 ? $"+{pct}%" : $"{pct}%";
    }
}
