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
    private enum DragMode
    {
        None,
        Scrub,
        MoveSegment,
        ResizeLeft,
        ResizeRight,
        PanTimeline,
        TrimVideoLeft,
        TrimVideoRight
    }

    private const double EdgeHitWidth = 6.0;
    private const double MinSegmentDuration = 0.25;
    private const double SnapThresholdPx = 7.0;

    private ProjectData? _project;
    private readonly List<BitmapImage> _cachedThumbs = new();
    private readonly Dictionary<int, Border> _audioBlockMap = new();
    private readonly Dictionary<int, Border> _subBlockMap = new();

    private int _selectedSegmentId = -1;
    private double _pixelsPerSecond = 48.0;
    private double _currentTime;

    private DragMode _dragMode = DragMode.None;
    private SegmentItem? _dragSegment;
    private Border? _dragSubBlock;
    private Border? _dragAudioBlock;
    private Border? _videoLeftMask;
    private Border? _videoRightMask;
    private Border? _videoLeftHandle;
    private Border? _videoRightHandle;
    private double _dragStartX;
    private double _dragOrigStart;
    private double _dragOrigEnd;
    private double _dragMinStart;
    private double _dragMaxEnd;
    private double _dragNewStart;
    private double _dragNewEnd;
    private bool _hasDragged;

    private double _panStartMouseX;
    private double _panStartOffset;

    public event EventHandler<double>? SeekRequested;
    public event EventHandler<SegmentItem>? SegmentSelected;
    public event EventHandler<SegmentItem>? SegmentTimingChanged;
    public event EventHandler<(double TrimStart, double TrimEnd)>? VideoTrimChanged;
    public event EventHandler<(SegmentItem? Segment, string Action)>? SegmentActionRequested;
    public event EventHandler<bool>? SubtitleTrackToggled;
    public event EventHandler<bool>? BlurTrackToggled;
    public event EventHandler<bool>? OriginalAudioToggled;
    public event EventHandler<bool>? DubAudioToggled;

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
            double clamped = Math.Clamp(value, 18.0, 140.0);
            if (Math.Abs(_pixelsPerSecond - clamped) < 0.01) return;

            // Giữ điểm nhìn ổn định quanh vị trí kim Playhead khi phóng to / thu nhỏ
            double oldPlayheadScreenX = (_currentTime * _pixelsPerSecond) - ScrollHost.HorizontalOffset;
            _pixelsPerSecond = clamped;
            RedrawAll();

            if (ScrollHost.ViewportWidth > 0 && oldPlayheadScreenX >= 0 && oldPlayheadScreenX <= ScrollHost.ViewportWidth)
            {
                double targetOffset = Math.Clamp((_currentTime * _pixelsPerSecond) - oldPlayheadScreenX, 0, Math.Max(0, ScrollHost.ScrollableWidth));
                ScrollHost.ScrollToHorizontalOffset(targetOffset);
            }
        }
    }

    public double CurrentTime
    {
        get => _currentTime;
        set
        {
            _currentTime = Math.Max(0, value);
            UpdatePlayheadVisual();
            if (_dragMode == DragMode.None)
                EnsurePlayheadVisible();
        }
    }

    private bool IsSubTrackLocked => BtnLockSub?.IsChecked == true;

    public void LoadProject(ProjectData? project, int selectedSegmentId = -1, bool reloadMediaCache = false)
    {
        bool projectChanged = _project?.ProjectId != project?.ProjectId;
        _project = project;
        if (selectedSegmentId >= 0 || projectChanged || project == null)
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

    private (double start, double end) GetEffectiveVideoTrim()
    {
        double dur = _project?.VideoDuration ?? 0;
        if (_project == null || dur <= 0) return (0, 0);

        double start = Math.Clamp(_project.TrimStart, 0, Math.Max(0, dur - 0.5));
        double end = _project.TrimEnd > start + 0.25 && _project.TrimEnd <= dur
            ? _project.TrimEnd
            : dur;
        return (start, end);
    }

    private double ComputeCanvasWidth()
    {
        double viewportW = ScrollHost.ActualWidth > 0 ? ScrollHost.ActualWidth : 900;
        double contentW = TotalDuration * _pixelsPerSecond + 120;
        return Math.Max(viewportW, contentW);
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
        double majorStep = _pixelsPerSecond >= 85 ? 1 : _pixelsPerSecond >= 45 ? 2 : _pixelsPerSecond >= 28 ? 3 : 6;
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
        _audioBlockMap.Clear();
        _subBlockMap.Clear();

        if (_project == null) return;

        double videoWidth = Math.Max(20, _project.VideoDuration * _pixelsPerSecond);

        // ---------------------------------------------------------------------
        // TRACK 2: BỘ LỌC / LÀM MỜ XÓA SUB GỐC (CAM) — CHUỘT PHẢI BẬT / TẮT / RESET
        // ---------------------------------------------------------------------
        FilterTrackCanvas.ContextMenu = BuildFilterTrackContextMenu(_project.BlurEnabled);

        if (_project.BlurEnabled)
        {
            var blurBar = new Border
            {
                Width = videoWidth,
                Height = 18,
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Color.FromArgb(95, 234, 88, 12)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(249, 115, 22)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 0, 6, 0),
                ToolTip = "Chuột phải để tắt hoặc đặt lại khung làm mờ",
                ContextMenu = BuildFilterTrackContextMenu(true),
                Child = new TextBlock
                {
                    Text = "Mosaic / Làm mờ phụ đề gốc",
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 237, 213)),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                }
            };
            Canvas.SetLeft(blurBar, 0);
            Canvas.SetTop(blurBar, 4);
            FilterTrackCanvas.Children.Add(blurBar);
        }

        // ---------------------------------------------------------------------
        // TRACK 3: MAIN VIDEO FILMSTRIP + SÓNG ÂM THANH GỐC — CHUỘT PHẢI THAO TÁC NHANH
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
                    Stretch = Stretch.UniformToFill,
                    IsHitTestVisible = false
                });
            }
            filmstripGrid.Children.Add(stripPanel);
        }
        else
        {
            filmstripGrid.Background = new SolidColorBrush(Color.FromRgb(30, 34, 46));
        }

        bool origMuted = BtnMuteOrig?.IsChecked == false;
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(190, 12, 12, 16)),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1, 6, 1),
            Margin = new Thickness(4, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = $"Main Video  {TimeSpan.FromSeconds(_project.VideoDuration):mm\\:ss}{(origMuted ? "  (Tắt tiếng)" : "")}",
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
            Cursor = Cursors.Hand,
            ToolTip = "Kéo để tua nhanh · Chuột phải để bật/tắt tiếng gốc hoặc tách câu",
            ContextMenu = BuildVideoTrackContextMenu(),
            Child = filmstripGrid
        };
        Canvas.SetLeft(filmstripBorder, 0);
        Canvas.SetTop(filmstripBorder, 3);
        VideoTrackCanvas.Children.Add(filmstripBorder);

        if (_project.WaveformPeaks.Count > 0)
        {
            var waveGeo = new StreamGeometry();
            using (var ctx = waveGeo.Open())
            {
                int count = _project.WaveformPeaks.Count;
                double stepX = videoWidth / count;
                double centerY = 48.0;
                double maxHalfH = 7.5;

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
                Opacity = origMuted ? 0.30 : 1.0,
                Stroke = new SolidColorBrush(Color.FromRgb(138, 138, 150)),
                StrokeThickness = 1.1,
                IsHitTestVisible = false
            };
            VideoTrackCanvas.Children.Add(wavePath);
        }
        // ---------------------------------------------------------------------
        // LỚP PHỦ & TAY NẮM CẮT ĐẦU / CUỐI (TRIM IN / OUT) CHO TRACK 3
        // ---------------------------------------------------------------------
        var (trimStart, trimEnd) = GetEffectiveVideoTrim();
        double trimStartPx = trimStart * _pixelsPerSecond;
        double trimEndPx = trimEnd * _pixelsPerSecond;
        const double track3Height = 54.0;

        _videoLeftMask = new Border
        {
            Width = Math.Max(0, trimStartPx),
            Height = track3Height,
            Background = new SolidColorBrush(Color.FromArgb(175, 10, 10, 14)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_videoLeftMask, 0);
        Canvas.SetTop(_videoLeftMask, 2);
        VideoTrackCanvas.Children.Add(_videoLeftMask);

        _videoRightMask = new Border
        {
            Width = Math.Max(0, videoWidth - trimEndPx),
            Height = track3Height,
            Background = new SolidColorBrush(Color.FromArgb(175, 10, 10, 14)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_videoRightMask, trimEndPx);
        Canvas.SetTop(_videoRightMask, 2);
        VideoTrackCanvas.Children.Add(_videoRightMask);

        _videoLeftHandle = new Border
        {
            Width = 7,
            Height = track3Height,
            Cursor = Cursors.SizeWE,
            Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
            CornerRadius = new CornerRadius(3, 0, 0, 3),
            ToolTip = $"Điểm đầu (In): {trimStart:0.00}s — Kéo để cắt đầu video"
        };
        _videoLeftHandle.MouseLeftButtonDown += (s, e) =>
        {
            e.Handled = true;
            _dragMode = DragMode.TrimVideoLeft;
            _dragStartX = e.GetPosition(TracksHostGrid).X;
            _dragOrigStart = trimStart;
            _dragOrigEnd = trimEnd;
            _dragNewStart = trimStart;
            _dragNewEnd = trimEnd;
            _dragMinStart = 0;
            _dragMaxEnd = _project.VideoDuration;
            _hasDragged = false;
            TracksHostGrid.CaptureMouse();
        };
        Canvas.SetLeft(_videoLeftHandle, Math.Max(0, trimStartPx));
        Canvas.SetTop(_videoLeftHandle, 2);
        VideoTrackCanvas.Children.Add(_videoLeftHandle);

        _videoRightHandle = new Border
        {
            Width = 7,
            Height = track3Height,
            Cursor = Cursors.SizeWE,
            Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
            CornerRadius = new CornerRadius(0, 3, 3, 0),
            ToolTip = $"Điểm cuối (Out): {trimEnd:0.00}s — Kéo để cắt đuôi video"
        };
        _videoRightHandle.MouseLeftButtonDown += (s, e) =>
        {
            e.Handled = true;
            _dragMode = DragMode.TrimVideoRight;
            _dragStartX = e.GetPosition(TracksHostGrid).X;
            _dragOrigStart = trimStart;
            _dragOrigEnd = trimEnd;
            _dragNewStart = trimStart;
            _dragNewEnd = trimEnd;
            _dragMinStart = 0;
            _dragMaxEnd = _project.VideoDuration;
            _hasDragged = false;
            TracksHostGrid.CaptureMouse();
        };
        Canvas.SetLeft(_videoRightHandle, Math.Max(0, trimEndPx - 7));
        Canvas.SetTop(_videoRightHandle, 2);
        VideoTrackCanvas.Children.Add(_videoRightHandle);

        // ---------------------------------------------------------------------
        // TRACK 1 (PHỤ ĐỀ) & TRACK 4 (THUYẾT MINH — KÉO DỜI & DOUBLE-CLICK NGHE)
        // ---------------------------------------------------------------------
        bool dubMuted = BtnMuteDub?.IsChecked == false;

        foreach (var seg in _project.Segments)
        {
            bool isSelected = seg.Id == _selectedSegmentId;
            double left = seg.Start * _pixelsPerSecond;
            double subWidth = Math.Max(10, seg.SlotDuration * _pixelsPerSecond);

            // Tạo khối Phụ đề (Track 1)
            var subGrid = new Grid();
            subGrid.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(seg.TranslatedText) ? seg.OriginalText : seg.TranslatedText,
                FontSize = 10,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 5, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            });

            if (isSelected && !IsSubTrackLocked && subWidth >= 22)
            {
                subGrid.Children.Add(new Border
                {
                    Width = 3,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
                    CornerRadius = new CornerRadius(2, 0, 0, 2),
                    IsHitTestVisible = false
                });
                subGrid.Children.Add(new Border
                {
                    Width = 3,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
                    CornerRadius = new CornerRadius(0, 2, 2, 0),
                    IsHitTestVisible = false
                });
            }

            var subBlock = new Border
            {
                Width = subWidth,
                Height = 20,
                Opacity = IsSubTrackLocked ? 0.78 : 1.0,
                Background = new SolidColorBrush(isSelected
                    ? Color.FromRgb(17, 94, 89)
                    : Color.FromRgb(15, 118, 110)),
                BorderBrush = new SolidColorBrush(isSelected
                    ? Color.FromRgb(229, 184, 75)
                    : Color.FromRgb(20, 184, 166)),
                BorderThickness = new Thickness(isSelected ? 1.6 : 1),
                CornerRadius = new CornerRadius(3),
                ToolTip = $"#{seg.Id} [{seg.TimeRangeDisplay}] — Kéo thân để dời, kéo 2 mép để co giãn (giữ Alt để tắt hít)\n{seg.TranslatedText}",
                ContextMenu = BuildSegmentContextMenu(seg),
                Child = subGrid
            };

            Canvas.SetLeft(subBlock, left);
            Canvas.SetTop(subBlock, 4);
            SubtitleTrackCanvas.Children.Add(subBlock);
            _subBlockMap[seg.Id] = subBlock;

            // Tạo khối Âm thanh thuyết minh (Track 4)
            Border? audioBlock = null;
            if (!string.IsNullOrWhiteSpace(seg.AudioFile) || seg.TtsDuration > 0)
            {
                bool isOverflow = seg.Status == "overflow";
                double audioDur = seg.TtsDuration > 0 ? seg.TtsDuration : seg.SlotDuration;
                double audioWidth = Math.Max(8, audioDur * _pixelsPerSecond);

                audioBlock = new Border
                {
                    Width = audioWidth,
                    Height = 22,
                    Cursor = IsSubTrackLocked ? Cursors.Arrow : Cursors.SizeAll,
                    Opacity = dubMuted ? 0.42 : 1.0,
                    Background = new SolidColorBrush(isOverflow
                        ? Color.FromRgb(127, 29, 29)
                        : Color.FromRgb(91, 33, 182)),
                    BorderBrush = new SolidColorBrush(isSelected
                        ? Color.FromRgb(229, 184, 75)
                        : isOverflow ? Color.FromRgb(239, 68, 68) : Color.FromRgb(139, 92, 246)),
                    BorderThickness = new Thickness(isSelected ? 1.6 : 1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0, 4, 0),
                    ToolTip = $"Thuyết minh #{seg.Id} • {seg.DurationDisplay}\nKéo trái/phải để dời câu · Double-click để nghe thử",
                    ContextMenu = BuildSegmentContextMenu(seg),
                    Child = new TextBlock
                    {
                        Text = $"♪ #{seg.Id} ({seg.SpeedRatio:0.00}x)",
                        FontSize = 10,
                        Foreground = Brushes.White,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        IsHitTestVisible = false
                    }
                };

                audioBlock.MouseLeftButtonDown += (s, e) =>
                {
                    e.Handled = true;
                    _selectedSegmentId = seg.Id;
                    SegmentSelected?.Invoke(this, seg);

                    // Double-click vào khối âm thanh tím để nghe thử ngay
                    if (e.ClickCount == 2)
                    {
                        RedrawTracksOnly();
                        SegmentActionRequested?.Invoke(this, (seg, "play"));
                        return;
                    }

                    if (IsSubTrackLocked)
                    {
                        RedrawTracksOnly();
                        SeekToSeconds(seg.Start);
                        return;
                    }

                    // Kéo khối âm thanh tím sẽ dời đồng bộ cả khối phụ đề phía trên
                    audioBlock.BorderBrush = new SolidColorBrush(Color.FromRgb(229, 184, 75));
                    audioBlock.BorderThickness = new Thickness(1.6);

                    _dragMode = DragMode.MoveSegment;
                    _dragSegment = seg;
                    _dragSubBlock = _subBlockMap.TryGetValue(seg.Id, out var sb) ? sb : null;
                    _dragAudioBlock = audioBlock;
                    _dragStartX = e.GetPosition(TracksHostGrid).X;
                    _dragOrigStart = seg.Start;
                    _dragOrigEnd = seg.End;
                    _dragNewStart = seg.Start;
                    _dragNewEnd = seg.End;
                    _hasDragged = false;

                    ComputeNeighborBounds(seg, out _dragMinStart, out _dragMaxEnd);
                    TracksHostGrid.CaptureMouse();
                };

                Canvas.SetLeft(audioBlock, left);
                Canvas.SetTop(audioBlock, 5);
                AudioTrackCanvas.Children.Add(audioBlock);
                _audioBlockMap[seg.Id] = audioBlock;
            }

            // Gắn sự kiện kéo/co giãn cho khối Phụ đề
            subBlock.MouseMove += (s, e) =>
            {
                if (_dragMode != DragMode.None) return;
                if (IsSubTrackLocked)
                {
                    subBlock.Cursor = Cursors.Arrow;
                    return;
                }

                var hit = DetectBlockDragMode(subBlock, e.GetPosition(subBlock).X);
                subBlock.Cursor = hit is DragMode.ResizeLeft or DragMode.ResizeRight
                    ? Cursors.SizeWE
                    : Cursors.SizeAll;
            };

            subBlock.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                _selectedSegmentId = seg.Id;
                SegmentSelected?.Invoke(this, seg);

                if (e.ClickCount == 2 || IsSubTrackLocked)
                {
                    RedrawTracksOnly();
                    SeekToSeconds(seg.Start);
                    return;
                }

                subBlock.BorderBrush = new SolidColorBrush(Color.FromRgb(229, 184, 75));
                subBlock.BorderThickness = new Thickness(1.6);

                var localX = e.GetPosition(subBlock).X;
                _dragMode = DetectBlockDragMode(subBlock, localX);
                _dragSegment = seg;
                _dragSubBlock = subBlock;
                _dragAudioBlock = _audioBlockMap.TryGetValue(seg.Id, out var ab) ? ab : null;
                _dragStartX = e.GetPosition(TracksHostGrid).X;
                _dragOrigStart = seg.Start;
                _dragOrigEnd = seg.End;
                _dragNewStart = seg.Start;
                _dragNewEnd = seg.End;
                _hasDragged = false;

                ComputeNeighborBounds(seg, out _dragMinStart, out _dragMaxEnd);
                TracksHostGrid.CaptureMouse();
            };
        }
    }

    private ContextMenu BuildVideoTrackContextMenu()
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(27, 27, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 52, 64)),
            Foreground = Brushes.White,
            Padding = new Thickness(3)
        };

        bool isOrigOn = BtnMuteOrig?.IsChecked == true;
        var muteItem = new MenuItem
        {
            Header = isOrigOn ? "🔇  Tắt tiếng video gốc" : "🔊  Bật tiếng video gốc",
            Foreground = Brushes.White
        };
        muteItem.Click += (_, _) =>
        {
            if (BtnMuteOrig != null) BtnMuteOrig.IsChecked = !isOrigOn;
            RedrawTracksOnly();
            OriginalAudioToggled?.Invoke(this, !isOrigOn);
        };
        menu.Items.Add(muteItem);

        var splitItem = new MenuItem { Header = "✂  Tách câu phụ đề tại Playhead", Foreground = Brushes.White };
        splitItem.Click += (_, _) => SegmentActionRequested?.Invoke(this, (null, "split"));
        menu.Items.Add(splitItem);

        var addItem = new MenuItem { Header = "➕  Thêm câu phụ đề tại Playhead", Foreground = Brushes.White };
        addItem.Click += (_, _) => SegmentActionRequested?.Invoke(this, (null, "add"));
        menu.Items.Add(addItem);

        menu.Items.Add(new Separator());
        
        var trimInItem = new MenuItem { Header = "⇥  Cắt đầu video (In) tại Playhead", Foreground = Brushes.White };
        trimInItem.Click += (_, _) => SegmentActionRequested?.Invoke(this, (null, "trim_in"));
        menu.Items.Add(trimInItem);

        var trimOutItem = new MenuItem { Header = "⇤  Cắt đuôi video (Out) tại Playhead", Foreground = Brushes.White };
        trimOutItem.Click += (_, _) => SegmentActionRequested?.Invoke(this, (null, "trim_out"));
        menu.Items.Add(trimOutItem);

        var resetTrimItem = new MenuItem { Header = "↺  Khôi phục toàn bộ độ dài gốc", Foreground = Brushes.White };
        resetTrimItem.Click += (_, _) => SegmentActionRequested?.Invoke(this, (null, "reset_trim"));
        menu.Items.Add(resetTrimItem);

        var reloadItem = new MenuItem { Header = "🔄  Tải lại dải ảnh & sóng âm", Foreground = Brushes.White };
        reloadItem.Click += (_, _) => SegmentActionRequested?.Invoke(this, (null, "reload_media"));
        menu.Items.Add(reloadItem);

        return menu;
    }

    private ContextMenu BuildFilterTrackContextMenu(bool blurEnabled)
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(27, 27, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 52, 64)),
            Foreground = Brushes.White,
            Padding = new Thickness(3)
        };

        var toggleItem = new MenuItem
        {
            Header = blurEnabled ? "👁  Tắt khung làm mờ (Mosaic)" : "➕  Bật làm mờ xóa sub gốc (Mosaic)",
            Foreground = Brushes.White
        };
        toggleItem.Click += (_, _) =>
        {
            if (BtnEyeBlur != null) BtnEyeBlur.IsChecked = !blurEnabled;
            BlurTrackToggled?.Invoke(this, !blurEnabled);
        };
        menu.Items.Add(toggleItem);

        if (blurEnabled)
        {
            var resetItem = new MenuItem { Header = "🎯  Đặt lại khung làm mờ mặc định", Foreground = Brushes.White };
            resetItem.Click += (_, _) => SegmentActionRequested?.Invoke(this, (null, "reset_blur"));
            menu.Items.Add(resetItem);
        }

        return menu;
    }

    private ContextMenu BuildSegmentContextMenu(SegmentItem seg)
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(27, 27, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 52, 64)),
            Foreground = Brushes.White,
            Padding = new Thickness(3)
        };

        void AddAction(string header, string action)
        {
            var item = new MenuItem { Header = header, Foreground = Brushes.White };
            item.Click += (_, _) => SegmentActionRequested?.Invoke(this, (seg, action));
            menu.Items.Add(item);
        }

        AddAction("▶  Nghe giọng câu này", "play");
        AddAction("↻  Tạo lại giọng câu này", "regen");
        AddAction("📍  Nhảy Playhead tới đầu câu", "jump");
        menu.Items.Add(new Separator());
        AddAction("✂  Tách câu tại vị trí Playhead", "split");
        AddAction("🗑  Xóa câu này", "delete");
        return menu;
    }

    private void SubtitleTrackCanvas_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Chỉ mở menu thêm câu khi chuột phải trúng vùng trống (không trúng khối phụ đề)
        if (_project == null || e.OriginalSource != SubtitleTrackCanvas) return;

        double clickSec = Math.Clamp(e.GetPosition(TracksHostGrid).X / _pixelsPerSecond, 0, _project.VideoDuration);
        SeekToSeconds(clickSec);

        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(27, 27, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 52, 64)),
            Foreground = Brushes.White,
            Padding = new Thickness(3)
        };
        var addItem = new MenuItem
        {
            Header = $"➕  Thêm câu phụ đề tại {TimeSpan.FromSeconds(clickSec):mm\\:ss\\.ff}",
            Foreground = new SolidColorBrush(Color.FromRgb(245, 208, 107))
        };
        addItem.Click += (_, _) => SegmentActionRequested?.Invoke(this, (null, "add"));
        menu.Items.Add(addItem);
        menu.IsOpen = true;
        e.Handled = true;
    }

    private static DragMode DetectBlockDragMode(Border block, double localX)
    {
        if (block.Width >= 20)
        {
            if (localX <= EdgeHitWidth) return DragMode.ResizeLeft;
            if (localX >= block.Width - EdgeHitWidth) return DragMode.ResizeRight;
        }
        return DragMode.MoveSegment;
    }

    private void ComputeNeighborBounds(SegmentItem target, out double minStart, out double maxEnd)
    {
        minStart = 0;
        maxEnd = _project?.VideoDuration ?? TotalDuration;
        if (_project == null) return;

        foreach (var other in _project.Segments)
        {
            if (other.Id == target.Id) continue;
            if (other.End <= target.Start + 0.05 && other.End > minStart)
                minStart = other.End;
            if (other.Start >= target.End - 0.05 && other.Start < maxEnd)
                maxEnd = other.Start;
        }

        // Phòng trường hợp timestamp Whisper có chồng nhẹ sẵn để tránh lỗi Clamp(min > max)
        minStart = Math.Min(minStart, target.Start);
        maxEnd = Math.Max(maxEnd, target.End);
    }

    private double ApplySnap(double candidateSec, out double? snappedLineSec)
    {
        snappedLineSec = null;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
            return candidateSec;

        double thresholdSec = SnapThresholdPx / _pixelsPerSecond;
        double bestTarget = candidateSec;
        double bestDist = thresholdSec;

        void TryCandidate(double target)
        {
            double dist = Math.Abs(candidateSec - target);
            if (dist <= bestDist)
            {
                bestDist = dist;
                bestTarget = target;
            }
        }

        TryCandidate(_currentTime);
        TryCandidate(_dragMinStart);
        TryCandidate(_dragMaxEnd);

        if (bestTarget != candidateSec)
            snappedLineSec = bestTarget;

        return bestTarget;
    }

    private void ShowSnapGuide(double? snapSec)
    {
        if (snapSec.HasValue)
        {
            double x = snapSec.Value * _pixelsPerSecond;
            SnapGuideLine.X1 = x;
            SnapGuideLine.X2 = x;
            SnapGuideLine.Visibility = Visibility.Visible;
        }
        else
        {
            SnapGuideLine.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowDragHint(double startSec, double endSec, double anchorX)
    {
        DragHintText.Text = $"{startSec:0.00}s → {endSec:0.00}s ({endSec - startSec:0.00}s)";
        double clampedX = Math.Clamp(anchorX, ScrollHost.HorizontalOffset + 4, Math.Max(4, TracksHostGrid.Width - 150));
        Canvas.SetLeft(DragHintBorder, clampedX);
        Canvas.SetTop(DragHintBorder, 2);
        DragHintBorder.Visibility = Visibility.Visible;
    }

    private void UpdatePlayheadVisual()
    {
        double x = _currentTime * _pixelsPerSecond;
        PlayheadLine.X1 = x;
        PlayheadLine.X2 = x;
        Canvas.SetLeft(PlayheadHead, x - 4);
        Canvas.SetTop(PlayheadHead, 0);
    }

    private void EnsurePlayheadVisible()
    {
        if (ScrollHost.ViewportWidth <= 0) return;
        double x = _currentTime * _pixelsPerSecond;
        double left = ScrollHost.HorizontalOffset;
        double right = left + ScrollHost.ViewportWidth;

        if (x > right - 32)
            ScrollHost.ScrollToHorizontalOffset(Math.Clamp(x - ScrollHost.ViewportWidth * 0.2, 0, Math.Max(0, ScrollHost.ScrollableWidth)));
        else if (x < left)
            ScrollHost.ScrollToHorizontalOffset(Math.Max(0, x - 40));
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

    private void ScrollHost_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Giữ Ctrl + Lăn chuột để MainWindow phóng to/thu nhỏ Timeline
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            return;

        double multiplier = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 1.8 : 0.85;
        double target = ScrollHost.HorizontalOffset - (e.Delta * multiplier);
        ScrollHost.ScrollToHorizontalOffset(Math.Clamp(target, 0, Math.Max(0, ScrollHost.ScrollableWidth)));
        e.Handled = true;
    }

    private void TracksHostGrid_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            _dragMode = DragMode.PanTimeline;
            _panStartMouseX = e.GetPosition(ScrollHost).X;
            _panStartOffset = ScrollHost.HorizontalOffset;
            TracksHostGrid.Cursor = Cursors.ScrollWE;
            TracksHostGrid.CaptureMouse();
            e.Handled = true;
        }
    }

    private void TracksHostGrid_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _dragMode == DragMode.PanTimeline)
        {
            _dragMode = DragMode.None;
            TracksHostGrid.Cursor = Cursors.Arrow;
            TracksHostGrid.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void TracksHostGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode != DragMode.None) return;
        _dragMode = DragMode.Scrub;
        TracksHostGrid.CaptureMouse();
        SeekFromMouse(e);
    }

    private void TracksHostGrid_MouseMove(object sender, MouseEventArgs e)
    {
        var hostPos = e.GetPosition(TracksHostGrid);

        if (_dragMode == DragMode.None)
        {
            if (_project != null)
            {
                double x = Math.Clamp(hostPos.X, 0, TracksHostGrid.Width);
                HoverLine.X1 = x;
                HoverLine.X2 = x;
                HoverLine.Visibility = Visibility.Visible;
            }
            return;
        }

        HoverLine.Visibility = Visibility.Collapsed;

        if (_dragMode == DragMode.PanTimeline)
        {
            double dx = e.GetPosition(ScrollHost).X - _panStartMouseX;
            ScrollHost.ScrollToHorizontalOffset(Math.Clamp(_panStartOffset - dx, 0, Math.Max(0, ScrollHost.ScrollableWidth)));
            return;
        }

        if (_dragMode == DragMode.Scrub && e.LeftButton == MouseButtonState.Pressed)
        {
            SeekFromMouse(e);
            return;
        }
        if (_dragMode is DragMode.TrimVideoLeft or DragMode.TrimVideoRight && _project != null && e.LeftButton == MouseButtonState.Pressed)
        {
            double dt = (hostPos.X - _dragStartX) / _pixelsPerSecond;
            double videoDur = _project.VideoDuration;
            double videoWidth = Math.Max(20, videoDur * _pixelsPerSecond);
            double? snapLine = null;
            _hasDragged = true;

            if (_dragMode == DragMode.TrimVideoLeft)
            {
                double maxIn = Math.Max(0, _dragOrigEnd - 0.5);
                double rawIn = Math.Clamp(_dragOrigStart + dt, 0, maxIn);
                _dragNewStart = Math.Clamp(ApplySnap(rawIn, out snapLine), 0, maxIn);
                _dragNewEnd = _dragOrigEnd;
            }
            else
            {
                double minOut = Math.Min(videoDur, _dragOrigStart + 0.5);
                double rawOut = Math.Clamp(_dragOrigEnd + dt, minOut, videoDur);
                _dragNewStart = _dragOrigStart;
                _dragNewEnd = Math.Clamp(ApplySnap(rawOut, out snapLine), minOut, videoDur);
            }

            double leftPx = _dragNewStart * _pixelsPerSecond;
            double rightPx = _dragNewEnd * _pixelsPerSecond;

            if (_videoLeftMask != null) _videoLeftMask.Width = Math.Max(0, leftPx);
            if (_videoLeftHandle != null) Canvas.SetLeft(_videoLeftHandle, Math.Max(0, leftPx));
            if (_videoRightMask != null)
            {
                _videoRightMask.Width = Math.Max(0, videoWidth - rightPx);
                Canvas.SetLeft(_videoRightMask, rightPx);
            }
            if (_videoRightHandle != null) Canvas.SetLeft(_videoRightHandle, Math.Max(0, rightPx - 7));

            ShowSnapGuide(snapLine);
            ShowDragHint(_dragNewStart, _dragNewEnd, _dragMode == DragMode.TrimVideoLeft ? leftPx : rightPx - 120);
            return;
        }

        if (_dragSegment != null && _dragSubBlock != null && e.LeftButton == MouseButtonState.Pressed)
        {
            double dx = hostPos.X - _dragStartX;
            if (!_hasDragged && Math.Abs(dx) < 3.0) return;
            _hasDragged = true;

            double dt = dx / _pixelsPerSecond;
            double dur = Math.Max(MinSegmentDuration, _dragOrigEnd - _dragOrigStart);
            double? snapLine = null;

            if (_dragMode == DragMode.MoveSegment)
            {
                double maxStart = Math.Max(_dragMinStart, _dragMaxEnd - dur);
                double rawStart = Math.Clamp(_dragOrigStart + dt, _dragMinStart, maxStart);

                // Thử hít mép trái trước; nếu không hít thì thử hít mép phải
                double snappedStart = ApplySnap(rawStart, out snapLine);
                if (!snapLine.HasValue)
                {
                    double snappedEnd = ApplySnap(rawStart + dur, out snapLine);
                    if (snapLine.HasValue)
                        snappedStart = snappedEnd - dur;
                }

                _dragNewStart = Math.Clamp(snappedStart, _dragMinStart, maxStart);
                _dragNewEnd = _dragNewStart + dur;
            }
            else if (_dragMode == DragMode.ResizeLeft)
            {
                double maxLeft = Math.Max(_dragMinStart, _dragOrigEnd - MinSegmentDuration);
                double rawStart = Math.Clamp(_dragOrigStart + dt, _dragMinStart, maxLeft);
                _dragNewStart = Math.Clamp(ApplySnap(rawStart, out snapLine), _dragMinStart, maxLeft);
                _dragNewEnd = _dragOrigEnd;
            }
            else if (_dragMode == DragMode.ResizeRight)
            {
                double minRight = Math.Min(_dragMaxEnd, _dragOrigStart + MinSegmentDuration);
                double rawEnd = Math.Clamp(_dragOrigEnd + dt, minRight, _dragMaxEnd);
                _dragNewStart = _dragOrigStart;
                _dragNewEnd = Math.Clamp(ApplySnap(rawEnd, out snapLine), minRight, _dragMaxEnd);
            }

            double newLeftPx = _dragNewStart * _pixelsPerSecond;
            _dragSubBlock.Width = Math.Max(10, (_dragNewEnd - _dragNewStart) * _pixelsPerSecond);
            Canvas.SetLeft(_dragSubBlock, newLeftPx);

            if (_dragAudioBlock != null)
                Canvas.SetLeft(_dragAudioBlock, newLeftPx);

            ShowSnapGuide(snapLine);
            ShowDragHint(_dragNewStart, _dragNewEnd, newLeftPx);
        }
    }

    private void TracksHostGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None || _dragMode == DragMode.PanTimeline) return;

        var finishedMode = _dragMode;
        var seg = _dragSegment;
        bool dragged = _hasDragged;

        _dragMode = DragMode.None;
        _dragSegment = null;
        _dragSubBlock = null;
        _dragAudioBlock = null;
        _hasDragged = false;
        DragHintBorder.Visibility = Visibility.Collapsed;
        SnapGuideLine.Visibility = Visibility.Collapsed;
        TracksHostGrid.ReleaseMouseCapture();

        if (finishedMode is DragMode.MoveSegment or DragMode.ResizeLeft or DragMode.ResizeRight && seg != null)
        {
            if (dragged)
            {
                seg.Start = Math.Round(_dragNewStart, 3);
                seg.End = Math.Round(_dragNewEnd, 3);
                RedrawTracksOnly();
                SegmentTimingChanged?.Invoke(this, seg);
            }
            else
            {
                RedrawTracksOnly();
                SeekToSeconds(seg.Start);
            }
        }
        if (finishedMode is DragMode.TrimVideoLeft or DragMode.TrimVideoRight && _project != null && dragged)
        {
            _project.TrimStart = Math.Round(_dragNewStart, 3);
            _project.TrimEnd = Math.Round(_dragNewEnd, 3);
            RedrawTracksOnly();
            VideoTrimChanged?.Invoke(this, (_project.TrimStart, _project.TrimEnd));
        }
    }

    private void TracksHostGrid_MouseLeave(object sender, MouseEventArgs e)
    {
        HoverLine.Visibility = Visibility.Collapsed;
    }

    private void ScrollHost_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawAll();

    private void BtnEyeSub_Click(object sender, RoutedEventArgs e) =>
        SubtitleTrackToggled?.Invoke(this, BtnEyeSub.IsChecked == true);

    private void BtnLockSub_Click(object sender, RoutedEventArgs e) =>
        RedrawTracksOnly();

    private void BtnEyeBlur_Click(object sender, RoutedEventArgs e) =>
        BlurTrackToggled?.Invoke(this, BtnEyeBlur.IsChecked == true);

    private void BtnMuteOrig_Click(object sender, RoutedEventArgs e)
    {
        RedrawTracksOnly();
        OriginalAudioToggled?.Invoke(this, BtnMuteOrig.IsChecked == true);
    }

    private void BtnMuteDub_Click(object sender, RoutedEventArgs e)
    {
        RedrawTracksOnly();
        DubAudioToggled?.Invoke(this, BtnMuteDub.IsChecked == true);
    }
}