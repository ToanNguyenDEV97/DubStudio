using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using DubStudio.Core.Models;

namespace DubStudio.App.Controls;

public partial class TimelineControl : UserControl
{
    private ProjectData? _project;
    private readonly List<BitmapImage> _cachedThumbs = new();
    private int _selectedSegmentId = -1;
    private double _pixelsPerSecond = 48.0;
    private double _currentTime;
    private bool _isScrubbing;

    public event EventHandler<double>? SeekRequested;
    public event EventHandler<SegmentItem>? SegmentSelected;
    public event EventHandler<bool>? SubtitleTrackToggled;
    public event EventHandler<bool>? BlurTrackToggled;
    public event EventHandler<bool>? OriginalAudioToggled;

    public TimelineControl()
    {
        InitializeComponent();
        UpdatePlayheadVisual();
    }

    public double PixelsPerSecond
    {
        get => _pixelsPerSecond;
        set
        {
            _pixelsPerSecond = Math.Clamp(value, 18.0, 140.0);
            RedrawAll();
        }
    }

    public double CurrentTime
    {
        get => _currentTime;
        set
        {
            _currentTime = Math.Max(0, value);
            UpdatePlayheadVisual();
        }
    }

    public void LoadProject(ProjectData? project, int selectedSegmentId = -1, bool reloadMediaCache = false)
    {
        bool projectChanged = _project?.ProjectId != project?.ProjectId;
        _project = project;
        _selectedSegmentId = selectedSegmentId;

        if (projectChanged || reloadMediaCache)
            LoadFilmstripBitmaps();

        RedrawAll();
    }

    public void HighlightSegment(int segmentId)
    {
        if (_selectedSegmentId == segmentId) return;
        _selectedSegmentId = segmentId;
        RedrawTracksOnly();
    }

    private void LoadFilmstripBitmaps()
    {
        _cachedThumbs.Clear();
        if (_project == null || _project.FilmstripFiles.Count == 0) return;

        foreach (var rel in _project.FilmstripFiles)
        {
            var full = System.IO.Path.Combine(_project.WorkspaceDir, rel);
            if (!File.Exists(full)) continue;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(full);
                bmp.DecodePixelWidth = 140;
                bmp.EndInit();
                bmp.Freeze();
                _cachedThumbs.Add(bmp);
            }
            catch { }
        }
    }

    private double TotalDuration => Math.Max(26.0, _project?.VideoDuration ?? 26.0);

    private double ComputeCanvasWidth()
    {
        var viewportW = ScrollHost.ActualWidth > 0 ? ScrollHost.ActualWidth : 900;
        return Math.Max(viewportW, TotalDuration * _pixelsPerSecond + 120);
    }

    public void RedrawAll()
    {
        var width = ComputeCanvasWidth();
        TracksHostGrid.Width = width;
        RulerCanvas.Width = width;
        SubtitleTrackCanvas.Width = width;
        FilterTrackCanvas.Width = width;
        VideoTrackCanvas.Width = width;
        AudioTrackCanvas.Width = width;
        PlayheadCanvas.Width = width;

        DrawRuler(width);
        RedrawTracksOnly();
        UpdatePlayheadVisual();
    }

    private void DrawRuler(double width)
    {
        RulerCanvas.Children.Clear();
        double majorStep = _pixelsPerSecond >= 70 ? 2 : _pixelsPerSecond >= 34 ? 3 : 6;
        double minorStep = majorStep / 3.0;

        var maxSec = width / _pixelsPerSecond;
        for (int idx = 0; idx * minorStep <= maxSec; idx++)
        {
            double s = idx * minorStep;
            var x = s * _pixelsPerSecond;
            bool isMajor = idx % 3 == 0;

            var tick = new Line
            {
                X1 = x,
                X2 = x,
                Y1 = isMajor ? 14 : 19,
                Y2 = 24,
                Stroke = isMajor
                    ? new SolidColorBrush(Color.FromRgb(75, 75, 86))
                    : new SolidColorBrush(Color.FromRgb(42, 42, 50)),
                StrokeThickness = 1
            };
            RulerCanvas.Children.Add(tick);

            if (isMajor)
            {
                var lbl = new TextBlock
                {
                    Text = TimeSpan.FromSeconds(s).ToString(@"mm\:ss"),
                    FontSize = 10,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = new SolidColorBrush(Color.FromRgb(118, 118, 130))
                };
                Canvas.SetLeft(lbl, x + 4);
                Canvas.SetTop(lbl, 4);
                RulerCanvas.Children.Add(lbl);
            }
        }
    }

    private void RedrawTracksOnly()
    {
        SubtitleTrackCanvas.Children.Clear();
        FilterTrackCanvas.Children.Clear();
        VideoTrackCanvas.Children.Clear();
        AudioTrackCanvas.Children.Clear();

        if (_project == null) return;

        double videoWidth = Math.Max(20, _project.VideoDuration * _pixelsPerSecond);

        // ---------------------------------------------------------------------
        // TRACK 2: BỘ LỌC / LÀM MỜ XÓA SUB GỐC (CAM)
        // ---------------------------------------------------------------------
        if (_project.BlurEnabled)
        {
            var blurBar = new Border
            {
                Width = videoWidth,
                Height = 18,
                Background = new SolidColorBrush(Color.FromArgb(95, 234, 88, 12)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(249, 115, 22)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 0, 6, 0),
                Child = new TextBlock
                {
                    Text = "Mosaic / Làm mờ phụ đề gốc",
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 237, 213)),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(blurBar, 0);
            Canvas.SetTop(blurBar, 4);
            FilterTrackCanvas.Children.Add(blurBar);
        }

        // ---------------------------------------------------------------------
        // TRACK 3: MAIN VIDEO FILMSTRIP + SÓNG ÂM THANH GỐC
        // ---------------------------------------------------------------------
        var filmstripGrid = new Grid { Width = videoWidth, Height = 36, ClipToBounds = true };

        if (_cachedThumbs.Count > 0)
        {
            const double tileW = 64.0;
            int tileCount = Math.Max(1, (int)Math.Ceiling(videoWidth / tileW));
            var stripPanel = new StackPanel { Orientation = Orientation.Horizontal };

            for (int i = 0; i < tileCount; i++)
            {
                int bmpIdx = Math.Clamp((int)((i / (double)tileCount) * _cachedThumbs.Count), 0, _cachedThumbs.Count - 1);
                stripPanel.Children.Add(new Image
                {
                    Source = _cachedThumbs[bmpIdx],
                    Width = tileW,
                    Height = 36,
                    Stretch = Stretch.UniformToFill
                });
            }
            filmstripGrid.Children.Add(stripPanel);
        }
        else
        {
            filmstripGrid.Background = new SolidColorBrush(Color.FromRgb(30, 34, 46));
        }

        // Nhãn "Main Video 01:05" nổi góc trái trên của Filmstrip
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(190, 12, 12, 16)),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1, 6, 1),
            Margin = new Thickness(4, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = $"Main Video  {TimeSpan.FromSeconds(_project.VideoDuration):mm\\:ss}",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(235, 235, 240))
            }
        };
        filmstripGrid.Children.Add(badge);

        var filmstripBorder = new Border
        {
            Width = videoWidth,
            Height = 36,
            CornerRadius = new CornerRadius(3),
            BorderBrush = new SolidColorBrush(Color.FromRgb(48, 48, 58)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = filmstripGrid
        };
        Canvas.SetLeft(filmstripBorder, 0);
        Canvas.SetTop(filmstripBorder, 3);
        VideoTrackCanvas.Children.Add(filmstripBorder);

        // Vẽ sóng âm thanh gốc ngay bên dưới Filmstrip bằng StreamGeometry siêu mượt
        if (_project.WaveformPeaks.Count > 0)
        {
            var waveGeo = new StreamGeometry();
            using (var ctx = waveGeo.Open())
            {
                int count = _project.WaveformPeaks.Count;
                double stepX = videoWidth / count;
                double centerY = 48.0;
                double maxHalfH = 7.5;

                // Đường giữa mảnh
                ctx.BeginFigure(new Point(0, centerY), false, false);
                ctx.LineTo(new Point(videoWidth, centerY), true, false);

                for (int i = 0; i < count; i++)
                {
                    double x = i * stepX;
                    double h = Math.Max(1.0, _project.WaveformPeaks[i] * maxHalfH);
                    ctx.BeginFigure(new Point(x, centerY - h), false, false);
                    ctx.LineTo(new Point(x, centerY + h), true, false);
                }
            }
            waveGeo.Freeze();

            var wavePath = new System.Windows.Shapes.Path
            {
                Data = waveGeo,
                Stroke = new SolidColorBrush(Color.FromRgb(138, 138, 150)),
                StrokeThickness = 1.1
            };
            VideoTrackCanvas.Children.Add(wavePath);
        }

        // ---------------------------------------------------------------------
        // TRACK 1 (PHỤ ĐỀ) & TRACK 4 (THUYẾT MINH)
        // ---------------------------------------------------------------------
        foreach (var seg in _project.Segments)
        {
            bool isSelected = seg.Id == _selectedSegmentId;
            double left = seg.Start * _pixelsPerSecond;
            double subWidth = Math.Max(8, seg.SlotDuration * _pixelsPerSecond);

            var subBlock = new Border
            {
                Width = subWidth,
                Height = 20,
                Background = new SolidColorBrush(isSelected
                    ? Color.FromRgb(17, 94, 89)
                    : Color.FromRgb(15, 118, 110)),
                BorderBrush = new SolidColorBrush(isSelected
                    ? Color.FromRgb(229, 184, 75)
                    : Color.FromRgb(20, 184, 166)),
                BorderThickness = new Thickness(isSelected ? 1.6 : 1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 0, 4, 0),
                ToolTip = $"#{seg.Id} [{seg.TimeRangeDisplay}]\n{seg.TranslatedText}",
                Child = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(seg.TranslatedText) ? seg.OriginalText : seg.TranslatedText,
                    FontSize = 10,
                    Foreground = Brushes.White,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            subBlock.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                _selectedSegmentId = seg.Id;
                RedrawTracksOnly();
                SegmentSelected?.Invoke(this, seg);
                SeekToSeconds(seg.Start);
            };
            Canvas.SetLeft(subBlock, left);
            Canvas.SetTop(subBlock, 4);
            SubtitleTrackCanvas.Children.Add(subBlock);

            if (!string.IsNullOrWhiteSpace(seg.AudioFile) || seg.TtsDuration > 0)
            {
                bool isOverflow = seg.Status == "overflow";
                double audioDur = seg.TtsDuration > 0 ? seg.TtsDuration : seg.SlotDuration;
                double audioWidth = Math.Max(8, audioDur * _pixelsPerSecond);

                var audioBlock = new Border
                {
                    Width = audioWidth,
                    Height = 22,
                    Background = new SolidColorBrush(isOverflow
                        ? Color.FromRgb(127, 29, 29)
                        : Color.FromRgb(91, 33, 182)),
                    BorderBrush = new SolidColorBrush(isSelected
                        ? Color.FromRgb(229, 184, 75)
                        : isOverflow ? Color.FromRgb(239, 68, 68) : Color.FromRgb(139, 92, 246)),
                    BorderThickness = new Thickness(isSelected ? 1.6 : 1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0, 4, 0),
                    ToolTip = $"Thuyết minh #{seg.Id} • {seg.DurationDisplay}",
                    Child = new TextBlock
                    {
                        Text = $"♪ #{seg.Id} ({seg.SpeedRatio:0.00}x)",
                        FontSize = 10,
                        Foreground = Brushes.White,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                audioBlock.MouseLeftButtonDown += (s, e) =>
                {
                    e.Handled = true;
                    _selectedSegmentId = seg.Id;
                    RedrawTracksOnly();
                    SegmentSelected?.Invoke(this, seg);
                    SeekToSeconds(seg.Start);
                };
                Canvas.SetLeft(audioBlock, left);
                Canvas.SetTop(audioBlock, 5);
                AudioTrackCanvas.Children.Add(audioBlock);
            }
        }
    }

    private void UpdatePlayheadVisual()
    {
        double x = _currentTime * _pixelsPerSecond;
        PlayheadLine.X1 = x;
        PlayheadLine.X2 = x;
        Canvas.SetLeft(PlayheadHead, x - 4);
        Canvas.SetTop(PlayheadHead, 0);
    }

    private void SeekFromMouse(MouseEventArgs e)
    {
        var pos = e.GetPosition(TracksHostGrid);
        var sec = Math.Clamp(pos.X / _pixelsPerSecond, 0, _project?.VideoDuration ?? TotalDuration);
        SeekToSeconds(sec);
    }

    private void SeekToSeconds(double sec)
    {
        CurrentTime = sec;
        SeekRequested?.Invoke(this, sec);
    }

    private void TracksHostGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isScrubbing = true;
        TracksHostGrid.CaptureMouse();
        SeekFromMouse(e);
    }

    private void TracksHostGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isScrubbing && e.LeftButton == MouseButtonState.Pressed)
            SeekFromMouse(e);
    }

    private void TracksHostGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isScrubbing) return;
        _isScrubbing = false;
        TracksHostGrid.ReleaseMouseCapture();
    }

    private void ScrollHost_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawAll();

    private void BtnEyeSub_Click(object sender, RoutedEventArgs e) =>
        SubtitleTrackToggled?.Invoke(this, BtnEyeSub.IsChecked == true);

    private void BtnEyeBlur_Click(object sender, RoutedEventArgs e) =>
        BlurTrackToggled?.Invoke(this, BtnEyeBlur.IsChecked == true);

    private void BtnMuteOrig_Click(object sender, RoutedEventArgs e) =>
        OriginalAudioToggled?.Invoke(this, BtnMuteOrig.IsChecked == true);
}
