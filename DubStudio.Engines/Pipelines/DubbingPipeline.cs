using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Exporters;
using DubStudio.Engines.Media;
using DubStudio.Engines.Providers;

namespace DubStudio.Engines.Pipelines;

public class DubbingPipeline
{
    private readonly WorkspaceService _workspaceService;
    private readonly FfmpegService _ffmpeg;
    private readonly IAudioTranscriber _transcriber;
    private readonly IContextTranslator _translator;
    private readonly ITtsProvider _ttsProvider;
    private readonly IAudioSeparator _separator;
    private readonly int _ttsConcurrency;
    private readonly bool _autoExtendSlotForTts;
    private readonly object _saveLock = new();
    private readonly object _slotLock = new();

    public string GlobalFilmGlossary { get; set; } = string.Empty;
    public string GlobalPronunciationDictionary { get; set; } = string.Empty;

    public DubbingPipeline(
        WorkspaceService workspaceService,
        FfmpegService ffmpeg,
        IAudioTranscriber transcriber,
        IContextTranslator translator,
        ITtsProvider ttsProvider,
        IAudioSeparator separator,
        int ttsConcurrency = 0,
        bool autoExtendSlotForTts = true)
    {
        _workspaceService = workspaceService;
        _ffmpeg = ffmpeg;
        _transcriber = transcriber;
        _translator = translator;
        _ttsProvider = ttsProvider;
        _separator = separator;
        _ttsConcurrency = ttsConcurrency;
        _autoExtendSlotForTts = autoExtendSlotForTts;
    }
    private void SaveProjectSafe(ProjectData project)
    {
        lock (_saveLock)
        {
            _workspaceService.SaveProject(project);
        }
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

    public static bool HasTimelineClipEdits(ProjectData project)
    {
        project.EnsureVideoClipsInitialized();
        if (project.VideoClips.Count == 0) return false;
        if (project.VideoClips.Count > 1) return true;

        var only = project.VideoClips[0];
        if (only.SourceStart > 0.08) return true;
        if (project.VideoDuration > 0.5 && only.SourceEnd < project.VideoDuration - 0.15) return true;
        if (Math.Abs(only.Speed - 1.0) > 0.015 || only.IsMuted) return true;
        return false;
    }

    public async Task TranscribeAsync(
    ProjectData project,
    IProgress<string>? progress = null,
    CancellationToken ct = default,
    bool mergeShortSentences = true,
    bool enableDiarization = false)
    {
        string wav16k = Path.Combine(project.WorkspaceDir, "audio", "original_16k.wav");
        if (HasTimelineClipEdits(project))
        {
            var ordered = project.VideoClips.OrderBy(c => c.TimelineStart).ThenBy(c => c.Id).ToList();
            double editedDur = ordered.Sum(c => c.Duration);
            progress?.Report($"Phát hiện Timeline đã cắt gọt ({editedDur:0.1}s / {project.VideoDuration:0.1}s gốc) — chỉ nhận dạng đúng phần giữ lại...");
            string editedWav = Path.Combine(project.WorkspaceDir, "audio", "edited_timeline_16k.wav");
            await _ffmpeg.ExtractEditedTimelineAudioForAsrAsync(project.SourceVideo, ordered, editedWav, ct);
            wav16k = editedWav;
        }

        var result = await _transcriber.TranscribeAsync(wav16k, project.SourceLang, progress, ct);

        var (workingSegments, cleanedNoise) = SubtitleSourceCleaner.CleanAndDeduplicateSegments(result.Segments);

        if (enableDiarization && SpeakerDiarizationModelManager.IsInstalled(_workspaceService.ModelsDir))
        {
            await SherpaSpeakerDiarizer.AssignSpeakersAsync(
                wav16k,
                workingSegments,
                _workspaceService.ModelsDir,
                progress: progress,
                ct: ct);
        }

        int rawCount = result.Segments.Count;
        var finalSegments = mergeShortSentences
            ? SubtitleMerger.MergeShortSegments(workingSegments)
            : workingSegments;

        project.SourceLang = result.DetectedLanguage;
        project.Segments = new ObservableCollection<SegmentItem>(finalSegments);
        foreach (var seg in project.Segments)
            seg.VoiceId = project.DefaultVoice;

        _workspaceService.SaveProject(project);

        var mergeNote = (mergeShortSentences || cleanedNoise > 0) && rawCount != project.Segments.Count
            ? $" (đã làm sạch & gộp gọn từ {rawCount} mảnh thô)"
            : string.Empty;
        progress?.Report($"Hoàn tất tách {project.Segments.Count} đoạn thoại{mergeNote} · ngôn ngữ: {project.SourceLang}.");
    }
    public async Task ExtractSubtitlesByOcrAsync(
    ProjectData project,
    string? ffmpegPath = null,
    OcrRegionConfig? region = null,
    IProgress<string>? progress = null,
    CancellationToken ct = default,
    bool enableDiarization = false,
    bool mergeShortSentences = true)
    {
        var rawSegments = await PaddleOcrSubtitleExtractor.ExtractFromVideoAsync(
            project.SourceVideo,
            project.WorkspaceDir,
            _workspaceService.ModelsDir,
            ffmpegPath,
            region,
            progress,
            ct);

        int initialOcrCount = rawSegments.Count;
        rawSegments = SubtitleSourceCleaner.CleanAndDeduplicateSegments(rawSegments).Cleaned;

        string wav16k = Path.Combine(project.WorkspaceDir, "audio", "original_16k.wav");
        if (HasTimelineClipEdits(project))
        {
            var ordered = project.VideoClips.OrderBy(c => c.TimelineStart).ThenBy(c => c.Id).ToList();
            rawSegments = RemapSegmentsToEditedTimeline(rawSegments, ordered);
            string editedWav = Path.Combine(project.WorkspaceDir, "audio", "edited_timeline_16k.wav");
            await _ffmpeg.ExtractEditedTimelineAudioForAsrAsync(project.SourceVideo, ordered, editedWav, ct);
            wav16k = editedWav;
        }

        if (enableDiarization &&
            File.Exists(wav16k) &&
            SpeakerDiarizationModelManager.IsInstalled(_workspaceService.ModelsDir))
        {
            await SherpaSpeakerDiarizer.AssignSpeakersAsync(
                wav16k,
                rawSegments,
                _workspaceService.ModelsDir,
                progress: progress,
                ct: ct);
        }

        var finalSegments = mergeShortSentences
            ? SubtitleMerger.MergeShortSegments(rawSegments)
            : rawSegments;

        project.Segments = new ObservableCollection<SegmentItem>(finalSegments);
        foreach (var seg in project.Segments)
            seg.VoiceId = project.DefaultVoice;

        _workspaceService.SaveProject(project);
        string cleanNote = initialOcrCount != project.Segments.Count
            ? $" (đã khử watermark/nháy lặp & gộp từ {initialOcrCount} khung chữ)"
            : string.Empty;
        progress?.Report($"OCR hoàn tất: trích xuất được {project.Segments.Count} câu phụ đề sạch{cleanNote}.");
    }

    private static List<SegmentItem> RemapSegmentsToEditedTimeline(
        IReadOnlyList<SegmentItem> sourceSegs,
        IReadOnlyList<VideoClipItem> orderedClips)
    {
        var mapped = new List<SegmentItem>();
        int nextId = 1;
        foreach (var clip in orderedClips)
        {
            double spd = Math.Max(0.25, clip.Speed);
            foreach (var s in sourceSegs)
            {
                double ovStart = Math.Max(clip.SourceStart, s.Start);
                double ovEnd = Math.Min(clip.SourceEnd, s.End);
                if (ovEnd - ovStart < 0.18) continue;

                double tlStart = clip.TimelineStart + (ovStart - clip.SourceStart) / spd;
                double tlEnd = clip.TimelineStart + (ovEnd - clip.SourceStart) / spd;
                mapped.Add(new SegmentItem
                {
                    Id = nextId++,
                    Start = Math.Round(tlStart, 3),
                    End = Math.Round(Math.Max(tlStart + 0.18, tlEnd), 3),
                    OriginalText = s.OriginalText,
                    TranslatedText = s.TranslatedText,
                    Speaker = s.Speaker,
                    Status = s.Status
                });
            }
        }
        return mapped;
    }

    private string BuildCombinedContext(ProjectData project)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(project.ContextNote))
            sb.AppendLine(project.ContextNote.Trim());

        if (!string.IsNullOrWhiteSpace(GlobalFilmGlossary))
            sb.AppendLine($"\n[Từ điển Tên riêng & Quy tắc dịch Toàn cục]\n{GlobalFilmGlossary.Trim()}");

        if (!string.IsNullOrWhiteSpace(project.FilmProfile))
            sb.AppendLine($"\n[Hồ sơ phim phân tích từ video]\n{project.FilmProfile.Trim()}");

        return sb.ToString().Trim();
    }

    private string BuildMergedPronunciationDict(ProjectData project)
    {
        if (string.IsNullOrWhiteSpace(GlobalPronunciationDictionary))
            return project.PronunciationDictionary ?? string.Empty;
        if (string.IsNullOrWhiteSpace(project.PronunciationDictionary))
            return GlobalPronunciationDictionary;
        return $"{GlobalPronunciationDictionary.Trim()}\n{project.PronunciationDictionary.Trim()}";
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

        if (_translator is OpenAiCompatibleTranslator oaiTrans &&
            oaiTrans.IsLocalOllamaEndpoint &&
            OllamaLocalManager.IsInstalled)
        {
            await OllamaLocalManager.EnsureServerRunningAsync(progress, ct);
        }

        // Pha 1/2: Tự động đọc toàn bộ kịch bản văn bản (+ 5 khung hình nếu bật) để lập Hồ sơ cốt truyện & khóa cứng đại từ xưng hô nhân vật
        if (string.IsNullOrWhiteSpace(project.FilmProfile) && project.Segments.Count >= 2)
        {
            var keyframesDir = Path.Combine(project.WorkspaceDir, "keyframes");
            var keyframes = Directory.Exists(keyframesDir)
                ? Directory.GetFiles(keyframesDir, "*.jpg").OrderBy(x => x).ToList()
                : new List<string>();

            try
            {
                string seedContext = BuildCombinedContext(project);
                var profile = await _translator.AnalyzeStoryBibleAsync(
                    project.Segments, keyframes, seedContext, progress, ct, project.TargetLang);
                if (!string.IsNullOrWhiteSpace(profile))
                {
                    project.FilmProfile = profile;
                    SaveProjectSafe(project);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                progress?.Report($"Bỏ qua bước lập Hồ sơ cốt truyện ({ex.Message.Split('\n')[0]}), tiếp tục dịch văn bản...");
            }
        }

        // Bước 2: Toàn bộ các lô 35 câu chỉ gửi văn bản thuần + Hồ sơ phim (không gửi lại ảnh)
        var combinedContext = BuildCombinedContext(project);
        var segById = targets.ToDictionary(s => s.Id);
        int savedCount = 0;

        var map = await _translator.TranslateSegmentsAsync(
            targets,
            Array.Empty<string>(),
            combinedContext,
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
                SaveProjectSafe(project);
            },
            targetLang: project.TargetLang);

        foreach (var seg in targets)
        {
            if (map.TryGetValue(seg.Id, out var translated) && seg.TranslatedText != translated)
            {
                seg.TranslatedText = translated;
                seg.Status = "translated";
            }
        }

        // Bước 3: Tự động quét & vá riêng các câu còn bị sót chữ tượng hình (Hán / Nhật / Hàn) trước khi đọc TTS
        var leakedCjk = ResidualForeignScriptDetector.FindSegmentsWithResidualCjk(targets, project.TargetLang);
        if (leakedCjk.Count > 0)
        {
            progress?.Report($"Phát hiện {leakedCjk.Count} câu còn sót chữ tượng hình — đang tự động dịch vá sạch 100%...");
            try
            {
                string strictFixNote =
                    $"{combinedContext}\n\n[YÊU CẦU VÁ LỖI BẮT BUỘC]: Các câu này đang còn sót chữ tượng hình ngoại ngữ chưa dịch hết. BẮT BUỘC dịch và phiên âm sạch 100% mọi từ/tên riêng sang chữ cái của ngôn ngữ đích, tuyệt đối không để lại ký tự tượng hình nào.";

                var repairInputs = leakedCjk.Select(s => new SegmentItem
                {
                    Id = s.Id,
                    Start = s.Start,
                    End = s.End,
                    Speaker = s.Speaker,
                    SpeakerGender = s.SpeakerGender,
                    OriginalText = !string.IsNullOrWhiteSpace(s.OriginalText) ? s.OriginalText : s.TranslatedText
                }).ToList();

                var repairedMap = await _translator.TranslateSegmentsAsync(
                    repairInputs,
                    Array.Empty<string>(),
                    strictFixNote,
                    progress: null,
                    ct: ct,
                    targetLang: project.TargetLang);

                foreach (var seg in leakedCjk)
                {
                    if (repairedMap.TryGetValue(seg.Id, out var fixedText) && !string.IsNullOrWhiteSpace(fixedText))
                        seg.TranslatedText = fixedText;

                    if (ResidualForeignScriptDetector.HasResidualCjk(seg.TranslatedText, project.TargetLang))
                    {
                        var cleaned = ResidualForeignScriptDetector.CleanStubbornCjkArtifacts(seg.TranslatedText, project.TargetLang);
                        if (!string.IsNullOrWhiteSpace(cleaned))
                            seg.TranslatedText = cleaned;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                foreach (var seg in leakedCjk)
                {
                    var cleaned = ResidualForeignScriptDetector.CleanStubbornCjkArtifacts(seg.TranslatedText, project.TargetLang);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                        seg.TranslatedText = cleaned;
                }
            }
        }

        SaveProjectSafe(project);
        progress?.Report($"Hoàn tất dịch & lưu {Math.Max(savedCount, map.Count)}/{targets.Count} câu.");
    }
        /// <summary>
    /// Quét nhanh các câu dịch có dấu hiệu bất thường để ưu tiên đưa vào Vòng 2 rà soát AI.
    /// </summary>
    public static List<SegmentItem> FindSuspiciousTranslatedSegments(ProjectData project, string? combinedContext = null)
    {
        var result = new List<SegmentItem>();
        var segs = project.Segments;
        if (segs.Count == 0) return result;

        string targetLang = string.IsNullOrWhiteSpace(project.TargetLang) ? "vi" : project.TargetLang;
        string genreHint = StoryBibleHelper.DetectGenreHint(segs, combinedContext ?? project.ContextNote);
        bool isHistoricalVi = genreHint == "Historical" &&
                              string.Equals(targetLang, "vi", StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            if (string.IsNullOrWhiteSpace(s.OriginalText) || string.IsNullOrWhiteSpace(s.TranslatedText))
                continue;

            string orig = s.OriginalText.Trim();
            string trans = s.TranslatedText.Trim();
            bool suspicious = false;

            // 1. Còn sót chữ Hán / Nhật / Hàn
            if (ResidualForeignScriptDetector.HasResidualCjk(trans, targetLang))
                suspicious = true;

            // 2. Chép nguyên văn bản gốc (chưa dịch)
            if (!suspicious && orig.Length >= 8 && string.Equals(orig, trans, StringComparison.OrdinalIgnoreCase))
                suspicious = true;

            // 3. Lặp y hệt bản dịch của câu ngay trước đó dù câu gốc khác nhau
            if (!suspicious && i > 0)
            {
                var prev = segs[i - 1];
                if (!string.IsNullOrWhiteSpace(prev.TranslatedText) &&
                    string.Equals(trans, prev.TranslatedText.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(orig, (prev.OriginalText ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    suspicious = true;
                }
            }

            // 4. Lọt đại từ hiện đại ("bạn", "tôi") trong bối cảnh Cổ trang / Tiên hiệp
            if (!suspicious && isHistoricalVi)
            {
                string padded = $" {trans.ToLowerInvariant()} ";
                if (padded.Contains(" bạn ") || padded.Contains(" tôi ") || padded.Contains(" các bạn "))
                    suspicious = true;
            }

            // 5. Độ dài dịch quá cụt hoặc quá phồng so với câu gốc (khi câu gốc đủ dài)
            if (!suspicious && orig.Length >= 10)
            {
                int transWords = trans.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                if (transWords <= 1 && orig.Length >= 14)
                    suspicious = true;
            }

            if (suspicious)
                result.Add(s);
            // 6. Bản dịch quá ngắn so với câu gốc dài hoặc audio đã tạo hụt quá sâu (< 55% slot)
            if (!suspicious && s.SlotDuration >= 3.0)
            {
                int origCjk = orig.Count(ch => ch >= '\u4E00' && ch <= '\u9FFF');
                int transWords = trans.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                if ((origCjk >= 12 && transWords < origCjk * 0.55) ||
                    (s.TtsDuration > 0.1 && s.TtsDuration < s.SlotDuration * 0.55))
                {
                    suspicious = true;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Vòng 2: Gọi AI rà soát & hiệu đính lại bản dịch nháp dựa trên câu gốc + Hồ sơ phim.
    /// Trả về (Số câu đã sửa, Tổng số câu đã kiểm tra).
    /// </summary>
    public async Task<(int UpdatedCount, int CheckedCount)> ProofreadTranslationAsync(
        ProjectData project,
        bool onlySuspicious = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (project.Segments.Count == 0)
            throw new InvalidOperationException("Chưa có phụ đề để rà soát.");

        if (_translator is not OpenAiCompatibleTranslator && _translator is not GeminiContextTranslator)
            throw new InvalidOperationException(
                "Nguồn dịch hiện tại (Dịch miễn phí) không hỗ trợ Rà soát ngữ cảnh Vòng 2. Hãy chọn Gemini, DeepSeek, OpenRouter, Groq hoặc Ollama.");

        var combinedContext = BuildCombinedContext(project);
        var targets = onlySuspicious
            ? FindSuspiciousTranslatedSegments(project, combinedContext)
            : project.Segments
                .Where(s => !string.IsNullOrWhiteSpace(s.OriginalText) && !string.IsNullOrWhiteSpace(s.TranslatedText))
                .ToList();

        if (targets.Count == 0)
        {
            progress?.Report(onlySuspicious
                ? "Không phát hiện câu dịch nào có dấu hiệu bất thường."
                : "Chưa có câu nào được dịch để rà soát.");
            return (0, 0);
        }

        if (_translator is OpenAiCompatibleTranslator oaiPr &&
            oaiPr.IsLocalOllamaEndpoint &&
            OllamaLocalManager.IsInstalled)
        {
            await OllamaLocalManager.EnsureServerRunningAsync(progress, ct);
        }

        var segById = targets.ToDictionary(s => s.Id);
        int updatedCount = 0;

        void ApplyBatch(IReadOnlyDictionary<int, string> batchMap)
        {
            foreach (var kv in batchMap)
            {
                if (!segById.TryGetValue(kv.Key, out var seg)) continue;
                string newText = (kv.Value ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(newText)) continue;

                if (!string.Equals(newText, seg.TranslatedText?.Trim(), StringComparison.Ordinal))
                {
                    seg.TranslatedText = newText;
                    seg.TtsCacheHash = string.Empty;
                    seg.Status = "translated"; // Đánh dấu để "Tạo tiếng thiếu" đọc lại đúng những câu vừa chỉnh
                    updatedCount++;
                }
            }
            SaveProjectSafe(project);
        }

        if (_translator is OpenAiCompatibleTranslator oai)
        {
            await oai.ProofreadSegmentsAsync(
                project.Segments, targets, combinedContext, progress, ct, ApplyBatch, project.TargetLang);
        }
        else if (_translator is GeminiContextTranslator gem)
        {
            await gem.ProofreadSegmentsAsync(
                project.Segments, targets, combinedContext, progress, ct, ApplyBatch, project.TargetLang);
        }

        SaveProjectSafe(project);
        progress?.Report($"Hoàn tất rà soát {targets.Count} câu — đã hiệu đính {updatedCount} câu mượt và chuẩn hơn.");
        return (updatedCount, targets.Count);
    }


    public static string ComputeTtsCacheHash(string spokenText, string voiceId, double maxSafeSpeed, double slotDuration)
    {
        string payload = string.Format(
            CultureInfo.InvariantCulture,
            "{0}|{1}|{2:0.00}|{3:0.00}",
            spokenText.Trim(),
            voiceId.Trim(),
            Math.Round(maxSafeSpeed, 2),
            Math.Round(slotDuration, 2));

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(digest, 0, 10);
    }

    public async Task SynthesizeSingleSegmentAsync(
        ProjectData project,
        SegmentItem seg,
        double maxSafeSpeed = 1.5,
        CancellationToken ct = default,
        bool forceRegenerate = false)
    {
        if (string.IsNullOrWhiteSpace(seg.TranslatedText)) return;

        // Giữ nguyên bản thu Microphone giọng thật của người dùng khi chạy Tạo giọng hàng loạt
        if (!forceRegenerate &&
            string.Equals(seg.VoiceId, "mic_recorded", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(seg.AudioFile) &&
            File.Exists(Path.Combine(project.WorkspaceDir, seg.AudioFile)))
        {
            return;
        }

        var ttsDir = Path.Combine(project.WorkspaceDir, "tts_segments");
        Directory.CreateDirectory(ttsDir);

        var rawAudio = Path.Combine(ttsDir, $"seg_{seg.Id:D4}_raw.mp3");
        var trimWav = Path.Combine(ttsDir, $"seg_{seg.Id:D4}_trim.wav");
        var finalWav = Path.Combine(ttsDir, $"seg_{seg.Id:D4}.wav");

        var rawVoice = (string.IsNullOrWhiteSpace(seg.VoiceId) ||
                (forceRegenerate && string.Equals(seg.VoiceId, "mic_recorded", StringComparison.OrdinalIgnoreCase)))
            ? project.DefaultVoice
            : seg.VoiceId;

        string voiceId;
        if (_ttsProvider is EdgeNativeTtsProvider)
        {
            voiceId = SpeakerVoiceAssigner.ResolveDefaultVoiceForLanguage(
                rawVoice, _ttsProvider.GetAvailableVoices(), project.TargetLang);
        }
        else if (_ttsProvider is VieNeuSidecarTtsProvider)
        {
            var available = _ttsProvider.GetAvailableVoices();
            bool validVieNeu = available.Any(v => string.Equals(v.Id, rawVoice, StringComparison.OrdinalIgnoreCase));
            if (validVieNeu)
            {
                voiceId = rawVoice;
            }
            else
            {
                bool defaultIsValid = available.Any(v => string.Equals(v.Id, project.DefaultVoice, StringComparison.OrdinalIgnoreCase));
                voiceId = defaultIsValid
                    ? project.DefaultVoice
                    : (available.FirstOrDefault()?.Id ?? "Phạm Tuyên");
            }
        }
        else
        {
            voiceId = rawVoice;
        }
        seg.VoiceId = voiceId;

        var spokenText = PronunciationProcessor.Apply(seg.TranslatedText, BuildMergedPronunciationDict(project));
        if (!HasSpeakableContent(spokenText))
            return;

        var preCheckHash = ComputeTtsCacheHash(spokenText, voiceId, maxSafeSpeed, seg.SlotDuration);

        // Bộ nhớ đệm Hash TTS: bỏ qua tức thì (0 ms) nếu câu, giọng đọc, tốc độ tối đa và slot chưa hề thay đổi
        if (!forceRegenerate &&
            seg.Status == "ready" &&
            seg.TtsDuration > 0.05 &&
            string.Equals(seg.TtsCacheHash, preCheckHash, StringComparison.Ordinal) &&
            HasValidSegmentAudioFile(project, seg))
        {
            return;
        }

        var speedCap = Math.Clamp(maxSafeSpeed, 1.0, 2.0);
        double preSsmlRate = 1.0;
        if (_ttsProvider is EdgeNativeTtsProvider)
        {
            double estNaturalSec = TranslationBudgetHelper.EstimateNaturalDurationSec(spokenText, project.TargetLang);
            double estAvailSlot = seg.SlotDuration + (_autoExtendSlotForTts ? 0.32 : 0.0);
            if (estNaturalSec > estAvailSlot * 1.06)
            {
                // Ưu tiên tăng nhịp đọc tự nhiên ngay từ mô hình Neural SSML (tối đa +28%) trước khi dùng FFmpeg atempo
                preSsmlRate = Math.Clamp(
                    Math.Round((estNaturalSec / Math.Max(0.25, estAvailSlot)) * 0.94, 2),
                    1.0,
                    Math.Min(1.28, speedCap));
            }
        }

        try
        {
            // EdgeNativeTtsProvider đã có sẵn 2 lượt thử kèm Watchdog 7.5s bên trong -> tránh nhân chồng 3x2 gây bão retry ở Lượt 1
            int maxAttempts = _ttsProvider is EdgeNativeTtsProvider ? 1 : 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    await _ttsProvider.SynthesizeToFileAsync(spokenText, voiceId, rawAudio, preSsmlRate, ct);
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < maxAttempts && !ct.IsCancellationRequested &&
                    (ex is System.Net.WebSockets.WebSocketException
                     || ex is IOException
                     || ex is HttpRequestException
                     || ex is TimeoutException
                     || ex is InvalidOperationException
                     || ex is OperationCanceledException))
                {
                    await Task.Delay(attempt * 900 + Random.Shared.Next(50, 220), ct);
                }
            }

            var actualDur = await _ffmpeg.TrimSilenceAndConvertAsync(rawAudio, trimWav, ct);

            // Nới khung thời gian thông minh 2 chiều (đuôi + tối đa 0.24s đầu câu) vào khoảng lặng
            if (_autoExtendSlotForTts)
            {
                lock (_slotLock)
                {
                    SlotAutoExtender.TryExtendToFit(
                        project.Segments,
                        seg,
                        actualDur,
                        project.VideoDuration);
                }
            }

            var postAtempoCap = Math.Max(1.0, speedCap / preSsmlRate);
            var postRatio = actualDur / Math.Max(0.15, seg.SlotDuration);

            if (postRatio < 0.82 && seg.SlotDuration >= 2.2 && preSsmlRate <= 1.01)
            {
                // Giãn nhẹ tốc độ đọc (tối thiểu 0.88x để giữ tự nhiên) cho đỡ hụt khung thời lượng
                double slowRatio = Math.Clamp(postRatio, 0.88, 0.95);
                var finalDur = await _ffmpeg.ChangeAudioSpeedAsync(trimWav, finalWav, slowRatio, ct);
                seg.SpeedRatio = Math.Round(slowRatio, 2);
                seg.TtsDuration = Math.Round(finalDur, 3);
                seg.Status = "ready";
            }
            else if (postRatio <= 1.02)
            {
                File.Move(trimWav, finalWav, overwrite: true);
                seg.SpeedRatio = Math.Round(preSsmlRate, 2);
                seg.TtsDuration = Math.Round(actualDur, 3);
                seg.Status = "ready";
            }

            else if (postRatio <= postAtempoCap + 0.01)
            {
                var appliedPost = Math.Clamp(postRatio, 1.0, 2.0);
                var finalDur = await _ffmpeg.ChangeAudioSpeedAsync(trimWav, finalWav, appliedPost, ct);
                seg.SpeedRatio = Math.Round(preSsmlRate * appliedPost, 2);
                seg.TtsDuration = Math.Round(finalDur, 3);
                seg.Status = "ready";
            }
            else
            {
                var appliedPost = Math.Clamp(postAtempoCap, 1.0, 2.0);
                double finalDur;
                if (appliedPost <= 1.02)
                {
                    File.Move(trimWav, finalWav, overwrite: true);
                    finalDur = actualDur;
                }
                else
                {
                    finalDur = await _ffmpeg.ChangeAudioSpeedAsync(trimWav, finalWav, appliedPost, ct);
                }
                seg.SpeedRatio = Math.Round(preSsmlRate * appliedPost, 2);
                seg.TtsDuration = Math.Round(finalDur, 3);
                seg.Status = "overflow";
            }

            seg.AudioFile = Path.Combine("tts_segments", Path.GetFileName(finalWav));
            seg.TtsCacheHash = ComputeTtsCacheHash(spokenText, voiceId, maxSafeSpeed, seg.SlotDuration);
            SaveProjectSafe(project);
        }
        finally
        {
            TryDeleteFileSafe(rawAudio);
            TryDeleteFileSafe(rawAudio + ".tmp");
            TryDeleteFileSafe(trimWav);
        }
    }

    private static bool HasSpeakableContent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
                return true;
        }
        return false;
    }

    private static bool HasValidSegmentAudioFile(ProjectData project, SegmentItem seg)
    {
        if (string.IsNullOrWhiteSpace(seg.AudioFile))
            return false;

        string fullPath = Path.IsPathRooted(seg.AudioFile)
            ? seg.AudioFile
            : Path.Combine(project.WorkspaceDir, seg.AudioFile);
        return File.Exists(fullPath) && new FileInfo(fullPath).Length >= 256;
    }

    private static void TryDeleteFileSafe(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static void CleanupStaleTtsTempFiles(string workspaceDir)
    {
        var ttsDir = Path.Combine(workspaceDir, "tts_segments");
        if (!Directory.Exists(ttsDir)) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(ttsDir, "*.tmp"))
                TryDeleteFileSafe(f);
            foreach (var f in Directory.EnumerateFiles(ttsDir, "*_raw.mp3"))
                TryDeleteFileSafe(f);
            foreach (var f in Directory.EnumerateFiles(ttsDir, "*_trim.wav"))
                TryDeleteFileSafe(f);
        }
        catch { }
    }

    /// <summary>
    /// Chạy tạo giọng song song có cô lập lỗi từng câu (1 câu lỗi mạng không bao giờ làm đứt gãy các câu khác),
    /// sau đó tự động chạy Vòng vét tuần tự 1 luồng (Sequential Sweep) cho mọi câu còn thiếu audio để đạt tỉ lệ hoàn thành 100%.
    /// </summary>
    private async Task RunFaultIsolatedTtsBatchAsync(
        ProjectData project,
        IReadOnlyList<SegmentItem> targets,
        double maxSafeSpeed,
        int maxConcurrency,
        string progressVerb,
        bool forceRegenerate,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        CleanupStaleTtsTempFiles(project.WorkspaceDir);

        var speakableTargets = targets
            .Where(s => HasSpeakableContent(s.TranslatedText))
            .ToList();
        if (speakableTargets.Count == 0)
            return;

        int configuredConcurrency = maxConcurrency > 0 ? maxConcurrency : _ttsConcurrency;
        int concurrency = ResolveTtsConcurrency(configuredConcurrency);
        if (_ttsProvider is EdgeNativeTtsProvider)
            concurrency = Math.Clamp(concurrency, 1, 2);

        using var gate = new SemaphoreSlim(concurrency, concurrency);
        int doneCount = 0;
        int totalCount = speakableTargets.Count;
        Exception? lastError = null;

        // Lượt 1: Chạy song song có điều nhịp + cô lập ngoại lệ từng câu
        var tasks = speakableTargets.Select(async seg =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await SynthesizeSingleSegmentAsync(project, seg, maxSafeSpeed, ct, forceRegenerate);
                int completed = Interlocked.Increment(ref doneCount);
                progress?.Report($"{progressVerb} {completed}/{totalCount} ({concurrency} luồng ổn định)...");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref lastError, ex);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        ct.ThrowIfCancellationRequested();

        // Lượt 2 (Vòng vét tuần tự 1 luồng): Tự động phục hồi các câu bị rớt kết nối tạm thời ở Lượt 1
        var missed = speakableTargets
            .Where(s => !HasValidSegmentAudioFile(project, s) || s.Status == "translated")
            .ToList();

        if (missed.Count > 0)
        {
            progress?.Report($"Đang chạy vòng vét ổn định (1 luồng) cho {missed.Count} câu bị nghẽn mạng...");
            for (int i = 0; i < missed.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(750, ct);
                var seg = missed[i];
                try
                {
                    await SynthesizeSingleSegmentAsync(project, seg, maxSafeSpeed, ct, forceRegenerate: true);
                    progress?.Report($"Đã vét thành công {i + 1}/{missed.Count} câu bổ sung (#{seg.Id})...");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }
        }

        CleanupStaleTtsTempFiles(project.WorkspaceDir);
        SaveProjectSafe(project);

        int stillMissing = speakableTargets.Count(s => !HasValidSegmentAudioFile(project, s));
        if (stillMissing >= speakableTargets.Count && lastError != null)
            throw lastError;
    }

    public async Task SynthesizeAllAsync(
        ProjectData project,
        bool onlyMissing = false,
        double maxSafeSpeed = 1.5,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        int maxConcurrency = 0)
    {
        if (project.Segments.Count == 0)
            throw new InvalidOperationException("Chưa có phụ đề để tạo giọng.");

        var targets = onlyMissing
            ? project.Segments.Where(s =>
                HasSpeakableContent(s.TranslatedText) &&
                (!HasValidSegmentAudioFile(project, s) || s.Status == "translated")).ToList()
            : project.Segments.Where(s => HasSpeakableContent(s.TranslatedText)).ToList();

        if (targets.Count == 0)
        {
            progress?.Report("Tất cả các câu đã có giọng đọc đầy đủ.");
            return;
        }

        await RunFaultIsolatedTtsBatchAsync(
            project,
            targets,
            maxSafeSpeed,
            maxConcurrency,
            progressVerb: "Đang tạo giọng",
            forceRegenerate: false,
            progress: progress,
            ct: ct);

        int missingAfter = targets.Count(s => !HasValidSegmentAudioFile(project, s));
        int overflowCount = project.Segments.Count(s => s.Status == "overflow");
        progress?.Report(missingAfter == 0
            ? $"Hoàn tất tạo giọng 100% ({overflowCount} câu cần chú ý)."
            : $"Hoàn tất tạo giọng (còn {missingAfter} câu chưa tạo được do nghẽn mạng · bấm 'Tạo giọng thiếu' để thử lại).");
    }
    /// <summary>
    /// Rà soát các câu tràn khung (Status == "overflow"), gọi AI rút gọn số âm tiết rồi tự tạo lại giọng đọc.
    /// </summary>
    public async Task<int> AutoShortenOverflowsAsync(
        ProjectData project,
        double maxSafeSpeed = 1.5,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        int maxConcurrency = 0)
    {
        var overflows = project.Segments
            .Where(s => s.Status == "overflow" && !string.IsNullOrWhiteSpace(s.TranslatedText))
            .ToList();

        if (overflows.Count == 0)
        {
            progress?.Report("Không có câu nào bị tràn thời lượng.");
            return 0;
        }

        if (_translator is OpenAiCompatibleTranslator oaiShorten &&
            oaiShorten.IsLocalOllamaEndpoint &&
            OllamaLocalManager.IsInstalled)
        {
            await OllamaLocalManager.EnsureServerRunningAsync(progress, ct);
        }

        progress?.Report($"Phát hiện {overflows.Count} câu tràn khung, đang gọi AI rút gọn...");
        var shortenedMap = await _translator.ShortenOverflowSegmentsAsync(
            overflows, BuildCombinedContext(project), progress, ct, project.TargetLang);

        var toResynthesize = new List<SegmentItem>();
        var backupBeforeShorten = new Dictionary<int, (string OldText, string OldStatus, string OldHash)>();

        foreach (var seg in overflows)
        {
            if (shortenedMap.TryGetValue(seg.Id, out var shorter) &&
                HasSpeakableContent(shorter) &&
                !string.Equals(shorter, seg.TranslatedText, StringComparison.Ordinal))
            {
                backupBeforeShorten[seg.Id] = (seg.TranslatedText, seg.Status, seg.TtsCacheHash);
                seg.TranslatedText = shorter;
                seg.TtsCacheHash = string.Empty;
                seg.Status = "translated";
                toResynthesize.Add(seg);
            }
        }

        if (toResynthesize.Count == 0)
        {
            progress?.Report("AI không thay đổi thêm câu nào.");
            return overflows.Count;
        }

        SaveProjectSafe(project);

        await RunFaultIsolatedTtsBatchAsync(
            project,
            toResynthesize,
            maxSafeSpeed,
            maxConcurrency,
            progressVerb: "Đang tạo lại giọng câu đã rút gọn",
            forceRegenerate: true,
            progress: progress,
            ct: ct);

        // Nếu mất mạng hoàn toàn khiến câu rút gọn không sinh được audio mới nhưng vẫn còn file wav cũ -> khôi phục trạng thái cũ để không bị mất tiếng
        foreach (var seg in toResynthesize)
        {
            if (seg.Status == "translated" &&
                HasValidSegmentAudioFile(project, seg) &&
                backupBeforeShorten.TryGetValue(seg.Id, out var bak))
            {
                seg.TranslatedText = bak.OldText;
                seg.Status = bak.OldStatus;
                seg.TtsCacheHash = bak.OldHash;
            }
        }
        SaveProjectSafe(project);

        int remaining = project.Segments.Count(s => s.Status == "overflow");
        progress?.Report($"Đã rút gọn {toResynthesize.Count} câu (còn {remaining} câu tràn khung).");
        return remaining;
    }

    public Dictionary<string, string> AssignVoicesForSegments(
        ProjectData project,
        string defaultVoiceId,
        bool multiVoiceMode)
    {
        var voices = _ttsProvider.GetAvailableVoices();
        var map = SpeakerVoiceAssigner.AssignVoices(project.Segments, voices, defaultVoiceId, multiVoiceMode, project.TargetLang);
        SaveProjectSafe(project);
        return map;
    }

    private static int ResolveTtsConcurrency(int configured)
    {
        if (configured > 0)
            return Math.Clamp(configured, 1, 6);

        return HardwareInfoService.Detect().RecommendedTtsConcurrency;
    }

    private static bool HasEditedVideoClips(ProjectData project)
    {
        if (project.VideoClips.Count == 0) return false;
        if (project.VideoClips.Count > 1) return true;

        var single = project.VideoClips[0];
        return single.SourceStart > 0.02
            || Math.Abs(single.SourceEnd - project.VideoDuration) > 0.05
            || Math.Abs(single.Speed - 1.0) > 0.005
            || single.IsFlippedH
            || single.IsMuted
            || Math.Abs(single.Volume - 1.0) > 0.01
            || single.FadeInSec > 0.02
            || single.FadeOutSec > 0.02;
    }

    public async Task<(string OutputVideo, string OutputSrt)> ExportVideoAsync(
        ProjectData project,
        double origVolume,
        double dubVolume,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        SubtitleStyle? subtitleStyle = null,
        bool burnSubtitles = false,
        ExportOptions? exportOptions = null)
    {
        project.EnsureVideoClipsInitialized();
        bool isVideoEdited = HasEditedVideoClips(project);
        double targetDuration = project.VideoClips.Count > 0
            ? project.VideoClips.Max(c => c.TimelineEnd)
            : project.VideoDuration;

        var dubWav = Path.Combine(project.WorkspaceDir, "audio", "dub_track.wav");
        var outAss = Path.Combine(project.WorkspaceDir, "output.ass");
        string targetMode = exportOptions?.ExportTargetMode ?? "Video";

        string? resolvedCustomBgm = null;
        if ((exportOptions?.ApplyCustomBgm ?? true) &&
            !string.IsNullOrWhiteSpace(project.CustomBgmPath) &&
            project.CustomBgmVolume > 0.004)
        {
            string candidateBgm = Path.IsPathRooted(project.CustomBgmPath)
                ? project.CustomBgmPath
                : Path.Combine(project.WorkspaceDir, project.CustomBgmPath);
            if (File.Exists(candidateBgm))
                resolvedCustomBgm = candidateBgm;
        }

        // Chế độ 0: Xuất 1 chạm sang Dự án Nháp CapCut PC (draft_content.json + Track Video + Track Audio TTS + Track Text)
        if (string.Equals(targetMode, "CapCutDraft", StringComparison.OrdinalIgnoreCase))
        {
            string? customRoot = exportOptions?.OutputDirectory;
            string? draftName = exportOptions?.OutputFileName;
            double ccOrigVol = exportOptions?.OrigVolume ?? origVolume;
            double ccDubVol = project.IsAiSubtitlesOnly ? 0.0 : (exportOptions?.DubVolume ?? dubVolume);

            string draftFolder = await CapCutDraftExporter.ExportDraftAsync(
                project,
                customRoot,
                draftName,
                subtitleStyle,
                ccOrigVol,
                ccDubVol,
                progress,
                ct);
            return (draftFolder, string.Empty);
        }

        // Chế độ 1: Xuất tức thì chỉ riêng cặp tệp Phụ đề (.SRT + .ASS) trong < 50 ms
        if (string.Equals(targetMode, "SubtitlesOnly", StringComparison.OrdinalIgnoreCase))
        {
            if (project.Segments.Count == 0)
                throw new InvalidOperationException("Dự án chưa có câu phụ đề nào để xuất.");

            string subDir = !string.IsNullOrWhiteSpace(exportOptions?.OutputDirectory)
                ? exportOptions!.OutputDirectory
                : project.WorkspaceDir;
            Directory.CreateDirectory(subDir);

            string targetSrt = exportOptions != null ? exportOptions.GetFullSrtPath() : Path.Combine(subDir, "output.srt");
            string targetAss = exportOptions != null ? exportOptions.GetFullAssPath() : Path.Combine(subDir, "output.ass");
            var (canvasW, canvasH) = project.GetOutputCanvasDimensions();

            progress?.Report("Đang xuất nhanh cặp tệp phụ đề .SRT & .ASS...");
            await FfmpegService.ExportSrtAsync(project.Segments, targetSrt, ct, subtitleStyle);
            await AssSubtitleGenerator.WriteFromSegmentsAsync(project.Segments, targetAss, canvasW, canvasH, subtitleStyle, ct);
            progress?.Report($"Đã xuất xong phụ đề: {targetSrt}");
            return (targetAss, targetSrt);
        }

        // Chế độ 2: Xuất siêu tốc chỉ riêng tệp Âm thanh (.MP3 / .WAV) không cần mã hóa hình ảnh
        if (string.Equals(targetMode, "AudioOnly", StringComparison.OrdinalIgnoreCase))
        {
            string audDir = !string.IsNullOrWhiteSpace(exportOptions?.OutputDirectory)
                ? exportOptions!.OutputDirectory
                : project.WorkspaceDir;
            Directory.CreateDirectory(audDir);

            string outAudio = exportOptions != null ? exportOptions.GetFullAudioPath() : Path.Combine(audDir, "output.mp3");
            string outAudioSrt = exportOptions != null ? exportOptions.GetFullSrtPath() : Path.Combine(audDir, "output.srt");

            double audOrigVol = exportOptions?.OrigVolume ?? origVolume;
            double audDubVol = project.IsAiSubtitlesOnly ? 0.0 : (exportOptions?.DubVolume ?? dubVolume);

            string? audBgmPath = null;
            if (!project.IsAiSubtitlesOnly &&
                audOrigVol > 0.005 &&
                File.Exists(project.SourceVideo) &&
                await _ffmpeg.HasAudioStreamAsync(project.SourceVideo, ct))
            {
                progress?.Report("Đang kiểm tra bộ tách nhạc nền ONNX...");
                var sep = await _separator.SeparateAsync(
                    project.SourceVideo,
                    Path.Combine(project.WorkspaceDir, "audio"),
                    progress,
                    ct);
                audBgmPath = sep.BgmPath;
            }

            bool hasAudSfx = project.SfxCues is { Count: > 0 };
            if (audDubVol > 0.005 || hasAudSfx)
            {
                progress?.Report("Đang trộn track giọng thuyết minh & hiệu ứng SFX...");
                var audSegs = audDubVol > 0.005 ? project.Segments : Enumerable.Empty<SegmentItem>();
                await _ffmpeg.BuildDubTrackAsync(audSegs, project.WorkspaceDir, targetDuration, dubWav, ct, project.SfxCues);
            }

            progress?.Report($"Đang xuất tệp âm thanh {Path.GetExtension(outAudio).ToUpperInvariant()}...");
            await _ffmpeg.ExportAudioOnlyAsync(
                project.SourceVideo,
                (audDubVol > 0.005 || hasAudSfx) ? dubWav : string.Empty,
                outAudio,
                audOrigVol,
                audDubVol > 0.005 ? audDubVol : 1.0,
                separatedBgmWav: audBgmPath,
                audioBitrateKbps: exportOptions?.AudioBitrateKbps ?? 192,
                audioSampleRate: exportOptions?.AudioSampleRate ?? 44100,
                ct: ct,
                videoClips: project.VideoClips,
                progress: progress,
                expectedDurationSec: targetDuration,
                customBgmPath: resolvedCustomBgm,
                customBgmVolume: project.CustomBgmVolume,
                customBgmAutoDuck: project.CustomBgmAutoDuck);

            if ((exportOptions?.ExportSrt ?? false) && project.Segments.Count > 0)
                await FfmpegService.ExportSrtAsync(project.Segments, outAudioSrt, ct, subtitleStyle);
            else
                outAudioSrt = string.Empty;

            progress?.Report($"Đã xuất xong âm thanh: {outAudio}");
            return (outAudio, outAudioSrt);
        }

        string outVideo;
        string outSrt;
        if (exportOptions != null && !string.IsNullOrWhiteSpace(exportOptions.OutputDirectory))
        {
            Directory.CreateDirectory(exportOptions.OutputDirectory);
            outVideo = exportOptions.GetFullVideoPath();
            outSrt = exportOptions.GetFullSrtPath();
        }
        else
        {
            outVideo = Path.Combine(project.WorkspaceDir, "output.mp4");
            outSrt = Path.Combine(project.WorkspaceDir, "output.srt");
        }

        double effectiveOrigVol = exportOptions?.OrigVolume ?? origVolume;
        double effectiveDubVol = project.IsAiSubtitlesOnly ? 0.0 : (exportOptions?.DubVolume ?? dubVolume);
        bool effectiveBurnSub = exportOptions?.BurnSubtitles ?? burnSubtitles;
        bool effectiveApplyOverlays = exportOptions != null
            ? (exportOptions.ApplyOverlays && exportOptions.ApplyBlurBox)
            : project.OverlaysTrackVisible;
        bool effectiveApplyCrop = (exportOptions?.ApplyCrop ?? true) && (project.Crop?.HasEffectiveCrop == true);
        bool effectiveApplyCanvas = (exportOptions?.ApplyCanvasFill ?? true) && (project.Canvas?.HasEffectiveCanvas == true);
        bool effectiveApplyColor = (exportOptions?.ApplyColorGrade ?? true) && (project.ColorGrade?.HasEffectiveColorGrade == true);
        bool effectiveExportSrt = exportOptions?.ExportSrt ?? true;

        string? bgmPath = null;
        if (!project.IsAiSubtitlesOnly &&
            effectiveOrigVol > 0.005 &&
            File.Exists(project.SourceVideo) &&
            await _ffmpeg.HasAudioStreamAsync(project.SourceVideo, ct))
        {
            progress?.Report("Đang kiểm tra bộ tách âm thanh...");
            var sep = await _separator.SeparateAsync(
                project.SourceVideo,
                Path.Combine(project.WorkspaceDir, "audio"),
                progress,
                ct);
            bgmPath = sep.BgmPath;
            if (exportOptions == null &&
                !string.IsNullOrWhiteSpace(bgmPath) &&
                File.Exists(bgmPath) &&
                effectiveOrigVol > 0.01)
            {
                effectiveOrigVol = Math.Max(effectiveOrigVol, 0.70);
            }
        }

        bool hasVideoSfx = project.SfxCues is { Count: > 0 };
        if ((!project.IsAiSubtitlesOnly && effectiveDubVol > 0.005) || hasVideoSfx)
        {
            progress?.Report("Đang ghép track lồng tiếng & hiệu ứng SFX vào đúng mốc thời gian...");
            var dubSegs = (!project.IsAiSubtitlesOnly && effectiveDubVol > 0.005)
                ? project.Segments
                : Enumerable.Empty<SegmentItem>();
            await _ffmpeg.BuildDubTrackAsync(dubSegs, project.WorkspaceDir, targetDuration, dubWav, ct, project.SfxCues);
            if (effectiveDubVol <= 0.005 && hasVideoSfx)
                effectiveDubVol = 1.0;
        }
        else if (File.Exists(dubWav))
        {
            File.Delete(dubWav);
        }

        PixelBox? cropBox = null;
        int fgRefWidth = Math.Max(2, project.VideoWidth);
        int fgRefHeight = Math.Max(2, project.VideoHeight);
        if (effectiveApplyCrop && project.Crop != null && project.VideoWidth > 0 && project.VideoHeight > 0)
        {
            int cx = Math.Clamp((int)Math.Round(project.Crop.X * project.VideoWidth), 0, Math.Max(0, project.VideoWidth - 32));
            int cy = Math.Clamp((int)Math.Round(project.Crop.Y * project.VideoHeight), 0, Math.Max(0, project.VideoHeight - 32));
            int cw = Math.Clamp((int)Math.Round(project.Crop.Width * project.VideoWidth), 32, project.VideoWidth - cx);
            int ch = Math.Clamp((int)Math.Round(project.Crop.Height * project.VideoHeight), 32, project.VideoHeight - cy);
            cw = Math.Max(2, (cw / 2) * 2);
            ch = Math.Max(2, (ch / 2) * 2);
            cx = Math.Max(0, (cx / 2) * 2);
            cy = Math.Max(0, (cy / 2) * 2);
            cropBox = new PixelBox(cx, cy, cw, ch);
            fgRefWidth = cw;
            fgRefHeight = ch;
        }

        CanvasRenderSpec? canvasSpec = null;
        int subRefWidth = fgRefWidth;
        int subRefHeight = fgRefHeight;
        if (effectiveApplyCanvas && project.Canvas != null && fgRefWidth > 16 && fgRefHeight > 16)
        {
            int canvasW = fgRefWidth;
            int canvasH = fgRefHeight;
            if (project.Canvas.HasCustomRatio)
            {
                var targetRatio = VideoCropConfig.TryGetPresetRatio(project.Canvas.AspectRatio);
                if (targetRatio.HasValue)
                {
                    int baseShort = Math.Max(32, Math.Min(fgRefWidth, fgRefHeight));
                    if (targetRatio.Value < 1.0)
                    {
                        canvasW = baseShort;
                        canvasH = (int)Math.Round(baseShort / targetRatio.Value);
                    }
                    else
                    {
                        canvasH = baseShort;
                        canvasW = (int)Math.Round(baseShort * targetRatio.Value);
                    }
                }
            }

            canvasW = Math.Max(32, (canvasW / 2) * 2);
            canvasH = Math.Max(32, (canvasH / 2) * 2);

            double fgScale = Math.Clamp(project.Canvas.ForegroundScale, 0.50, 1.35);
            double fitScale = Math.Min((double)canvasW / fgRefWidth, (double)canvasH / fgRefHeight) * fgScale;
            int scaledFgW = Math.Max(16, ((int)Math.Round(fgRefWidth * fitScale) / 2) * 2);
            int scaledFgH = Math.Max(16, ((int)Math.Round(fgRefHeight * fitScale) / 2) * 2);

            canvasSpec = new CanvasRenderSpec(
                CanvasWidth: canvasW,
                CanvasHeight: canvasH,
                ForegroundWidth: scaledFgW,
                ForegroundHeight: scaledFgH,
                BlurFillEnabled: project.Canvas.IsBlurFillEnabled,
                BlurStrength: Math.Clamp(project.Canvas.BlurStrength, 8, 60),
                BackgroundDim: Math.Clamp(project.Canvas.BackgroundDim, 0.0, 0.65));

            subRefWidth = canvasW;
            subRefHeight = canvasH;
        }

        project.EnsureOverlaysInitialized(targetDuration);
        var resolvedOverlays = new List<ResolvedVideoOverlay>();
        var assTextBanners = new List<AssPositionedTextBanner>();
        if (effectiveApplyOverlays && project.OverlaysTrackVisible && subRefWidth > 16 && subRefHeight > 16)
        {
            double textScale = Math.Min(
                Math.Clamp(subRefHeight / 450.0, 0.8, 4.5),
                Math.Clamp(subRefWidth / 360.0, 0.8, 4.5));

            foreach (var ov in project.Overlays.Where(o => o.IsEnabled && o.End > o.Start + 0.04))
            {
                double nx = ov.X;
                double ny = ov.Y;
                double nw = ov.W;
                double nh = ov.H;

                if (!effectiveApplyCrop && project.Crop?.HasEffectiveCrop == true && !effectiveApplyCanvas)
                {
                    nx = Math.Clamp(project.Crop.X + nx * project.Crop.Width, 0.0, 0.98);
                    ny = Math.Clamp(project.Crop.Y + ny * project.Crop.Height, 0.0, 0.98);
                    nw = Math.Clamp(nw * project.Crop.Width, 0.02, 1.0 - nx);
                    nh = Math.Clamp(nh * project.Crop.Height, 0.02, 1.0 - ny);
                }

                int px = Math.Clamp((int)Math.Round(nx * subRefWidth), 0, Math.Max(0, subRefWidth - 12));
                int py = Math.Clamp((int)Math.Round(ny * subRefHeight), 0, Math.Max(0, subRefHeight - 12));
                int pw = Math.Clamp((int)Math.Round(nw * subRefWidth), 12, subRefWidth - px);
                int ph = Math.Clamp((int)Math.Round(nh * subRefHeight), 12, subRefHeight - py);
                pw = Math.Max(8, (pw / 2) * 2);
                ph = Math.Max(8, (ph / 2) * 2);

                if (string.Equals(ov.Type, "Text", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(ov.TextContent))
                        continue;

                    int centerX = Math.Clamp(px + pw / 2, 8, subRefWidth - 8);
                    int centerY = Math.Clamp(py + ph / 2, 8, subRefHeight - 8);
                    int scaledBannerFs = Math.Clamp((int)Math.Round(ov.TextFontSize * textScale), 16, 160);
                    assTextBanners.Add(new AssPositionedTextBanner(
                        Id: ov.Id,
                        StartSeconds: Math.Max(0, ov.Start),
                        EndSeconds: Math.Max(ov.Start + 0.1, ov.End),
                        Text: ov.TextContent.Trim(),
                        CenterX: centerX,
                        CenterY: centerY,
                        FontName: string.IsNullOrWhiteSpace(ov.TextFontFamily) ? "Segoe UI" : ov.TextFontFamily,
                        FontSize: scaledBannerFs,
                        Bold: ov.TextBold,
                        TextColorHex: string.IsNullOrWhiteSpace(ov.TextColorHex) ? "#F5D06B" : ov.TextColorHex,
                        BoxColorHex: string.IsNullOrWhiteSpace(ov.FillColorHex) ? "#101014" : ov.FillColorHex,
                        BoxOpacity: Math.Clamp(ov.BackgroundOpacity * ov.Opacity, 0.0, 1.0)));
                    continue;
                }

                string? fullImg = null;
                if (string.Equals(ov.Type, "Image", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ov.ImagePath))
                {
                    fullImg = Path.IsPathRooted(ov.ImagePath)
                        ? ov.ImagePath
                        : Path.Combine(project.WorkspaceDir, ov.ImagePath);
                    if (!File.Exists(fullImg))
                        continue;
                }

                bool alwaysOn = ov.Start <= 0.05 && ov.End >= targetDuration - 0.08;
                IReadOnlyList<(double Start, double End)>? timedWindows = null;
                if (ov.SyncWithSubtitlesOnly && project.Segments.Count > 0)
                {
                    timedWindows = BuildMergedDialogueWindows(project.Segments, Math.Max(0, ov.Start), Math.Max(ov.Start + 0.1, ov.End));
                    if (timedWindows.Count == 0)
                        continue; // Không có câu thoại nào trong vùng thời gian này -> giữ sạch 100% khung hình!
                    alwaysOn = false;
                }

                resolvedOverlays.Add(new ResolvedVideoOverlay(
                    Type: ov.Type,
                    X: px,
                    Y: py,
                    Width: pw,
                    Height: ph,
                    StartSec: Math.Max(0, ov.Start),
                    EndSec: Math.Max(ov.Start + 0.1, ov.End),
                    AlwaysActive: alwaysOn,
                    Opacity: Math.Clamp(ov.Opacity, 0.05, 1.0),
                    FillColorHex: ov.FillColorHex,
                    BlurStrength: Math.Clamp(ov.BlurStrength, 4, 40),
                    FullImagePath: fullImg,
                    FeatherEdges: ov.FeatherEdges,
                    ActiveWindows: timedWindows));
            }
        }

        string? assPathToBurn = null;
        bool wantDialogueSubs = effectiveBurnSub && project.Segments.Count > 0 && (subtitleStyle == null || subtitleStyle.IsVisible);
        if (wantDialogueSubs || assTextBanners.Count > 0)
        {
            progress?.Report("Đang tạo file phụ đề & tiêu đề .ass sắc nét...");
            var segsToBurn = wantDialogueSubs ? project.Segments : Enumerable.Empty<SegmentItem>();
            await AssSubtitleGenerator.WriteFromSegmentsAsync(
                segsToBurn,
                outAss,
                subRefWidth,
                subRefHeight,
                subtitleStyle,
                ct,
                assTextBanners);
            assPathToBurn = outAss;
        }

        progress?.Report("Đang mã hóa và xuất video hoàn chỉnh: 0%...");

        var duckWindows = (!project.IsAiSubtitlesOnly &&
                            string.IsNullOrWhiteSpace(bgmPath) &&
                            project.Segments.Count > 0)
        ? BuildMergedDialogueWindows(project.Segments, 0, targetDuration, padSec: 0.08, initialMergeGapSec: 0.25, maxWindowsCap: 60)
        : null;

        await _ffmpeg.ExportFinalVideoAsync(
            project.SourceVideo,
            dubWav,
            outVideo,
            effectiveOrigVol,
            effectiveDubVol,
            bgmPath,
            blurBox: null,
            assPathToBurn,
            ct,
            videoClips: project.VideoClips,
            exportOptions: exportOptions,
            cropBox: cropBox,
            canvasSpec: canvasSpec,
            overlays: resolvedOverlays,
            colorGrade: effectiveApplyColor ? project.ColorGrade : null,
            progress: progress,
            expectedTotalDurationSec: targetDuration,
            customBgmPath: resolvedCustomBgm,
            customBgmVolume: project.CustomBgmVolume,
            customBgmAutoDuck: project.CustomBgmAutoDuck,
            dialogueDuckWindows: duckWindows);
            
        if (effectiveExportSrt && project.Segments.Count > 0)
            await FfmpegService.ExportSrtAsync(project.Segments, outSrt, ct, subtitleStyle);
        else
            outSrt = string.Empty;

        progress?.Report($"Xuất thành công: {outVideo}");
        return (outVideo, outSrt);
    }

    /// <summary>
    /// Gom các mốc thời gian có lời thoại gần nhau thành danh sách cửa sổ [Start..End] gọn nhẹ
    /// để bộ lọc FFmpeg chỉ bật làm mờ phụ đề gốc đúng những giây có chữ xuất hiện.
    /// </summary>
    public static List<(double Start, double End)> BuildMergedDialogueWindows(
        IEnumerable<SegmentItem> segments,
        double clipMinSec,
        double clipMaxSec,
        double padSec = 0.08,
        double initialMergeGapSec = 0.38,
        int maxWindowsCap = 55)
    {
        var raw = segments
            .Where(s => (!string.IsNullOrWhiteSpace(s.OriginalText) || !string.IsNullOrWhiteSpace(s.TranslatedText)) &&
                        s.End > s.Start + 0.03)
            .Select(s => (
                Start: Math.Max(clipMinSec, Math.Round(s.Start - padSec, 3)),
                End: Math.Min(clipMaxSec, Math.Round(s.End + padSec, 3))))
            .Where(w => w.End > w.Start + 0.04)
            .OrderBy(w => w.Start)
            .ToList();

        if (raw.Count == 0)
            return raw;

        double gapThreshold = initialMergeGapSec;
        while (true)
        {
            var merged = new List<(double Start, double End)> { raw[0] };
            for (int i = 1; i < raw.Count; i++)
            {
                var last = merged[^1];
                var cur = raw[i];
                if (cur.Start <= last.End + gapThreshold)
                    merged[^1] = (last.Start, Math.Max(last.End, cur.End));
                else
                    merged.Add(cur);
            }

            if (merged.Count <= maxWindowsCap || gapThreshold >= 8.0)
                return merged;

            gapThreshold *= 1.65;
        }
    }
}
