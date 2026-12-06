using System.Collections.ObjectModel;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Media;

namespace DubStudio.Engines.Pipelines;

public class DubbingPipeline
{
    private readonly WorkspaceService _workspaceService;
    private readonly FfmpegService _ffmpeg;
    private readonly IAudioTranscriber _transcriber;
    private readonly IContextTranslator _translator;
    private readonly ITtsProvider _ttsProvider;
    private readonly IAudioSeparator _separator;

    public DubbingPipeline(
        WorkspaceService workspaceService,
        FfmpegService ffmpeg,
        IAudioTranscriber transcriber,
        IContextTranslator translator,
        ITtsProvider ttsProvider,
        IAudioSeparator separator)
    {
        _workspaceService = workspaceService;
        _ffmpeg = ffmpeg;
        _transcriber = transcriber;
        _translator = translator;
        _ttsProvider = ttsProvider;
        _separator = separator;
    }

    public async Task<ProjectData> PrepareProjectAsync(
        string sourceVideo,
        string contextNote,
        string defaultVoice,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(sourceVideo))
            throw new FileNotFoundException("Không tìm thấy file video gốc.", sourceVideo);

        progress?.Report("Đang phân tích thông số video...");
        var wsDir = _workspaceService.CreateProjectWorkspace(out var projectId);
        var info = await _ffmpeg.GetVideoMediaInfoAsync(sourceVideo, ct);

        progress?.Report("Đang tách âm thanh 16kHz và phân tích sóng âm...");
        var wav16k = Path.Combine(wsDir, "audio", "original_16k.wav");
        await _ffmpeg.ExtractAudioForAsrAsync(sourceVideo, wav16k, ct);
        var waveform = await Task.Run(() => FfmpegService.ExtractWaveformPeaks(wav16k, 340), ct);

        progress?.Report("Đang trích xuất khung hình ngữ cảnh & dải ảnh Timeline...");
        await _ffmpeg.ExtractContextKeyframesAsync(sourceVideo, Path.Combine(wsDir, "keyframes"), 5, ct);
        var filmstrip = await _ffmpeg.ExtractFilmstripAsync(sourceVideo, wsDir, info.Duration, 18, ct);

        var project = new ProjectData
        {
            ProjectId = projectId,
            WorkspaceDir = wsDir,
            SourceVideo = sourceVideo,
            VideoDuration = Math.Round(info.Duration, 3),
            VideoWidth = info.Width,
            VideoHeight = info.Height,
            VideoFps = info.Fps,
            ContextNote = contextNote,
            DefaultVoice = defaultVoice,
            FilmstripFiles = filmstrip,
            WaveformPeaks = waveform
        };
        _workspaceService.SaveProject(project);
        progress?.Report($"Đã nạp xong video ({info.Width}×{info.Height} · {info.Fps:0.##} fps).");
        return project;
    }

    public async Task TranscribeAsync(
        ProjectData project, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var wav16k = Path.Combine(project.WorkspaceDir, "audio", "original_16k.wav");
        var result = await _transcriber.TranscribeAsync(wav16k, project.SourceLang, progress, ct);

        project.SourceLang = result.DetectedLanguage;
        project.Segments = new ObservableCollection<SegmentItem>(result.Segments);
        foreach (var seg in project.Segments)
            seg.VoiceId = project.DefaultVoice;

        _workspaceService.SaveProject(project);
        progress?.Report($"Hoàn tất tách {project.Segments.Count} đoạn thoại (ngôn ngữ: {project.SourceLang}).");
    }

    public async Task TranslateAsync(
    ProjectData project,
    bool onlyMissing = false,
    IProgress<string>? progress = null,
    CancellationToken ct = default)
    {
        if (project.Segments.Count == 0)
            throw new InvalidOperationException("Chưa có phụ đề gốc. Hãy chạy bước Nhận dạng giọng nói trước.");

        var targets = onlyMissing
            ? project.Segments.Where(s => string.IsNullOrWhiteSpace(s.TranslatedText) && !string.IsNullOrWhiteSpace(s.OriginalText)).ToList()
            : project.Segments.ToList();

        if (targets.Count == 0)
        {
            progress?.Report("Không có câu nào bị thiếu bản dịch.");
            return;
        }

        var keyframesDir = Path.Combine(project.WorkspaceDir, "keyframes");
        var keyframes = Directory.Exists(keyframesDir)
            ? Directory.GetFiles(keyframesDir, "*.jpg").OrderBy(x => x).ToList()
            : new List<string>();

        var segById = targets.ToDictionary(s => s.Id);
        int savedCount = 0;

        var map = await _translator.TranslateSegmentsAsync(
            targets,
            keyframes,
            project.ContextNote,
            progress,
            ct,
            onBatchCompleted: batchMap =>
            {
                foreach (var kv in batchMap)
                {
                    if (segById.TryGetValue(kv.Key, out var seg))
                    {
                        seg.TranslatedText = kv.Value;
                        seg.Status = "translated";
                        savedCount++;
                    }
                }
                _workspaceService.SaveProject(project);
            });

        // Đồng bộ lần cuối phòng trường hợp provider không kích hoạt callback
        foreach (var seg in targets)
        {
            if (map.TryGetValue(seg.Id, out var translated) && seg.TranslatedText != translated)
            {
                seg.TranslatedText = translated;
                seg.Status = "translated";
            }
        }

        _workspaceService.SaveProject(project);
        progress?.Report($"Hoàn tất dịch & lưu {Math.Max(savedCount, map.Count)}/{targets.Count} câu.");
    }

    public async Task SynthesizeSingleSegmentAsync(
        ProjectData project,
        SegmentItem seg,
        double maxSafeSpeed = 1.5,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(seg.TranslatedText)) return;

        var ttsDir = Path.Combine(project.WorkspaceDir, "tts_segments");
        Directory.CreateDirectory(ttsDir);

        var rawAudio = Path.Combine(ttsDir, $"seg_{seg.Id:D4}_raw.mp3");
        var trimWav = Path.Combine(ttsDir, $"seg_{seg.Id:D4}_trim.wav");
        var finalWav = Path.Combine(ttsDir, $"seg_{seg.Id:D4}.wav");

        await _ttsProvider.SynthesizeToFileAsync(seg.TranslatedText, seg.VoiceId, rawAudio, ct);
        var actualDur = await _ffmpeg.TrimSilenceAndConvertAsync(rawAudio, trimWav, ct);

        var speedCap = Math.Clamp(maxSafeSpeed, 1.0, 2.0);
        var ratio = actualDur / seg.SlotDuration;

        if (ratio <= 1.02)
        {
            File.Move(trimWav, finalWav, overwrite: true);
            seg.SpeedRatio = 1.0;
            seg.TtsDuration = Math.Round(actualDur, 3);
            seg.Status = "ready";
        }
        else if (ratio <= speedCap)
        {
            var finalDur = await _ffmpeg.ChangeAudioSpeedAsync(trimWav, finalWav, ratio, ct);
            seg.SpeedRatio = Math.Round(ratio, 2);
            seg.TtsDuration = Math.Round(finalDur, 3);
            seg.Status = "ready";
        }
        else
        {
            var finalDur = await _ffmpeg.ChangeAudioSpeedAsync(trimWav, finalWav, speedCap, ct);
            seg.SpeedRatio = Math.Round(speedCap, 2);
            seg.TtsDuration = Math.Round(finalDur, 3);
            seg.Status = "overflow";
        }

        if (File.Exists(rawAudio)) File.Delete(rawAudio);
        if (File.Exists(trimWav)) File.Delete(trimWav);

        seg.AudioFile = Path.Combine("tts_segments", Path.GetFileName(finalWav));
        _workspaceService.SaveProject(project);
    }

    public async Task SynthesizeAllAsync(
        ProjectData project,
        bool onlyMissing = false,
        double maxSafeSpeed = 1.5,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (project.Segments.Count == 0)
            throw new InvalidOperationException("Chưa có phụ đề để tạo giọng.");

        var targets = onlyMissing
            ? project.Segments.Where(s =>
                !string.IsNullOrWhiteSpace(s.TranslatedText) &&
                (string.IsNullOrWhiteSpace(s.AudioFile) ||
                 !File.Exists(Path.Combine(project.WorkspaceDir, s.AudioFile)) ||
                 s.Status == "translated")).ToList()
            : project.Segments.Where(s => !string.IsNullOrWhiteSpace(s.TranslatedText)).ToList();

        if (targets.Count == 0)
        {
            progress?.Report("Tất cả các câu đã có giọng đọc đầy đủ.");
            return;
        }

        using var sem = new SemaphoreSlim(3);
        int done = 0;
        int total = targets.Count;

        var tasks = targets.Select(async seg =>
        {
            await sem.WaitAsync(ct);
            try
            {
                await SynthesizeSingleSegmentAsync(project, seg, maxSafeSpeed, ct);
                var count = Interlocked.Increment(ref done);
                progress?.Report($"Đang tạo giọng & căn nhịp ({maxSafeSpeed:0.0}x): {count}/{total} câu...");
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
        var overflowCount = project.Segments.Count(s => s.Status == "overflow");
        progress?.Report($"Hoàn tất tạo giọng ({overflowCount} câu cần chú ý).");
    }

    public async Task<(string OutputVideo, string OutputSrt)> ExportVideoAsync(
        ProjectData project,
        double origVolume,
        double dubVolume,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var dubWav = Path.Combine(project.WorkspaceDir, "audio", "dub_track.wav");
        var outMp4 = Path.Combine(project.WorkspaceDir, "output.mp4");
        var outSrt = Path.Combine(project.WorkspaceDir, "output.srt");

        progress?.Report("Đang kiểm tra bộ tách âm thanh...");
        var sep = await _separator.SeparateAsync(
            Path.Combine(project.WorkspaceDir, "audio", "original_16k.wav"),
            Path.Combine(project.WorkspaceDir, "audio"),
            progress,
            ct);

        progress?.Report("Đang ghép track lồng tiếng vào đúng từng mốc thời gian...");
        await _ffmpeg.BuildDubTrackAsync(project.Segments, project.WorkspaceDir, project.VideoDuration, dubWav, ct);

        PixelBox? blurBox = null;
        if (project.BlurEnabled && project.VideoWidth > 0 && project.VideoHeight > 0)
        {
            int bx = Math.Clamp((int)Math.Round(project.BlurX * project.VideoWidth), 0, project.VideoWidth - 16);
            int by = Math.Clamp((int)Math.Round(project.BlurY * project.VideoHeight), 0, project.VideoHeight - 16);
            int bw = Math.Clamp((int)Math.Round(project.BlurW * project.VideoWidth), 16, project.VideoWidth - bx);
            int bh = Math.Clamp((int)Math.Round(project.BlurH * project.VideoHeight), 16, project.VideoHeight - by);
            blurBox = new PixelBox(bx, by, bw, bh);
        }

        progress?.Report(blurBox != null
            ? "Đang áp hiệu ứng làm mờ phụ đề gốc và xuất video..."
            : "Đang trộn âm thanh và xuất video + phụ đề SRT...");

        await _ffmpeg.ExportFinalVideoAsync(
            project.SourceVideo, dubWav, outMp4, origVolume, dubVolume, sep.BgmPath, blurBox, ct);
        await FfmpegService.ExportSrtAsync(project.Segments, outSrt, ct);

        progress?.Report($"Xuất thành công: {outMp4}");
        return (outMp4, outSrt);
    }
}
