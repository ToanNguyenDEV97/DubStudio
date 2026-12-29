using System.Diagnostics;
using System.Text;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Providers;

namespace DubStudio.Engines.Pipelines;

public class BatchQueueRunner
{
    private readonly DubbingPipeline _pipeline;
    private readonly WorkspaceService _workspaceService;

    public BatchQueueRunner(DubbingPipeline pipeline, WorkspaceService workspaceService)
    {
        _pipeline = pipeline;
        _workspaceService = workspaceService;
    }

    public async Task<BatchRunSummary> RunQueueAsync(
        IReadOnlyList<BatchJobItem> jobs,
        BatchRunOptions options,
        Action<Action>? uiDispatch = null,
        IProgress<string>? overallProgress = null,
        CancellationToken ct = default)
    {
        var dispatch = uiDispatch ?? (action => action());
        var logsDir = Path.Combine(_workspaceService.AppDataRoot, "Logs");
        Directory.CreateDirectory(logsDir);

        var logPath = Path.Combine(logsDir, $"batch_{DateTime.Now:yyyyMMdd_HHmmss}.log");
        var logSb = new StringBuilder();
        logSb.AppendLine($"=== DubStudio Batch Run: {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
        logSb.AppendLine($"Số video trong danh sách: {jobs.Count}");
        logSb.AppendLine($"Thư mục xuất: {(string.IsNullOrWhiteSpace(options.ExportDirectory) ? "(Theo từng workspace)" : options.ExportDirectory)}");
        logSb.AppendLine();

        if (!string.IsNullOrWhiteSpace(options.ExportDirectory))
            Directory.CreateDirectory(options.ExportDirectory);

        string sharedFilmProfile = options.InitialFilmProfile?.Trim() ?? string.Empty;
        int completedCount = 0;
        int failedCount = 0;
        int canceledCount = 0;

        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];

            // Bỏ qua các video đã hoàn tất từ lần chạy trước
            if (job.Status == BatchJobStatus.Completed)
            {
                completedCount++;
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                canceledCount++;
                dispatch(() =>
                {
                    job.Status = BatchJobStatus.Canceled;
                    job.ProgressText = "Đã hủy trước khi chạy.";
                });
                continue;
            }

            var sw = Stopwatch.StartNew();
            string header = $"[{i + 1}/{jobs.Count}] {job.FileName}";
            logSb.AppendLine($"{DateTime.Now:HH:mm:ss} START {header} -> {job.SourceVideoPath}");

            dispatch(() =>
            {
                job.Status = BatchJobStatus.Running;
                job.ErrorMessage = null;
                job.ProgressPercent = 2;
                job.ProgressText = "Đang khởi tạo dự án...";
                job.ElapsedDisplay = "00:00";
            });

            void UpdateStep(double percent, string text)
            {
                dispatch(() =>
                {
                    job.ProgressPercent = percent;
                    job.ProgressText = text;
                    job.ElapsedDisplay = sw.Elapsed.ToString(@"mm\:ss");
                });
                overallProgress?.Report($"{header} — {text}");
            }

            try
            {
                // Bước 0 (nếu là Link URL): Tự động tải video + phụ đề gốc từ TikTok / Douyin / YouTube / Bilibili
                if (job.IsUrlPendingDownload && !string.IsNullOrWhiteSpace(job.SourceUrl))
                {
                    var dlProg = new Progress<string>(msg => UpdateStep(6, msg));
                    UpdateStep(3, $"Đang tải video từ Link: {job.SourceUrl}...");
                    var dlRes = await YtDlpVideoDownloader.DownloadVideoAsync(
                        job.SourceUrl,
                        _workspaceService.AppDataRoot,
                        options.FfmpegPath,
                        options.UrlMaxQualityTag,
                        options.UrlFetchSourceSubtitle,
                        dlProg,
                        ct,
                        options.UrlCookieBrowser);

                    dispatch(() =>
                    {
                        job.SourceVideoPath = dlRes.VideoFilePath;
                        job.DownloadedSubtitlePath = dlRes.SubtitleFilePath;
                    });
                    header = $"[{i + 1}/{jobs.Count}] {Path.GetFileName(dlRes.VideoFilePath)}";
                    logSb.AppendLine($"  -> Đã tải xong URL về: {dlRes.VideoFilePath}");
                }

                if (!File.Exists(job.SourceVideoPath))
                    throw new FileNotFoundException("Không tìm thấy file video gốc.", job.SourceVideoPath);

                // Bước 1: Nạp video & tách âm thanh / keyframes
                var prepProgress = new Progress<string>(msg => UpdateStep(12, msg));
                UpdateStep(5, "Đang nạp video & phân tích âm thanh...");
                var project = await _pipeline.PrepareProjectAsync(
                    job.SourceVideoPath,
                    options.ContextNote,
                    options.DefaultVoice,
                    prepProgress,
                    ct);

                project.SourceLang = options.SourceLang;
                project.TargetLang = string.IsNullOrWhiteSpace(options.TargetLang) ? "vi" : options.TargetLang;
                project.WorkMode = string.IsNullOrWhiteSpace(options.WorkMode) ? "Dubbing" : options.WorkMode;
                project.PronunciationDictionary = options.PronunciationDictionary;
                project.SubtitleStyle = options.SubtitleStyle ?? new SubtitleStyle();

                // Đồng bộ Template dựng hình (Crop, Nền mờ 9:16, Khung mờ/Logo/Tiêu đề, Bộ lọc Màu & Nhạc nền BGM) từ dự án mẫu
                if (options.ApplyVisualTemplate && options.HasAnyVisualTemplate)
                {
                    if (options.TemplateCrop != null)
                        project.Crop = options.TemplateCrop.Clone();
                    if (options.TemplateCanvas != null)
                        project.Canvas = options.TemplateCanvas.Clone();
                    if (options.TemplateColorGrade != null)
                        project.ColorGrade = options.TemplateColorGrade.Clone();

                    if (options.TemplateOverlays is { Count: > 0 })
                    {
                        double refDur = options.TemplateReferenceDuration > 0.5 ? options.TemplateReferenceDuration : project.VideoDuration;
                        var clonedOverlays = new List<VideoOverlayItem>();
                        foreach (var srcOv in options.TemplateOverlays.Where(o => o.IsEnabled))
                        {
                            var copy = srcOv.Clone();
                            // Nếu lớp phủ mẫu là loại phủ xuyên suốt tập phim (Logo kênh, Tiêu đề, Khung mờ xóa sub gốc) -> tự co giãn theo đúng thời lượng tập mới!
                            bool wasFullSpan = srcOv.Start <= 0.25 && srcOv.End >= refDur * 0.85;
                            if (wasFullSpan)
                            {
                                copy.Start = 0.0;
                                copy.End = Math.Round(Math.Max(0.5, project.VideoDuration), 3);
                            }
                            else
                            {
                                copy.Start = Math.Clamp(copy.Start, 0.0, Math.Max(0.0, project.VideoDuration - 0.3));
                                copy.End = Math.Clamp(copy.End, copy.Start + 0.3, Math.Max(0.5, project.VideoDuration));
                            }

                            if (string.Equals(copy.Type, "Image", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(copy.ImagePath) &&
                                File.Exists(copy.ImagePath))
                            {
                                var ovDir = Path.Combine(project.WorkspaceDir, "overlays");
                                Directory.CreateDirectory(ovDir);
                                var destImgName = Path.GetFileName(copy.ImagePath);
                                var destImgFull = Path.Combine(ovDir, destImgName);
                                File.Copy(copy.ImagePath, destImgFull, overwrite: true);
                                copy.ImagePath = Path.Combine("overlays", destImgName);
                            }
                            clonedOverlays.Add(copy);
                        }
                        project.Overlays = clonedOverlays;
                        project.OverlaysTrackVisible = clonedOverlays.Count > 0;
                    }

                    if (!string.IsNullOrWhiteSpace(options.TemplateCustomBgmFullPath) &&
                        File.Exists(options.TemplateCustomBgmFullPath))
                    {
                        var audDir = Path.Combine(project.WorkspaceDir, "audio");
                        Directory.CreateDirectory(audDir);
                        var bgmName = Path.GetFileName(options.TemplateCustomBgmFullPath);
                        var bgmDest = Path.Combine(audDir, bgmName);
                        File.Copy(options.TemplateCustomBgmFullPath, bgmDest, overwrite: true);
                        project.CustomBgmPath = Path.Combine("audio", bgmName);
                        project.CustomBgmVolume = options.TemplateCustomBgmVolume;
                        project.CustomBgmAutoDuck = options.TemplateCustomBgmAutoDuck;
                    }
                }

                if (!string.IsNullOrWhiteSpace(sharedFilmProfile))
                    project.FilmProfile = sharedFilmProfile;

                _workspaceService.SaveProject(project);
                dispatch(() => job.WorkspaceDir = project.WorkspaceDir);

                // Bước 2: Nạp phụ đề mềm có sẵn từ Link (nếu có) hoặc chạy Whisper ASR
                bool loadedFromSourceSub = false;
                if (!string.IsNullOrWhiteSpace(job.DownloadedSubtitlePath) && File.Exists(job.DownloadedSubtitlePath))
                {
                    try
                    {
                        var parsed = SubtitleFileParser.ParseFile(
                            job.DownloadedSubtitlePath,
                            SubtitleImportMode.AsOriginal,
                            options.DefaultVoice);
                        if (parsed.Count > 0)
                        {
                            project.Segments = new System.Collections.ObjectModel.ObservableCollection<SegmentItem>(parsed);
                            _workspaceService.SaveProject(project);
                            loadedFromSourceSub = true;
                            UpdateStep(35, $"Đã nạp sẵn {parsed.Count} câu phụ đề gốc từ Link (bỏ qua Whisper)!");
                            logSb.AppendLine($"  -> Đã nạp {parsed.Count} câu phụ đề mềm từ nguồn, bỏ qua bước Whisper.");
                        }
                    }
                    catch { /* Nếu file sub lỗi thì chạy Whisper bình thường */ }
                }

                if (!loadedFromSourceSub)
                {
                    var asrProgress = new Progress<string>(msg => UpdateStep(30, msg));
                    UpdateStep(20, "Đang chạy Whisper nhận dạng giọng nói...");
                    await _pipeline.TranscribeAsync(
                        project,
                        asrProgress,
                        ct,
                        mergeShortSentences: options.MergeShortSentences,
                        enableDiarization: options.EnableSpeakerDiarization);
                }

                // Bước 3: Dịch thuật theo ngữ cảnh
                var transProgress = new Progress<string>(msg => UpdateStep(52, msg));
                UpdateStep(40, "Đang dịch phụ đề theo ngữ cảnh...");
                await _pipeline.TranslateAsync(project, onlyMissing: false, transProgress, ct);

                // Lưu Hồ sơ phim của tập đầu làm chuẩn cho các tập kế tiếp trong cùng lô
                if (options.ShareFilmProfileAcrossBatch &&
                    string.IsNullOrWhiteSpace(sharedFilmProfile) &&
                    !string.IsNullOrWhiteSpace(project.FilmProfile))
                {
                    sharedFilmProfile = project.FilmProfile;
                    logSb.AppendLine($"  -> Đã tạo Hồ sơ phim dùng chung từ {job.FileName}.");
                }

                if (!project.IsAiSubtitlesOnly)
                {
                    // Bước 4: Tạo giọng đọc thuyết minh đa luồng
                    if (options.MultiVoiceMode)
                        _pipeline.AssignVoicesForSegments(project, options.DefaultVoice, multiVoiceMode: true);

                    var ttsProgress = new Progress<string>(msg => UpdateStep(76, msg));
                    UpdateStep(62, "Đang tạo giọng đọc thuyết minh...");
                    await _pipeline.SynthesizeAllAsync(
                        project,
                        onlyMissing: false,
                        options.MaxSafeSpeed,
                        ttsProgress,
                        ct);

                    // Bước 5: Tự động rút gọn câu tràn khung (nếu bật)
                    if (options.AutoShortenOverflow && project.Segments.Any(s => s.Status == "overflow"))
                    {
                        var shortenProgress = new Progress<string>(msg => UpdateStep(86, msg));
                        UpdateStep(82, "Đang tự rút gọn các câu tràn khung...");
                        await _pipeline.AutoShortenOverflowsAsync(
                            project,
                            options.MaxSafeSpeed,
                            shortenProgress,
                            ct);
                    }
                }

                // Bước 6: Xuất MP4 + SRT (+ đóng cứng .ass nếu bật)
                var exportProgress = new Progress<string>(msg => UpdateStep(94, msg));
                UpdateStep(90, "Đang trộn âm thanh & xuất video MP4...");
                var (outMp4, outSrt) = await _pipeline.ExportVideoAsync(
                    project,
                    options.OrigVolume,
                    options.DubVolume,
                    exportProgress,
                    ct,
                    subtitleStyle: options.SubtitleStyle,
                    burnSubtitles: options.BurnSubtitles);

                string finalMp4 = outMp4;
                string finalSrt = outSrt;

                if (!string.IsNullOrWhiteSpace(options.ExportDirectory))
                {
                    var (destMp4, destSrt) = ResolveUniqueExportPaths(
                        options.ExportDirectory,
                        Path.GetFileNameWithoutExtension(job.SourceVideoPath));

                    File.Copy(outMp4, destMp4, overwrite: true);
                    if (File.Exists(outSrt))
                        File.Copy(outSrt, destSrt, overwrite: true);

                    finalMp4 = destMp4;
                    finalSrt = destSrt;
                }

                sw.Stop();
                completedCount++;
                logSb.AppendLine($"{DateTime.Now:HH:mm:ss} OK    {header} ({sw.Elapsed:mm\\:ss}) -> {finalMp4}");

                dispatch(() =>
                {
                    job.OutputVideoPath = finalMp4;
                    job.OutputSrtPath = finalSrt;
                    job.ProgressPercent = 100;
                    job.ElapsedDisplay = sw.Elapsed.ToString(@"mm\:ss");
                    job.ProgressText = $"Hoàn tất ({sw.Elapsed:mm\\:ss}) → {Path.GetFileName(finalMp4)}";
                    job.Status = BatchJobStatus.Completed;
                });
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                canceledCount++;
                logSb.AppendLine($"{DateTime.Now:HH:mm:ss} STOP  {header} (Đã hủy bởi người dùng)");

                dispatch(() =>
                {
                    job.ElapsedDisplay = sw.Elapsed.ToString(@"mm\:ss");
                    job.ProgressText = "Đã dừng theo yêu cầu.";
                    job.Status = BatchJobStatus.Canceled;
                });
                break;
            }
            catch (Exception ex)
            {
                sw.Stop();
                failedCount++;
                string shortErr = ex.Message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
                                  ?? ex.Message;

                logSb.AppendLine($"{DateTime.Now:HH:mm:ss} FAIL  {header} ({sw.Elapsed:mm\\:ss})");
                logSb.AppendLine($"  Chi tiết lỗi: {ex}");

                dispatch(() =>
                {
                    job.ElapsedDisplay = sw.Elapsed.ToString(@"mm\:ss");
                    job.ErrorMessage = ex.Message;
                    job.ProgressText = $"Lỗi: {shortErr}";
                    job.Status = BatchJobStatus.Failed;
                });

                if (!options.ContinueOnError)
                    break;
            }
            finally
            {
                // Ghi log sau mỗi video để không mất lịch sử nếu có sự cố
                await File.WriteAllTextAsync(logPath, logSb.ToString(), new UTF8Encoding(false), CancellationToken.None);
            }
        }

        logSb.AppendLine();
        logSb.AppendLine($"=== KẾT THÚC: Thành công {completedCount} | Lỗi {failedCount} | Đã hủy {canceledCount} ===");
        await File.WriteAllTextAsync(logPath, logSb.ToString(), new UTF8Encoding(false), CancellationToken.None);

        overallProgress?.Report($"Hoàn tất hàng đợi: {completedCount} thành công, {failedCount} lỗi.");
        return new BatchRunSummary(jobs.Count, completedCount, failedCount, canceledCount, logPath);
    }

    private static (string Mp4Path, string SrtPath) ResolveUniqueExportPaths(string exportDir, string rawBaseName)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var safeBase = new string(rawBaseName.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(safeBase))
            safeBase = "video";

        string candidateMp4 = Path.Combine(exportDir, $"{safeBase}_dub.mp4");
        string candidateSrt = Path.Combine(exportDir, $"{safeBase}_dub.srt");

        if (!File.Exists(candidateMp4))
            return (candidateMp4, candidateSrt);

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        return (
            Path.Combine(exportDir, $"{safeBase}_dub_{stamp}.mp4"),
            Path.Combine(exportDir, $"{safeBase}_dub_{stamp}.srt"));
    }
}