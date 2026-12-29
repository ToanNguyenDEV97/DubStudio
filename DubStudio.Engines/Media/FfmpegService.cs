using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Media;

public record VideoMediaInfo(double Duration, int Width, int Height, double Fps);

public record PixelBox(int X, int Y, int Width, int Height);

public record CanvasRenderSpec(
    int CanvasWidth,
    int CanvasHeight,
    int ForegroundWidth,
    int ForegroundHeight,
    bool BlurFillEnabled,
    int BlurStrength,
    double BackgroundDim);

public record ResolvedVideoOverlay(
    string Type,
    int X,
    int Y,
    int Width,
    int Height,
    double StartSec,
    double EndSec,
    bool AlwaysActive,
    double Opacity,
    string FillColorHex,
    int BlurStrength,
    string? FullImagePath,
    bool FeatherEdges = false,
    IReadOnlyList<(double Start, double End)>? ActiveWindows = null);

public class FfmpegService
{
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegService(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _ffmpegPath = ResolveExecutablePath(ffmpegPath, "ffmpeg");
        string? probeHint = (string.IsNullOrWhiteSpace(ffprobePath) || string.Equals(ffprobePath.Trim(), "ffprobe", StringComparison.OrdinalIgnoreCase))
            ? _ffmpegPath
            : ffprobePath;
        _ffprobePath = ResolveExecutablePath(probeHint, "ffprobe");
    }

    public static string ResolveExecutablePath(string? configuredPath, string toolName = "ffmpeg")
    {
        var exeName = $"{toolName}.exe";

        // 1. Ưu tiên đường dẫn người dùng tự trỏ (hoặc tìm file cùng thư mục nếu truyền đường dẫn của ffmpeg.exe sang ffprobe)
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var trimmed = configuredPath.Trim();
            if (File.Exists(trimmed))
            {
                var fileName = Path.GetFileNameWithoutExtension(trimmed);
                if (string.Equals(fileName, toolName, StringComparison.OrdinalIgnoreCase))
                    return trimmed;

                var siblingDir = Path.GetDirectoryName(trimmed);
                if (!string.IsNullOrWhiteSpace(siblingDir))
                {
                    var siblingExe = Path.Combine(siblingDir, exeName);
                    if (File.Exists(siblingExe))
                        return siblingExe;
                }
            }
            else if (Directory.Exists(trimmed))
            {
                var dirExe = Path.Combine(trimmed, exeName);
                if (File.Exists(dirExe))
                    return dirExe;
            }
        }

        // 2. Tự động tìm bộ FFmpeg đóng gói kèm app (tools\ffmpeg\ hoặc FFmpeg\) hoặc trong AppData
        var searchPaths = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, "FFmpeg", exeName),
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
        if (string.IsNullOrWhiteSpace(configuredPath))
            return toolName;

        var trimmedFallback = configuredPath.Trim();
        return string.Equals(Path.GetFileNameWithoutExtension(trimmedFallback), toolName, StringComparison.OrdinalIgnoreCase)
            ? trimmedFallback
            : toolName;
    }

    private static string Inv(double val, string fmt = "0.000") =>
        val.ToString(fmt, CultureInfo.InvariantCulture);

    private static void KillProcessSafe(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Bỏ qua nếu tiến trình vừa tự thoát
        }
    }

    private static string FormatShortClock(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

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

        await using var killReg = ct.Register(() => KillProcessSafe(proc));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            KillProcessSafe(proc);
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Lỗi chạy {exe} (code {proc.ExitCode}):\n{stderr}");

        return stdout;
    }

    private async Task RunFfmpegWithProgressAsync(
        string[] baseArgs,
        double expectedDurationSec,
        IProgress<string>? progress,
        string stagePrefix,
        string? outputFileToCleanOnCancel,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // Chèn -progress pipe:1 -nostats ngay đầu để nhận luồng tiến độ chuẩn xác trên stdout
        psi.ArgumentList.Add("-progress");
        psi.ArgumentList.Add("pipe:1");
        psi.ArgumentList.Add("-nostats");
        foreach (var arg in baseArgs)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException(
                $"Không tìm thấy '{_ffmpegPath}'. Hãy cài FFmpeg hoặc cấu hình đường dẫn đầy đủ trong Cài đặt AI.");
        }

        await using var killReg = ct.Register(() => KillProcessSafe(proc));
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        double currentOutSec = 0.0;
        double currentSpeed = 0.0;
        var throttleSw = Stopwatch.StartNew();

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line == null)
                    break;

                int eqIdx = line.IndexOf('=');
                if (eqIdx <= 0) continue;

                var key = line[..eqIdx].Trim();
                var val = line[(eqIdx + 1)..].Trim();

                if (key.Equals("out_time", StringComparison.OrdinalIgnoreCase))
                {
                    if (TimeSpan.TryParse(val, CultureInfo.InvariantCulture, out var ts) && ts.TotalSeconds > 0)
                        currentOutSec = ts.TotalSeconds;
                }
                else if (key.Equals("out_time_us", StringComparison.OrdinalIgnoreCase) && currentOutSec <= 0.001)
                {
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us > 0)
                        currentOutSec = us / 1_000_000.0;
                }
                else if (key.Equals("speed", StringComparison.OrdinalIgnoreCase))
                {
                    var cleanSpd = val.TrimEnd('x', 'X').Trim();
                    if (double.TryParse(cleanSpd, NumberStyles.Float, CultureInfo.InvariantCulture, out double spd) && spd > 0.01)
                        currentSpeed = spd;
                }
                else if (key.Equals("progress", StringComparison.OrdinalIgnoreCase) && progress != null && expectedDurationSec > 0.1)
                {
                    bool isEnd = val.Equals("end", StringComparison.OrdinalIgnoreCase);
                    if (!isEnd && throttleSw.ElapsedMilliseconds < 200)
                        continue;

                    throttleSw.Restart();
                    double pct = isEnd
                        ? 100.0
                        : Math.Clamp(currentOutSec / expectedDurationSec * 100.0, 0.0, 99.4);

                    string curClock = FormatShortClock(Math.Min(currentOutSec, expectedDurationSec));
                    string totClock = FormatShortClock(expectedDurationSec);
                    string speedPart = currentSpeed > 0.05 ? $" · {currentSpeed:0.1}x" : string.Empty;
                    string etaPart = (!isEnd && currentSpeed > 0.05 && expectedDurationSec > currentOutSec)
                        ? $" · còn ~{FormatShortClock((expectedDurationSec - currentOutSec) / currentSpeed)}"
                        : string.Empty;

                    progress.Report($"{stagePrefix}: {pct:0}% ({curClock}/{totClock}{speedPart}{etaPart})");
                }
            }

            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            KillProcessSafe(proc);
            try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }
            if (!string.IsNullOrWhiteSpace(outputFileToCleanOnCancel))
            {
                try { if (File.Exists(outputFileToCleanOnCancel)) File.Delete(outputFileToCleanOnCancel); } catch { }
            }
            throw;
        }

        var stderr = await stderrTask;
        if (ct.IsCancellationRequested)
        {
            if (!string.IsNullOrWhiteSpace(outputFileToCleanOnCancel))
            {
                try { if (File.Exists(outputFileToCleanOnCancel)) File.Delete(outputFileToCleanOnCancel); } catch { }
            }
            throw new OperationCanceledException(ct);
        }

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Lỗi chạy {_ffmpegPath} (code {proc.ExitCode}):\n{stderr}");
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

    /// <summary>
    /// Chỉ trích xuất âm thanh 16 kHz Mono đúng theo danh sách VideoClips đã cắt gọt trên Timeline
    /// để Whisper và Phân vai nhân vật không tốn thời gian xử lý phần intro/outro đã bị cắt bỏ.
    /// </summary>
    public async Task ExtractEditedTimelineAudioForAsrAsync(
        string videoPath,
        IReadOnlyList<VideoClipItem> orderedClips,
        string outWav,
        CancellationToken ct = default)
    {
        if (orderedClips.Count == 0)
        {
            await ExtractAudioForAsrAsync(videoPath, outWav, ct);
            return;
        }

        var dir = Path.GetDirectoryName(outWav);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        if (!await HasAudioStreamAsync(videoPath, ct))
        {
            double totalDur = Math.Max(0.2, orderedClips.Sum(c => c.Duration));
            await RunProcessAsync(_ffmpegPath, new[]
            {
                "-y", "-f", "lavfi", "-i", $"anullsrc=r=16000:cl=mono:d={Inv(totalDur)}",
                "-acodec", "pcm_s16le", "-ar", "16000", "-ac", "1", outWav
            }, ct);
            return;
        }

        var filterParts = new List<string>();
        var concatInputs = new StringBuilder();

        for (int i = 0; i < orderedClips.Count; i++)
        {
            var c = orderedClips[i];
            double st = Math.Max(0, c.SourceStart);
            double en = Math.Max(st + 0.05, c.SourceEnd);
            double spd = Math.Clamp(c.Speed, 0.5, 4.0);

            string tempoChain = "";
            if (Math.Abs(spd - 1.0) > 0.015)
            {
                double rem = spd;
                while (rem > 2.0)
                {
                    tempoChain += ",atempo=2.0";
                    rem /= 2.0;
                }
                tempoChain += $",atempo={Inv(Math.Clamp(rem, 0.5, 2.0), "0.000")}";
            }

            string volChain = c.IsMuted ? ",volume=0" : "";
            filterParts.Add($"[0:a]atrim=start={Inv(st)}:end={Inv(en)},asetpts=PTS-STARTPTS{volChain}{tempoChain}[a{i}]");
            concatInputs.Append($"[a{i}]");
        }

        string fullFilter = orderedClips.Count == 1
            ? $"{filterParts[0]};[a0]aformat=sample_rates=16000:channel_layouts=mono[aout]"
            : $"{string.Join(";", filterParts)};{concatInputs}concat=n={orderedClips.Count}:v=0:a=1,aformat=sample_rates=16000:channel_layouts=mono[aout]";

        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", videoPath,
            "-filter_complex", fullFilter,
            "-map", "[aout]",
            "-acodec", "pcm_s16le", "-ar", "16000", "-ac", "1",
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
        // Ngưỡng cắt êm -52dB/-53dB giữ lại 30ms âm đầu & 65ms đuôi hơi thở tự nhiên, chống cụt chữ cuối ("ạ", "nhé", "ơi", "mạng"...)
        const string af =
            "silenceremove=start_periods=1:start_silence=0.03:start_threshold=-52dB," +
            "areverse," +
            "silenceremove=start_periods=1:start_silence=0.065:start_threshold=-53dB," +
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

    private readonly record struct WavPcmSlice(
        string FilePath,
        int Channels,
        long DataOffset,
        long StartFrame,
        int FrameCount,
        float Gain);

    public async Task BuildDubTrackAsync(
        IEnumerable<SegmentItem> segments,
        string workspaceDir,
        double totalDuration,
        string outDubWav,
        CancellationToken ct = default,
        IReadOnlyList<SoundEffectCueItem>? sfxCues = null)
    {
        static string ResolveSegFile(string ws, string path) =>
            Path.IsPathRooted(path) ? path : Path.Combine(ws, path);

        var validSegs = segments
            .Where(s => !string.IsNullOrWhiteSpace(s.AudioFile) &&
                        File.Exists(ResolveSegFile(workspaceDir, s.AudioFile!)))
            .ToList();

        var validSfx = sfxCues?
            .Where(x => !string.IsNullOrWhiteSpace(x.FilePath) &&
                        x.Volume > 0.01 &&
                        File.Exists(ResolveSegFile(workspaceDir, x.FilePath)))
            .ToList() ?? new List<SoundEffectCueItem>();

        // Cho phép xuất bản dựng video thuần khi người dùng chưa tạo giọng thuyết minh và không có SFX
        if (validSegs.Count == 0 && validSfx.Count == 0)
        {
            if (File.Exists(outDubWav))
                File.Delete(outDubWav);
            return;
        }

        var legacyScript = Path.Combine(workspaceDir, "build_dub_filter.txt");
        if (File.Exists(legacyScript))
            File.Delete(legacyScript);

        var outDir = Path.GetDirectoryName(outDubWav);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        const int OutSampleRate = 44100;
        const int OutChannels = 2;
        const int BytesPerFrame = OutChannels * 2;
        const int ChunkFrames = OutSampleRate * 60; // Trộn cuốn chiếu từng khung 60s (~21 MB RAM cố định)

        var tempConvertedFiles = new List<string>();
        try
        {
            var slices = new List<WavPcmSlice>(validSegs.Count + validSfx.Count);
            foreach (var seg in validSegs)
            {
                ct.ThrowIfCancellationRequested();
                var segPath = ResolveSegFile(workspaceDir, seg.AudioFile!);
                long startFrame = Math.Max(0L, (long)Math.Round(seg.Start * OutSampleRate));

                if (!TryInspectPcm16Wav(segPath, OutSampleRate, out int ch, out long dataOffset, out int frameCount))
                {
                    var normWav = Path.Combine(Path.GetTempPath(), $"dubstudio_seg_norm_{Guid.NewGuid():N}.wav");
                    tempConvertedFiles.Add(normWav);
                    await RunProcessAsync(_ffmpegPath, new[]
                    {
                        "-y", "-i", segPath,
                        "-vn", "-ar", "44100", "-ac", "2", "-c:a", "pcm_s16le",
                        normWav
                    }, ct);

                    if (!TryInspectPcm16Wav(normWav, OutSampleRate, out ch, out dataOffset, out frameCount))
                        continue;

                    segPath = normWav;
                }

                if (frameCount > 0)
                {
                    float normGain = ComputeBalancedSegmentGain(segPath, ch, dataOffset, frameCount);
                    slices.Add(new WavPcmSlice(segPath, ch, dataOffset, startFrame, frameCount, normGain));
                }
            }

            foreach (var sfx in validSfx)
            {
                ct.ThrowIfCancellationRequested();
                var sfxPath = ResolveSegFile(workspaceDir, sfx.FilePath);
                long startFrame = Math.Max(0L, (long)Math.Round(Math.Max(0, sfx.TimelineStart) * OutSampleRate));

                if (!TryInspectPcm16Wav(sfxPath, OutSampleRate, out int ch, out long dataOffset, out int frameCount))
                {
                    var normWav = Path.Combine(Path.GetTempPath(), $"dubstudio_sfx_norm_{Guid.NewGuid():N}.wav");
                    tempConvertedFiles.Add(normWav);
                    await RunProcessAsync(_ffmpegPath, new[]
                    {
                        "-y", "-i", sfxPath,
                        "-vn", "-ar", "44100", "-ac", "2", "-c:a", "pcm_s16le",
                        normWav
                    }, ct);

                    if (!TryInspectPcm16Wav(normWav, OutSampleRate, out ch, out dataOffset, out frameCount))
                        continue;

                    sfxPath = normWav;
                }

                if (frameCount > 0)
                {
                    float gain = (float)Math.Clamp(sfx.Volume, 0.05, 1.8);
                    slices.Add(new WavPcmSlice(sfxPath, ch, dataOffset, startFrame, frameCount, gain));
                }
            }

            if (slices.Count == 0)
            {
                if (File.Exists(outDubWav))
                    File.Delete(outDubWav);
                return;
            }

            long maxAllowedFrames = (int.MaxValue - 44) / BytesPerFrame;
            long totalFrames = Math.Clamp(
                (long)Math.Round(Math.Max(0.1, totalDuration) * OutSampleRate),
                1L,
                maxAllowedFrames);
            int totalDataBytes = (int)(totalFrames * BytesPerFrame);

            await using var outFs = new FileStream(outDubWav, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            WriteWavHeader(outFs, OutSampleRate, OutChannels, totalDataBytes);

            var mixAcc = new int[ChunkFrames * OutChannels];
            var outBuf = new byte[ChunkFrames * BytesPerFrame];
            var readBuf = new byte[65536];

            for (long chunkStart = 0; chunkStart < totalFrames; chunkStart += ChunkFrames)
            {
                ct.ThrowIfCancellationRequested();
                int curFrames = (int)Math.Min(ChunkFrames, totalFrames - chunkStart);
                long chunkEnd = chunkStart + curFrames;
                Array.Clear(mixAcc, 0, curFrames * OutChannels);

                foreach (var slice in slices)
                {
                    long segStart = slice.StartFrame;
                    long segEnd = segStart + slice.FrameCount;
                    if (segEnd <= chunkStart || segStart >= chunkEnd)
                        continue;

                    long overlapStart = Math.Max(chunkStart, segStart);
                    long overlapEnd = Math.Min(chunkEnd, segEnd);
                    int framesToMix = (int)(overlapEnd - overlapStart);
                    if (framesToMix <= 0) continue;

                    long srcFrameOffset = overlapStart - segStart;
                    int dstFrameOffset = (int)(overlapStart - chunkStart);
                    int srcBytesPerFrame = slice.Channels * 2;

                    using var segFs = new FileStream(slice.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    segFs.Seek(slice.DataOffset + srcFrameOffset * srcBytesPerFrame, SeekOrigin.Begin);

                    // Envelope micro-fade 12 ms (~529 mẫu ở 44.1kHz) khử tiếng click/pop ở ranh giới câu + chuẩn hóa biên độ
                    int fadeFrames = Math.Min(529, slice.FrameCount / 4);
                    long curSegFrame = srcFrameOffset;
                    int framesRemaining = framesToMix;
                    int dstIdx = dstFrameOffset * OutChannels;
                    while (framesRemaining > 0)
                    {
                        int maxFramesInBuf = readBuf.Length / srcBytesPerFrame;
                        int batchFrames = Math.Min(framesRemaining, maxFramesInBuf);
                        int bytesRead = ReadUpTo(segFs, readBuf, batchFrames * srcBytesPerFrame);
                        int actualFrames = bytesRead / srcBytesPerFrame;
                        if (actualFrames <= 0) break;

                        if (slice.Channels == 2)
                        {
                            for (int f = 0; f < actualFrames; f++, curSegFrame++)
                            {
                                float env = slice.Gain;
                                if (fadeFrames > 1)
                                {
                                    if (curSegFrame < fadeFrames)
                                        env *= (float)(curSegFrame + 1) / fadeFrames;
                                    else if (curSegFrame >= slice.FrameCount - fadeFrames)
                                        env *= (float)(slice.FrameCount - curSegFrame) / fadeFrames;
                                }

                                int b = f * 4;
                                short sL = (short)(readBuf[b] | (readBuf[b + 1] << 8));
                                short sR = (short)(readBuf[b + 2] | (readBuf[b + 3] << 8));
                                mixAcc[dstIdx++] += (int)Math.Round(sL * env);
                                mixAcc[dstIdx++] += (int)Math.Round(sR * env);
                            }
                        }
                        else
                        {
                            for (int f = 0; f < actualFrames; f++, curSegFrame++)
                            {
                                float env = slice.Gain;
                                if (fadeFrames > 1)
                                {
                                    if (curSegFrame < fadeFrames)
                                        env *= (float)(curSegFrame + 1) / fadeFrames;
                                    else if (curSegFrame >= slice.FrameCount - fadeFrames)
                                        env *= (float)(slice.FrameCount - curSegFrame) / fadeFrames;
                                }

                                int b = f * 2;
                                short sMono = (short)(readBuf[b] | (readBuf[b + 1] << 8));
                                int scaled = (int)Math.Round(sMono * env);
                                mixAcc[dstIdx++] += scaled;
                                mixAcc[dstIdx++] += scaled;
                            }
                        }

                        framesRemaining -= actualFrames;
                    }
                }

                int totalSamples = curFrames * OutChannels;
                for (int i = 0; i < totalSamples; i++)
                {
                    int val = mixAcc[i];
                    // Limiter mềm bảo vệ đỉnh sóng nếu 2 câu sát nhau giao thoa
                    if (val > 28500)
                        val = 28500 + (int)Math.Round((val - 28500) * 0.25);
                    else if (val < -28500)
                        val = -28500 + (int)Math.Round((val + 28500) * 0.25);

                    int clamped = Math.Clamp(val, short.MinValue + 1, short.MaxValue);
                    int b = i * 2;
                    outBuf[b] = (byte)(clamped & 0xFF);
                    outBuf[b + 1] = (byte)((clamped >> 8) & 0xFF);
                }

                await outFs.WriteAsync(outBuf.AsMemory(0, curFrames * BytesPerFrame), ct);
            }
        }
        finally
        {
            foreach (var tmp in tempConvertedFiles)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private static float ComputeBalancedSegmentGain(string wavPath, int channels, long dataOffset, int frameCount)
    {
        try
        {
            using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Seek(dataOffset, SeekOrigin.Begin);

            int bytesPerFrame = channels * 2;
            long totalBytes = (long)frameCount * bytesPerFrame;
            var buf = new byte[Math.Min(65536L, Math.Max(2048L, totalBytes))];

            int maxPeak = 0;
            double sumSq = 0.0;
            long activeCount = 0;
            long remaining = totalBytes;

            while (remaining >= 2)
            {
                int toRead = (int)Math.Min(remaining, buf.Length);
                toRead -= toRead % 2;
                int read = fs.Read(buf, 0, toRead);
                if (read < 2) break;

                for (int i = 0; i + 1 < read; i += 2)
                {
                    short s = (short)(buf[i] | (buf[i + 1] << 8));
                    int abs = s == short.MinValue ? 32767 : Math.Abs(s);
                    if (abs > maxPeak) maxPeak = abs;
                    if (abs >= 140)
                    {
                        sumSq += (double)abs * abs;
                        activeCount++;
                    }
                }
                remaining -= read;
            }

            if (maxPeak < 60 || activeCount < 32)
                return 1.0f;

            double activeRms = Math.Sqrt(sumSq / activeCount);
            // Mục tiêu RMS thoại cân bằng ~ -17 dBFS (~4600), giới hạn đỉnh <= -1.4 dBFS (~27800)
            double gain = Math.Clamp(4600.0 / Math.Max(120.0, activeRms), 0.65, 2.15);
            if (maxPeak * gain > 27800.0)
                gain = 27800.0 / maxPeak;

            return (float)Math.Clamp(gain, 0.40, 2.15);
        }
        catch
        {
            return 1.0f;
        }
    }

    private static bool TryInspectPcm16Wav(
        string wavPath,
        int expectedSampleRate,
        out int channels,
        out long dataOffset,
        out int frameCount)
    {
        channels = 0;
        dataOffset = 0;
        frameCount = 0;

        try
        {
            using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 44) return false;

            using var br = new BinaryReader(fs);
            var riff = Encoding.ASCII.GetString(br.ReadBytes(4));
            _ = br.ReadInt32();
            var wave = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (riff != "RIFF" || wave != "WAVE") return false;

            short audioFormat = 0;
            short bitsPerSample = 0;
            int sampleRate = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                var chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                int chunkSize = br.ReadInt32();
                if (chunkSize < 0) return false;

                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16 || fs.Position + chunkSize > fs.Length) return false;
                    long nextPos = fs.Position + chunkSize + (chunkSize & 1);
                    audioFormat = br.ReadInt16();
                    channels = br.ReadInt16();
                    sampleRate = br.ReadInt32();
                    _ = br.ReadInt32(); // byteRate
                    _ = br.ReadInt16(); // blockAlign
                    bitsPerSample = br.ReadInt16();
                    fs.Position = Math.Min(nextPos, fs.Length);
                }
                else if (chunkId == "data")
                {
                    if (audioFormat != 1 ||
                        bitsPerSample != 16 ||
                        sampleRate != expectedSampleRate ||
                        channels is not (1 or 2))
                    {
                        return false;
                    }

                    dataOffset = fs.Position;
                    int availBytes = (int)Math.Min((long)chunkSize, fs.Length - fs.Position);
                    frameCount = availBytes / (channels * 2);
                    return frameCount > 0;
                }
                else
                {
                    long skip = (long)chunkSize + (chunkSize & 1);
                    if (fs.Position + skip > fs.Length) break;
                    fs.Position += skip;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static void WriteWavHeader(Stream stream, int sampleRate, int channels, int dataBytes)
    {
        using var bw = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        int blockAlign = channels * 2;
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign);
        bw.Write((short)blockAlign);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
    }

    private static int ReadUpTo(Stream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, total, count - total);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    private static string NormalizeHexColorForFfmpeg(string? rawHex)
    {
        if (string.IsNullOrWhiteSpace(rawHex))
            return "0x101014";

        var clean = rawHex.Trim().TrimStart('#');
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            clean = clean[2..];

        if (clean.Length == 8)
            clean = clean[2..]; // ARGB -> RGB

        if (clean.Length != 6 || !clean.All(Uri.IsHexDigit))
            return "0x101014";

        return $"0x{clean.ToUpperInvariant()}";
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
        CancellationToken ct = default,
        IEnumerable<VideoClipItem>? videoClips = null,
        ExportOptions? exportOptions = null,
        PixelBox? cropBox = null,
        CanvasRenderSpec? canvasSpec = null,
        IReadOnlyList<ResolvedVideoOverlay>? overlays = null,
        VideoColorConfig? colorGrade = null,
        IProgress<string>? progress = null,
        double expectedTotalDurationSec = 0,
        string? customBgmPath = null,
        double customBgmVolume = 0.18,
        bool customBgmAutoDuck = true,
        IReadOnlyList<(double Start, double End)>? dialogueDuckWindows = null)
    {
        var opts = exportOptions ?? new ExportOptions();
        var hasOrigAudio = await HasAudioStreamAsync(sourceVideo, ct);
        var sourceDuration = await GetMediaDurationAsync(sourceVideo, ct);
        var orderedClips = videoClips?
            .Where(c => c.SourceEnd > c.SourceStart + 0.02)
            .OrderBy(c => c.TimelineStart)
            .ThenBy(c => c.Id)
            .ToList();

        bool useClipEdits = false;
        if (orderedClips is { Count: > 0 })
        {
            if (orderedClips.Count > 1)
            {
                useClipEdits = true;
            }
            else
            {
                var single = orderedClips[0];
                useClipEdits = single.SourceStart > 0.02
                    || (sourceDuration > 0 && Math.Abs(single.SourceEnd - sourceDuration) > 0.05)
                    || Math.Abs(single.Speed - 1.0) > 0.005
                    || single.IsFlippedH
                    || single.IsMuted
                    || Math.Abs(single.Volume - 1.0) > 0.01
                    || single.FadeInSec > 0.02
                    || single.FadeOutSec > 0.02;
            }
        }

        double effectiveExpectedDur = expectedTotalDurationSec > 0.1
            ? expectedTotalDurationSec
            : (useClipEdits && orderedClips != null
                ? orderedClips.Sum(c => c.Duration)
                : sourceDuration);

        // Hỗ trợ giữ nguyên nhạc nền tách ONNX (Kim_Vocal_2) kể cả khi video đã cắt ghép / đổi tốc độ Clip trên Timeline!
        bool useSeparatedBgm = !string.IsNullOrWhiteSpace(separatedBgmWav) && File.Exists(separatedBgmWav);
        bool hasDub = !string.IsNullOrWhiteSpace(dubWav) && File.Exists(dubWav);
        bool hasCustomBgm = !string.IsNullOrWhiteSpace(customBgmPath) && File.Exists(customBgmPath) && customBgmVolume > 0.004;
        bool hasOverlaysList = overlays is { Count: > 0 };
        bool hasLegacyBlur = !hasOverlaysList && blurBox != null && blurBox.Width >= 8 && blurBox.Height >= 8;
        bool hasCrop = cropBox != null && cropBox.Width >= 32 && cropBox.Height >= 32;
        bool hasColor = colorGrade != null && colorGrade.HasEffectiveColorGrade;
        bool hasCanvas = canvasSpec != null && canvasSpec.CanvasWidth >= 32 && canvasSpec.CanvasHeight >= 32;
        bool hasHardSub = !string.IsNullOrWhiteSpace(burnSubtitleAssPath) && File.Exists(burnSubtitleAssPath);
        bool hasResize = opts.TargetResolution > 0;
        bool hasCustomFps = opts.TargetFps > 0;

        var filters = new List<string>();
        var inputs = new List<string> { "-y", "-i", sourceVideo };
        int nextInputIdx = 1;

        int bgmInputIdx = -1;
        if (useSeparatedBgm)
        {
            bgmInputIdx = nextInputIdx++;
            inputs.AddRange(new[] { "-i", separatedBgmWav! });
        }

        int dubInputIdx = -1;
        if (hasDub)
        {
            dubInputIdx = nextInputIdx++;
            inputs.AddRange(new[] { "-i", dubWav });
        }

        int customBgmInputIdx = -1;
        if (hasCustomBgm)
        {
            customBgmInputIdx = nextInputIdx++;
            inputs.AddRange(new[] { "-stream_loop", "-1", "-i", customBgmPath! });
        }

        // Nạp trước các tệp hình ảnh PNG/JPG của lớp phủ Image
        var imageInputMap = new Dictionary<int, int>();
        if (hasOverlaysList && overlays != null)
        {
            for (int i = 0; i < overlays.Count; i++)
            {
                var ov = overlays[i];
                if (string.Equals(ov.Type, "Image", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(ov.FullImagePath) &&
                    File.Exists(ov.FullImagePath))
                {
                    imageInputMap[i] = nextInputIdx++;
                    inputs.AddRange(new[] { "-i", ov.FullImagePath! });
                }
            }
        }

        // 1. Luồng Video (và Audio gốc hoặc Nhạc nền ONNX đã tách) sau khi cắt ghép đa đoạn VideoClips
        string vCurrent = "[0:v]";
        bool hasBaseAudioToEdit = useSeparatedBgm || hasOrigAudio;
        string baseAudioTag = useSeparatedBgm ? $"[{bgmInputIdx}:a]" : "[0:a]";
        string aOrigLabel = baseAudioTag;

        if (useClipEdits && orderedClips != null)
        {
            AppendVideoClipsFilters(filters, orderedClips, hasBaseAudioToEdit, baseAudioTag);
            vCurrent = "[v_edited]";
            if (hasBaseAudioToEdit)
                aOrigLabel = "[a_edited]";
        }

        // 2. Cắt khung hình (Crop) trước
        if (hasCrop)
        {
            int cw = Math.Max(2, (cropBox!.Width / 2) * 2);
            int ch = Math.Max(2, (cropBox.Height / 2) * 2);
            int cx = Math.Max(0, (cropBox.X / 2) * 2);
            int cy = Math.Max(0, (cropBox.Y / 2) * 2);
            filters.Add($"{vCurrent}crop={cw}:{ch}:{cx}:{cy},setsar=1[vcropped]");
            vCurrent = "[vcropped]";
        }

        // 2a. Chỉnh màu & Ánh sáng (áp trước Nền mờ lấp đầy để cả khung chính và nền mờ cùng đồng điệu tông màu, nhưng không làm đổi màu Logo / Phụ đề)
        if (hasColor && colorGrade != null)
        {
            var colorChain = new List<string>();
            bool needEq =
                Math.Abs(colorGrade.Brightness) > 0.004 ||
                Math.Abs(colorGrade.Contrast - 1.0) > 0.008 ||
                Math.Abs(colorGrade.Saturation - 1.0) > 0.008 ||
                Math.Abs(colorGrade.Gamma - 1.0) > 0.008;

            if (needEq)
            {
                double b = Math.Clamp(colorGrade.Brightness, -0.5, 0.5);
                double c = Math.Clamp(colorGrade.Contrast, 0.2, 2.5);
                double s = Math.Clamp(colorGrade.Saturation, 0.0, 3.0);
                double g = Math.Clamp(colorGrade.Gamma, 0.3, 3.0);
                colorChain.Add($"eq=brightness={Inv(b, "0.###")}:contrast={Inv(c, "0.###")}:saturation={Inv(s, "0.###")}:gamma={Inv(g, "0.###")}");
            }

            if (Math.Abs(colorGrade.Warmth) > 0.008)
            {
                double w = Math.Clamp(colorGrade.Warmth, -0.5, 0.5);
                colorChain.Add(
                    $"colorbalance=rm={Inv(w * 0.45, "0.###")}:gm={Inv(w * 0.10, "0.###")}:bm={Inv(-w * 0.45, "0.###")}:" +
                    $"rh={Inv(w * 0.28, "0.###")}:bh={Inv(-w * 0.28, "0.###")}");
            }

            if (colorChain.Count > 0)
            {
                filters.Add($"{vCurrent}{string.Join(",", colorChain)},format=yuv420p[vcolor]");
                vCurrent = "[vcolor]";
            }
        }

        // 2b. Tỉ lệ khung nền & Làm mờ vùng xung quanh để lấp đầy khung hình (CapCut Canvas Blur Fill)
        if (hasCanvas && canvasSpec != null)
        {
            int outW = Math.Max(32, (canvasSpec.CanvasWidth / 2) * 2);
            int outH = Math.Max(32, (canvasSpec.CanvasHeight / 2) * 2);
            int fgW = Math.Max(16, (canvasSpec.ForegroundWidth / 2) * 2);
            int fgH = Math.Max(16, (canvasSpec.ForegroundHeight / 2) * 2);

            if (canvasSpec.BlurFillEnabled)
            {
                // Thu nhỏ 1/4 trước khi gblur rồi phóng mượt trở lại -> tốc độ xuất nhanh gấp ~16 lần & độ mịn chuẩn CapCut
                int bgSmallW = Math.Max(64, ((outW / 4) / 2) * 2);
                int bgSmallH = Math.Max(64, ((outH / 4) / 2) * 2);
                double sigma = Math.Clamp(canvasSpec.BlurStrength * 0.38, 2.5, 24.0);
                double dim = Math.Clamp(canvasSpec.BackgroundDim, 0.0, 0.65);
                string dimPart = dim > 0.005 ? $",eq=brightness=-{Inv(dim, "0.00")}" : "";

                filters.Add(
                    $"{vCurrent}split=2[v_cbg0][v_cfg0];" +
                    $"[v_cbg0]scale={bgSmallW}:{bgSmallH}:force_original_aspect_ratio=increase,crop={bgSmallW}:{bgSmallH}," +
                    $"gblur=sigma={Inv(sigma, "0.00")}{dimPart},scale={outW}:{outH}:flags=bicubic[v_cbg];" +
                    $"[v_cfg0]scale={fgW}:{fgH}:flags=lanczos[v_cfg];" +
                    "[v_cbg][v_cfg]overlay=(W-w)/2:(H-h)/2,format=yuv420p,setsar=1[vcanvas]");
                vCurrent = "[vcanvas]";
            }
            else
            {
                int clampedFgW = Math.Min(outW, fgW);
                int clampedFgH = Math.Min(outH, fgH);
                filters.Add(
                    $"{vCurrent}scale={clampedFgW}:{clampedFgH}:flags=lanczos," +
                    $"pad={outW}:{outH}:(ow-iw)/2:(oh-ih)/2:black,format=yuv420p,setsar=1[vcanvas]");
                vCurrent = "[vcanvas]";
            }
        }

        // 2c. Đa lớp phủ theo thời gian trên Track 2 (Mosaic Blur / Khối màu SolidBox / Ảnh & Logo PNG)
        if (hasOverlaysList && overlays != null)
        {
            for (int i = 0; i < overlays.Count; i++)
            {
                var ov = overlays[i];
                if (ov.Width < 8 || ov.Height < 8) continue;

                string enableExpr;
                if (ov.ActiveWindows is { Count: > 0 })
                {
                    var terms = ov.ActiveWindows.Select(w =>
                        $"between(t,{Inv(Math.Max(0, w.Start))},{Inv(Math.Max(w.Start + 0.05, w.End))})");
                    enableExpr = $":enable='{string.Join("+", terms)}'";
                }
                else
                {
                    enableExpr = ov.AlwaysActive
                        ? ""
                        : $":enable='between(t,{Inv(Math.Max(0, ov.StartSec))},{Inv(Math.Max(ov.StartSec + 0.05, ov.EndSec))})'";
                }
                double op = Math.Clamp(ov.Opacity, 0.05, 1.0);

                if (string.Equals(ov.Type, "Image", StringComparison.OrdinalIgnoreCase))
                {
                    if (!imageInputMap.TryGetValue(i, out int imgIdx)) continue;
                    string alphaFilter = op < 0.99 ? $",colorchannelmixer=aa={Inv(op, "0.00")}" : "";
                    filters.Add(
                        $"[{imgIdx}:v]scale={ov.Width}:{ov.Height}:flags=lanczos,format=rgba{alphaFilter}[vov_img{i}];" +
                        $"{vCurrent}[vov_img{i}]overlay={ov.X}:{ov.Y}:eof_action=repeat{enableExpr},format=yuv420p[vov_out{i}]");
                    vCurrent = $"[vov_out{i}]";
                }
                else if (string.Equals(ov.Type, "SolidBox", StringComparison.OrdinalIgnoreCase))
                {
                    string hex0x = NormalizeHexColorForFfmpeg(ov.FillColorHex);
                    filters.Add(
                        $"{vCurrent}drawbox=x={ov.X}:y={ov.Y}:w={ov.Width}:h={ov.Height}:" +
                        $"color={hex0x}@{Inv(op, "0.00")}:t=fill{enableExpr}[vov_out{i}]");
                    vCurrent = $"[vov_out{i}]";
                }
                else
                {
                    // Mosaic / Gaussian Blur an toàn trên mọi kích thước hộp (hỗ trợ viền mờ mềm FeatherEdges không để lại vệt vuông)
                    double sigma = Math.Clamp(ov.BlurStrength * 0.95, 2.5, 36.0);
                    if (ov.FeatherEdges && ov.Width >= 24 && ov.Height >= 16)
                    {
                        int fx = Math.Clamp(ov.Width / 9, 5, 26);
                        int fy = Math.Clamp(ov.Height / 4, 4, 20);
                        string maxAlpha = Inv(op * 255.0, "0.0");
                        filters.Add(
                            $"{vCurrent}split=2[vov_base{i}][vov_src{i}];" +
                            $"[vov_src{i}]crop={ov.Width}:{ov.Height}:{ov.X}:{ov.Y},gblur=sigma={Inv(sigma, "0.00")}," +
                            $"format=rgba,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':" +
                            $"a='{maxAlpha}*min(1,min(min(X,W-X)/{fx}.0,min(Y,H-Y)/{fy}.0))'[vov_blur{i}];" +
                            $"[vov_base{i}][vov_blur{i}]overlay={ov.X}:{ov.Y}{enableExpr},format=yuv420p[vov_out{i}]");
                    }
                    else
                    {
                        string alphaPart = op < 0.985 ? $",format=rgba,colorchannelmixer=aa={Inv(op, "0.00")}" : "";
                        filters.Add(
                            $"{vCurrent}split=2[vov_base{i}][vov_src{i}];" +
                            $"[vov_src{i}]crop={ov.Width}:{ov.Height}:{ov.X}:{ov.Y},gblur=sigma={Inv(sigma, "0.00")}{alphaPart}[vov_blur{i}];" +
                            $"[vov_base{i}][vov_blur{i}]overlay={ov.X}:{ov.Y}{enableExpr},format=yuv420p[vov_out{i}]");
                    }
                    vCurrent = $"[vov_out{i}]";
                }
            }
        }
        else if (hasLegacyBlur)
        {
            double sigma = Math.Clamp(Math.Min(blurBox!.Width, blurBox.Height) * 0.22, 3.0, 22.0);
            filters.Add(
                $"{vCurrent}split=2[vbase][vblursrc];" +
                $"[vblursrc]crop={blurBox.Width}:{blurBox.Height}:{blurBox.X}:{blurBox.Y},gblur=sigma={Inv(sigma, "0.00")}[vblurred];" +
                $"[vbase][vblurred]overlay={blurBox.X}:{blurBox.Y},format=yuv420p[vblurdone]");
            vCurrent = "[vblurdone]";
        }

        // 3. Đổi độ phân giải (tính theo cạnh ngắn để giữ đúng cả 16:9 ngang & 9:16 dọc)
        if (hasResize)
        {
            int s = opts.TargetResolution;
            filters.Add(
                $"{vCurrent}scale='if(gt(ih,iw),{s},-2)':'if(gt(ih,iw),-2,{s})':flags=lanczos," +
                "scale=trunc(iw/2)*2:trunc(ih/2)*2[vscaled]");
            vCurrent = "[vscaled]";
        }

        // 4. Đóng phụ đề cứng .ass (áp sau khi scale để chữ sắc nét nhất)
        if (hasHardSub)
        {
            var assEscaped = AssSubtitleGenerator.EscapePathForFfmpegFilter(burnSubtitleAssPath!);
            filters.Add($"{vCurrent}ass='{assEscaped}'[vsubdone]");
            vCurrent = "[vsubdone]";
        }

        // 5. Ép tốc độ khung hình FPS nếu người dùng chọn
        if (hasCustomFps)
        {
            filters.Add($"{vCurrent}fps={opts.TargetFps}[vfpsdone]");
            vCurrent = "[vfpsdone]";
        }

        string videoMap = vCurrent == "[0:v]" ? "0:v:0" : vCurrent;

        // 6. Trộn luồng âm thanh (aOrigLabel đã bao hàm cả nhạc nền ONNX cắt theo Clip hoặc tiếng gốc cắt theo Clip + Custom BGM ngoài)
        string? audioMap = null;
        string dubSourceTag = hasDub ? $"[{dubInputIdx}:a]" : string.Empty;
        string? dubForCustomDuckTag = null;

        if (hasDub && hasCustomBgm && customBgmAutoDuck)
        {
            filters.Add($"[{dubInputIdx}:a]asplit=2[dub_main_in][dub_cbgm_sc]");
            dubSourceTag = "[dub_main_in]";
            dubForCustomDuckTag = "[dub_cbgm_sc]";
        }

        string baseMixOutLabel = hasCustomBgm ? "[amix_pre]" : "[aout]";
        if (useSeparatedBgm && hasDub)
        {
            filters.Add(
                $"{aOrigLabel}volume={Inv(origVolume, "0.00")}[bgm];" +
                $"{dubSourceTag}volume={Inv(dubVolume, "0.00")}[dub];" +
                $"[bgm][dub]amix=inputs=2:duration=first:normalize=0{baseMixOutLabel}");
            audioMap = baseMixOutLabel;
        }
        else if (useSeparatedBgm)
        {
            filters.Add($"{aOrigLabel}volume={Inv(origVolume, "0.00")}{baseMixOutLabel}");
            audioMap = baseMixOutLabel;
        }
        else if (hasOrigAudio && hasDub)
        {
            filters.Add(
                $"{dubSourceTag}volume={Inv(dubVolume, "0.00")},asplit=2[dub_sc][dub_mix];" +
                $"{aOrigLabel}volume={Inv(origVolume, "0.00")}[orig]");

            string origForSidechain = "[orig]";
            if (dialogueDuckWindows is { Count: > 0 })
            {
                var terms = dialogueDuckWindows.Select(w =>
                    $"between(t,{Inv(Math.Max(0, w.Start))},{Inv(Math.Max(w.Start + 0.05, w.End))})");
                filters.Add($"[orig]volume=volume=0.22:enable='{string.Join("+", terms)}'[orig_slot_duck]");
                origForSidechain = "[orig_slot_duck]";
            }

            filters.Add(
                $"{origForSidechain}[dub_sc]sidechaincompress=threshold=0.02:ratio=6:attack=35:release=550[ducked];" +
                $"[ducked][dub_mix]amix=inputs=2:duration=first:normalize=0{baseMixOutLabel}");
            audioMap = baseMixOutLabel;
        }

        else if (hasOrigAudio)
        {
            filters.Add($"{aOrigLabel}volume={Inv(origVolume, "0.00")}{baseMixOutLabel}");
            audioMap = baseMixOutLabel;
        }
        else if (hasDub)
        {
            filters.Add($"{dubSourceTag}volume={Inv(dubVolume, "0.00")}{baseMixOutLabel}");
            audioMap = baseMixOutLabel;
        }

        if (hasCustomBgm)
        {
            double bgmTrimDur = Math.Max(0.2, effectiveExpectedDur);
            filters.Add(
                $"[{customBgmInputIdx}:a]atrim=0:{Inv(bgmTrimDur)},asetpts=PTS-STARTPTS," +
                $"volume={Inv(customBgmVolume, "0.00")},aformat=sample_rates=44100:channel_layouts=stereo[cbgm_raw]");

            string cbgmFinal = "[cbgm_raw]";
            if (dubForCustomDuckTag != null)
            {
                filters.Add(
                    $"{dubForCustomDuckTag}volume={Inv(Math.Max(0.5, dubVolume), "0.00")}[dub_cbgm_key];" +
                    "[cbgm_raw][dub_cbgm_key]sidechaincompress=threshold=0.022:ratio=3.8:attack=55:release=380[cbgm_duck]");
                cbgmFinal = "[cbgm_duck]";
            }

            if (audioMap != null)
            {
                filters.Add($"{audioMap}{cbgmFinal}amix=inputs=2:duration=first:normalize=0[aout]");
                audioMap = "[aout]";
            }
            else
            {
                filters.Add($"{cbgmFinal}anull[aout]");
                audioMap = "[aout]";
            }
        }

        // Ghi script bộ lọc ra thư mục Temp (tránh để sót file rác cạnh video xuất) & tự dự phòng cho FFmpeg < 7.1
        string? filterScriptPath = null;
        int filterFlagIdx = -1;
        if (filters.Count > 0)
        {
            filterScriptPath = Path.Combine(Path.GetTempPath(), $"dubstudio_export_filter_{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(filterScriptPath, string.Join(";\n", filters), new UTF8Encoding(false), ct);
            filterFlagIdx = inputs.Count;
            inputs.AddRange(new[] { "-/filter_complex", filterScriptPath });
        }

        inputs.AddRange(new[] { "-map", videoMap });
        if (audioMap != null)
            inputs.AddRange(new[] { "-map", audioMap });

        // Chỉ stream copy khi không dùng bộ lọc nào và không truyền ExportOptions tùy chỉnh
        bool needReencode = videoMap != "0:v:0" || exportOptions != null;
        if (needReencode)
            AppendVideoCodecArgs(inputs, opts);
        else
            inputs.AddRange(new[] { "-c:v", "copy" });

        if (audioMap != null)
        {
            int bitrate = Math.Clamp(opts.AudioBitrateKbps, 96, 320);
            int sampleRate = opts.AudioSampleRate is 48000 ? 48000 : 44100;
            inputs.AddRange(new[] { "-c:a", "aac", "-b:a", $"{bitrate}k", "-ar", sampleRate.ToString(CultureInfo.InvariantCulture) });
        }

        var ext = Path.GetExtension(outMp4).ToLowerInvariant();
        if (ext is ".mp4" or ".mov")
            inputs.AddRange(new[] { "-movflags", "+faststart" });

        var outDir = Path.GetDirectoryName(outMp4);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        inputs.Add(outMp4);

        try
        {
            await RunFfmpegWithProgressAsync(
                inputs.ToArray(),
                effectiveExpectedDur,
                progress,
                "Đang xuất video",
                outMp4,
                ct);
        }
        catch (InvalidOperationException ex) when (
            filterFlagIdx >= 0 &&
            (ex.Message.Contains("/filter_complex", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("Unrecognized option", StringComparison.OrdinalIgnoreCase)))
        {
            inputs[filterFlagIdx] = "-filter_complex_script";
            await RunFfmpegWithProgressAsync(
                inputs.ToArray(),
                effectiveExpectedDur,
                progress,
                "Đang xuất video",
                outMp4,
                ct);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(filterScriptPath))
            {
                try { if (File.Exists(filterScriptPath)) File.Delete(filterScriptPath); } catch { }
            }
        }
    }

    private static void AppendVideoCodecArgs(List<string> args, ExportOptions opts)
    {
        int crf = Math.Clamp(opts.CrfQuality, 14, 32);
        string preset = string.IsNullOrWhiteSpace(opts.EncodePreset) ? "fast" : opts.EncodePreset;
        string codec = string.IsNullOrWhiteSpace(opts.VideoCodec) ? "libx264" : opts.VideoCodec;

        switch (codec)
        {
            case "libx265":
                args.AddRange(new[] { "-c:v", "libx265", "-preset", preset, "-crf", (crf + 4).ToString(CultureInfo.InvariantCulture), "-tag:v", "hvc1", "-pix_fmt", "yuv420p" });
                break;
            case "h264_nvenc":
                string nvPreset = preset switch { "ultrafast" => "p1", "slow" => "p6", "medium" => "p5", _ => "p4" };
                args.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", nvPreset, "-rc", "vbr", "-cq", crf.ToString(CultureInfo.InvariantCulture), "-b:v", "0", "-pix_fmt", "yuv420p" });
                break;
            case "h264_qsv":
                args.AddRange(new[] { "-c:v", "h264_qsv", "-preset", preset == "ultrafast" ? "veryfast" : preset, "-global_quality", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p" });
                break;
            case "h264_amf":
                string amfQuality = preset switch { "ultrafast" => "speed", "slow" => "quality", _ => "balanced" };
                args.AddRange(new[] { "-c:v", "h264_amf", "-quality", amfQuality, "-rc", "cqp", "-qp_i", crf.ToString(CultureInfo.InvariantCulture), "-qp_p", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p" });
                break;
            default:
                args.AddRange(new[] { "-c:v", "libx264", "-preset", preset, "-crf", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p" });
                break;
        }
    }
    private static void AppendVideoClipsFilters(
        List<string> filters,
        List<VideoClipItem> clips,
        bool hasOrigAudio,
        string audioSourceTag = "[0:a]")
    {
        int n = clips.Count;
        if (n > 1)
        {
            filters.Add($"[0:v]split={n}{string.Concat(Enumerable.Range(0, n).Select(i => $"[vsrc{i}]"))}");
            if (hasOrigAudio)
                filters.Add($"{audioSourceTag}asplit={n}{string.Concat(Enumerable.Range(0, n).Select(i => $"[asrc{i}]"))}");
        }

        var concatInputs = new StringBuilder();

        for (int i = 0; i < n; i++)
        {
            var clip = clips[i];
            string vIn = n > 1 ? $"[vsrc{i}]" : "[0:v]";
            string aIn = n > 1 ? $"[asrc{i}]" : audioSourceTag;

            double srcStart = Math.Max(0, clip.SourceStart);
            double srcEnd = Math.Max(srcStart + 0.05, clip.SourceEnd);
            double speed = Math.Clamp(clip.Speed, 0.25, 4.0);
            double clipDur = Math.Max(0.1, (srcEnd - srcStart) / speed);
            double fadeIn = Math.Clamp(clip.FadeInSec, 0, clipDur * 0.5);
            double fadeOut = Math.Clamp(clip.FadeOutSec, 0, clipDur * 0.5);

            string sStart = Inv(srcStart);
            string sEnd = Inv(srcEnd);

            var vf = new StringBuilder($"{vIn}trim=start={sStart}:end={sEnd},setpts=PTS-STARTPTS");
            if (Math.Abs(speed - 1.0) > 0.001)
                vf.Append($",setpts={Inv(1.0 / speed, "0.#####")}*PTS");
            if (clip.IsFlippedH)
                vf.Append(",hflip");
            if (fadeIn > 0.02)
                vf.Append($",fade=t=in:st=0:d={Inv(fadeIn, "0.00")}");
            if (fadeOut > 0.02)
                vf.Append($",fade=t=out:st={Inv(Math.Max(0, clipDur - fadeOut), "0.00")}:d={Inv(fadeOut, "0.00")}");
            vf.Append($",setsar=1[vc{i}]");
            filters.Add(vf.ToString());

            concatInputs.Append($"[vc{i}]");

            if (hasOrigAudio)
            {
                var af = new StringBuilder($"{aIn}atrim=start={sStart}:end={sEnd},asetpts=PTS-STARTPTS");
                if (Math.Abs(speed - 1.0) > 0.001)
                    AppendAtempoChain(af, speed);

                double clipVol = clip.IsMuted ? 0.0 : Math.Clamp(clip.Volume, 0.0, 2.0);
                if (clipVol <= 0.001)
                {
                    af.Append(",volume=0");
                }
                else
                {
                    if (Math.Abs(clipVol - 1.0) > 0.01)
                        af.Append($",volume={Inv(clipVol, "0.00")}");
                    if (fadeIn > 0.02)
                        af.Append($",afade=t=in:st=0:d={Inv(fadeIn, "0.00")}");
                    if (fadeOut > 0.02)
                        af.Append($",afade=t=out:st={Inv(Math.Max(0, clipDur - fadeOut), "0.00")}:d={Inv(fadeOut, "0.00")}");
                }

                af.Append($",aformat=sample_rates=44100:channel_layouts=stereo[ac{i}]");
                filters.Add(af.ToString());

                concatInputs.Append($"[ac{i}]");
            }
        }

        if (hasOrigAudio)
            filters.Add($"{concatInputs}concat=n={n}:v=1:a=1[v_edited][a_edited]");
        else
            filters.Add($"{concatInputs}concat=n={n}:v=1:a=0[v_edited]");
    }
    private static void AppendAtempoChain(StringBuilder sb, double speed)
    {
        double remaining = speed;
        while (remaining > 2.0)
        {
            sb.Append(",atempo=2.0");
            remaining /= 2.0;
        }
        while (remaining < 0.5)
        {
            sb.Append(",atempo=0.5");
            remaining /= 0.5;
        }
        if (Math.Abs(remaining - 1.0) > 0.001)
            sb.Append($",atempo={Inv(remaining, "0.####")}");
    }

    private static void AppendAudioOnlyClipsFilters(
        List<string> filters,
        List<VideoClipItem> clips,
        string audioSourceTag,
        string outLabel)
    {
        int n = clips.Count;
        if (n > 1)
            filters.Add($"{audioSourceTag}asplit={n}{string.Concat(Enumerable.Range(0, n).Select(i => $"[absrc{i}]"))}");

        var concatInputs = new StringBuilder();
        for (int i = 0; i < n; i++)
        {
            var clip = clips[i];
            string aIn = n > 1 ? $"[absrc{i}]" : audioSourceTag;
            double srcStart = Math.Max(0, clip.SourceStart);
            double srcEnd = Math.Max(srcStart + 0.05, clip.SourceEnd);
            double speed = Math.Clamp(clip.Speed, 0.25, 4.0);
            double clipDur = Math.Max(0.1, (srcEnd - srcStart) / speed);
            double fadeIn = Math.Clamp(clip.FadeInSec, 0, clipDur * 0.5);
            double fadeOut = Math.Clamp(clip.FadeOutSec, 0, clipDur * 0.5);

            var af = new StringBuilder($"{aIn}atrim=start={Inv(srcStart)}:end={Inv(srcEnd)},asetpts=PTS-STARTPTS");
            if (Math.Abs(speed - 1.0) > 0.001)
                AppendAtempoChain(af, speed);

            double clipVol = clip.IsMuted ? 0.0 : Math.Clamp(clip.Volume, 0.0, 2.0);
            if (clipVol <= 0.001)
            {
                af.Append(",volume=0");
            }
            else
            {
                if (Math.Abs(clipVol - 1.0) > 0.01)
                    af.Append($",volume={Inv(clipVol, "0.00")}");
                if (fadeIn > 0.02)
                    af.Append($",afade=t=in:st=0:d={Inv(fadeIn, "0.00")}");
                if (fadeOut > 0.02)
                    af.Append($",afade=t=out:st={Inv(Math.Max(0, clipDur - fadeOut), "0.00")}:d={Inv(fadeOut, "0.00")}");
            }

            af.Append($",aformat=sample_rates=44100:channel_layouts=stereo[abc{i}]");
            filters.Add(af.ToString());
            concatInputs.Append($"[abc{i}]");
        }

        if (n > 1)
            filters.Add($"{concatInputs}concat=n={n}:v=0:a=1{outLabel}");
        else
            filters.Add($"[abc0]anull{outLabel}");
    }

    public async Task ExportAudioOnlyAsync(
        string sourceVideo,
        string dubWav,
        string outAudioPath,
        double origVolume = 0.20,
        double dubVolume = 1.0,
        string? separatedBgmWav = null,
        int audioBitrateKbps = 192,
        int audioSampleRate = 44100,
        CancellationToken ct = default,
        IEnumerable<VideoClipItem>? videoClips = null,
        IProgress<string>? progress = null,
        double expectedDurationSec = 0,
        string? customBgmPath = null,
        double customBgmVolume = 0.18,
        bool customBgmAutoDuck = true)
    {
        bool hasDub = !string.IsNullOrWhiteSpace(dubWav) && File.Exists(dubWav) && dubVolume > 0.005;
        bool useBgm = !string.IsNullOrWhiteSpace(separatedBgmWav) && File.Exists(separatedBgmWav) && origVolume > 0.005;
        bool hasOrig = !useBgm && origVolume > 0.005 && File.Exists(sourceVideo) && await HasAudioStreamAsync(sourceVideo, ct);
        bool hasCustomBgm = !string.IsNullOrWhiteSpace(customBgmPath) && File.Exists(customBgmPath) && customBgmVolume > 0.004;

        if (!hasDub && !useBgm && !hasOrig && !hasCustomBgm)
            throw new InvalidOperationException("Không có nguồn âm thanh nào để xuất (chưa tạo giọng thuyết minh hoặc âm lượng đang để 0%).");

        var orderedClips = videoClips?
            .Where(c => c.SourceEnd > c.SourceStart + 0.02)
            .OrderBy(c => c.TimelineStart)
            .ThenBy(c => c.Id)
            .ToList();

        bool useClipEdits = orderedClips is { Count: > 1 } ||
            (orderedClips is { Count: 1 } sc &&
             (sc[0].SourceStart > 0.02 || Math.Abs(sc[0].Speed - 1.0) > 0.005 || sc[0].IsMuted || Math.Abs(sc[0].Volume - 1.0) > 0.01 || sc[0].FadeInSec > 0.02 || sc[0].FadeOutSec > 0.02));

        var outDir = Path.GetDirectoryName(outAudioPath);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        string ext = Path.GetExtension(outAudioPath).ToLowerInvariant();
        int sampleRate = audioSampleRate is 48000 ? 48000 : 44100;
        int bitrate = Math.Clamp(audioBitrateKbps, 96, 320);

        var args = new List<string> { "-y" };
        var filters = new List<string>();
        int nextIdx = 0;

        int origIdx = -1, bgmIdx = -1, dubIdx = -1, customBgmIdx = -1;
        if (hasOrig)
        {
            origIdx = nextIdx++;
            args.AddRange(new[] { "-i", sourceVideo });
        }
        if (useBgm)
        {
            bgmIdx = nextIdx++;
            args.AddRange(new[] { "-i", separatedBgmWav! });
        }
        if (hasDub)
        {
            dubIdx = nextIdx++;
            args.AddRange(new[] { "-i", dubWav });
        }
        if (hasCustomBgm)
        {
            customBgmIdx = nextIdx++;
            args.AddRange(new[] { "-stream_loop", "-1", "-i", customBgmPath! });
        }

        string? baseAudioLabel = useBgm ? $"[{bgmIdx}:a]" : (hasOrig ? $"[{origIdx}:a]" : null);
        if (useClipEdits && orderedClips != null && baseAudioLabel != null)
        {
            AppendAudioOnlyClipsFilters(filters, orderedClips, baseAudioLabel, "[abase_edit]");
            baseAudioLabel = "[abase_edit]";
        }

        string dubSrcTag = hasDub ? $"[{dubIdx}:a]" : string.Empty;
        string? dubCustomScTag = null;
        if (hasDub && hasCustomBgm && customBgmAutoDuck)
        {
            filters.Add($"[{dubIdx}:a]asplit=2[dub_a_main][dub_a_csc]");
            dubSrcTag = "[dub_a_main]";
            dubCustomScTag = "[dub_a_csc]";
        }

        string preOutLabel = hasCustomBgm ? "[aout_pre]" : "[aout]";
        string? audioMap = null;
        if (useBgm && hasDub)
        {
            filters.Add(
                $"{baseAudioLabel}volume={Inv(origVolume, "0.00")}[bgm];" +
                $"{dubSrcTag}volume={Inv(dubVolume, "0.00")}[dub];" +
                $"[bgm][dub]amix=inputs=2:duration=first:normalize=0{preOutLabel}");
            audioMap = preOutLabel;
        }
        else if (hasOrig && hasDub)
        {
            filters.Add(
                $"{dubSrcTag}volume={Inv(dubVolume, "0.00")},asplit=2[dub_sc][dub_mix];" +
                $"{baseAudioLabel}volume={Inv(origVolume, "0.00")}[orig];" +
                "[orig][dub_sc]sidechaincompress=threshold=0.02:ratio=6:attack=40:release=550[ducked];" +
                $"[ducked][dub_mix]amix=inputs=2:duration=first:normalize=0{preOutLabel}");
            audioMap = preOutLabel;
        }
        else if (hasDub)
        {
            if (hasCustomBgm || Math.Abs(dubVolume - 1.0) > 0.01)
            {
                filters.Add($"{dubSrcTag}volume={Inv(dubVolume, "0.00")}{preOutLabel}");
                audioMap = preOutLabel;
            }
            else
            {
                audioMap = $"{dubIdx}:a:0";
            }
        }
        else if (baseAudioLabel != null)
        {
            filters.Add($"{baseAudioLabel}volume={Inv(origVolume, "0.00")}{preOutLabel}");
            audioMap = preOutLabel;
        }

        if (hasCustomBgm)
        {
            double trimDur = Math.Max(0.2, expectedDurationSec > 0.1 ? expectedDurationSec : 60.0);
            filters.Add(
                $"[{customBgmIdx}:a]atrim=0:{Inv(trimDur)},asetpts=PTS-STARTPTS," +
                $"volume={Inv(customBgmVolume, "0.00")},aformat=sample_rates=44100:channel_layouts=stereo[cbgm_a0]");

            string cbgmOut = "[cbgm_a0]";
            if (dubCustomScTag != null)
            {
                filters.Add(
                    $"{dubCustomScTag}volume={Inv(Math.Max(0.5, dubVolume), "0.00")}[dub_a_key];" +
                    "[cbgm_a0][dub_a_key]sidechaincompress=threshold=0.022:ratio=3.8:attack=55:release=380[cbgm_aduck]");
                cbgmOut = "[cbgm_aduck]";
            }

            if (audioMap != null)
            {
                filters.Add($"{audioMap}{cbgmOut}amix=inputs=2:duration=first:normalize=0[aout]");
                audioMap = "[aout]";
            }
            else
            {
                filters.Add($"{cbgmOut}anull[aout]");
                audioMap = "[aout]";
            }
        }

        if (filters.Count > 0)
            args.AddRange(new[] { "-filter_complex", string.Join(";", filters) });

        args.AddRange(new[] { "-vn", "-map", audioMap!, "-ar", sampleRate.ToString(CultureInfo.InvariantCulture), "-ac", "2" });
        if (ext == ".wav")
            args.AddRange(new[] { "-c:a", "pcm_s16le" });
        else
            args.AddRange(new[] { "-c:a", "libmp3lame", "-b:a", $"{bitrate}k" });

        args.Add(outAudioPath);
        await RunFfmpegWithProgressAsync(
            args.ToArray(),
            expectedDurationSec,
            progress,
            "Đang xuất âm thanh",
            outAudioPath,
            ct);
    }

    public static async Task ExportSrtAsync(
        IEnumerable<SegmentItem> segments,
        string outSrtPath,
        CancellationToken ct = default,
        SubtitleStyle? subtitleStyle = null)
    {
        bool bilingual = subtitleStyle?.IsBilingual == true;
        bool origOnTop = subtitleStyle?.BilingualOriginalOnTop == true;

        var sb = new StringBuilder();
        int idx = 1;
        foreach (var seg in segments)
        {
            var primary = string.IsNullOrWhiteSpace(seg.TranslatedText) ? seg.OriginalText : seg.TranslatedText;
            if (string.IsNullOrWhiteSpace(primary)) continue;

            string lineOut = primary.Trim();
            if (bilingual &&
                !string.IsNullOrWhiteSpace(seg.TranslatedText) &&
                !string.IsNullOrWhiteSpace(seg.OriginalText) &&
                !string.Equals(seg.TranslatedText.Trim(), seg.OriginalText.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                string orig = seg.OriginalText.Trim();
                string trans = seg.TranslatedText.Trim();
                lineOut = origOnTop ? $"{orig}\r\n{trans}" : $"{trans}\r\n{orig}";
            }

            sb.AppendLine(idx.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine($"{FormatSrtTime(seg.Start)} --> {FormatSrtTime(seg.End)}");
            sb.AppendLine(lineOut);
            sb.AppendLine();
            idx++;
        }

        var dir = Path.GetDirectoryName(outSrtPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(outSrtPath, sb.ToString(), new UTF8Encoding(true), ct);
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
