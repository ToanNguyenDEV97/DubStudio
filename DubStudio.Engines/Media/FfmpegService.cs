using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Media;

public record VideoMediaInfo(double Duration, int Width, int Height, double Fps);

public record PixelBox(int X, int Y, int Width, int Height);

public class FfmpegService
{
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegService(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _ffmpegPath = ResolveExecutable(ffmpegPath, "ffmpeg");
        _ffprobePath = ResolveExecutable(ffprobePath, "ffprobe");
    }

    private static string ResolveExecutable(string configuredPath, string toolName)
    {
        var exeName = $"{toolName}.exe";

        // 1. Ưu tiên đường dẫn người dùng tự trỏ (nếu file thực sự tồn tại)
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath.Trim()))
            return configuredPath.Trim();

        // 2. Tự động tìm bộ FFmpeg đóng gói kèm app (tools\ffmpeg\) hoặc trong AppData
        var searchPaths = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, exeName),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DubStudio", "ffmpeg", "bin", exeName)
        };

        foreach (var candidate in searchPaths)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        // 3. Cuối cùng mới tìm theo PATH hệ thống
        return string.IsNullOrWhiteSpace(configuredPath) ? toolName : configuredPath.Trim();
    }

    private static string Inv(double val, string fmt = "0.000") =>
        val.ToString(fmt, CultureInfo.InvariantCulture);

    private async Task<string> RunProcessAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException(
                $"Không tìm thấy '{exe}'. Hãy cài FFmpeg hoặc cấu hình đường dẫn đầy đủ trong Cài đặt AI.");
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        await proc.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Lỗi chạy {exe} (code {proc.ExitCode}):\n{stderr}");

        return stdout;
    }

    public async Task<double> GetMediaDurationAsync(string mediaPath, CancellationToken ct = default)
    {
        var outJson = await RunProcessAsync(_ffprobePath, new[]
        {
            "-v", "error",
            "-show_entries", "format=duration",
            "-of", "json",
            mediaPath
        }, ct);

        using var doc = JsonDocument.Parse(outJson);
        if (doc.RootElement.TryGetProperty("format", out var fmt) &&
            fmt.TryGetProperty("duration", out var durProp) &&
            double.TryParse(durProp.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var dur))
        {
            return dur;
        }
        return 0.0;
    }

    public async Task<VideoMediaInfo> GetVideoMediaInfoAsync(string videoPath, CancellationToken ct = default)
    {
        var outJson = await RunProcessAsync(_ffprobePath, new[]
        {
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "stream=width,height,r_frame_rate",
            "-show_entries", "format=duration",
            "-of", "json",
            videoPath
        }, ct);

        using var doc = JsonDocument.Parse(outJson);
        double duration = 0;
        int width = 0, height = 0;
        double fps = 25;

        if (doc.RootElement.TryGetProperty("format", out var fmt) &&
            fmt.TryGetProperty("duration", out var dProp))
        {
            double.TryParse(dProp.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out duration);
        }

        if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
        {
            var st = streams[0];
            if (st.TryGetProperty("width", out var wProp)) width = wProp.GetInt32();
            if (st.TryGetProperty("height", out var hProp)) height = hProp.GetInt32();
            if (st.TryGetProperty("r_frame_rate", out var fpsProp))
            {
                var raw = fpsProp.GetString() ?? "";
                var parts = raw.Split('/');
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var num) &&
                    double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var den) &&
                    den > 0)
                {
                    fps = Math.Round(num / den, 2);
                }
                else if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var direct))
                {
                    fps = Math.Round(direct, 2);
                }
            }
        }

        return new VideoMediaInfo(duration, width, height, fps);
    }

    public async Task<bool> HasAudioStreamAsync(string videoPath, CancellationToken ct = default)
    {
        var output = await RunProcessAsync(_ffprobePath, new[]
        {
            "-v", "error",
            "-select_streams", "a",
            "-show_entries", "stream=codec_type",
            "-of", "csv=p=0",
            videoPath
        }, ct);

        return !string.IsNullOrWhiteSpace(output);
    }

    public async Task ExtractAudioForAsrAsync(string videoPath, string outWav, CancellationToken ct = default)
    {
        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", videoPath,
            "-vn", "-acodec", "pcm_s16le", "-ar", "16000", "-ac", "1",
            outWav
        }, ct);
    }

    public async Task<List<string>> ExtractContextKeyframesAsync(
        string videoPath, string outDir, int count = 5, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outDir);
        var duration = await GetMediaDurationAsync(videoPath, ct);
        var frames = new List<string>();
        if (duration <= 0) return frames;

        var step = duration / (count + 1);
        for (int i = 1; i <= count; i++)
        {
            var ts = Inv(step * i, "0.00");
            var framePath = Path.Combine(outDir, $"frame_{i:D2}.jpg");
            await RunProcessAsync(_ffmpegPath, new[]
            {
                "-y", "-ss", ts, "-i", videoPath,
                "-frames:v", "1", "-vf", "scale=640:-1", "-q:v", "4",
                framePath
            }, ct);

            if (File.Exists(framePath))
                frames.Add(framePath);
        }

        return frames;
    }

    /// <summary>
    /// Trích xuất nhanh chuỗi ảnh nhỏ (Filmstrip) bằng 1 lệnh FFmpeg duy nhất để vẽ lên Timeline.
    /// </summary>
    public async Task<List<string>> ExtractFilmstripAsync(
        string videoPath, string workspaceDir, double duration, int targetCount = 18, CancellationToken ct = default)
    {
        var stripDir = Path.Combine(workspaceDir, "filmstrip");
        Directory.CreateDirectory(stripDir);
        if (duration <= 0.1) return new List<string>();

        var count = Math.Clamp(targetCount, 6, 30);
        var fpsRate = Math.Max(0.05, count / duration);
        var outPattern = Path.Combine(stripDir, "thumb_%03d.jpg");

        try
        {
            await RunProcessAsync(_ffmpegPath, new[]
            {
                "-y", "-i", videoPath,
                "-vf", $"fps={Inv(fpsRate, "0.0000")},scale=160:90:force_original_aspect_ratio=increase,crop=160:90",
                "-q:v", "6",
                "-frames:v", count.ToString(CultureInfo.InvariantCulture),
                outPattern
            }, ct);
        }
        catch
        {
            // Không làm gián đoạn nạp video nếu filmstrip lỗi trên codec lạ
            return new List<string>();
        }

        return Directory.GetFiles(stripDir, "thumb_*.jpg")
            .OrderBy(p => p)
            .Select(p => Path.Combine("filmstrip", Path.GetFileName(p)))
            .ToList();
    }

    /// <summary>
    /// Đọc trực tiếp biên độ sóng âm từ file WAV 16kHz 16-bit PCM để vẽ waveform lên Timeline.
    /// </summary>
    public static List<float> ExtractWaveformPeaks(string wav16kPath, int bucketCount = 320)
    {
        var peaks = new List<float>(bucketCount);
        if (!File.Exists(wav16kPath)) return peaks;

        try
        {
            using var fs = File.OpenRead(wav16kPath);
            using var br = new BinaryReader(fs);

            if (fs.Length < 44) return peaks;
            fs.Position = 12; // Bỏ qua "RIFF", fileSize, "WAVE"

            long dataStart = -1;
            int dataSize = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                var chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                var chunkSize = br.ReadInt32();
                if (chunkId == "data")
                {
                    dataStart = fs.Position;
                    dataSize = Math.Min(chunkSize, (int)(fs.Length - fs.Position));
                    break;
                }
                if (chunkSize < 0 || fs.Position + chunkSize > fs.Length) break;
                fs.Position += chunkSize;
            }

            if (dataStart < 0 || dataSize < 2) return peaks;

            int totalSamples = dataSize / 2;
            int samplesPerBucket = Math.Max(1, totalSamples / bucketCount);
            fs.Position = dataStart;

            var buffer = new byte[Math.Min(samplesPerBucket * 2, 65536)];
            float globalMax = 0.01f;

            for (int b = 0; b < bucketCount && fs.Position < dataStart + dataSize; b++)
            {
                int remainingBytes = (int)Math.Min(samplesPerBucket * 2L, dataStart + dataSize - fs.Position);
                int maxAbs = 0;

                while (remainingBytes > 1)
                {
                    int toRead = Math.Min(remainingBytes, buffer.Length);
                    if (toRead % 2 != 0) toRead--;
                    int read = fs.Read(buffer, 0, toRead);
                    if (read < 2) break;

                    for (int i = 0; i + 1 < read; i += 2)
                    {
                        short sample = BitConverter.ToInt16(buffer, i);
                        int abs = sample == short.MinValue ? 32767 : Math.Abs(sample);
                        if (abs > maxAbs) maxAbs = abs;
                    }
                    remainingBytes -= read;
                }

                float norm = maxAbs / 32768f;
                if (norm > globalMax) globalMax = norm;
                peaks.Add(norm);
            }

            // Chuẩn hóa nhẹ để sóng âm rõ nét trên Timeline
            for (int i = 0; i < peaks.Count; i++)
                peaks[i] = Math.Clamp(peaks[i] / globalMax, 0.04f, 1.0f);
        }
        catch
        {
            return new List<float>();
        }

        return peaks;
    }

    public async Task<double> TrimSilenceAndConvertAsync(string inAudio, string outWav, CancellationToken ct = default)
    {
        const string af =
            "silenceremove=start_periods=1:start_silence=0.04:start_threshold=-45dB," +
            "areverse," +
            "silenceremove=start_periods=1:start_silence=0.04:start_threshold=-45dB," +
            "areverse";

        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", inAudio,
            "-af", af, "-ar", "44100", "-ac", "2",
            outWav
        }, ct);

        return await GetMediaDurationAsync(outWav, ct);
    }

    public async Task<double> ChangeAudioSpeedAsync(string inWav, string outWav, double ratio, CancellationToken ct = default)
    {
        var safeRatio = Math.Clamp(ratio, 0.5, 2.0);
        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", inWav,
            "-af", $"atempo={Inv(safeRatio)}",
            "-ar", "44100", "-ac", "2",
            outWav
        }, ct);

        return await GetMediaDurationAsync(outWav, ct);
    }

    public async Task BuildDubTrackAsync(
        IEnumerable<SegmentItem> segments,
        string workspaceDir,
        double totalDuration,
        string outDubWav,
        CancellationToken ct = default)
    {
        var validSegs = segments
            .Where(s => !string.IsNullOrWhiteSpace(s.AudioFile) &&
                        File.Exists(Path.Combine(workspaceDir, s.AudioFile)))
            .ToList();

        if (validSegs.Count == 0)
            throw new InvalidOperationException("Chưa có đoạn âm thanh lồng tiếng nào để ghép.");

        var args = new List<string>
        {
            "-y",
            "-f", "lavfi", "-t", Inv(totalDuration),
            "-i", "anullsrc=r=44100:cl=stereo"
        };

        var filterLines = new List<string>();
        var mixInputs = new StringBuilder("[0:a]");

        for (int i = 0; i < validSegs.Count; i++)
        {
            var seg = validSegs[i];
            var inputIdx = i + 1;
            args.Add("-i");
            args.Add(Path.Combine(workspaceDir, seg.AudioFile!));

            var delayMs = Math.Max(0, (int)Math.Round(seg.Start * 1000));
            filterLines.Add($"[{inputIdx}:a]adelay={delayMs}:all=1[a{inputIdx}]");
            mixInputs.Append($"[a{inputIdx}]");
        }

        filterLines.Add($"{mixInputs}amix=inputs={validSegs.Count + 1}:duration=first:normalize=0[dub]");

        var filterScriptPath = Path.Combine(workspaceDir, "build_dub_filter.txt");
        await File.WriteAllTextAsync(filterScriptPath, string.Join(";\n", filterLines), new UTF8Encoding(false), ct);

        args.AddRange(new[]
        {
            "-filter_complex_script", filterScriptPath,
            "-map", "[dub]", "-ar", "44100", "-ac", "2",
            outDubWav
        });

        await RunProcessAsync(_ffmpegPath, args.ToArray(), ct);
    }

    public async Task ExportFinalVideoAsync(
        string sourceVideo,
        string dubWav,
        string outMp4,
        double origVolume = 0.25,
        double dubVolume = 1.0,
        string? separatedBgmWav = null,
        PixelBox? blurBox = null,
        string? burnSubtitleAssPath = null,
        CancellationToken ct = default)
    {
        var hasOrigAudio = await HasAudioStreamAsync(sourceVideo, ct);
        var filters = new List<string>();
        var inputs = new List<string> { "-y", "-i", sourceVideo };

        bool hasBlur = blurBox != null && blurBox.Width >= 8 && blurBox.Height >= 8;
        bool hasHardSub = !string.IsNullOrWhiteSpace(burnSubtitleAssPath) && File.Exists(burnSubtitleAssPath);

        string videoMap = "0:v:0";

        if (hasBlur && hasHardSub)
        {
            var assEscaped = AssSubtitleGenerator.EscapePathForFfmpegFilter(burnSubtitleAssPath!);
            filters.Add(
                $"[0:v]split=2[vbase][vblursrc];" +
                $"[vblursrc]crop={blurBox!.Width}:{blurBox.Height}:{blurBox.X}:{blurBox.Y},boxblur=10:2[vblurred];" +
                $"[vbase][vblurred]overlay={blurBox.X}:{blurBox.Y}[vblurdone];" +
                $"[vblurdone]ass='{assEscaped}'[vout]");
            videoMap = "[vout]";
        }
        else if (hasBlur)
        {
            filters.Add(
                $"[0:v]split=2[vbase][vblursrc];" +
                $"[vblursrc]crop={blurBox!.Width}:{blurBox.Height}:{blurBox.X}:{blurBox.Y},boxblur=10:2[vblurred];" +
                $"[vbase][vblurred]overlay={blurBox.X}:{blurBox.Y}[vout]");
            videoMap = "[vout]";
        }
        else if (hasHardSub)
        {
            var assEscaped = AssSubtitleGenerator.EscapePathForFfmpegFilter(burnSubtitleAssPath!);
            filters.Add($"[0:v]ass='{assEscaped}'[vout]");
            videoMap = "[vout]";
        }

        if (!string.IsNullOrWhiteSpace(separatedBgmWav) && File.Exists(separatedBgmWav))
        {
            inputs.AddRange(new[] { "-i", separatedBgmWav, "-i", dubWav });
            filters.Add(
                $"[1:a]volume={Inv(origVolume, "0.00")}[bgm];" +
                $"[2:a]volume={Inv(dubVolume, "0.00")}[dub];" +
                "[bgm][dub]amix=inputs=2:duration=first:normalize=0[aout]");
        }
        else if (hasOrigAudio)
        {
            inputs.AddRange(new[] { "-i", dubWav });
            filters.Add(
                $"[1:a]volume={Inv(dubVolume, "0.00")},asplit=2[dub_sc][dub_mix];" +
                $"[0:a]volume={Inv(origVolume, "0.00")}[orig];" +
                "[orig][dub_sc]sidechaincompress=threshold=0.02:ratio=6:attack=40:release=250[ducked];" +
                "[ducked][dub_mix]amix=inputs=2:duration=first:normalize=0[aout]");
        }
        else
        {
            inputs.AddRange(new[] { "-i", dubWav });
            filters.Add($"[1:a]volume={Inv(dubVolume, "0.00")}[aout]");
        }

        inputs.AddRange(new[]
        {
            "-filter_complex", string.Join(";", filters),
            "-map", videoMap,
            "-map", "[aout]"
        });

        if (videoMap == "[vout]")
            inputs.AddRange(new[] { "-c:v", "libx264", "-preset", "fast", "-crf", "20", "-pix_fmt", "yuv420p" });
        else
            inputs.AddRange(new[] { "-c:v", "copy" });

        inputs.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", outMp4 });

        await RunProcessAsync(_ffmpegPath, inputs.ToArray(), ct);
    }

    public static async Task ExportSrtAsync(
        IEnumerable<SegmentItem> segments, string outSrtPath, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        int idx = 1;
        foreach (var seg in segments)
        {
            var text = string.IsNullOrWhiteSpace(seg.TranslatedText) ? seg.OriginalText : seg.TranslatedText;
            if (string.IsNullOrWhiteSpace(text)) continue;

            sb.AppendLine(idx.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine($"{FormatSrtTime(seg.Start)} --> {FormatSrtTime(seg.End)}");
            sb.AppendLine(text.Trim());
            sb.AppendLine();
            idx++;
        }

        await File.WriteAllTextAsync(outSrtPath, sb.ToString(), new UTF8Encoding(false), ct);
    }

    private static string FormatSrtTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2},{ts.Milliseconds:D3}";
    }

    public async Task<string> CreatePreviewProxyAsync(
        string sourceVideo, string workspaceDir, CancellationToken ct = default)
    {
        var proxyPath = Path.Combine(workspaceDir, "preview_wmp.mp4");
        if (File.Exists(proxyPath) && new FileInfo(proxyPath).Length > 10_000)
            return proxyPath;

        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", sourceVideo,
            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
            "-c:v", "libx264", "-profile:v", "baseline", "-level", "3.1",
            "-preset", "ultrafast", "-crf", "24",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-ar", "44100", "-ac", "2", "-b:a", "128k",
            "-movflags", "+faststart",
            proxyPath
        }, ct);

        return proxyPath;
    }
}
