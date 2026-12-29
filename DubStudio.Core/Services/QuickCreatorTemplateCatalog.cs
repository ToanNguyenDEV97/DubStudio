using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public sealed record QuickCreatorTemplateInfo(
    string Id,
    string BadgeIcon,
    string Title,
    string ShortChipLabel,
    string Subtitle,
    string WorkMode,
    string? PreferredSourceLang,
    string TranslateStyleTag,
    string ContextNote,
    bool MultiVoiceMode,
    bool UseOcrRecognition,
    string PreferredVoiceId,
    double OrigVolume,
    double DubVolume);

/// <summary>
/// Kho Mẫu Dựng Nhanh 1 Chạm tối ưu riêng cho người dùng làm Review Phim TikTok/Douyin &amp; Reup đa nền tảng.
/// Tự thiết lập đồng bộ: Chế độ làm việc, Tỉ lệ khung &amp; Nền mờ, Khung làm mờ che sub cứng gốc, Bộ lọc Reup, Phong cách dịch &amp; Phụ đề.
/// </summary>
public static class QuickCreatorTemplateCatalog
{
    public static readonly IReadOnlyList<QuickCreatorTemplateInfo> All = new List<QuickCreatorTemplateInfo>
    {
        new(
            Id: "tiktok_review",
            BadgeIcon: "📱",
            Title: "Review Phim TikTok / Douyin (9:16 Nền mờ + Che sub gốc)",
            ShortChipLabel: "📱 Review TikTok 9:16",
            Subtitle: "Tự dựng khung dọc 9:16 nền mờ, đặt sẵn khung mờ che sub cứng gốc, giọng Nam Minh & văn phong Review cuốn hút.",
            WorkMode: "Dubbing",
            PreferredSourceLang: null,
            TranslateStyleTag: "review",
            ContextNote: "Video review tóm tắt phim ngắn TikTok/Douyin: câu gọn gàng, cuốn hút, tự nhiên, xưng mình - các bạn.",
            MultiVoiceMode: false,
            UseOcrRecognition: false,
            PreferredVoiceId: "vi-VN-NamMinhNeural",
            OrigVolume: 0.18,
            DubVolume: 1.05),

        new(
            Id: "douyin_drama",
            BadgeIcon: "⚔",
            Title: "Phim Ngắn / Cổ Trang Douyin (Phân vai Đa Nhân Vật)",
            ShortChipLabel: "⚔ Cổ trang / Phân vai",
            Subtitle: "Khung 9:16 nền mờ + che sub Trung gốc, tự bật Phân vai nhiều giọng Nam/Nữ & xưng hô cổ trang/phim ngắn.",
            WorkMode: "Dubbing",
            PreferredSourceLang: "zh",
            TranslateStyleTag: "historical",
            ContextNote: "Phim ngắn Trung Quốc / cổ trang tiên hiệp: dịch mượt đúng cảm xúc, giữ xưng hô ta - ngươi, huynh - muội hoặc tổng tài chuẩn ngữ cảnh.",
            MultiVoiceMode: true,
            UseOcrRecognition: false,
            PreferredVoiceId: "vi-VN-NamMinhNeural",
            OrigVolume: 0.20,
            DubVolume: 1.05),

        new(
            Id: "reup_shield",
            BadgeIcon: "🛡",
            Title: "Reup Đa Nền Tảng — Lách Bản Quyền 1 Chạm",
            ShortChipLabel: "🛡 Reup Lách Bản Quyền",
            Subtitle: "Tự bật Lật gương ngang + Viền mờ 4 cạnh 88% + Bộ lọc màu Tươi mới + Nhịp tốc độ 1.04x tự nhiên.",
            WorkMode: "Dubbing",
            PreferredSourceLang: null,
            TranslateStyleTag: "default",
            ContextNote: "Dịch tự nhiên, mạch lạc như người thuyết minh thực tế, giữ nhất quán đại từ xưng hô.",
            MultiVoiceMode: false,
            UseOcrRecognition: false,
            PreferredVoiceId: "vi-VN-NamMinhNeural",
            OrigVolume: 0.18,
            DubVolume: 1.05),

        new(
            Id: "youtube_16x9",
            BadgeIcon: "🎬",
            Title: "Reup & Tổng Hợp YouTube / Facebook Ngang (16:9)",
            ShortChipLabel: "🎬 YouTube Ngang 16:9",
            Subtitle: "Đưa mọi video dọc/vuông vào khung ngang 16:9 nền mờ chuyên nghiệp, phụ đề vàng điện ảnh & thuyết minh rõ nét.",
            WorkMode: "Dubbing",
            PreferredSourceLang: null,
            TranslateStyleTag: "movie",
            ContextNote: "Phim & video tổng hợp YouTube/Facebook: thoại tự nhiên đúng khẩu ngữ đời thường, mạch lạc dễ nghe.",
            MultiVoiceMode: false,
            UseOcrRecognition: false,
            PreferredVoiceId: "vi-VN-NamMinhNeural",
            OrigVolume: 0.20,
            DubVolume: 1.00),

        new(
            Id: "ocr_hardsub",
            BadgeIcon: "🔍",
            Title: "Video Chỉ Có Chữ In Cứng — Quét OCR & Che Chữ Cũ",
            ShortChipLabel: "🔍 Quét Sub Cứng OCR",
            Subtitle: "Chuyển Bước 1 sang PaddleOCR v5 khoanh vùng sub gốc + tự đặt khung làm mờ đè lên chữ ngoại ngữ cũ.",
            WorkMode: "Dubbing",
            PreferredSourceLang: "zh",
            TranslateStyleTag: "review",
            ContextNote: "Video kiến thức / review Douyin có phụ đề cứng: dịch ngắn gọn, tự nhiên, súc tích vừa khít thời lượng chữ hiện trên màn hình.",
            MultiVoiceMode: false,
            UseOcrRecognition: true,
            PreferredVoiceId: "vi-VN-HoaiMyNeural",
            OrigVolume: 0.22,
            DubVolume: 1.05),

        new(
            Id: "bilingual_sub",
            BadgeIcon: "🎓",
            Title: "Phụ Đề Song Ngữ Siêu Tốc (Giữ 100% Âm Gốc)",
            ShortChipLabel: "🎓 Phụ đề Song ngữ",
            Subtitle: "Bỏ qua TTS chạy cực nhanh, giữ nguyên nhạc/giọng gốc & hiển thị song ngữ Việt - Ngoại ngữ đẹp mắt.",
            WorkMode: "AiSubtitles",
            PreferredSourceLang: null,
            TranslateStyleTag: "default",
            ContextNote: "Dịch chuẩn xác, cô đọng để hiển thị phụ đề song ngữ song song với câu gốc.",
            MultiVoiceMode: false,
            UseOcrRecognition: false,
            PreferredVoiceId: "vi-VN-HoaiMyNeural",
            OrigVolume: 1.00,
            DubVolume: 1.00)
    };

    public static QuickCreatorTemplateInfo? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return All.FirstOrDefault(t => string.Equals(t.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static void ApplySubtitleStylePreset(string templateId, SubtitleStyle style)
    {
        style.IsVisible = true;
        switch (templateId.ToLowerInvariant())
        {
            case "tiktok_review":
            case "ocr_hardsub":
                style.IsBilingual = false;
                style.TextColorHex = "#FFFFFF";
                style.OutlineColorHex = "#000000";
                style.OutlineWidth = 3.0;
                style.BackgroundColorHex = "#000000";
                style.BackgroundOpacity = 0.80;
                style.FontSize = 25;
                style.IsBold = true;
                style.BottomMargin = 54;
                break;

            case "douyin_drama":
                style.IsBilingual = false;
                style.TextColorHex = "#F5D06B";
                style.OutlineColorHex = "#000000";
                style.OutlineWidth = 2.6;
                style.BackgroundColorHex = "#000000";
                style.BackgroundOpacity = 0.65;
                style.FontSize = 24;
                style.IsBold = true;
                style.BottomMargin = 52;
                break;

            case "youtube_16x9":
                style.IsBilingual = false;
                style.TextColorHex = "#E5B84B";
                style.OutlineColorHex = "#000000";
                style.OutlineWidth = 2.2;
                style.BackgroundColorHex = "#000000";
                style.BackgroundOpacity = 0.55;
                style.FontSize = 22;
                style.IsBold = true;
                style.BottomMargin = 36;
                break;

            case "bilingual_sub":
                style.IsBilingual = true;
                style.BilingualOriginalOnTop = false;
                style.TextColorHex = "#F5D06B";
                style.SecondaryTextColorHex = "#E4E4EC";
                style.OutlineColorHex = "#000000";
                style.OutlineWidth = 2.4;
                style.BackgroundColorHex = "#000000";
                style.BackgroundOpacity = 0.68;
                style.FontSize = 22;
                style.IsBold = true;
                style.BottomMargin = 42;
                break;

            case "reup_shield":
                // Giữ kiểu chữ rõ nét chống chìm trên nền viền mờ
                style.OutlineColorHex = "#000000";
                if (style.OutlineWidth < 2.2) style.OutlineWidth = 2.6;
                style.IsBold = true;
                break;
        }
    }

    /// <summary>
    /// Áp dụng biến đổi NLE (Khung hình Nền mờ, Khung che sub cứng tính theo đúng tọa độ vùng video hiển thị, Lật gương, Tốc độ &amp; Màu Reup) lên dự án đang mở.
    /// </summary>
    public static void ApplyVisualEffectsToProject(string templateId, ProjectData project, SubtitleStyle style)
    {
        var tmpl = GetById(templateId);
        if (tmpl == null) return;

        ApplySubtitleStylePreset(templateId, style);
        project.SubtitleStyle = style;
        project.WorkMode = tmpl.WorkMode;
        project.ContextNote = tmpl.ContextNote;
        if (!string.IsNullOrWhiteSpace(tmpl.PreferredSourceLang))
            project.SourceLang = tmpl.PreferredSourceLang;

        project.EnsureVideoClipsInitialized();
        project.Canvas ??= new VideoCanvasConfig();
        project.ColorGrade ??= new VideoColorConfig();

        string key = templateId.ToLowerInvariant();
        switch (key)
        {
            case "tiktok_review":
            case "douyin_drama":
                project.Canvas.AspectRatio = "9:16";
                project.Canvas.IsBlurFillEnabled = true;
                project.Canvas.BlurStrength = 28;
                project.Canvas.ForegroundScale = 1.0;
                project.Canvas.BackgroundDim = 0.18;
                EnsureSmartHardsubBlurOverlay(project, label: "Che sub cứng gốc");
                break;

            case "youtube_16x9":
                project.Canvas.AspectRatio = "16:9";
                project.Canvas.IsBlurFillEnabled = true;
                project.Canvas.BlurStrength = 30;
                project.Canvas.ForegroundScale = 1.0;
                project.Canvas.BackgroundDim = 0.20;
                break;

            case "ocr_hardsub":
                EnsureSmartHardsubBlurOverlay(project, label: "Vùng OCR & Che sub gốc");
                break;

            case "reup_shield":
                // 1) Lật ngang gương & nhích nhịp 1.04x tự nhiên cho toàn bộ clip trên Timeline
                double cursor = 0.0;
                foreach (var clip in project.VideoClips.OrderBy(c => c.TimelineStart).ThenBy(c => c.Id))
                {
                    clip.IsFlippedH = true;
                    if (Math.Abs(clip.Speed - 1.0) < 0.015)
                        clip.Speed = 1.04;
                    clip.TimelineStart = Math.Round(cursor, 3);
                    cursor += clip.Duration;
                }
                if (project.VideoClips.Count == 1)
                {
                    project.TrimStart = project.VideoClips[0].SourceStart;
                    project.TrimEnd = project.VideoClips[0].SourceEnd;
                }

                // 2) Bật Viền mờ 4 cạnh 88% (giữ nguyên tỉ lệ hiện có hoặc Original)
                project.Canvas.IsBlurFillEnabled = true;
                project.Canvas.ForegroundScale = 0.88;
                project.Canvas.BlurStrength = 26;
                project.Canvas.BackgroundDim = 0.16;

                // 3) Áp dụng bộ lọc màu Tươi mới Reup (AntiIdFresh) để làm mới pixel & tăng độ trong trẻo
                project.ColorGrade.ApplyPreset("AntiIdFresh");
                break;

            case "bilingual_sub":
                // Không ép đổi tỉ lệ gốc để giữ nguyên khung hình của MV/bài giảng
                break;
        }
    }

    private static void EnsureSmartHardsubBlurOverlay(ProjectData project, string label)
    {
        double totalDur = project.VideoClips.Count > 0
            ? Math.Max(1.0, project.VideoClips.Max(c => c.TimelineEnd))
            : Math.Max(1.0, project.VideoDuration);

        project.EnsureOverlaysInitialized(totalDur);
        project.OverlaysTrackVisible = true;

        // Tính đúng vị trí khung video thực tế nằm bên trong Canvas (kể cả khi video ngang 16:9 đặt trong nền mờ dọc 9:16!)
        var (fnx, fny, fnw, fnh) = project.GetForegroundRectInCanvas();
        double bx = Math.Round(Math.Clamp(fnx + fnw * 0.07, 0.02, 0.88), 4);
        double bw = Math.Round(Math.Clamp(fnw * 0.86, 0.10, 1.0 - bx), 4);
        double bh = Math.Round(Math.Clamp(fnh * 0.135, 0.055, 0.24), 4);
        double by = Math.Round(Math.Clamp(fny + fnh * 0.775, 0.05, 1.0 - bh), 4);

        var existing = project.Overlays.FirstOrDefault(o =>
            string.Equals(o.Type, "Blur", StringComparison.OrdinalIgnoreCase) && o.IsEnabled);

        if (existing != null)
        {
            existing.Start = 0.0;
            existing.End = Math.Round(totalDur, 3);
            existing.X = bx;
            existing.Y = by;
            existing.W = bw;
            existing.H = bh;
            existing.Label = label;
            if (existing.BlurStrength < 12) existing.BlurStrength = 16;
        }
        else
        {
            int nextId = project.Overlays.Count == 0 ? 1 : project.Overlays.Max(o => o.Id) + 1;
            project.Overlays.Add(new VideoOverlayItem
            {
                Id = nextId,
                Type = "Blur",
                Label = label,
                IsEnabled = true,
                Start = 0.0,
                End = Math.Round(totalDur, 3),
                X = bx,
                Y = by,
                W = bw,
                H = bh,
                Opacity = 1.0,
                BlurStrength = 16
            });
        }

        project.BlurEnabled = true;
        project.BlurX = bx;
        project.BlurY = by;
        project.BlurW = bw;
        project.BlurH = bh;
    }
}
