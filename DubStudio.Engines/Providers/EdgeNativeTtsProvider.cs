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

    private readonly EdgeDrmTokenGenerator _drm = new(TrustedClientToken);

    public string ProviderName => "Microsoft Edge TTS (C# Native)";

    /// <summary>
    /// Danh sách giọng tiếng Việt phổ biến.
    /// Lưu ý: đổi tên kiểu trả về nếu ITtsProvider của bạn dùng tên class khác (ví dụ TtsVoice).
    /// </summary>
    public IReadOnlyList<VoiceOption> GetAvailableVoices() => new List<VoiceOption>
    {
        new VoiceOption("vi-VN-HoaiMyNeural", "Nữ miền Bắc - Hoài My (Edge)", "Female"),
        new VoiceOption("vi-VN-NamMinhNeural", "Nam miền Bắc - Nam Minh (Edge)", "Male"),
        new VoiceOption("en-US-EmmaMultilingualNeural", "Đa ngôn ngữ - Emma (Edge)", "Female"),
        new VoiceOption("en-US-AndrewMultilingualNeural", "Đa ngôn ngữ - Andrew (Edge)", "Male")
    };
    public Task SynthesizeToFileAsync(
        string text,
        string voiceId,
        string outputPath,
        CancellationToken ct = default)
    {
        return SynthesizeAsync(text, voiceId, outputPath, speedMultiplier: 1.0, ct);
    }

    /// <summary>
    /// Hàm gọi chính tạo file MP3 trực tiếp qua WebSocket.
    /// Đối chiếu lại tham số của ITtsProvider.SynthesizeAsync trong DubStudio.Core nếu khác thứ tự.
    /// </summary>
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

        var targetVoice = string.IsNullOrWhiteSpace(voiceId) ? "vi-VN-HoaiMyNeural" : voiceId.Trim();
        var rateStr = FormatRate(speedMultiplier);

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        // Thử tối đa 2 lần: nếu lần 1 lỗi 403 do lệch đồng hồ Windows sẽ tự bù giờ và chạy lại
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var ws = new ClientWebSocket();
            ws.Options.CollectHttpResponseDetails = true;
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ApplyEdgeHeaders(ws.Options);

            var connectionId = Guid.NewGuid().ToString("N");
            var gecToken = _drm.GenerateSecMsGecV2();
            var uri = new Uri(
                $"{WssBaseUrl}?TrustedClientToken={TrustedClientToken}" +
                $"&Sec-MS-GEC={gecToken}" +
                $"&Sec-MS-GEC-Version={SecMsGecVersion}" +
                $"&ConnectionId={connectionId}");

            try
            {
                await ws.ConnectAsync(uri, ct);
            }
            catch (WebSocketException ex) when (attempt == 0 && ws.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                if (TryAdjustClockSkew(ws.HttpResponseHeaders))
                    continue;

                throw new InvalidOperationException(
                    "Microsoft Edge TTS từ chối kết nối (HTTP 403). " +
                    "Kiểm tra lại hằng số Sec-MS-GEC v2 trong EdgeDrmTokenGenerator hoặc đồng bộ giờ Windows.", ex);
            }

            await SendConfigAndSsmlAsync(ws, targetVoice, rateStr, cleanText, ct);
            await ReceiveAudioToFileAsync(ws, outputPath, ct);
            return;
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
        var ssml =
            "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'>" +
            $"<voice name='{voiceId}'>" +
            $"<prosody pitch='+0Hz' rate='{rateStr}' volume='+0%'>{escaped}</prosody>" +
            "</voice></speak>";

        var ssmlMsg =
            $"X-RequestId:{requestId}\r\n" +
            "Content-Type:application/ssml+xml\r\n" +
            $"X-Timestamp:{timestamp}Z\r\n" +
            "Path:ssml\r\n\r\n" +
            ssml;

        await SendTextAsync(ws, ssmlMsg, ct);
    }

    private static async Task ReceiveAudioToFileAsync(
        ClientWebSocket ws,
        string outputPath,
        CancellationToken ct)
    {
        var tempPath = outputPath + ".tmp";
        long totalAudioBytes = 0;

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
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            throw new InvalidOperationException("Không nhận được dữ liệu âm thanh nào từ Microsoft Edge TTS.");
        }

        File.Move(tempPath, outputPath, overwrite: true);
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