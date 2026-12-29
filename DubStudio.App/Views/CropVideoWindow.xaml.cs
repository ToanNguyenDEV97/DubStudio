using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DubStudio.Core.Models;
using DubStudio.Engines.Media;

namespace DubStudio.App.Views;

public partial class CropVideoWindow : Window
{
    private readonly ProjectData _project;
    private readonly string _ffmpegExePath;
    private readonly int _videoWidth;
    private readonly int _videoHeight;
    private readonly double _videoDuration;
    private readonly VideoCropConfig _crop;

    private double _renderW = 640;
    private double _renderH = 360;
    private Point _dragStartMouse;
    private VideoCropConfig _dragStartCrop = new();
    private bool _isDraggingHandle;
    private bool _suppressTimeSliderEvent;

    private readonly DispatcherTimer _scrubDebounceTimer;
    private CancellationTokenSource? _frameExtractCts;

    public VideoCropConfig ResultCrop => _crop;
    public double PreviewedSourceTime => SliderPreviewTime.Value;

    public CropVideoWindow(
        ProjectData project,
        string? configuredFfmpegPath,
        double initialSourceSec)
    {
        InitializeComponent();

        _project = project;
        _ffmpegExePath = FfmpegService.ResolveExecutablePath(configuredFfmpegPath, "ffmpeg");
        _videoWidth = Math.Max(64, project.VideoWidth > 0 ? project.VideoWidth : 1920);
        _videoHeight = Math.Max(64, project.VideoHeight > 0 ? project.VideoHeight : 1080);
        _videoDuration = Math.Max(0.5, project.VideoDuration);

        // Giống CapCut PC: nếu chưa từng cắt thì khởi đầu ở 100% khung gốc (Tự do) thay vì thu nhỏ sẵn
        if (project.Crop != null && project.Crop.HasEffectiveCrop)
        {
            _crop = project.Crop.Clone();
            _crop.X = Math.Clamp(_crop.X, 0.0, 0.96);
            _crop.Y = Math.Clamp(_crop.Y, 0.0, 0.96);
            _crop.Width = Math.Clamp(_crop.Width, 0.04, 1.0 - _crop.X);
            _crop.Height = Math.Clamp(_crop.Height, 0.04, 1.0 - _crop.Y);
        }
        else
        {
            _crop = new VideoCropConfig
            {
                IsEnabled = true,
                X = 0.0,
                Y = 0.0,
                Width = 1.0,
                Height = 1.0,
                AspectPreset = "Free"
            };
        }

        TxtSourceSummary.Text =
            $"Gốc: {_videoWidth}×{_videoHeight} · {_project.VideoFps:0.##} fps · Kéo 4 góc, 4 cạnh hoặc lăn chuột để thu phóng";

        _suppressTimeSliderEvent = true;
        SliderPreviewTime.Maximum = _videoDuration;
        double clampedInit = Math.Clamp(initialSourceSec, 0.0, Math.Max(0.0, _videoDuration - 0.05));
        SliderPreviewTime.Value = clampedInit;
        UpdateScrubTimecodeText(clampedInit);
        _suppressTimeSliderEvent = false;

        _scrubDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(140)
        };
        _scrubDebounceTimer.Tick += async (_, _) =>
        {
            _scrubDebounceTimer.Stop();
            await ExtractPreviewFrameAsync(SliderPreviewTime.Value);
        };

        Loaded += async (_, _) =>
        {
            UpdateStageLayout();
            UpdateRatioButtonVisuals();
            await ExtractPreviewFrameAsync(clampedInit);
        };

        Closed += (_, _) =>
        {
            _scrubDebounceTimer.Stop();
            try
            {
                _frameExtractCts?.Cancel();
                _frameExtractCts?.Dispose();
            }
            catch { }
        };
    }

    private double? GetLockedNormRatio()
    {
        var targetAspect = VideoCropConfig.TryGetPresetRatio(_crop.AspectPreset);
        if (!targetAspect.HasValue) return null;
        double srcAspect = (double)_videoWidth / _videoHeight;
        return targetAspect.Value / srcAspect;
    }

    private (double MinW, double MinH) GetMinNormalizedSize()
    {
        double minW = Math.Min(0.25, Math.Max(36.0 / _videoWidth, 42.0 / Math.Max(120.0, _renderW)));
        double minH = Math.Min(0.25, Math.Max(36.0 / _videoHeight, 42.0 / Math.Max(120.0, _renderH)));
        return (minW, minH);
    }

    private bool IsSourceFlippedAtTime(double sourceSec)
    {
        if (_project.VideoClips == null || _project.VideoClips.Count == 0)
            return false;

        var matching = _project.VideoClips.FirstOrDefault(c =>
            sourceSec >= c.SourceStart - 0.05 && sourceSec <= c.SourceEnd + 0.05);
        return matching?.IsFlippedH == true;
    }

    private async Task ExtractPreviewFrameAsync(double sourceSec)
    {
        if (string.IsNullOrWhiteSpace(_project.SourceVideo) || !File.Exists(_project.SourceVideo))
            return;

        _frameExtractCts?.Cancel();
        _frameExtractCts?.Dispose();
        var cts = new CancellationTokenSource();
        _frameExtractCts = cts;

        BadgeLoadingFrame.Visibility = Visibility.Visible;
        bool flipH = IsSourceFlippedAtTime(sourceSec);

        try
        {
            var bmp = await Task.Run(() => CaptureFrameBitmap(_project.SourceVideo, sourceSec, flipH, cts.Token), cts.Token);
            if (bmp == null && sourceSec > 0.2 && !cts.IsCancellationRequested)
            {
                // Dự phòng khi timestamp sát cuối video vượt quá keyframe cuối
                bmp = await Task.Run(() => CaptureFrameBitmap(_project.SourceVideo, Math.Max(0, sourceSec - 0.35), flipH, cts.Token), cts.Token);
            }

            if (!cts.IsCancellationRequested && bmp != null)
            {
                PreviewImage.Source = bmp;
            }
        }
        catch (OperationCanceledException)
        {
            // Bỏ qua khi người dùng đang kéo thanh tua liên tục
        }
        catch
        {
            // Không chặn thao tác cắt khung nếu video có frame lỗi
        }
        finally
        {
            if (_frameExtractCts == cts)
                BadgeLoadingFrame.Visibility = Visibility.Collapsed;
        }
    }

    private BitmapImage? CaptureFrameBitmap(string videoPath, double sec, bool flipH, CancellationToken ct)
    {
        string vf = flipH
            ? "scale='min(1280,iw)':-2,hflip"
            : "scale='min(1280,iw)':-2";

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(Math.Max(0, sec).ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-frames:v");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add(vf);
        psi.ArgumentList.Add("-q:v");
        psi.ArgumentList.Add("3");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("image2pipe");
        psi.ArgumentList.Add("-vcodec");
        psi.ArgumentList.Add("mjpeg");
        psi.ArgumentList.Add("-");

        using var proc = Process.Start(psi);
        if (proc == null) return null;

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
        });

        // Đọc song song stderr để tránh treo buffer trên video nhiều metadata
        _ = proc.StandardError.ReadToEndAsync();

        using var ms = new MemoryStream();
        proc.StandardOutput.BaseStream.CopyTo(ms);
        proc.WaitForExit(4000);

        if (ct.IsCancellationRequested || ms.Length < 128)
            return null;

        ms.Position = 0;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void PreviewStageHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateStageLayout();

    private void UpdateStageLayout()
    {
        double availW = Math.Max(120, PreviewStageHost.ActualWidth);
        double availH = Math.Max(100, PreviewStageHost.ActualHeight);

        double scale = Math.Min(availW / _videoWidth, availH / _videoHeight);
        _renderW = Math.Max(80, Math.Round(_videoWidth * scale));
        _renderH = Math.Max(60, Math.Round(_videoHeight * scale));

        FrameContainer.Width = _renderW;
        FrameContainer.Height = _renderH;
        CropOverlayCanvas.Width = _renderW;
        CropOverlayCanvas.Height = _renderH;

        SnapLineVertical.X1 = _renderW * 0.5;
        SnapLineVertical.Y1 = 0;
        SnapLineVertical.X2 = _renderW * 0.5;
        SnapLineVertical.Y2 = _renderH;

        SnapLineHorizontal.X1 = 0;
        SnapLineHorizontal.Y1 = _renderH * 0.5;
        SnapLineHorizontal.X2 = _renderW;
        SnapLineHorizontal.Y2 = _renderH * 0.5;

        SyncCropVisuals();
    }

    private (int PxX, int PxY, int PxW, int PxH) GetPixelCropRect()
    {
        int cx = Math.Clamp((int)Math.Round(_crop.X * _videoWidth), 0, Math.Max(0, _videoWidth - 32));
        int cy = Math.Clamp((int)Math.Round(_crop.Y * _videoHeight), 0, Math.Max(0, _videoHeight - 32));
        int cw = Math.Clamp((int)Math.Round(_crop.Width * _videoWidth), 32, _videoWidth - cx);
        int ch = Math.Clamp((int)Math.Round(_crop.Height * _videoHeight), 32, _videoHeight - cy);
        cw = Math.Max(2, (cw / 2) * 2);
        ch = Math.Max(2, (ch / 2) * 2);
        cx = Math.Max(0, (cx / 2) * 2);
        cy = Math.Max(0, (cy / 2) * 2);
        return (cx, cy, cw, ch);
    }

    private void SyncCropVisuals(bool showSnapV = false, bool showSnapH = false)
    {
        double left = Math.Clamp(_crop.X * _renderW, 0, _renderW);
        double top = Math.Clamp(_crop.Y * _renderH, 0, _renderH);
        double width = Math.Clamp(_crop.Width * _renderW, 24, Math.Max(24, _renderW - left));
        double height = Math.Clamp(_crop.Height * _renderH, 24, Math.Max(24, _renderH - top));
        double right = left + width;
        double bottom = top + height;

        Canvas.SetLeft(CropBoxBorder, left);
        Canvas.SetTop(CropBoxBorder, top);
        CropBoxBorder.Width = width;
        CropBoxBorder.Height = height;

        // 4 mảng che tối xung quanh khung cắt
        Canvas.SetLeft(MaskTop, 0);
        Canvas.SetTop(MaskTop, 0);
        MaskTop.Width = _renderW;
        MaskTop.Height = Math.Max(0, top);

        Canvas.SetLeft(MaskBottom, 0);
        Canvas.SetTop(MaskBottom, bottom);
        MaskBottom.Width = _renderW;
        MaskBottom.Height = Math.Max(0, _renderH - bottom);

        Canvas.SetLeft(MaskLeft, 0);
        Canvas.SetTop(MaskLeft, top);
        MaskLeft.Width = Math.Max(0, left);
        MaskLeft.Height = Math.Max(0, height);

        Canvas.SetLeft(MaskRight, right);
        Canvas.SetTop(MaskRight, top);
        MaskRight.Width = Math.Max(0, _renderW - right);
        MaskRight.Height = Math.Max(0, height);

        SnapLineVertical.Visibility = showSnapV ? Visibility.Visible : Visibility.Collapsed;
        SnapLineHorizontal.Visibility = showSnapH ? Visibility.Visible : Visibility.Collapsed;

        // Ẩn tay nắm cạnh khi khung quá hẹp để không đè vào 4 góc chữ L
        ThumbEdgeTop.Visibility = width >= 64 ? Visibility.Visible : Visibility.Collapsed;
        ThumbEdgeBottom.Visibility = width >= 64 ? Visibility.Visible : Visibility.Collapsed;
        ThumbEdgeLeft.Visibility = height >= 64 ? Visibility.Visible : Visibility.Collapsed;
        ThumbEdgeRight.Visibility = height >= 64 ? Visibility.Visible : Visibility.Collapsed;

        var (pxX, pxY, pxW, pxH) = GetPixelCropRect();
        string ratioText = string.Equals(_crop.AspectPreset, "Free", StringComparison.OrdinalIgnoreCase)
            ? "Tự do"
            : _crop.AspectPreset;

        TxtPixelReadout.Text = $"{pxW} × {pxH} px  (X: {pxX}, Y: {pxY})";
        TxtFloatingBadge.Text = $"{pxW} × {pxH} · {ratioText}";
        FloatingDimBadge.Visibility = (width >= 120 && height >= 56) ? Visibility.Visible : Visibility.Collapsed;
    }

    // =========================================================================
    // KÉO THẢ 8 TAY NẮM & NAM CHÂM HÍT TÂM CHUẨN CAPCUT PC
    // =========================================================================
    private void CropHandle_DragStarted(object sender, DragStartedEventArgs e)
    {
        _isDraggingHandle = true;
        _dragStartMouse = Mouse.GetPosition(CropOverlayCanvas);
        _dragStartCrop = _crop.Clone();
        ThirdsGrid.Opacity = 0.90;
        CenterCrosshair.Visibility = Visibility.Visible;
    }

    private void CropHandle_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDraggingHandle = false;
        ThirdsGrid.Opacity = 0.45;
        CenterCrosshair.Visibility = Visibility.Collapsed;
        SnapLineVertical.Visibility = Visibility.Collapsed;
        SnapLineHorizontal.Visibility = Visibility.Collapsed;
    }

    private (double Dnx, double Dny) GetTotalNormalizedDelta()
    {
        var cur = Mouse.GetPosition(CropOverlayCanvas);
        double dnx = (cur.X - _dragStartMouse.X) / Math.Max(1.0, _renderW);
        double dny = (cur.Y - _dragStartMouse.Y) / Math.Max(1.0, _renderH);
        return (dnx, dny);
    }

    private void ThumbMove_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_isDraggingHandle) return;
        var (dnx, dny) = GetTotalNormalizedDelta();
        var s = _dragStartCrop;

        double newX = Math.Clamp(s.X + dnx, 0.0, Math.Max(0.0, 1.0 - s.Width));
        double newY = Math.Clamp(s.Y + dny, 0.0, Math.Max(0.0, 1.0 - s.Height));

        bool snapV = false;
        bool snapH = false;
        bool bypassSnap = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;

        if (!bypassSnap)
        {
            double tolX = 7.0 / Math.Max(100.0, _renderW);
            double tolY = 7.0 / Math.Max(100.0, _renderH);
            double centerX = (1.0 - s.Width) * 0.5;
            double centerY = (1.0 - s.Height) * 0.5;

            if (s.Width < 0.995 && Math.Abs(newX - centerX) <= tolX)
            {
                newX = centerX;
                snapV = true;
            }
            if (s.Height < 0.995 && Math.Abs(newY - centerY) <= tolY)
            {
                newY = centerY;
                snapH = true;
            }
        }

        _crop.X = newX;
        _crop.Y = newY;
        SyncCropVisuals(snapV, snapH);
    }

    private void ResizeFromCorner(bool anchorRight, bool anchorBottom)
    {
        if (!_isDraggingHandle) return;
        var (dnx, dny) = GetTotalNormalizedDelta();
        var s = _dragStartCrop;
        var (minW, minH) = GetMinNormalizedSize();

        double anchorX = anchorRight ? (s.X + s.Width) : s.X;
        double anchorY = anchorBottom ? (s.Y + s.Height) : s.Y;
        double maxW = Math.Max(minW, anchorRight ? anchorX : (1.0 - anchorX));
        double maxH = Math.Max(minH, anchorBottom ? anchorY : (1.0 - anchorY));

        double rawW = anchorRight ? (s.Width - dnx) : (s.Width + dnx);
        double rawH = anchorBottom ? (s.Height - dny) : (s.Height + dny);

        double newW, newH;
        var lockedR = GetLockedNormRatio();
        if (lockedR.HasValue)
        {
            double r = lockedR.Value;
            // Ưu tiên trục mà người dùng kéo mạnh hơn để cả khung ngang (16:9) lẫn dọc (9:16) đều mượt
            double desiredW = Math.Abs(rawW - s.Width) >= Math.Abs(rawH - s.Height) * r
                ? rawW
                : rawH * r;

            double maxAllowedW = Math.Min(maxW, maxH * r);
            double minAllowedW = Math.Max(minW, minH * r);
            newW = Math.Clamp(desiredW, Math.Min(minAllowedW, maxAllowedW), maxAllowedW);
            newH = newW / r;
        }
        else
        {
            newW = Math.Clamp(rawW, minW, maxW);
            newH = Math.Clamp(rawH, minH, maxH);
        }

        _crop.Width = newW;
        _crop.Height = newH;
        _crop.X = Math.Clamp(anchorRight ? (anchorX - newW) : anchorX, 0.0, Math.Max(0.0, 1.0 - newW));
        _crop.Y = Math.Clamp(anchorBottom ? (anchorY - newH) : anchorY, 0.0, Math.Max(0.0, 1.0 - newH));
        SyncCropVisuals();
    }

    private void ResizeVerticalEdge(bool isTopEdge)
    {
        if (!_isDraggingHandle) return;
        var (_, dny) = GetTotalNormalizedDelta();
        var s = _dragStartCrop;
        var (minW, minH) = GetMinNormalizedSize();

        double anchorY = isTopEdge ? (s.Y + s.Height) : s.Y;
        double boundMaxH = Math.Max(minH, isTopEdge ? anchorY : (1.0 - anchorY));
        double rawH = isTopEdge ? (s.Height - dny) : (s.Height + dny);

        var lockedR = GetLockedNormRatio();
        if (lockedR.HasValue)
        {
            double r = lockedR.Value;
            double maxAllowedH = Math.Min(boundMaxH, 1.0 / r);
            double minAllowedH = Math.Max(minH, minW / r);
            double newH = Math.Clamp(rawH, Math.Min(minAllowedH, maxAllowedH), maxAllowedH);
            double newW = newH * r;
            double centerX = s.X + s.Width * 0.5;

            _crop.Width = newW;
            _crop.Height = newH;
            _crop.X = Math.Clamp(centerX - newW * 0.5, 0.0, Math.Max(0.0, 1.0 - newW));
            _crop.Y = Math.Clamp(isTopEdge ? (anchorY - newH) : anchorY, 0.0, Math.Max(0.0, 1.0 - newH));
        }
        else
        {
            double newH = Math.Clamp(rawH, minH, boundMaxH);
            _crop.Height = newH;
            _crop.Y = Math.Clamp(isTopEdge ? (anchorY - newH) : anchorY, 0.0, Math.Max(0.0, 1.0 - newH));
        }

        SyncCropVisuals();
    }

    private void ResizeHorizontalEdge(bool isLeftEdge)
    {
        if (!_isDraggingHandle) return;
        var (dnx, _) = GetTotalNormalizedDelta();
        var s = _dragStartCrop;
        var (minW, minH) = GetMinNormalizedSize();

        double anchorX = isLeftEdge ? (s.X + s.Width) : s.X;
        double boundMaxW = Math.Max(minW, isLeftEdge ? anchorX : (1.0 - anchorX));
        double rawW = isLeftEdge ? (s.Width - dnx) : (s.Width + dnx);

        var lockedR = GetLockedNormRatio();
        if (lockedR.HasValue)
        {
            double r = lockedR.Value;
            double maxAllowedW = Math.Min(boundMaxW, r);
            double minAllowedW = Math.Max(minW, minH * r);
            double newW = Math.Clamp(rawW, Math.Min(minAllowedW, maxAllowedW), maxAllowedW);
            double newH = newW / r;
            double centerY = s.Y + s.Height * 0.5;

            _crop.Width = newW;
            _crop.Height = newH;
            _crop.X = Math.Clamp(isLeftEdge ? (anchorX - newW) : anchorX, 0.0, Math.Max(0.0, 1.0 - newW));
            _crop.Y = Math.Clamp(centerY - newH * 0.5, 0.0, Math.Max(0.0, 1.0 - newH));
        }
        else
        {
            double newW = Math.Clamp(rawW, minW, boundMaxW);
            _crop.Width = newW;
            _crop.X = Math.Clamp(isLeftEdge ? (anchorX - newW) : anchorX, 0.0, Math.Max(0.0, 1.0 - newW));
        }

        SyncCropVisuals();
    }

    private void ThumbCornerNW_DragDelta(object sender, DragDeltaEventArgs e) => ResizeFromCorner(anchorRight: true, anchorBottom: true);
    private void ThumbCornerNE_DragDelta(object sender, DragDeltaEventArgs e) => ResizeFromCorner(anchorRight: false, anchorBottom: true);
    private void ThumbCornerSW_DragDelta(object sender, DragDeltaEventArgs e) => ResizeFromCorner(anchorRight: true, anchorBottom: false);
    private void ThumbCornerSE_DragDelta(object sender, DragDeltaEventArgs e) => ResizeFromCorner(anchorRight: false, anchorBottom: false);

    private void ThumbEdgeTop_DragDelta(object sender, DragDeltaEventArgs e) => ResizeVerticalEdge(isTopEdge: true);
    private void ThumbEdgeBottom_DragDelta(object sender, DragDeltaEventArgs e) => ResizeVerticalEdge(isTopEdge: false);
    private void ThumbEdgeLeft_DragDelta(object sender, DragDeltaEventArgs e) => ResizeHorizontalEdge(isLeftEdge: true);
    private void ThumbEdgeRight_DragDelta(object sender, DragDeltaEventArgs e) => ResizeHorizontalEdge(isLeftEdge: false);

    // =========================================================================
    // LĂN CHUỘT THU PHÓNG KHUNG CẮT QUANH TÂM & PHÍM TẮT DỊCH PIXEL
    // =========================================================================
    private void PreviewStageHost_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 0.94 : 1.06;
        var (minW, minH) = GetMinNormalizedSize();

        double centerX = _crop.X + _crop.Width * 0.5;
        double centerY = _crop.Y + _crop.Height * 0.5;

        double newW, newH;
        var lockedR = GetLockedNormRatio();
        if (lockedR.HasValue)
        {
            double r = lockedR.Value;
            double maxAllowedW = Math.Min(1.0, r);
            double minAllowedW = Math.Max(minW, minH * r);
            newW = Math.Clamp(_crop.Width * factor, Math.Min(minAllowedW, maxAllowedW), maxAllowedW);
            newH = newW / r;
        }
        else
        {
            newW = Math.Clamp(_crop.Width * factor, minW, 1.0);
            newH = Math.Clamp(_crop.Height * factor, minH, 1.0);
        }

        _crop.Width = newW;
        _crop.Height = newH;
        _crop.X = Math.Clamp(centerX - newW * 0.5, 0.0, Math.Max(0.0, 1.0 - newW));
        _crop.Y = Math.Clamp(centerY - newH * 0.5, 0.0, Math.Max(0.0, 1.0 - newH));
        SyncCropVisuals();
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            ConfirmAndClose();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            double pxStep = shift ? 10.0 : 1.0;
            double stepX = pxStep / _videoWidth;
            double stepY = pxStep / _videoHeight;

            if (e.Key == Key.Left) _crop.X = Math.Clamp(_crop.X - stepX, 0.0, Math.Max(0.0, 1.0 - _crop.Width));
            if (e.Key == Key.Right) _crop.X = Math.Clamp(_crop.X + stepX, 0.0, Math.Max(0.0, 1.0 - _crop.Width));
            if (e.Key == Key.Up) _crop.Y = Math.Clamp(_crop.Y - stepY, 0.0, Math.Max(0.0, 1.0 - _crop.Height));
            if (e.Key == Key.Down) _crop.Y = Math.Clamp(_crop.Y + stepY, 0.0, Math.Max(0.0, 1.0 - _crop.Height));

            SyncCropVisuals();
            e.Handled = true;
        }
    }

    // =========================================================================
    // CHỌN TỈ LỆ KHUNG HÌNH, CĂN GIỮA, ĐẶT LẠI & THANH TUA CẢNH
    // =========================================================================
    private void BtnRatioPreset_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string preset)
            return;

        _crop.AspectPreset = preset;
        var lockedR = GetLockedNormRatio();
        if (lockedR.HasValue)
        {
            double r = lockedR.Value;
            double centerX = _crop.X + _crop.Width * 0.5;
            double centerY = _crop.Y + _crop.Height * 0.5;

            double newW, newH;
            if (r <= 1.0)
            {
                newH = 1.0;
                newW = Math.Clamp(r, 0.06, 1.0);
            }
            else
            {
                newW = 1.0;
                newH = Math.Clamp(1.0 / r, 0.06, 1.0);
            }

            _crop.Width = newW;
            _crop.Height = newH;
            // Giữ bám theo tâm vùng chủ thể người dùng đang đặt
            _crop.X = Math.Clamp(centerX - newW * 0.5, 0.0, Math.Max(0.0, 1.0 - newW));
            _crop.Y = Math.Clamp(centerY - newH * 0.5, 0.0, Math.Max(0.0, 1.0 - newH));
        }

        UpdateRatioButtonVisuals();
        SyncCropVisuals();
    }

    private void UpdateRatioButtonVisuals()
    {
        var buttons = new[]
        {
            BtnRatioFree, BtnRatio9x16, BtnRatio16x9, BtnRatio1x1,
            BtnRatio4x3, BtnRatio3x4, BtnRatio21x9
        };

        string active = _crop.AspectPreset ?? "Free";
        foreach (var btn in buttons)
        {
            if (btn == null) continue;
            bool selected = string.Equals(btn.Tag?.ToString(), active, StringComparison.OrdinalIgnoreCase);
            btn.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(selected ? "#2B2414" : "#18181F"));
            btn.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(selected ? "#E5B84B" : "#292934"));
            btn.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(selected ? "#F5D06B" : "#C4C4CE"));
        }
    }

    private void BtnCenterCrop_Click(object sender, RoutedEventArgs e)
    {
        _crop.X = Math.Clamp((1.0 - _crop.Width) * 0.5, 0.0, 1.0);
        _crop.Y = Math.Clamp((1.0 - _crop.Height) * 0.5, 0.0, 1.0);
        SyncCropVisuals(showSnapV: true, showSnapH: true);
    }

    private void BtnResetCrop_Click(object sender, RoutedEventArgs e)
    {
        _crop.AspectPreset = "Free";
        _crop.X = 0.0;
        _crop.Y = 0.0;
        _crop.Width = 1.0;
        _crop.Height = 1.0;
        UpdateRatioButtonVisuals();
        SyncCropVisuals();
    }

    private void SliderPreviewTime_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressTimeSliderEvent || !IsLoaded) return;
        UpdateScrubTimecodeText(SliderPreviewTime.Value);
        _scrubDebounceTimer.Stop();
        _scrubDebounceTimer.Start();
    }

    private void BtnStepBack_Click(object sender, RoutedEventArgs e) =>
        SliderPreviewTime.Value = Math.Max(0.0, SliderPreviewTime.Value - 1.0);

    private void BtnStepForward_Click(object sender, RoutedEventArgs e) =>
        SliderPreviewTime.Value = Math.Min(SliderPreviewTime.Maximum, SliderPreviewTime.Value + 1.0);

    private void UpdateScrubTimecodeText(double sec)
    {
        if (TxtScrubTimecode == null) return;
        var cur = TimeSpan.FromSeconds(Math.Max(0, sec));
        var tot = TimeSpan.FromSeconds(Math.Max(0, _videoDuration));
        TxtScrubTimecode.Text = $"{cur:mm\\:ss\\.f} / {tot:mm\\:ss\\.f}";
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void BtnConfirm_Click(object sender, RoutedEventArgs e) => ConfirmAndClose();

    private void ConfirmAndClose()
    {
        bool hasEffective = _crop.X > 0.003 || _crop.Y > 0.003 || _crop.Width < 0.997 || _crop.Height < 0.997;
        if (!hasEffective)
        {
            _crop.IsEnabled = false;
            _crop.X = 0.0;
            _crop.Y = 0.0;
            _crop.Width = 1.0;
            _crop.Height = 1.0;
            _crop.AspectPreset = "Free";
        }
        else
        {
            _crop.IsEnabled = true;
            _crop.X = Math.Round(Math.Clamp(_crop.X, 0.0, 0.96), 4);
            _crop.Y = Math.Round(Math.Clamp(_crop.Y, 0.0, 0.96), 4);
            _crop.Width = Math.Round(Math.Clamp(_crop.Width, 0.04, 1.0 - _crop.X), 4);
            _crop.Height = Math.Round(Math.Clamp(_crop.Height, 0.04, 1.0 - _crop.Y), 4);
        }

        DialogResult = true;
    }
}
