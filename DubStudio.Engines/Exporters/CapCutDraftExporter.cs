using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Exporters;

public record CapCutRootDetection(
    string DraftsDirectory,
    string? RootMetaJsonPath,
    bool IsCapCutInstalled);

public static class CapCutDraftExporter
{
    private const long MicrosPerSec = 1_000_000L;

    private static readonly JsonSerializerOptions CompactUtf8Json = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Tự động nhận diện đúng thư mục lưu Dự án Nháp thực tế của CapCut PC trên Windows
    /// (kể cả khi người dùng đã đổi ổ lưu sang D:\Capcut\CapCut Drafts trong cài đặt CapCut).
    /// </summary>
    public static CapCutRootDetection DetectCapCutDraftsDirectory()
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var metaCandidates = new[]
        {
            Path.Combine(localApp, "CapCut", "User Data", "Projects", "com.lveditor.draft", "root_meta_info.json"),
            Path.Combine(localApp, "JianyingPro", "User Data", "Projects", "com.lveditor.draft", "root_meta_info.json")
        };

        foreach (var metaPath in metaCandidates)
        {
            if (!File.Exists(metaPath))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("all_draft_store", out var store) &&
                    store.ValueKind == JsonValueKind.Array)
                {
                    string? bestCustomRoot = null;
                    long bestModTime = -1;

                    foreach (var item in store.EnumerateArray())
                    {
                        if (!item.TryGetProperty("draft_root_path", out var rp) || rp.ValueKind != JsonValueKind.String)
                            continue;

                        var candidateDir = rp.GetString();
                        if (string.IsNullOrWhiteSpace(candidateDir) || !Directory.Exists(candidateDir))
                            continue;

                        long mod = item.TryGetProperty("tm_draft_modified", out var tm) && tm.TryGetInt64(out var v) ? v : 0;
                        if (mod >= bestModTime)
                        {
                            bestModTime = mod;
                            bestCustomRoot = candidateDir;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(bestCustomRoot))
                        return new CapCutRootDetection(Path.GetFullPath(bestCustomRoot), metaPath, true);
                }
            }
            catch { /* Fallback về thư mục cha bên dưới */ }

            var parentDir = Path.GetDirectoryName(metaPath)!;
            if (Directory.Exists(parentDir))
                return new CapCutRootDetection(parentDir, metaPath, true);
        }

        var defaultFolders = new[]
        {
            Path.Combine(localApp, "CapCut", "User Data", "Projects", "com.lveditor.draft"),
            Path.Combine(localApp, "CapCut Drafts"),
            @"D:\Capcut\CapCut Drafts",
            @"D:\CapCut Drafts"
        };

        foreach (var dir in defaultFolders)
        {
            if (Directory.Exists(dir))
                return new CapCutRootDetection(dir, null, true);
        }

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CapCut Drafts");
        return new CapCutRootDetection(fallback, null, false);
    }

    public static async Task<string> ExportDraftAsync(
        ProjectData project,
        string? customParentDir,
        string? preferredDraftName,
        SubtitleStyle? subtitleStyle = null,
        double origVolume = 0.20,
        double dubVolume = 1.00,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(project.SourceVideo) || !File.Exists(project.SourceVideo))
            throw new FileNotFoundException("Không tìm thấy tệp video gốc của dự án.", project.SourceVideo);

        var detected = DetectCapCutDraftsDirectory();
        string parentDir = !string.IsNullOrWhiteSpace(customParentDir)
            ? customParentDir.Trim()
            : detected.DraftsDirectory;
        Directory.CreateDirectory(parentDir);

        string rawName = string.IsNullOrWhiteSpace(preferredDraftName)
            ? $"DubStudio_{Path.GetFileNameWithoutExtension(project.SourceVideo)}"
            : preferredDraftName.Trim();
        string safeBaseName = SanitizeFolderName(rawName);
        string draftFolder = ResolveUniqueDraftFolder(parentDir, safeBaseName, out string finalDraftName);

        Directory.CreateDirectory(draftFolder);
        string resourcesDir = Path.Combine(draftFolder, "Resources");
        string dubResDir = Path.Combine(resourcesDir, "dub_audio");
        Directory.CreateDirectory(resourcesDir);
        Directory.CreateDirectory(dubResDir);
        Directory.CreateDirectory(Path.Combine(draftFolder, "adjust_mask"));
        Directory.CreateDirectory(Path.Combine(draftFolder, "common_attachment"));
        Directory.CreateDirectory(Path.Combine(draftFolder, "matting"));
        Directory.CreateDirectory(Path.Combine(draftFolder, "subdraft"));

        progress?.Report($"Đang khởi tạo cấu trúc Dự án Nháp CapCut PC '{finalDraftName}'...");

        project.EnsureVideoClipsInitialized();
        var style = subtitleStyle ?? project.SubtitleStyle ?? new SubtitleStyle();
        var (canvasW, canvasH) = project.GetOutputCanvasDimensions();
        if (canvasW <= 0) canvasW = project.VideoWidth > 0 ? project.VideoWidth : 1920;
        if (canvasH <= 0) canvasH = project.VideoHeight > 0 ? project.VideoHeight : 1080;

        double fps = project.VideoFps > 1 ? Math.Round(project.VideoFps, 2) : 30.0;
        double totalDurationSec = project.VideoClips.Count > 0
            ? Math.Max(0.2, project.VideoClips.Max(c => c.TimelineEnd))
            : Math.Max(0.2, project.VideoDuration);
        long totalDurationUs = ToUs(totalDurationSec);

        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long nowUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        string draftId = NewCapCutId();

        // Sao chép ảnh bìa dự án từ keyframes (nếu đã tách sẵn) để hiển thị đẹp trên trang chủ CapCut
        string coverPath = Path.Combine(draftFolder, "draft_cover.jpg");
        TryCopyCoverThumbnail(project.WorkspaceDir, coverPath);

        long totalMaterialBytes = new FileInfo(project.SourceVideo).Length;
        var metaMaterialItems = new JsonArray
        {
            new JsonObject
            {
                ["ai_group_type"] = "",
                ["create_time"] = nowSec,
                ["duration"] = ToUs(Math.Max(0.2, project.VideoDuration)),
                ["extra_info"] = Path.GetFileName(project.SourceVideo),
                ["file_Path"] = ToForwardPath(Path.GetFullPath(project.SourceVideo)),
                ["height"] = Math.Max(2, project.VideoHeight),
                ["id"] = Guid.NewGuid().ToString("D"),
                ["import_time"] = nowSec,
                ["import_time_ms"] = nowUs,
                ["item_source"] = 1,
                ["md5"] = "",
                ["metetype"] = "video",
                ["roughcut_time_range"] = new JsonObject { ["duration"] = ToUs(Math.Max(0.2, project.VideoDuration)), ["start"] = 0 },
                ["sub_time_range"] = new JsonObject { ["duration"] = -1, ["start"] = -1 },
                ["type"] = 0,
                ["width"] = Math.Max(2, project.VideoWidth)
            }
        };

        var videosArray = new JsonArray();
        var audiosArray = new JsonArray();
        var textsArray = new JsonArray();
        var speedsArray = new JsonArray();
        var canvasesArray = new JsonArray();
        var channelMappingsArray = new JsonArray();
        var tracksArray = new JsonArray();

        // =====================================================================
        // 1. TRACK VIDEO CHÍNH (Giữ nguyên các vết cắt, tốc độ, âm lượng, lật gương & nền mờ)
        // =====================================================================
        string mainVideoMatId = NewCapCutId();
        videosArray.Add(BuildVideoMaterialNode(
            id: mainVideoMatId,
            filePath: Path.GetFullPath(project.SourceVideo),
            width: Math.Max(2, project.VideoWidth),
            height: Math.Max(2, project.VideoHeight),
            durationUs: ToUs(Math.Max(0.2, project.VideoDuration)),
            isPhoto: false,
            hasAudio: true));

        var mainVideoSegments = new JsonArray();
        bool useBlurCanvas = project.Canvas?.HasEffectiveCanvas == true && project.Canvas.IsBlurFillEnabled;
        double fgScale = project.Canvas?.HasEffectiveCanvas == true
            ? Math.Clamp(project.Canvas.ForegroundScale, 0.50, 1.35)
            : 1.0;

        foreach (var clip in project.VideoClips.OrderBy(c => c.TimelineStart).ThenBy(c => c.Id))
        {
            ct.ThrowIfCancellationRequested();
            string speedId = NewCapCutId();
            string canvasId = NewCapCutId();
            string chanId = NewCapCutId();

            double clipSpeed = Math.Clamp(clip.Speed, 0.25, 4.0);
            speedsArray.Add(new JsonObject
            {
                ["id"] = speedId,
                ["type"] = "speed",
                ["mode"] = 0,
                ["speed"] = clipSpeed,
                ["curve_speed"] = null
            });

            canvasesArray.Add(new JsonObject
            {
                ["id"] = canvasId,
                ["type"] = useBlurCanvas ? "canvas_blur" : "canvas_color",
                ["color"] = "",
                ["blur"] = useBlurCanvas ? 0.375 : 0.0,
                ["image"] = "",
                ["album_image"] = "",
                ["image_id"] = "",
                ["image_name"] = "",
                ["source_platform"] = 0,
                ["team_id"] = ""
            });

            channelMappingsArray.Add(BuildChannelMappingNode(chanId));

            double effOrigVol = project.IsAiSubtitlesOnly
                ? (clip.IsMuted ? 0.0 : Math.Clamp(clip.Volume, 0.0, 2.0))
                : (clip.IsMuted ? 0.0 : Math.Clamp(origVolume * clip.Volume, 0.0, 2.0));

            long srcStartUs = ToUs(Math.Max(0, clip.SourceStart));
            long srcDurUs = ToUs(Math.Max(0.1, clip.SourceEnd - clip.SourceStart));
            long dstStartUs = ToUs(Math.Max(0, clip.TimelineStart));
            long dstDurUs = ToUs(Math.Max(0.1, clip.Duration));

            mainVideoSegments.Add(BuildSegmentNode(
                id: NewCapCutId(),
                materialId: mainVideoMatId,
                extraRefs: new[] { speedId, canvasId, chanId },
                srcStartUs: srcStartUs,
                srcDurUs: srcDurUs,
                dstStartUs: dstStartUs,
                dstDurUs: dstDurUs,
                speed: clipSpeed,
                volume: effOrigVol,
                includeClipTransform: true,
                scaleX: fgScale,
                scaleY: fgScale,
                transX: 0.0,
                transY: 0.0,
                flipH: clip.IsFlippedH,
                renderIndex: 0,
                trackRenderIndex: 0));
        }

        tracksArray.Add(new JsonObject
        {
            ["id"] = NewCapCutId(),
            ["type"] = "video",
            ["attribute"] = 0,
            ["flag"] = 0,
            ["segments"] = mainVideoSegments
        });

        // =====================================================================
        // 2. TRACK LOGO / ẢNH CHÈN (Nếu có lớp phủ Image trên Track 2)
        // =====================================================================
        if (project.OverlaysTrackVisible)
        {
            var imgOverlays = project.Overlays
                .Where(o => o.IsEnabled && string.Equals(o.Type, "Image", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(o.ImagePath))
                .ToList();

            if (imgOverlays.Count > 0)
            {
                var imgSegments = new JsonArray();
                foreach (var ov in imgOverlays)
                {
                    string srcImg = Path.IsPathRooted(ov.ImagePath)
                        ? ov.ImagePath
                        : Path.Combine(project.WorkspaceDir, ov.ImagePath);
                    if (!File.Exists(srcImg)) continue;

                    string copiedImg = Path.Combine(resourcesDir, $"logo_{ov.Id}_{Path.GetFileName(srcImg)}");
                    File.Copy(srcImg, copiedImg, overwrite: true);
                    totalMaterialBytes += new FileInfo(copiedImg).Length;

                    string imgMatId = NewCapCutId();
                    string speedId = NewCapCutId();
                    string chanId = NewCapCutId();
                    long durUs = ToUs(Math.Max(0.2, ov.End - ov.Start));

                    videosArray.Add(BuildVideoMaterialNode(
                        id: imgMatId,
                        filePath: copiedImg,
                        width: 512,
                        height: 512,
                        durationUs: 10_800_000_000L,
                        isPhoto: true,
                        hasAudio: false));
                    speedsArray.Add(new JsonObject { ["id"] = speedId, ["type"] = "speed", ["mode"] = 0, ["speed"] = 1.0, ["curve_speed"] = null });
                    channelMappingsArray.Add(BuildChannelMappingNode(chanId));

                    // Hệ tọa độ CapCut: tâm khung hình là (0,0), X sang phải [-1..+1], Y lên trên [+1..-1]
                    double cx = (ov.X + ov.W * 0.5 - 0.5) * 2.0;
                    double cy = (0.5 - (ov.Y + ov.H * 0.5)) * 2.0;
                    double sc = Math.Clamp(Math.Max(ov.W, ov.H), 0.08, 1.5);

                    imgSegments.Add(BuildSegmentNode(
                        id: NewCapCutId(),
                        materialId: imgMatId,
                        extraRefs: new[] { speedId, chanId },
                        srcStartUs: 0,
                        srcDurUs: durUs,
                        dstStartUs: ToUs(Math.Max(0, ov.Start)),
                        dstDurUs: durUs,
                        speed: 1.0,
                        volume: 1.0,
                        includeClipTransform: true,
                        scaleX: sc,
                        scaleY: sc,
                        transX: cx,
                        transY: cy,
                        flipH: false,
                        renderIndex: 0,
                        trackRenderIndex: 1,
                        alpha: Math.Clamp(ov.Opacity, 0.1, 1.0)));
                }

                if (imgSegments.Count > 0)
                {
                    tracksArray.Add(new JsonObject
                    {
                        ["id"] = NewCapCutId(),
                        ["type"] = "video",
                        ["attribute"] = 0,
                        ["flag"] = 0,
                        ["segments"] = imgSegments
                    });
                }
            }
        }

        // =====================================================================
        // 3. TRACK PHỤ ĐỀ TEXT (Chỉnh sửa trực tiếp phông chữ & hiệu ứng mẫu trên CapCut)
        // =====================================================================
        var orderedSegs = project.Segments
            .Where(s => s.End > s.Start + 0.04)
            .OrderBy(s => s.Start)
            .ToList();

        if (orderedSegs.Count > 0)
        {
            progress?.Report($"Đang đóng gói {orderedSegs.Count} câu phụ đề vào Track Text của CapCut...");
            var textSegments = new JsonArray();
            var (tr, tg, tb) = ParseHexToRgb01(style.TextColorHex, (1.0, 1.0, 1.0));
            var (or, og, ob) = ParseHexToRgb01(style.OutlineColorHex, (0.0, 0.0, 0.0));
            double capcutTextSize = Math.Clamp(Math.Round(style.FontSize * 0.48, 1), 6.0, 22.0);
            double strokeWidth = style.OutlineWidth > 0.1 ? Math.Clamp(Math.Round(style.OutlineWidth * 0.032, 3), 0.02, 0.16) : 0.0;
            // Quy đổi lề đáy sang hệ tọa độ Y của CapCut (-1.0 là sát mép dưới, 0.0 là chính giữa)
            double normBottomY = Math.Clamp(-0.88 + (style.BottomMargin / 260.0), -0.92, -0.15);

            foreach (var seg in orderedSegs)
            {
                string primary = string.IsNullOrWhiteSpace(seg.TranslatedText) ? seg.OriginalText : seg.TranslatedText;
                if (string.IsNullOrWhiteSpace(primary)) continue;

                string finalSubText = primary.Trim();
                if (style.IsBilingual &&
                    !string.IsNullOrWhiteSpace(seg.TranslatedText) &&
                    !string.IsNullOrWhiteSpace(seg.OriginalText) &&
                    !string.Equals(seg.TranslatedText.Trim(), seg.OriginalText.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    finalSubText = style.BilingualOriginalOnTop
                        ? $"{seg.OriginalText.Trim()}\n{seg.TranslatedText.Trim()}"
                        : $"{seg.TranslatedText.Trim()}\n{seg.OriginalText.Trim()}";
                }

                string txtMatId = NewCapCutId();
                string speedId = NewCapCutId();
                speedsArray.Add(new JsonObject { ["id"] = speedId, ["type"] = "speed", ["mode"] = 0, ["speed"] = 1.0, ["curve_speed"] = null });

                textsArray.Add(BuildTextMaterialNode(
                    id: txtMatId,
                    text: finalSubText,
                    r: tr, g: tg, b: tb,
                    outR: or, outG: og, outB: ob,
                    strokeWidth: strokeWidth,
                    fontSize: capcutTextSize,
                    bold: style.IsBold));

                long startUs = ToUs(Math.Max(0, seg.Start));
                long durUs = ToUs(Math.Max(0.12, seg.End - seg.Start));

                textSegments.Add(BuildSegmentNode(
                    id: NewCapCutId(),
                    materialId: txtMatId,
                    extraRefs: new[] { speedId },
                    srcStartUs: null,
                    srcDurUs: null,
                    dstStartUs: startUs,
                    dstDurUs: durUs,
                    speed: 1.0,
                    volume: 1.0,
                    includeClipTransform: true,
                    scaleX: 1.0,
                    scaleY: 1.0,
                    transX: 0.0,
                    transY: normBottomY,
                    flipH: false,
                    renderIndex: 14000,
                    trackRenderIndex: 2));
            }

            if (textSegments.Count > 0)
            {
                tracksArray.Add(new JsonObject
                {
                    ["id"] = NewCapCutId(),
                    ["type"] = "text",
                    ["attribute"] = 0,
                    ["flag"] = 0,
                    ["segments"] = textSegments
                });
            }
        }

        // =====================================================================
        // 4. TRACK AUDIO THUYẾT MINH AI (Từng câu audio rời đặt khớp mili-giây)
        // =====================================================================
        if (!project.IsAiSubtitlesOnly)
        {
            var audioSegments = new JsonArray();
            int copiedVoices = 0;

            foreach (var seg in orderedSegs)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(seg.AudioFile)) continue;

                string srcAudio = Path.IsPathRooted(seg.AudioFile)
                    ? seg.AudioFile
                    : Path.Combine(project.WorkspaceDir, seg.AudioFile);
                if (!File.Exists(srcAudio)) continue;

                string ext = Path.GetExtension(srcAudio);
                if (string.IsNullOrWhiteSpace(ext)) ext = ".wav";
                string destAudioName = $"dub_{seg.Id:D4}{ext}";
                string destAudioFull = Path.Combine(dubResDir, destAudioName);
                File.Copy(srcAudio, destAudioFull, overwrite: true);
                totalMaterialBytes += new FileInfo(destAudioFull).Length;
                copiedVoices++;

                double rawAudioDur = seg.TtsDuration > 0.08
                    ? seg.TtsDuration
                    : Math.Max(0.2, seg.End - seg.Start);

                long startUs = ToUs(Math.Max(0, seg.Start));
                long durUs = ToUs(rawAudioDur);

                string audMatId = NewCapCutId();
                string speedId = NewCapCutId();
                string chanId = NewCapCutId();

                audiosArray.Add(BuildAudioMaterialNode(audMatId, destAudioFull, durUs));
                speedsArray.Add(new JsonObject { ["id"] = speedId, ["type"] = "speed", ["mode"] = 0, ["speed"] = 1.0, ["curve_speed"] = null });
                channelMappingsArray.Add(BuildChannelMappingNode(chanId));

                audioSegments.Add(BuildSegmentNode(
                    id: NewCapCutId(),
                    materialId: audMatId,
                    extraRefs: new[] { speedId, chanId },
                    srcStartUs: 0,
                    srcDurUs: durUs,
                    dstStartUs: startUs,
                    dstDurUs: durUs,
                    speed: 1.0,
                    volume: Math.Clamp(dubVolume, 0.0, 2.0),
                    includeClipTransform: false,
                    scaleX: 1, scaleY: 1, transX: 0, transY: 0, flipH: false,
                    renderIndex: 0,
                    trackRenderIndex: 3));
            }

            if (audioSegments.Count > 0)
            {
                progress?.Report($"Đã sao chép {copiedVoices} tệp giọng thuyết minh vào thư mục Nháp CapCut...");
                tracksArray.Add(new JsonObject
                {
                    ["id"] = NewCapCutId(),
                    ["type"] = "audio",
                    ["attribute"] = 0,
                    ["flag"] = 0,
                    ["segments"] = audioSegments
                });
            }
        }

        // =====================================================================
        // 5. TRACK NHẠC NỀN BGM NGOÀI (Nếu có Custom BGM)
        // =====================================================================
        if (!string.IsNullOrWhiteSpace(project.CustomBgmPath) && project.CustomBgmVolume > 0.005)
        {
            string srcBgm = Path.IsPathRooted(project.CustomBgmPath)
                ? project.CustomBgmPath
                : Path.Combine(project.WorkspaceDir, project.CustomBgmPath);
            if (File.Exists(srcBgm))
            {
                string destBgm = Path.Combine(resourcesDir, $"bgm_{Path.GetFileName(srcBgm)}");
                File.Copy(srcBgm, destBgm, overwrite: true);
                totalMaterialBytes += new FileInfo(destBgm).Length;

                string bgmMatId = NewCapCutId();
                string speedId = NewCapCutId();
                string chanId = NewCapCutId();
                audiosArray.Add(BuildAudioMaterialNode(bgmMatId, destBgm, totalDurationUs));
                speedsArray.Add(new JsonObject { ["id"] = speedId, ["type"] = "speed", ["mode"] = 0, ["speed"] = 1.0, ["curve_speed"] = null });
                channelMappingsArray.Add(BuildChannelMappingNode(chanId));

                var bgmSegs = new JsonArray
                {
                    BuildSegmentNode(
                        id: NewCapCutId(),
                        materialId: bgmMatId,
                        extraRefs: new[] { speedId, chanId },
                        srcStartUs: 0,
                        srcDurUs: totalDurationUs,
                        dstStartUs: 0,
                        dstDurUs: totalDurationUs,
                        speed: 1.0,
                        volume: Math.Clamp(project.CustomBgmVolume, 0.01, 1.5),
                        includeClipTransform: false,
                        scaleX: 1, scaleY: 1, transX: 0, transY: 0, flipH: false,
                        renderIndex: 0,
                        trackRenderIndex: 4)
                };

                tracksArray.Add(new JsonObject
                {
                    ["id"] = NewCapCutId(),
                    ["type"] = "audio",
                    ["attribute"] = 0,
                    ["flag"] = 0,
                    ["segments"] = bgmSegs
                });
            }
        }

        // =====================================================================
        // 5b. TRACK HIỆU ỨNG ÂM THANH SFX REVIEW (Whoosh, Ding, Boom...)
        // =====================================================================
        if (project.SfxCues is { Count: > 0 })
        {
            var sfxSegments = new JsonArray();
            foreach (var sfx in project.SfxCues.OrderBy(x => x.TimelineStart))
            {
                if (string.IsNullOrWhiteSpace(sfx.FilePath)) continue;
                string srcSfx = Path.IsPathRooted(sfx.FilePath)
                    ? sfx.FilePath
                    : Path.Combine(project.WorkspaceDir, sfx.FilePath);
                if (!File.Exists(srcSfx)) continue;

                string destSfx = Path.Combine(resourcesDir, $"sfx_{sfx.Id}_{Path.GetFileName(srcSfx)}");
                File.Copy(srcSfx, destSfx, overwrite: true);
                totalMaterialBytes += new FileInfo(destSfx).Length;

                // Ước lượng thời lượng chuẩn PCM 44.1kHz 16-bit Mono
                double sfxDurSec = Math.Max(0.15, (new FileInfo(destSfx).Length - 44) / (44100.0 * 2.0));
                long durUs = ToUs(sfxDurSec);
                long startUs = ToUs(Math.Max(0, sfx.TimelineStart));

                string sfxMatId = NewCapCutId();
                string speedId = NewCapCutId();
                string chanId = NewCapCutId();
                audiosArray.Add(BuildAudioMaterialNode(sfxMatId, destSfx, durUs));
                speedsArray.Add(new JsonObject { ["id"] = speedId, ["type"] = "speed", ["mode"] = 0, ["speed"] = 1.0, ["curve_speed"] = null });
                channelMappingsArray.Add(BuildChannelMappingNode(chanId));

                sfxSegments.Add(BuildSegmentNode(
                    id: NewCapCutId(),
                    materialId: sfxMatId,
                    extraRefs: new[] { speedId, chanId },
                    srcStartUs: 0,
                    srcDurUs: durUs,
                    dstStartUs: startUs,
                    dstDurUs: durUs,
                    speed: 1.0,
                    volume: Math.Clamp(sfx.Volume, 0.05, 1.8),
                    includeClipTransform: false,
                    scaleX: 1, scaleY: 1, transX: 0, transY: 0, flipH: false,
                    renderIndex: 0,
                    trackRenderIndex: 5));
            }

            if (sfxSegments.Count > 0)
            {
                tracksArray.Add(new JsonObject
                {
                    ["id"] = NewCapCutId(),
                    ["type"] = "audio",
                    ["attribute"] = 0,
                    ["flag"] = 0,
                    ["segments"] = sfxSegments
                });
            }
        }

        // =====================================================================
        // 6. ĐÓNG GÓI DRAFT_CONTENT.JSON, DRAFT_META_INFO.JSON & VIRTUAL STORE
        // =====================================================================
        string ratioTag = project.Canvas?.HasCustomRatio == true
            ? project.Canvas.AspectRatio
            : "original";

        var materialsObj = BuildEmptyMaterialsShell();
        materialsObj["videos"] = videosArray;
        materialsObj["audios"] = audiosArray;
        materialsObj["texts"] = textsArray;
        materialsObj["speeds"] = speedsArray;
        materialsObj["canvases"] = canvasesArray;
        materialsObj["sound_channel_mappings"] = channelMappingsArray;

        var draftContent = new JsonObject
        {
            ["id"] = draftId,
            ["version"] = 360000,
            ["new_version"] = "151.0.0",
            ["name"] = finalDraftName,
            ["duration"] = totalDurationUs,
            ["create_time"] = nowSec,
            ["update_time"] = nowSec,
            ["fps"] = fps,
            ["is_drop_frame_timecode"] = false,
            ["color_space"] = 0,
            ["config"] = new JsonObject
            {
                ["adjust_max_index"] = 1,
                ["attachment_info"] = new JsonArray(),
                ["combination_max_index"] = 1,
                ["export_range"] = null,
                ["extract_audio_last_index"] = 1,
                ["lyrics_recognition_id"] = "",
                ["lyrics_sync"] = true,
                ["lyrics_taskinfo"] = new JsonArray(),
                ["maintrack_adsorb"] = true,
                ["material_save_mode"] = 0,
                ["multi_language_current"] = "none",
                ["multi_language_list"] = new JsonArray(),
                ["multi_language_main"] = "none",
                ["multi_language_mode"] = "none",
                ["original_sound_last_index"] = 1,
                ["record_audio_last_index"] = 1,
                ["sticker_max_index"] = 1,
                ["subtitle_keywords_config"] = null,
                ["subtitle_recognition_id"] = "",
                ["subtitle_sync"] = true,
                ["subtitle_taskinfo"] = new JsonArray(),
                ["system_font_list"] = new JsonArray(),
                ["video_mute"] = false,
                ["zoom_info_params"] = null
            },
            ["canvas_config"] = new JsonObject
            {
                ["width"] = canvasW,
                ["height"] = canvasH,
                ["ratio"] = ratioTag,
                ["background"] = null
            },
            ["tracks"] = tracksArray,
            ["group_container"] = null,
            ["materials"] = materialsObj,
            ["keyframes"] = new JsonObject
            {
                ["adjusts"] = new JsonArray(),
                ["audios"] = new JsonArray(),
                ["effects"] = new JsonArray(),
                ["filters"] = new JsonArray(),
                ["handwrites"] = new JsonArray(),
                ["stickers"] = new JsonArray(),
                ["texts"] = new JsonArray(),
                ["videos"] = new JsonArray()
            },
            ["keyframe_graph_list"] = new JsonArray(),
            ["platform"] = BuildPlatformNode(),
            ["last_modified_platform"] = BuildPlatformNode(),
            ["mutable_config"] = null,
            ["cover"] = null,
            ["retouch_cover"] = null,
            ["extra_info"] = null,
            ["relationships"] = new JsonArray(),
            ["render_index_track_mode_on"] = true,
            ["free_render_index_mode_on"] = false,
            ["static_cover_image_path"] = "",
            ["source"] = "default",
            ["time_marks"] = null,
            ["path"] = "",
            ["lyrics_effects"] = new JsonArray(),
            ["draft_type"] = "video"
        };

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        string contentJsonStr = draftContent.ToJsonString(CompactUtf8Json);
        string draftContentPath = Path.Combine(draftFolder, "draft_content.json");
        await File.WriteAllTextAsync(draftContentPath, contentJsonStr, utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(draftFolder, "draft_content.json.bak"), contentJsonStr, utf8NoBom, ct);

        var draftMeta = new JsonObject
        {
            ["cloud_draft_cover"] = true,
            ["cloud_draft_sync"] = false,
            ["cloud_package_completed_time"] = "",
            ["draft_cloud_capcut_purchase_info"] = "",
            ["draft_cloud_last_action_download"] = false,
            ["draft_cloud_package_type"] = "",
            ["draft_cloud_purchase_info"] = "",
            ["draft_cloud_template_id"] = "",
            ["draft_cloud_tutorial_info"] = "",
            ["draft_cloud_videocut_purchase_info"] = "",
            ["draft_cover"] = File.Exists(coverPath) ? "draft_cover.jpg" : "",
            ["draft_deeplink_url"] = "",
            ["draft_enterprise_info"] = new JsonObject
            {
                ["draft_enterprise_extra"] = "",
                ["draft_enterprise_id"] = "",
                ["draft_enterprise_name"] = "",
                ["enterprise_material"] = new JsonArray()
            },
            ["draft_fold_path"] = ToForwardPath(draftFolder),
            ["draft_id"] = draftId,
            ["draft_is_ae_produce"] = false,
            ["draft_is_ai_packaging_used"] = false,
            ["draft_is_ai_shorts"] = false,
            ["draft_is_ai_translate"] = false,
            ["draft_is_article_video_draft"] = false,
            ["draft_is_cloud_temp_draft"] = false,
            ["draft_is_from_deeplink"] = "false",
            ["draft_is_invisible"] = false,
            ["draft_is_web_article_video"] = false,
            ["draft_materials"] = new JsonArray
            {
                new JsonObject { ["type"] = 0, ["value"] = metaMaterialItems },
                new JsonObject { ["type"] = 1, ["value"] = new JsonArray() },
                new JsonObject { ["type"] = 2, ["value"] = new JsonArray() },
                new JsonObject { ["type"] = 3, ["value"] = new JsonArray() },
                new JsonObject { ["type"] = 6, ["value"] = new JsonArray() },
                new JsonObject { ["type"] = 7, ["value"] = new JsonArray() },
                new JsonObject { ["type"] = 8, ["value"] = new JsonArray() }
            },
            ["draft_materials_copied_info"] = new JsonArray(),
            ["draft_name"] = finalDraftName,
            ["draft_need_rename_folder"] = false,
            ["draft_new_version"] = "",
            ["draft_removable_storage_device"] = "",
            ["draft_root_path"] = ToForwardPath(parentDir),
            ["draft_segment_extra_info"] = new JsonArray(),
            ["draft_timeline_materials_size_"] = totalMaterialBytes,
            ["draft_type"] = "",
            ["tm_draft_cloud_completed"] = "",
            ["tm_draft_cloud_modified"] = 0,
            ["tm_draft_create"] = nowUs,
            ["tm_draft_modified"] = nowUs,
            ["tm_draft_removed"] = 0,
            ["tm_duration"] = totalDurationUs
        };

        await File.WriteAllTextAsync(
            Path.Combine(draftFolder, "draft_meta_info.json"),
            draftMeta.ToJsonString(CompactUtf8Json),
            utf8NoBom,
            ct);

        var virtualStore = new JsonObject
        {
            ["draft_materials"] = new JsonArray(),
            ["draft_virtual_store"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = 0,
                    ["value"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["creation_time"] = 0,
                            ["display_name"] = "",
                            ["filter_type"] = 0,
                            ["id"] = "",
                            ["import_time"] = 0,
                            ["import_time_us"] = 0,
                            ["sort_sub_type"] = 0,
                            ["sort_type"] = 0,
                            ["subdraft_filter_type"] = 0
                        }
                    }
                },
                new JsonObject { ["type"] = 1, ["value"] = new JsonArray() },
                new JsonObject { ["type"] = 2, ["value"] = new JsonArray() }
            }
        };

        await File.WriteAllTextAsync(
            Path.Combine(draftFolder, "draft_virtual_store.json"),
            virtualStore.ToJsonString(CompactUtf8Json),
            utf8NoBom,
            ct);

        // Nếu xuất đúng vào thư mục gốc của CapCut PC trên máy -> Đăng ký luôn vào danh sách trang chủ CapCut (khi CapCut không khóa file)
        if (!string.IsNullOrWhiteSpace(detected.RootMetaJsonPath) &&
            string.Equals(Path.GetFullPath(parentDir).TrimEnd('\\', '/'),
                          Path.GetFullPath(detected.DraftsDirectory).TrimEnd('\\', '/'),
                          StringComparison.OrdinalIgnoreCase))
        {
            TryRegisterDraftInRootMeta(
                detected.RootMetaJsonPath,
                draftId,
                finalDraftName,
                draftFolder,
                parentDir,
                File.Exists(coverPath) ? coverPath : string.Empty,
                totalMaterialBytes,
                nowUs,
                totalDurationUs);
        }

        progress?.Report($"Đã xuất thành công Dự án Nháp CapCut PC: {draftFolder}");
        return draftFolder;
    }

    private static void TryRegisterDraftInRootMeta(
        string rootMetaPath,
        string draftId,
        string draftName,
        string draftFolder,
        string draftRootDir,
        string coverFullPath,
        long materialsBytes,
        long nowUs,
        long durationUs)
    {
        try
        {
            // Không ghi đè root_meta_info.json nếu CapCut.exe đang chạy (tránh xung đột ghi; CapCut tự quét thư mục khi khởi động lại)
            if (Process.GetProcessesByName("CapCut").Length > 0)
                return;

            if (!File.Exists(rootMetaPath))
                return;

            var raw = File.ReadAllText(rootMetaPath, Encoding.UTF8);
            var rootNode = JsonNode.Parse(raw) as JsonObject;
            if (rootNode == null) return;

            if (rootNode["all_draft_store"] is not JsonArray storeArr)
            {
                storeArr = new JsonArray();
                rootNode["all_draft_store"] = storeArr;
            }

            string fwdFold = ToForwardPath(draftFolder);
            for (int i = storeArr.Count - 1; i >= 0; i--)
            {
                var existingFold = storeArr[i]?["draft_fold_path"]?.GetValue<string>();
                if (string.Equals(existingFold, fwdFold, StringComparison.OrdinalIgnoreCase))
                    storeArr.RemoveAt(i);
            }

            var entry = new JsonObject
            {
                ["cloud_draft_cover"] = true,
                ["cloud_draft_sync"] = false,
                ["draft_cloud_last_action_download"] = false,
                ["draft_cloud_purchase_info"] = "",
                ["draft_cloud_template_id"] = "",
                ["draft_cloud_tutorial_info"] = "",
                ["draft_cloud_videocut_purchase_info"] = "",
                ["draft_cover"] = string.IsNullOrWhiteSpace(coverFullPath) ? "" : $"{fwdFold}\\draft_cover.jpg",
                ["draft_fold_path"] = fwdFold,
                ["draft_id"] = draftId,
                ["draft_is_ai_shorts"] = false,
                ["draft_is_cloud_temp_draft"] = false,
                ["draft_is_invisible"] = false,
                ["draft_is_web_article_video"] = false,
                ["draft_json_file"] = $"{fwdFold}\\draft_content.json",
                ["draft_name"] = draftName,
                ["draft_new_version"] = "",
                ["draft_root_path"] = draftRootDir,
                ["draft_timeline_materials_size"] = materialsBytes,
                ["draft_type"] = "",
                ["draft_web_article_video_enter_from"] = "",
                ["streaming_edit_draft_ready"] = true,
                ["tm_draft_cloud_completed"] = "",
                ["tm_draft_cloud_entry_id"] = -1,
                ["tm_draft_cloud_modified"] = 0,
                ["tm_draft_cloud_parent_entry_id"] = -1,
                ["tm_draft_cloud_space_id"] = -1,
                ["tm_draft_cloud_user_id"] = -1,
                ["tm_draft_create"] = nowUs,
                ["tm_draft_modified"] = nowUs,
                ["tm_draft_removed"] = 0,
                ["tm_duration"] = durationUs
            };

            storeArr.Insert(0, entry);
            if (rootNode["draft_ids"] != null && int.TryParse(rootNode["draft_ids"]!.ToString(), out int curIds))
                rootNode["draft_ids"] = curIds + 1;

            File.Copy(rootMetaPath, rootMetaPath + ".dubstudio.bak", overwrite: true);
            File.WriteAllText(rootMetaPath, rootNode.ToJsonString(CompactUtf8Json), new UTF8Encoding(false));
        }
        catch { /* An toàn tuyệt đối: không bao giờ làm hỏng xuất nháp nếu file meta bị khóa */ }
    }

    private static void TryCopyCoverThumbnail(string workspaceDir, string destCoverJpg)
    {
        try
        {
            var kfDir = Path.Combine(workspaceDir, "keyframes");
            if (!Directory.Exists(kfDir)) return;
            var firstImg = Directory.EnumerateFiles(kfDir, "*.*")
                .FirstOrDefault(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(firstImg))
                File.Copy(firstImg, destCoverJpg, overwrite: true);
        }
        catch { }
    }

    private static JsonObject BuildEmptyMaterialsShell() => new()
    {
        ["ai_translates"] = new JsonArray(),
        ["audio_balances"] = new JsonArray(),
        ["audio_effects"] = new JsonArray(),
        ["audio_fades"] = new JsonArray(),
        ["audio_pannings"] = new JsonArray(),
        ["audio_pitch_shifts"] = new JsonArray(),
        ["audio_track_indexes"] = new JsonArray(),
        ["audios"] = new JsonArray(),
        ["beats"] = new JsonArray(),
        ["canvases"] = new JsonArray(),
        ["chromas"] = new JsonArray(),
        ["color_curves"] = new JsonArray(),
        ["common_mask"] = new JsonArray(),
        ["digital_human_model_dressing"] = new JsonArray(),
        ["digital_humans"] = new JsonArray(),
        ["drafts"] = new JsonArray(),
        ["effects"] = new JsonArray(),
        ["flowers"] = new JsonArray(),
        ["green_screens"] = new JsonArray(),
        ["handwrites"] = new JsonArray(),
        ["hsl"] = new JsonArray(),
        ["hsl_curves"] = new JsonArray(),
        ["images"] = new JsonArray(),
        ["log_color_wheels"] = new JsonArray(),
        ["loudnesses"] = new JsonArray(),
        ["manual_beautys"] = new JsonArray(),
        ["manual_deformations"] = new JsonArray(),
        ["material_animations"] = new JsonArray(),
        ["material_colors"] = new JsonArray(),
        ["multi_language_refs"] = new JsonArray(),
        ["placeholder_infos"] = new JsonArray(),
        ["placeholders"] = new JsonArray(),
        ["plugin_effects"] = new JsonArray(),
        ["primary_color_wheels"] = new JsonArray(),
        ["realtime_denoises"] = new JsonArray(),
        ["shapes"] = new JsonArray(),
        ["smart_crops"] = new JsonArray(),
        ["smart_relights"] = new JsonArray(),
        ["sound_channel_mappings"] = new JsonArray(),
        ["speeds"] = new JsonArray(),
        ["stickers"] = new JsonArray(),
        ["tail_leaders"] = new JsonArray(),
        ["text_templates"] = new JsonArray(),
        ["texts"] = new JsonArray(),
        ["time_marks"] = new JsonArray(),
        ["transitions"] = new JsonArray(),
        ["video_effects"] = new JsonArray(),
        ["video_radius"] = new JsonArray(),
        ["video_shadows"] = new JsonArray(),
        ["video_strokes"] = new JsonArray(),
        ["video_trackings"] = new JsonArray(),
        ["videos"] = new JsonArray(),
        ["vocal_beautifys"] = new JsonArray(),
        ["vocal_separations"] = new JsonArray()
    };

    private static JsonObject BuildPlatformNode() => new()
    {
        ["app_id"] = 359289,
        ["app_source"] = "cc",
        ["app_version"] = "5.5.0",
        ["device_id"] = "dubstudio_pc",
        ["hard_disk_id"] = "",
        ["mac_address"] = "",
        ["os"] = "windows",
        ["os_version"] = "10.0.22631"
    };

    private static JsonObject BuildChannelMappingNode(string id) => new()
    {
        ["id"] = id,
        ["type"] = "",
        ["audio_channel_mapping"] = 0,
        ["is_config_open"] = false
    };

    private static JsonObject BuildVideoMaterialNode(
        string id,
        string filePath,
        int width,
        int height,
        long durationUs,
        bool isPhoto,
        bool hasAudio) => new()
    {
        ["id"] = id,
        ["type"] = isPhoto ? "photo" : "video",
        ["duration"] = durationUs,
        ["path"] = ToForwardPath(filePath),
        ["media_path"] = "",
        ["local_id"] = "",
        ["has_audio"] = hasAudio,
        ["reverse_path"] = "",
        ["intensifies_path"] = "",
        ["reverse_intensifies_path"] = "",
        ["intensifies_audio_path"] = "",
        ["cartoon_path"] = "",
        ["width"] = width,
        ["height"] = height,
        ["category_id"] = "",
        ["category_name"] = "local",
        ["material_id"] = "",
        ["material_name"] = Path.GetFileName(filePath),
        ["material_url"] = "",
        ["crop"] = new JsonObject
        {
            ["upper_left_x"] = 0.0,
            ["upper_left_y"] = 0.0,
            ["upper_right_x"] = 1.0,
            ["upper_right_y"] = 0.0,
            ["lower_left_x"] = 0.0,
            ["lower_left_y"] = 1.0,
            ["lower_right_x"] = 1.0,
            ["lower_right_y"] = 1.0
        },
        ["crop_ratio"] = "free",
        ["audio_fade"] = null,
        ["crop_scale"] = 1.0,
        ["extra_type_option"] = 0,
        ["source"] = 0,
        ["source_platform"] = 0,
        ["formula_id"] = "",
        ["check_flag"] = 62978047,
        ["local_material_id"] = Guid.NewGuid().ToString("D"),
        ["aigc_type"] = "none"
    };

    private static JsonObject BuildAudioMaterialNode(string id, string filePath, long durationUs) => new()
    {
        ["id"] = id,
        ["type"] = "extract_music",
        ["name"] = Path.GetFileName(filePath),
        ["duration"] = durationUs,
        ["path"] = ToForwardPath(filePath),
        ["category_name"] = "local",
        ["wave_points"] = new JsonArray(),
        ["music_id"] = Guid.NewGuid().ToString("D"),
        ["app_id"] = 0,
        ["text_id"] = "",
        ["tone_type"] = "",
        ["source_platform"] = 0,
        ["video_id"] = "",
        ["effect_id"] = "",
        ["resource_id"] = "",
        ["third_resource_id"] = "",
        ["category_id"] = "",
        ["intensifies_path"] = "",
        ["formula_id"] = "",
        ["check_flag"] = 1,
        ["team_id"] = "",
        ["local_material_id"] = Guid.NewGuid().ToString("D"),
        ["copyright_limit_type"] = "none"
    };

    private static JsonObject BuildTextMaterialNode(
        string id,
        string text,
        double r, double g, double b,
        double outR, double outG, double outB,
        double strokeWidth,
        double fontSize,
        bool bold)
    {
        var strokesArr = new JsonArray();
        if (strokeWidth > 0.005)
        {
            strokesArr.Add(new JsonObject
            {
                ["content"] = new JsonObject
                {
                    ["render_type"] = "solid",
                    ["solid"] = new JsonObject
                    {
                        ["color"] = new JsonArray(outR, outG, outB)
                    }
                },
                ["width"] = strokeWidth
            });
        }

        var innerContent = new JsonObject
        {
            ["text"] = text,
            ["styles"] = new JsonArray
            {
                new JsonObject
                {
                    ["fill"] = new JsonObject
                    {
                        ["content"] = new JsonObject
                        {
                            ["render_type"] = "solid",
                            ["solid"] = new JsonObject
                            {
                                ["color"] = new JsonArray(r, g, b)
                            }
                        }
                    },
                    ["strokes"] = strokesArr,
                    ["size"] = fontSize,
                    ["bold"] = bold,
                    ["range"] = new JsonArray(0, text.Length)
                }
            }
        };

        return new JsonObject
        {
            ["id"] = id,
            ["name"] = NewCapCutId(),
            ["type"] = "subtitle",
            ["content"] = innerContent.ToJsonString(CompactUtf8Json),
            ["alignment"] = 1,
            ["typesetting"] = 0,
            ["letter_spacing"] = 0.0,
            ["line_spacing"] = 0.02,
            ["line_feed"] = 1,
            ["line_max_width"] = 0.84,
            ["force_apply_line_max_width"] = true,
            ["check_flag"] = strokeWidth > 0.005 ? 47 : 7,
            ["text_size"] = 30,
            ["font_size"] = fontSize,
            ["bold_width"] = bold ? 0.008 : 0.0,
            ["italic_degree"] = 0,
            ["underline"] = false,
            ["global_alpha"] = 1.0,
            ["has_shadow"] = false,
            ["background_alpha"] = 1.0,
            ["add_type"] = 1,
            ["recognize_text"] = text,
            ["language"] = "vi-VN",
            ["fonts"] = new JsonArray(),
            ["fixed_width"] = -1.0,
            ["fixed_height"] = -1.0,
            ["group_id"] = "dubstudio_sub_group"
        };
    }

    private static JsonObject BuildSegmentNode(
        string id,
        string materialId,
        IEnumerable<string> extraRefs,
        long? srcStartUs,
        long? srcDurUs,
        long dstStartUs,
        long dstDurUs,
        double speed,
        double volume,
        bool includeClipTransform,
        double scaleX,
        double scaleY,
        double transX,
        double transY,
        bool flipH,
        int renderIndex,
        int trackRenderIndex,
        double alpha = 1.0)
    {
        var refsArr = new JsonArray();
        foreach (var r in extraRefs)
            refsArr.Add(r);

        JsonNode? srcRange = (srcStartUs.HasValue && srcDurUs.HasValue)
            ? new JsonObject { ["start"] = srcStartUs.Value, ["duration"] = srcDurUs.Value }
            : null;

        JsonNode? clipNode = includeClipTransform
            ? new JsonObject
            {
                ["scale"] = new JsonObject { ["x"] = scaleX, ["y"] = scaleY },
                ["rotation"] = 0.0,
                ["transform"] = new JsonObject { ["x"] = transX, ["y"] = transY },
                ["flip"] = new JsonObject { ["vertical"] = false, ["horizontal"] = flipH },
                ["alpha"] = alpha
            }
            : null;

        JsonNode? uniformNode = includeClipTransform
            ? new JsonObject { ["on"] = true, ["value"] = 1.0 }
            : null;

        return new JsonObject
        {
            ["id"] = id,
            ["source_timerange"] = srcRange,
            ["target_timerange"] = new JsonObject { ["start"] = dstStartUs, ["duration"] = dstDurUs },
            ["render_timerange"] = new JsonObject { ["start"] = 0, ["duration"] = 0 },
            ["desc"] = "",
            ["state"] = 0,
            ["speed"] = speed,
            ["is_loop"] = false,
            ["is_tone_modify"] = false,
            ["reverse"] = false,
            ["intensifies_audio"] = false,
            ["cartoon"] = false,
            ["volume"] = volume,
            ["last_nonzero_volume"] = volume > 0.001 ? volume : 1.0,
            ["clip"] = clipNode,
            ["uniform_scale"] = uniformNode,
            ["material_id"] = materialId,
            ["extra_material_refs"] = refsArr,
            ["render_index"] = renderIndex,
            ["keyframe_refs"] = new JsonArray(),
            ["enable_lut"] = true,
            ["enable_adjust"] = true,
            ["enable_hsl"] = false,
            ["visible"] = true,
            ["group_id"] = "",
            ["enable_color_curves"] = true,
            ["enable_hsl_curves"] = true,
            ["track_render_index"] = trackRenderIndex,
            ["hdr_settings"] = includeClipTransform && renderIndex == 0
                ? new JsonObject { ["mode"] = 1, ["intensity"] = 1.0, ["nits"] = 1000 }
                : null,
            ["enable_color_wheels"] = true,
            ["track_attribute"] = 0,
            ["is_placeholder"] = false,
            ["template_id"] = "",
            ["enable_smart_color_adjust"] = false,
            ["template_scene"] = "default",
            ["common_keyframes"] = new JsonArray(),
            ["caption_info"] = null,
            ["responsive_layout"] = new JsonObject
            {
                ["enable"] = false,
                ["target_follow"] = "",
                ["size_layout"] = 0,
                ["horizontal_pos_layout"] = 0,
                ["vertical_pos_layout"] = 0
            },
            ["enable_color_match_adjust"] = false,
            ["enable_color_correct_adjust"] = false,
            ["enable_adjust_mask"] = false,
            ["raw_segment_id"] = "",
            ["lyric_keyframes"] = null,
            ["enable_video_mask"] = true,
            ["digital_human_template_group_id"] = "",
            ["color_correct_alg_result"] = "",
            ["source"] = "segmentsourcenormal"
        };
    }

    private static (double R, double G, double B) ParseHexToRgb01(string? hex, (double, double, double) fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string clean = hex.Trim().TrimStart('#');
        if (clean.Length == 8) clean = clean[2..];
        if (clean.Length != 6) return fallback;

        if (int.TryParse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r) &&
            int.TryParse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g) &&
            int.TryParse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b))
        {
            return (Math.Round(r / 255.0, 4), Math.Round(g / 255.0, 4), Math.Round(b / 255.0, 4));
        }
        return fallback;
    }

    private static long ToUs(double seconds) =>
        Math.Max(0L, (long)Math.Round(seconds * MicrosPerSec));

    private static string NewCapCutId() =>
        Guid.NewGuid().ToString("D").ToUpperInvariant();

    private static string ToForwardPath(string path) =>
        path.Replace('\\', '/');

    private static string SanitizeFolderName(string raw)
    {
        var sb = new StringBuilder();
        var invalid = Path.GetInvalidFileNameChars();
        foreach (char c in raw)
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        string res = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(res) ? $"DubStudio_Draft_{DateTime.Now:MMdd_HHmm}" : res;
    }

    private static string ResolveUniqueDraftFolder(string parentDir, string baseName, out string chosenName)
    {
        chosenName = baseName;
        string candidate = Path.Combine(parentDir, chosenName);
        int idx = 2;
        while (Directory.Exists(candidate))
        {
            chosenName = $"{baseName} ({idx})";
            candidate = Path.Combine(parentDir, chosenName);
            idx++;
        }
        return candidate;
    }
}
