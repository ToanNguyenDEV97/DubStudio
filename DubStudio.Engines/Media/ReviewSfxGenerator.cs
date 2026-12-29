namespace DubStudio.Engines.Media;

public record ReviewSfxPreset(
    string Key,
    string Emoji,
    string DisplayName,
    string Description,
    double DefaultDurationSec);

/// <summary>
/// Bộ tổng hợp hiệu ứng âm thanh nhấn nhá (SFX) chuẩn Studio 44.1 kHz 16-bit PCM WAV sạch 100% bản quyền
/// chuyên dụng cho Review Phim TikTok / Douyin &amp; Reup (Whoosh, Ding, Boom, Pop, Shutter, Riser).
/// </summary>
public static class ReviewSfxGenerator
{
    private const int SampleRate = 44100;

    public static readonly IReadOnlyList<ReviewSfxPreset> Catalog = new List<ReviewSfxPreset>
    {
        new("whoosh", "💨", "Whoosh Chuyển Cảnh", "Tiếng lướt gió mượt khi đổi cảnh hoặc mở Hook", 0.42),
        new("ding", "🔔", "Ding Nhấn Điểm Sáng", "Tiếng chuông trong trẻo khi bật mí chi tiết quan trọng", 0.65),
        new("boom", "💥", "Boom Kịch Tính Trầm", "Tiếng trống trầm điện ảnh ở cú twist / cao trào", 0.85),
        new("pop", "🫧", "Pop Nhấn Chữ TikTok", "Tiếng bật nhẹ vui tai khi hiện tiêu đề / phụ đề", 0.16),
        new("shutter", "📸", "Shutter Chụp Khung Hình", "Tiếng màn trập máy ảnh đóng băng khung hình giới thiệu nhân vật", 0.24),
        new("riser", "🚀", "Riser Dẫn Cao Trào", "Âm thanh dâng cao hồi hộp dẫn vào tình tiết bất ngờ", 1.10)
    };

    public static string EnsureSfxWavGenerated(string appDataRoot, string sfxKey)
    {
        var sfxDir = Path.Combine(appDataRoot, "sfx_bank");
        Directory.CreateDirectory(sfxDir);

        string cleanKey = (sfxKey ?? "whoosh").Trim().ToLowerInvariant();
        string path = Path.Combine(sfxDir, $"sfx_{cleanKey}_44k.wav");
        if (File.Exists(path) && new FileInfo(path).Length > 1000)
            return path;

        short[] samples = cleanKey switch
        {
            "ding" => SynthesizeDing(),
            "boom" => SynthesizeCinematicBoom(),
            "pop" => SynthesizePop(),
            "shutter" => SynthesizeCameraShutter(),
            "riser" => SynthesizeSuspenseRiser(),
            _ => SynthesizeWhoosh()
        };

        WriteMonoPcm16Wav(path, samples, SampleRate);
        return path;
    }

    private static short[] SynthesizeWhoosh()
    {
        int n = (int)(SampleRate * 0.42);
        var data = new short[n];
        var rng = new Random(202601);
        double lp = 0.0, bp = 0.0;

        for (int i = 0; i < n; i++)
        {
            double t = i / (double)n;
            // Chuông Gaussian bất đối xứng (lên nhanh, vuốt đuôi mượt)
            double env = Math.Sin(Math.PI * Math.Pow(t, 0.72));
            env = Math.Pow(Math.Max(0, env), 1.8);

            // Quét tần số cộng hưởng từ 260 Hz -> 1650 Hz -> 380 Hz
            double cutoff = 0.04 + 0.22 * Math.Sin(Math.PI * t);
            double white = rng.NextDouble() * 2.0 - 1.0;
            lp += cutoff * (white - lp);
            bp += cutoff * (lp - bp);

            double tonal = Math.Sin(2.0 * Math.PI * (180.0 + 340.0 * t) * (i / (double)SampleRate)) * 0.18;
            double val = (bp * 2.2 + tonal) * env * 24000.0;
            data[i] = Clamp16(val);
        }
        return data;
    }

    private static short[] SynthesizeDing()
    {
        int n = (int)(SampleRate * 0.65);
        var data = new short[n];
        for (int i = 0; i < n; i++)
        {
            double sec = i / (double)SampleRate;
            double attack = Math.Min(1.0, i / (SampleRate * 0.004));
            double env1 = attack * Math.Exp(-sec * 5.8);
            double env2 = attack * Math.Exp(-sec * 9.5);
            double env3 = attack * Math.Exp(-sec * 16.0);

            double f0 = 1567.98; // G6 sáng rõ
            double sig = Math.Sin(2.0 * Math.PI * f0 * sec) * 0.62 * env1
                       + Math.Sin(2.0 * Math.PI * (f0 * 2.0) * sec) * 0.26 * env2
                       + Math.Sin(2.0 * Math.PI * (f0 * 3.01) * sec) * 0.12 * env3;

            data[i] = Clamp16(sig * 24500.0);
        }
        return data;
    }

    private static short[] SynthesizeCinematicBoom()
    {
        int n = (int)(SampleRate * 0.85);
        var data = new short[n];
        var rng = new Random(202602);
        double noiseLp = 0.0;
        double phase = 0.0;

        for (int i = 0; i < n; i++)
        {
            double sec = i / (double)SampleRate;
            double attack = Math.Min(1.0, i / (SampleRate * 0.008));
            double subEnv = attack * Math.Exp(-sec * 4.1);
            double punchEnv = attack * Math.Exp(-sec * 18.0);

            double freq = 46.0 + 95.0 * Math.Exp(-sec * 22.0);
            phase += 2.0 * Math.PI * freq / SampleRate;

            double white = rng.NextDouble() * 2.0 - 1.0;
            noiseLp += 0.06 * (white - noiseLp);

            double sub = Math.Tanh(Math.Sin(phase) * 1.45) * subEnv * 0.80;
            double thump = noiseLp * punchEnv * 0.55;
            data[i] = Clamp16((sub + thump) * 26500.0);
        }
        return data;
    }

    private static short[] SynthesizePop()
    {
        int n = (int)(SampleRate * 0.14);
        var data = new short[n];
        double phase = 0.0;
        for (int i = 0; i < n; i++)
        {
            double sec = i / (double)SampleRate;
            double t = i / (double)n;
            double freq = 260.0 + 560.0 * Math.Pow(t, 0.85);
            phase += 2.0 * Math.PI * freq / SampleRate;
            double env = Math.Sin(Math.PI * t) * Math.Exp(-sec * 10.0);
            data[i] = Clamp16(Math.Sin(phase) * env * 24000.0);
        }
        return data;
    }

    private static short[] SynthesizeCameraShutter()
    {
        int n = (int)(SampleRate * 0.22);
        var data = new short[n];
        var rng = new Random(202603);
        for (int i = 0; i < n; i++)
        {
            double sec = i / (double)SampleRate;
            double click1 = sec < 0.045 ? Math.Exp(-sec * 95.0) : 0.0;
            double click2 = sec >= 0.065 ? Math.Exp(-(sec - 0.065) * 75.0) : 0.0;
            double noise = rng.NextDouble() * 2.0 - 1.0;
            double mech = Math.Sin(2.0 * Math.PI * 1250.0 * sec) * 0.35;
            data[i] = Clamp16((noise * 0.75 + mech) * (click1 + click2 * 0.85) * 24500.0);
        }
        return data;
    }

    private static short[] SynthesizeSuspenseRiser()
    {
        int n = (int)(SampleRate * 1.10);
        var data = new short[n];
        var rng = new Random(202604);
        double phase = 0.0, lp = 0.0;

        for (int i = 0; i < n; i++)
        {
            double t = i / (double)n;
            double env = Math.Pow(t, 2.2) * (t > 0.94 ? (1.0 - t) / 0.06 : 1.0);
            double freq = 130.0 + 780.0 * Math.Pow(t, 2.0);
            phase += 2.0 * Math.PI * freq / SampleRate;

            double white = rng.NextDouble() * 2.0 - 1.0;
            lp += (0.03 + 0.25 * t) * (white - lp);

            double sig = (Math.Sin(phase) * 0.55 + Math.Sin(phase * 1.5) * 0.22 + lp * 0.65) * env;
            data[i] = Clamp16(sig * 24500.0);
        }
        return data;
    }

    private static short Clamp16(double val) =>
        (short)Math.Clamp((int)Math.Round(val), short.MinValue + 2, short.MaxValue - 2);

    private static void WriteMonoPcm16Wav(string filePath, short[] samples, int sampleRate)
    {
        int dataBytes = samples.Length * 2;
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        foreach (short s in samples)
            bw.Write(s);
    }
}
