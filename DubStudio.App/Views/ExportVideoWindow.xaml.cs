using System.IO;
using System.Windows;
using System.Windows.Controls;
using DubStudio.Core.Models;
using Microsoft.Win32;

namespace DubStudio.App.Views;

public partial class ExportVideoWindow : Window
{
    private readonly ProjectData _project;
    private readonly double _editedDuration;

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
        TxtFileName.Text = $"{baseName}_dub_{DateTime.Now:yyyyMMdd_HHmm}";
        TxtOutputDir.Text = !string.IsNullOrWhiteSpace(config.CustomExportDirectory)
            ? config.CustomExportDirectory
            : project.WorkspaceDir;

        SliderExpOrigVol.Value = Math.Clamp(origVolume, 0, 1);
        SliderExpDubVol.Value = Math.Clamp(dubVolume, 0, 1.5);
        TxtExpOrigVol.Text = $"{SliderExpOrigVol.Value * 100:0}%";
        TxtExpDubVol.Text = $"{SliderExpDubVol.Value * 100:0}%";

        ChkBurnSub.IsChecked = activeStyle.IsVisible && project.Segments.Count > 0;
        ChkBurnSub.IsEnabled = project.Segments.Count > 0;
        ChkExportSrt.IsChecked = project.Segments.Count > 0;
        ChkExportSrt.IsEnabled = project.Segments.Count > 0;
        ChkApplyBlur.IsChecked = project.BlurEnabled;
        ChkApplyBlur.IsEnabled = project.BlurEnabled;
        bool hasCrop = project.Crop?.HasEffectiveCrop == true;
        ChkApplyCrop.IsChecked = hasCrop;
        ChkApplyCrop.IsEnabled = hasCrop;

        var (effW, effH) = project.GetEffectiveVideoDimensions();
        int clipCount = Math.Max(1, project.VideoClips.Count);
        string dimSummary = hasCrop
            ? $"{project.VideoWidth}×{project.VideoHeight} (Crop → {effW}×{effH})"
            : $"{project.VideoWidth}×{project.VideoHeight}";
        TxtProjectSummary.Text =
            $"{dimSummary} · {project.VideoFps:0.##} fps · {clipCount} đoạn video · {project.Segments.Count} câu phụ đề";

        UpdateEstimatePreview();
    }

    private static string GetSelectedTag(ComboBox combo, string fallback) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private static int GetSelectedIntTag(ComboBox combo, int fallback) =>
        int.TryParse(GetSelectedTag(combo, fallback.ToString()), out var val) ? val : fallback;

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
        var (baseW, baseH) = useCrop
            ? _project.GetEffectiveVideoDimensions()
            : (Math.Max(2, _project.VideoWidth), Math.Max(2, _project.VideoHeight));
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
        int targetRes = GetSelectedIntTag(CmbResolution, 0);
        int targetFps = GetSelectedIntTag(CmbFps, 0);
        int crf = GetSelectedIntTag(CmbQuality, 20);
        int audioKbps = GetSelectedIntTag(CmbAudioBitrate, 192);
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
            ApplyCrop = ChkApplyCrop.IsChecked == true,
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