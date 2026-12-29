using System.IO;
using System.Windows;
using System.Windows.Controls;
using DubStudio.Core.Models;
using DubStudio.Engines.Exporters;
using Microsoft.Win32;

namespace DubStudio.App.Views;

public partial class ExportVideoWindow : Window
{
    private readonly ProjectData _project;
    private readonly double _editedDuration;
    private readonly string _normalExportDir;
    private readonly CapCutRootDetection _capcutDetection;

    public ExportOptions ResultOptions { get; private set; } = new();

    public ExportVideoWindow(
        ProjectData project,
        AppConfig config,
        SubtitleStyle activeStyle,
        double origVolume,
        double dubVolume,
        double editedDuration)
    {
        InitializeComponent();
        _project = project;
        _editedDuration = Math.Max(0.1, editedDuration > 0 ? editedDuration : project.VideoDuration);

        var baseName = Path.GetFileNameWithoutExtension(project.SourceVideo);
        string suffix = project.IsAiSubtitlesOnly ? "sub" : "dub";
        TxtFileName.Text = $"{baseName}_{suffix}_{DateTime.Now:yyyyMMdd_HHmm}";
        _normalExportDir = !string.IsNullOrWhiteSpace(config.CustomExportDirectory)
            ? config.CustomExportDirectory
            : project.WorkspaceDir;
        _capcutDetection = CapCutDraftExporter.DetectCapCutDraftsDirectory();
        TxtOutputDir.Text = _normalExportDir;

        double initOrig = project.IsAiSubtitlesOnly ? 1.0 : origVolume;
        double initDub = project.IsAiSubtitlesOnly ? 0.0 : dubVolume;
        SliderExpOrigVol.Value = Math.Clamp(initOrig, 0, 1);
        SliderExpDubVol.Value = Math.Clamp(initDub, 0, 1.5);
        TxtExpOrigVol.Text = $"{SliderExpOrigVol.Value * 100:0}%";
        TxtExpDubVol.Text = $"{SliderExpDubVol.Value * 100:0}%";
        SliderExpDubVol.IsEnabled = !project.IsAiSubtitlesOnly;

        RadExportSubOnly.IsEnabled = project.Segments.Count > 0;

        ChkBurnSub.IsChecked = activeStyle.IsVisible && project.Segments.Count > 0;
        ChkBurnSub.IsEnabled = project.Segments.Count > 0;
        ChkExportSrt.IsChecked = project.Segments.Count > 0;
        ChkExportSrt.IsEnabled = project.Segments.Count > 0;
        project.EnsureOverlaysInitialized(_editedDuration);
        bool hasAnyOverlay = project.OverlaysTrackVisible &&
                             (project.Overlays.Any(o => o.IsEnabled) || project.BlurEnabled);
        ChkApplyBlur.IsChecked = hasAnyOverlay;
        ChkApplyBlur.IsEnabled = hasAnyOverlay;

        bool hasCrop = project.Crop?.HasEffectiveCrop == true;
        ChkApplyCrop.IsChecked = hasCrop;
        ChkApplyCrop.IsEnabled = hasCrop;

        bool hasCanvas = project.Canvas?.HasEffectiveCanvas == true;
        ChkApplyCanvas.IsChecked = hasCanvas;
        ChkApplyCanvas.IsEnabled = hasCanvas;

        bool hasColor = project.ColorGrade?.HasEffectiveColorGrade == true;
        ChkApplyColor.IsChecked = hasColor;
        ChkApplyColor.IsEnabled = hasColor;

        bool hasCustomBgm = !string.IsNullOrWhiteSpace(project.CustomBgmPath);
        ChkApplyCustomBgm.IsChecked = hasCustomBgm;
        ChkApplyCustomBgm.IsEnabled = hasCustomBgm;

        var (outCanvasW, outCanvasH) = project.GetOutputCanvasDimensions();
        int clipCount = Math.Max(1, project.VideoClips.Count);
        int ovCount = project.OverlaysTrackVisible ? project.Overlays.Count(o => o.IsEnabled) : 0;
        string dimSummary = (hasCrop || hasCanvas)
            ? $"{project.VideoWidth}×{project.VideoHeight} → {outCanvasW}×{outCanvasH}"
            : $"{project.VideoWidth}×{project.VideoHeight}";
        string ovSummary = ovCount > 0 ? $" · {ovCount} lớp phủ" : "";
        TxtProjectSummary.Text =
            $"{dimSummary} · {project.VideoFps:0.##} fps · {clipCount} đoạn video{ovSummary} · {project.Segments.Count} câu phụ đề";

        UpdateEstimatePreview();
    }

    private static string GetSelectedTag(ComboBox combo, string fallback) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private static int GetSelectedIntTag(ComboBox combo, int fallback) =>
        int.TryParse(GetSelectedTag(combo, fallback.ToString()), out var val) ? val : fallback;

    private string GetCurrentExportTargetMode()
    {
        if (RadExportCapCutDraft?.IsChecked == true) return "CapCutDraft";
        if (RadExportAudioOnly?.IsChecked == true) return "AudioOnly";
        if (RadExportSubOnly?.IsChecked == true) return "SubtitlesOnly";
        return "Video";
    }

    private void ExportMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || CmbFormat == null) return;
        string mode = GetCurrentExportTargetMode();

        CmbFormat.Items.Clear();
        if (mode == "CapCutDraft")
        {
            CmbFormat.Items.Add(new ComboBoxItem { Tag = "capcut", Content = "CAPCUT", IsSelected = true });
            CmbFormat.IsEnabled = false;
            TxtOutputDir.Text = _capcutDetection.DraftsDirectory;

            CardVideoSettings.Visibility = Visibility.Collapsed;
            RowAudioEncoding.Visibility = Visibility.Collapsed;
            RowAudioMixSliders.Visibility = Visibility.Visible;
            TxtCard3Header.Text = "ÂM LƯỢNG TRACK ĐƯA SANG DỰ ÁN NHÁP CAPCUT PC";
            ChkBurnSub.Visibility = Visibility.Collapsed;
            ChkExportSrt.Visibility = Visibility.Collapsed;
            ChkApplyBlur.Visibility = Visibility.Collapsed;
            ChkApplyCrop.Visibility = Visibility.Collapsed;
            ChkApplyCanvas.Visibility = Visibility.Collapsed;
            ChkApplyColor.Visibility = Visibility.Collapsed;
            ChkApplyCustomBgm.Visibility = Visibility.Collapsed;
        }
        else if (mode == "AudioOnly")
        {
            if (string.Equals(TxtOutputDir.Text, _capcutDetection.DraftsDirectory, StringComparison.OrdinalIgnoreCase))
                TxtOutputDir.Text = _normalExportDir;
            CmbFormat.Items.Add(new ComboBoxItem { Tag = "mp3", Content = "MP3", IsSelected = true });
            CmbFormat.Items.Add(new ComboBoxItem { Tag = "wav", Content = "WAV" });
            CmbFormat.IsEnabled = true;

            CardVideoSettings.Visibility = Visibility.Collapsed;
            RowAudioEncoding.Visibility = Visibility.Visible;
            RowAudioMixSliders.Visibility = Visibility.Visible;
            TxtCard3Header.Text = "ÂM THANH TRỘN & TỆP KÈM THEO";
            ChkBurnSub.Visibility = Visibility.Collapsed;
            ChkApplyBlur.Visibility = Visibility.Collapsed;
            ChkApplyCrop.Visibility = Visibility.Collapsed;
            ChkApplyCanvas.Visibility = Visibility.Collapsed;
            ChkApplyColor.Visibility = Visibility.Collapsed;
            ChkApplyCustomBgm.Visibility = Visibility.Visible;
            ChkExportSrt.Visibility = Visibility.Visible;

            // Khi xuất riêng Audio thuyết minh, mặc định để Tiếng gốc 0% (chỉ lấy voice sạch) trừ khi dự án chưa có câu thuyết minh
            if (!_project.IsAiSubtitlesOnly && _project.Segments.Any(s => !string.IsNullOrWhiteSpace(s.AudioFile)))
                SliderExpOrigVol.Value = 0.0;
        }
        else if (mode == "SubtitlesOnly")
        {
            if (string.Equals(TxtOutputDir.Text, _capcutDetection.DraftsDirectory, StringComparison.OrdinalIgnoreCase))
                TxtOutputDir.Text = _normalExportDir;
            CmbFormat.Items.Add(new ComboBoxItem { Tag = "srt", Content = "SRT+ASS", IsSelected = true });
            CmbFormat.IsEnabled = false;

            CardVideoSettings.Visibility = Visibility.Collapsed;
            RowAudioEncoding.Visibility = Visibility.Collapsed;
            RowAudioMixSliders.Visibility = Visibility.Collapsed;
            TxtCard3Header.Text = "TÙY CHỌN XUẤT PHỤ ĐỀ TỨC THÌ";
            ChkBurnSub.Visibility = Visibility.Collapsed;
            ChkExportSrt.Visibility = Visibility.Collapsed;
            ChkApplyBlur.Visibility = Visibility.Collapsed;
            ChkApplyCrop.Visibility = Visibility.Collapsed;
            ChkApplyCanvas.Visibility = Visibility.Collapsed;
            ChkApplyColor.Visibility = Visibility.Collapsed;
            ChkApplyCustomBgm.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (string.Equals(TxtOutputDir.Text, _capcutDetection.DraftsDirectory, StringComparison.OrdinalIgnoreCase))
                TxtOutputDir.Text = _normalExportDir;
            CmbFormat.Items.Add(new ComboBoxItem { Tag = "mp4", Content = "MP4", IsSelected = true });
            CmbFormat.Items.Add(new ComboBoxItem { Tag = "mov", Content = "MOV" });
            CmbFormat.Items.Add(new ComboBoxItem { Tag = "mkv", Content = "MKV" });
            CmbFormat.IsEnabled = true;

            CardVideoSettings.Visibility = Visibility.Visible;
            RowAudioEncoding.Visibility = Visibility.Visible;
            RowAudioMixSliders.Visibility = Visibility.Visible;
            TxtCard3Header.Text = "ÂM THANH & LỚP PHỦ";
            ChkBurnSub.Visibility = Visibility.Visible;
            ChkExportSrt.Visibility = Visibility.Visible;
            ChkApplyBlur.Visibility = Visibility.Visible;
            ChkApplyCrop.Visibility = Visibility.Visible;
            ChkApplyCanvas.Visibility = Visibility.Visible;
            ChkApplyColor.Visibility = Visibility.Visible;
            ChkApplyCustomBgm.Visibility = Visibility.Visible;
        }

        UpdateEstimatePreview();
    }

    private void ExportParam_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateEstimatePreview();
    }

    private void CropToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateEstimatePreview();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        TxtExpOrigVol.Text = $"{SliderExpOrigVol.Value * 100:0}%";
        TxtExpDubVol.Text = $"{SliderExpDubVol.Value * 100:0}%";
    }

    private void BtnBrowseDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Chọn thư mục lưu video xuất ra"
        };
        if (Directory.Exists(TxtOutputDir.Text))
            dlg.InitialDirectory = TxtOutputDir.Text;

        if (dlg.ShowDialog(this) == true)
            TxtOutputDir.Text = dlg.FolderName;
    }

    private (int OutW, int OutH) ComputeOutputDimensions(int targetShortSide)
    {
        bool useCrop = ChkApplyCrop?.IsChecked == true && _project.Crop?.HasEffectiveCrop == true;
        bool useCanvas = ChkApplyCanvas?.IsChecked == true && _project.Canvas?.HasEffectiveCanvas == true;

        var (fgW, fgH) = useCrop
            ? _project.GetEffectiveVideoDimensions()
            : (Math.Max(2, _project.VideoWidth), Math.Max(2, _project.VideoHeight));

        int baseW = fgW;
        int baseH = fgH;
        if (useCanvas && _project.Canvas!.HasCustomRatio)
        {
            var canvasRatio = VideoCropConfig.TryGetPresetRatio(_project.Canvas.AspectRatio);
            if (canvasRatio.HasValue)
            {
                int baseShort = Math.Max(32, Math.Min(fgW, fgH));
                if (canvasRatio.Value < 1.0)
                {
                    baseW = baseShort;
                    baseH = (int)Math.Round(baseShort / canvasRatio.Value);
                }
                else
                {
                    baseH = baseShort;
                    baseW = (int)Math.Round(baseShort * canvasRatio.Value);
                }
                baseW = Math.Max(2, (baseW / 2) * 2);
                baseH = Math.Max(2, (baseH / 2) * 2);
            }
        }

        int srcW = Math.Max(2, baseW);
        int srcH = Math.Max(2, baseH);
        if (targetShortSide <= 0) return (srcW, srcH);

        bool isPortrait = srcH > srcW;
        double ratio = srcW / (double)srcH;
        int outW, outH;

        if (isPortrait)
        {
            outW = targetShortSide;
            outH = (int)Math.Round(targetShortSide / ratio);
        }
        else
        {
            outH = targetShortSide;
            outW = (int)Math.Round(targetShortSide * ratio);
        }

        // Luôn làm tròn chẵn chia hết cho 2 cho chuẩn yuv420p
        outW = Math.Max(2, (outW / 2) * 2);
        outH = Math.Max(2, (outH / 2) * 2);
        return (outW, outH);
    }

    private void UpdateEstimatePreview()
    {
        string mode = GetCurrentExportTargetMode();
        int audioKbps = GetSelectedIntTag(CmbAudioBitrate, 192);

        if (mode == "CapCutDraft")
        {
            int voiceCount = _project.Segments.Count(s => !string.IsNullOrWhiteSpace(s.AudioFile));
            TxtEstimateSummary.Text =
                $"⚡ Xuất tức thì (< 1 giây) · {_project.Segments.Count} thẻ phụ đề Text · {voiceCount} file Audio thuyết minh";
            TxtEstimateDetail.Text = _capcutDetection.IsCapCutInstalled
                ? $"✓ Đã tự trỏ vào thư mục Nháp CapCut PC trên máy: {TxtOutputDir.Text}"
                : $"Tạo thư mục dự án CapCut PC (draft_content.json) tại: {TxtOutputDir.Text}";
            return;
        }

        if (mode == "SubtitlesOnly")
        {
            TxtEstimateSummary.Text = $"⚡ Xuất tức thì (< 1 giây) · {_project.Segments.Count} câu phụ đề";
            TxtEstimateDetail.Text = "Tạo đồng thời tệp .SRT (chuẩn Unicode) và .ASS (giữ nguyên Font, Màu, Viền & Song ngữ)";
            return;
        }

        if (mode == "AudioOnly")
        {
            string audFmt = GetSelectedTag(CmbFormat, "mp3").ToUpperInvariant();
            double audMB = audFmt == "WAV"
                ? (_editedDuration * 44100.0 * 4.0) / (1024.0 * 1024.0)
                : (audioKbps * _editedDuration) / 8.0 / 1024.0;
            TxtEstimateSummary.Text =
                $"⚡ Xuất siêu tốc (~1–2 giây) · Thời lượng: {TimeSpan.FromSeconds(_editedDuration):mm\\:ss} · ~{Math.Max(0.2, audMB):0.1} MB";
            TxtEstimateDetail.Text =
                $"Đầu ra âm thanh thuần: {audFmt} · {(audFmt == "WAV" ? "PCM 16-bit Lossless" : $"{audioKbps} kbps")} (không mã hóa lại video)";
            return;
        }

        int targetRes = GetSelectedIntTag(CmbResolution, 0);
        int targetFps = GetSelectedIntTag(CmbFps, 0);
        int crf = GetSelectedIntTag(CmbQuality, 20);
        string codec = GetSelectedTag(CmbCodec, "libx264");

        var (outW, outH) = ComputeOutputDimensions(targetRes);
        double effectiveFps = targetFps > 0 ? targetFps : Math.Max(24, _project.VideoFps);

        // Ước tính gần đúng tốc độ bit video theo độ phân giải, FPS và CRF
        double pixelRatio = (outW * (double)outH) / (1920.0 * 1080.0);
        double fpsRatio = effectiveFps / 30.0;
        double baseVideoKbps = crf switch
        {
            <= 17 => 9000,
            <= 20 => 5500,
            <= 23 => 3400,
            _ => 2100
        };
        if (codec == "libx265") baseVideoKbps *= 0.72;

        double totalKbps = Math.Max(400, baseVideoKbps * pixelRatio * Math.Pow(fpsRatio, 0.7)) + audioKbps;
        double estMB = (totalKbps * _editedDuration) / 8.0 / 1024.0;

        string codecLabel = codec switch
        {
            "libx265" => "H.265",
            "h264_nvenc" => "NVENC H.264",
            "h264_qsv" => "QSV H.264",
            "h264_amf" => "AMF H.264",
            _ => "H.264"
        };

        TxtEstimateSummary.Text =
            $"Thời lượng: {TimeSpan.FromSeconds(_editedDuration):mm\\:ss} · Ước tính dung lượng: ~{Math.Max(0.5, estMB):0.0} MB";
        TxtEstimateDetail.Text =
            $"Đầu ra: {outW}×{outH} · {effectiveFps:0.##} fps · {codecLabel} · AAC {audioKbps} kbps";
    }

    private void BtnConfirmExport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtFileName.Text))
        {
            MessageBox.Show("Hãy nhập tên tệp video cần xuất.", "Thiếu tên tệp", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtFileName.Focus();
            return;
        }
        if (string.IsNullOrWhiteSpace(TxtOutputDir.Text))
        {
            MessageBox.Show("Hãy chọn thư mục lưu tệp xuất ra.", "Thiếu thư mục", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultOptions = new ExportOptions
        {
            ExportTargetMode = GetCurrentExportTargetMode(),
            OutputFileName = TxtFileName.Text.Trim(),
            OutputDirectory = TxtOutputDir.Text.Trim(),
            ContainerFormat = GetSelectedTag(CmbFormat, "mp4"),
            TargetResolution = GetSelectedIntTag(CmbResolution, 0),
            TargetFps = GetSelectedIntTag(CmbFps, 0),
            VideoCodec = GetSelectedTag(CmbCodec, "libx264"),
            CrfQuality = GetSelectedIntTag(CmbQuality, 20),
            EncodePreset = GetSelectedTag(CmbPreset, "fast"),
            AudioBitrateKbps = GetSelectedIntTag(CmbAudioBitrate, 192),
            AudioSampleRate = GetSelectedIntTag(CmbSampleRate, 44100),
            OrigVolume = Math.Round(SliderExpOrigVol.Value, 2),
            DubVolume = Math.Round(SliderExpDubVol.Value, 2),
            BurnSubtitles = ChkBurnSub.IsChecked == true,
            ExportSrt = ChkExportSrt.IsChecked == true,
            ApplyBlurBox = ChkApplyBlur.IsChecked == true,
            ApplyOverlays = ChkApplyBlur.IsChecked == true,
            ApplyCrop = ChkApplyCrop.IsChecked == true,
            ApplyCanvasFill = ChkApplyCanvas.IsChecked == true,
            ApplyColorGrade = ChkApplyColor.IsChecked == true,
            ApplyCustomBgm = ChkApplyCustomBgm.IsChecked == true,
            OpenFolderAfterExport = ChkOpenFolder.IsChecked == true
        };

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}