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
        TrimClipLeft,
        TrimClipRight,
        PanTimeline,
        MoveVideoClip,
        MoveOverlay,
        ResizeOverlayLeft,
        ResizeOverlayRight
    }

    private const double EdgeHitWidth = 6.0;
    private const double MinSegmentDuration = 0.25;
    private const double MinClipDuration = 0.30;
    private const double SnapThresholdPx = 7.0;

    private ProjectData? _project;
    private readonly List<BitmapImage> _cachedThumbs = new();
    private readonly Dictionary<int, Border> _audioBlockMap = new();
    private readonly Dictionary<int, Border> _subBlockMap = new();

    private int _selectedSegmentId = -1;
    private int _selectedVideoClipId = -1;
    private int _selectedOverlayId = -1;
    private double _pixelsPerSecond = 48.0;
    private double _currentTime;

    private DragMode _dragMode = DragMode.None;
    private SegmentItem? _dragSegment;
    private VideoClipItem? _dragClip;
    private VideoOverlayItem? _dragOverlay;
    private Border? _dragClipBlock;
    private Border? _dragOverlayBlock;
    private Border? _dragSubBlock;
    private Border? _dragAudioBlock;
    private double _dragStartX;
    private double _dragOrigStart;
    private double _dragOrigEnd;
    private double _dragOrigTimelineStart;
    private double _dragMinStart;
    private double _dragMaxEnd;
    private double _dragNewStart;
    private double _dragNewEnd;
    private bool _hasDragged;

    private double _panStartMouseX;
    private double _panStartOffset;

    public bool IsSnapEnabled { get; set; } = true;
    public int SelectedVideoClipId => _selectedVideoClipId;
    public int SelectedOverlayId => _selectedOverlayId;
    public IReadOnlyList<BitmapImage> CachedFilmstripThumbs => _cachedThumbs;

    public event EventHandler<double>? SeekRequested;
    public event EventHandler<SegmentItem>? SegmentSelected;
    public event EventHandler<SegmentItem>? SegmentTimingChanged;
    public event EventHandler<(SegmentItem? Segment, string Action)>? SegmentActionRequested;
    public event EventHandler<VideoClipItem?>? VideoClipSelected;
    public event EventHandler<VideoClipItem>? VideoClipChanged;
    public event EventHandler<(VideoClipItem Clip, string Action)>? VideoClipActionRequested;
    public event EventHandler<VideoOverlayItem?>? OverlaySelected;
    public event EventHandler<VideoOverlayItem>? OverlayTimingChanged;
    public event EventHandler<(VideoOverlayItem? Overlay, string Action, double ClickTime)>? OverlayActionRequested;
    public event EventHandler? UndoSnapshotRequested;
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
    private bool IsOverlayTrackLocked => BtnLockOverlay?.IsChecked == true;

    public void LoadProject(ProjectData? project, int selectedSegmentId = -1, bool reloadMediaCache = false, int selectedClipId = -1, int selectedOverlayId = -2)
    {
        bool projectChanged = _project?.ProjectId != project?.ProjectId;
        _project = project;
        _project?.EnsureVideoClipsInitialized();
        if (_project != null)
        {
            double dur = _project.VideoClips.Count > 0 ? _project.VideoClips.Max(c => c.TimelineEnd) : _project.VideoDuration;
            _project.EnsureOverlaysInitialized(dur);
            if (BtnEyeBlur != null)
                BtnEyeBlur.IsChecked = _project.OverlaysTrackVisible;
        }

        if (selectedSegmentId >= 0 || projectChanged || project == null)
            _selectedSegmentId = selectedSegmentId;

        if (selectedOverlayId != -2)
            _selectedOverlayId = selectedOverlayId;
        else if (project == null || projectChanged || !_project!.Overlays.Any(o => o.Id == _selectedOverlayId))
            _selectedOverlayId = -1;

        if (selectedClipId >= 0)
        {
            _selectedVideoClipId = selectedClipId;
            if (selectedOverlayId == -2) _selectedOverlayId = -1;
        }
        else if (project == null)
            _selectedVideoClipId = -1;
        else if (_selectedOverlayId >= 0 || _selectedSegmentId >= 0)
            _selectedVideoClipId = -1;
        else if (projectChanged || !_project!.VideoClips.Any(c => c.Id == _selectedVideoClipId))
            _selectedVideoClipId = _project!.VideoClips.FirstOrDefault()?.Id ?? -1;

        if (projectChanged || reloadMediaCache)
            LoadFilmstripBitmaps();

        RedrawAll();
    }

    public void HighlightSegment(int segmentId)
    {
        if (_selectedSegmentId == segmentId && _selectedOverlayId == -1) return;
        _selectedSegmentId = segmentId;
        if (segmentId >= 0)
        {
            _selectedVideoClipId = -1;
            _selectedOverlayId = -1;
        }
        RedrawTracksOnly();
    }

    public void SelectVideoClip(int clipId)
    {
        if (_selectedVideoClipId == clipId && _selectedOverlayId == -1) return;
        _selectedVideoClipId = clipId;
        if (clipId >= 0)
        {
            _selectedSegmentId = -1;
            _selectedOverlayId = -1;
        }
        RedrawTracksOnly();
    }

    public void SelectOverlay(int overlayId)
    {
        if (_selectedOverlayId == overlayId) return;
        _selectedOverlayId = overlayId;
        if (overlayId >= 0)
        {
            _selectedSegmentId = -1;
            _selectedVideoClipId = -1;
        }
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

    private double TotalDuration
    {
        get
        {
            if (_project == null) return 26.0;
            double clipEnd = _project.VideoClips.Count > 0 ? _project.VideoClips.Max(c => c.TimelineEnd) : _project.VideoDuration;
            double segEnd = _project.Segments.Count > 0 ? _project.Segments.Max(s => s.End) : 0;
            double ovEnd = _project.Overlays.Count > 0 ? _project.Overlays.Max(o => o.End) : 0;
            return Math.Max(26.0, Math.Max(clipEnd, Math.Max(segEnd, ovEnd)));
        }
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
        _project.EnsureVideoClipsInitialized();

        double totalEditedDur = _project.VideoClips.Count > 0
            ? _project.VideoClips.Max(c => c.TimelineEnd)
            : _project.VideoDuration;
        double totalTrackWidth = Math.Max(20, totalEditedDur * _pixelsPerSecond);

        // ---------------------------------------------------------------------
        // TRACK 2: ĐA LỚP PHỦ THEO THỜI GIAN (MOSAIC BLUR / KHỐI CHE / ẢNH LOGO)
        // ---------------------------------------------------------------------
        _project.EnsureOverlaysInitialized(totalEditedDur);
        bool trackVisible = _project.OverlaysTrackVisible;
        var orderedOverlays = _project.Overlays
            .OrderBy(o => o.Start)
            .ThenByDescending(o => o.Duration)
            .ToList();

        // Phân làn thông minh khi có nhiều lớp phủ chồng thời gian lên nhau
        var laneEnds = new List<double>();
        var overlayLaneMap = new Dictionary<int, int>();
        foreach (var ov in orderedOverlays)
        {
            int assignedLane = -1;
            for (int l = 0; l < laneEnds.Count; l++)
            {
                if (laneEnds[l] <= ov.Start + 0.03)
                {
                    assignedLane = l;
                    laneEnds[l] = ov.End;
                    break;
                }
            }
            if (assignedLane < 0)
            {
                assignedLane = laneEnds.Count;
                laneEnds.Add(ov.End);
            }
            overlayLaneMap[ov.Id] = assignedLane;
        }

        bool multiLane = laneEnds.Count >= 2;

        foreach (var ov in orderedOverlays)
        {
            bool isOvSelected = ov.Id == _selectedOverlayId;
            double ovLeft = Math.Max(0, ov.Start * _pixelsPerSecond);
            double ovWidth = Math.Max(12, ov.Duration * _pixelsPerSecond);
            int lane = overlayLaneMap.GetValueOrDefault(ov.Id, 0);

            double blockHeight = multiLane ? 11.0 : 18.0;
            double blockTop = multiLane ? (lane % 2 == 0 ? 2.0 : 13.5) : 4.0;

            Color bgCol, borderCol, textCol;
            string prefix;
            string fallbackLabel;
            switch (ov.Type)
            {
                case "Text":
                    bgCol = Color.FromArgb(150, 6, 95, 70);
                    borderCol = Color.FromRgb(52, 211, 153);
                    textCol = Color.FromRgb(209, 250, 229);
                    prefix = "𝐓 ";
                    fallbackLabel = string.IsNullOrWhiteSpace(ov.TextContent)
                        ? $"Tiêu đề #{ov.Id}"
                        : ov.TextContent.Replace("\r", " ").Replace("\n", " ");
                    break;
                case "Image":
                    bgCol = Color.FromArgb(140, 3, 105, 161);
                    borderCol = Color.FromRgb(56, 189, 248);
                    textCol = Color.FromRgb(224, 242, 254);
                    prefix = "🖼 ";
                    fallbackLabel = string.IsNullOrWhiteSpace(ov.ImagePath) ? $"Logo #{ov.Id}" : System.IO.Path.GetFileName(ov.ImagePath);
                    break;
                case "SolidBox":
                    bgCol = Color.FromArgb(145, 109, 40, 217);
                    borderCol = Color.FromRgb(167, 139, 250);
                    textCol = Color.FromRgb(243, 232, 255);
                    prefix = "■ ";
                    fallbackLabel = $"Khối che #{ov.Id}";
                    break;
                default:
                    bgCol = Color.FromArgb(135, 234, 88, 12);
                    borderCol = Color.FromRgb(249, 115, 22);
                    textCol = Color.FromRgb(255, 237, 213);
                    prefix = "▓ ";
                    fallbackLabel = $"Làm mờ #{ov.Id}";
                    break;
            }

            string title = prefix + (string.IsNullOrWhiteSpace(ov.Label) ? fallbackLabel : ov.Label);
            var ovGrid = new Grid();
            ovGrid.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = multiLane ? 8.5 : 10,
                FontWeight = isOvSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = new SolidColorBrush(textCol),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 5, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            });

            if (isOvSelected && !IsOverlayTrackLocked && ovWidth >= 22)
            {
                ovGrid.Children.Add(new Border
                {
                    Width = 3,
                    Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    CornerRadius = new CornerRadius(2, 0, 0, 2),
                    IsHitTestVisible = false
                });
                ovGrid.Children.Add(new Border
                {
                    Width = 3,
                    Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    CornerRadius = new CornerRadius(0, 2, 2, 0),
                    IsHitTestVisible = false
                });
            }

            var ovBlock = new Border
            {
                Width = ovWidth,
                Height = blockHeight,
                Opacity = (!trackVisible || !ov.IsEnabled) ? 0.35 : 1.0,
                Cursor = _isRazorMode ? Cursors.Cross : (IsOverlayTrackLocked ? Cursors.Arrow : Cursors.SizeAll),
                Background = new SolidColorBrush(bgCol),
                BorderBrush = new SolidColorBrush(isOvSelected ? Color.FromRgb(229, 184, 75) : borderCol),
                BorderThickness = new Thickness(isOvSelected ? 1.8 : 1.0),
                CornerRadius = new CornerRadius(3),
                ToolTip = $"{title} ({ov.Start:0.00}s → {ov.End:0.00}s)\nKéo thân để dời thời điểm · Kéo 2 mép để co giãn · Chuột phải để tùy chọn",
                ContextMenu = BuildOverlayItemContextMenu(ov),
                Child = ovGrid
            };

            // Ưu tiên block đang chọn và block thời lượng ngắn nổi lên trên để luôn bấm chọn được
            int zPriority = isOvSelected ? 14 : (ov.Duration < totalEditedDur * 0.85 ? 8 : 3) + (lane % 3);
            Panel.SetZIndex(ovBlock, zPriority);

            ovBlock.MouseMove += (s, e) =>
            {
                if (_dragMode != DragMode.None) return;
                if (_isRazorMode) { ovBlock.Cursor = Cursors.Cross; return; }
                if (IsOverlayTrackLocked) { ovBlock.Cursor = Cursors.Arrow; return; }
                double lx = e.GetPosition(ovBlock).X;
                if (ovBlock.Width >= 20 && (lx <= EdgeHitWidth || lx >= ovBlock.Width - EdgeHitWidth))
                    ovBlock.Cursor = Cursors.SizeWE;
                else
                    ovBlock.Cursor = Cursors.SizeAll;
            };

            ovBlock.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                double hostX = e.GetPosition(TracksHostGrid).X;
                _selectedOverlayId = ov.Id;
                _selectedSegmentId = -1;
                _selectedVideoClipId = -1;
                OverlaySelected?.Invoke(this, ov);

                if (_isRazorMode)
                {
                    double cutSec = Math.Clamp(hostX / _pixelsPerSecond, 0, TotalDuration);
                    SeekToSeconds(cutSec);
                    OverlayActionRequested?.Invoke(this, (ov, "split_overlay", cutSec));
                    return;
                }

                if (e.ClickCount == 2 || IsOverlayTrackLocked)
                {
                    RedrawTracksOnly();
                    SeekToSeconds(ov.Start);
                    return;
                }

                ovBlock.BorderBrush = new SolidColorBrush(Color.FromRgb(229, 184, 75));
                ovBlock.BorderThickness = new Thickness(1.8);

                double lx = e.GetPosition(ovBlock).X;
                if (ovBlock.Width >= 20 && lx <= EdgeHitWidth)
                    _dragMode = DragMode.ResizeOverlayLeft;
                else if (ovBlock.Width >= 20 && lx >= ovBlock.Width - EdgeHitWidth)
                    _dragMode = DragMode.ResizeOverlayRight;
                else
                    _dragMode = DragMode.MoveOverlay;

                _dragOverlay = ov;
                _dragOverlayBlock = ovBlock;
                _dragStartX = hostX;
                _dragOrigStart = ov.Start;
                _dragOrigEnd = ov.End;
                _dragNewStart = ov.Start;
                _dragNewEnd = ov.End;
                _dragMinStart = 0;
                _dragMaxEnd = Math.Max(totalEditedDur, ov.End);
                _hasDragged = false;
                TracksHostGrid.CaptureMouse();
            };

            Canvas.SetLeft(ovBlock, ovLeft);
            Canvas.SetTop(ovBlock, blockTop);
            FilterTrackCanvas.Children.Add(ovBlock);
        }

        // ---------------------------------------------------------------------
        // TRACK 3: ĐA ĐOẠN VIDEO CLIP (FILMSTRIP + SÓNG ÂM DÀY TRONG KHUNG VIỀN VÀNG)
        // ---------------------------------------------------------------------
        bool origTrackMuted = BtnMuteOrig?.IsChecked == false;
        double srcTotalDur = Math.Max(0.1, _project.VideoDuration);

        foreach (var clip in _project.VideoClips.OrderBy(c => c.TimelineStart))
        {
            bool isSelected = clip.Id == _selectedVideoClipId;
            double clipLeft = clip.TimelineStart * _pixelsPerSecond;
            double clipWidth = Math.Max(16, clip.Duration * _pixelsPerSecond);

            var clipGrid = new Grid { Width = clipWidth, Height = 52, ClipToBounds = true };
            clipGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });
            clipGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });

            // Dải ảnh Filmstrip đúng theo khoảng [clip.SourceStart, clip.SourceEnd]
            var filmContainer = new Grid { ClipToBounds = true, Background = new SolidColorBrush(Color.FromRgb(24, 26, 34)) };
            if (_cachedThumbs.Count > 0)
            {
                const double tileW = 62.0;
                int tileCount = Math.Max(1, (int)Math.Ceiling(clipWidth / tileW));
                var stripPanel = new StackPanel { Orientation = Orientation.Horizontal };

                for (int i = 0; i < tileCount; i++)
                {
                    double fracInClip = tileCount <= 1 ? 0.5 : i / (double)tileCount;
                    double srcSec = clip.SourceStart + fracInClip * (clip.SourceEnd - clip.SourceStart);
                    int bmpIdx = Math.Clamp((int)((srcSec / srcTotalDur) * _cachedThumbs.Count), 0, _cachedThumbs.Count - 1);

                    var img = new Image
                    {
                        Source = _cachedThumbs[bmpIdx],
                        Width = tileW,
                        Height = 34,
                        Stretch = Stretch.UniformToFill,
                        IsHitTestVisible = false
                    };
                    if (clip.IsFlippedH)
                    {
                        img.RenderTransformOrigin = new Point(0.5, 0.5);
                        img.RenderTransform = new ScaleTransform(-1, 1);
                    }
                    stripPanel.Children.Add(img);
                }
                filmContainer.Children.Add(stripPanel);
            }

            // Nhãn "Main Video 01:05" + huy hiệu lật ngang / tắt tiếng / âm lượng / fade
            string volFlag = (clip.IsMuted || origTrackMuted)
                ? " 🔇"
                : (Math.Abs(clip.Volume - 1.0) > 0.02 ? $" {clip.Volume * 100:0}%" : "");
            string fadeFlag = (clip.FadeInSec > 0.02 || clip.FadeOutSec > 0.02) ? " ◐" : "";
            string flags = (clip.IsFlippedH ? " ↔" : "") + volFlag + fadeFlag;
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(195, 14, 14, 18)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 6, 1),
                Margin = new Thickness(4, 3, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = $"{clip.Label}  {TimeSpan.FromSeconds(clip.Duration):mm\\:ss}{flags}",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(238, 238, 242))
                }
            };
            filmContainer.Children.Add(badge);

            // Vạch xiên báo hiệu vùng Fade In / Fade Out trên đầu clip
            if (clip.FadeInSec > 0.02)
            {
                double fiW = Math.Clamp(clip.FadeInSec * _pixelsPerSecond, 6, clipWidth * 0.5);
                var fiPoly = new Polygon
                {
                    Points = new PointCollection { new Point(0, 0), new Point(fiW, 0), new Point(0, 34) },
                    Fill = new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)),
                    IsHitTestVisible = false
                };
                filmContainer.Children.Add(fiPoly);
            }
            if (clip.FadeOutSec > 0.02)
            {
                double foW = Math.Clamp(clip.FadeOutSec * _pixelsPerSecond, 6, clipWidth * 0.5);
                var foPoly = new Polygon
                {
                    Points = new PointCollection { new Point(clipWidth - foW, 0), new Point(clipWidth, 0), new Point(clipWidth, 34) },
                    Fill = new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)),
                    IsHitTestVisible = false
                };
                filmContainer.Children.Add(foPoly);
            }
            Grid.SetRow(filmContainer, 0);
            clipGrid.Children.Add(filmContainer);

            // Sóng âm dày sắc nét đặt gọn bên dưới Filmstrip trong cùng khung clip
            var waveHost = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(22, 22, 26)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(34, 34, 42)),
                BorderThickness = new Thickness(0, 1, 0, 0),
                ClipToBounds = true,
                IsHitTestVisible = false
            };

            if (_project.WaveformPeaks.Count > 0)
            {
                var waveGeo = new StreamGeometry();
                using (var ctx = waveGeo.Open())
                {
                    double centerY = 8.5;
                    double maxHalfH = 6.5;
                    const double barStep = 2.6;
                    int barCount = Math.Max(4, (int)(clipWidth / barStep));
                    int peakTotal = _project.WaveformPeaks.Count;

                    ctx.BeginFigure(new Point(0, centerY), false, false);
                    ctx.LineTo(new Point(clipWidth, centerY), true, false);

                    for (int b = 0; b < barCount; b++)
                    {
                        double x = b * barStep + 1.0;
                        double frac = b / (double)barCount;
                        double srcSec = clip.SourceStart + frac * (clip.SourceEnd - clip.SourceStart);
                        int pIdx = Math.Clamp((int)((srcSec / srcTotalDur) * peakTotal), 0, peakTotal - 1);
                        double localSec = frac * clip.Duration;
                        double envGain = Math.Clamp(clip.Volume, 0.0, 2.0);
                        if (clip.FadeInSec > 0.02 && localSec < clip.FadeInSec)
                            envGain *= Math.Clamp(localSec / clip.FadeInSec, 0.0, 1.0);
                        if (clip.FadeOutSec > 0.02 && localSec > clip.Duration - clip.FadeOutSec)
                            envGain *= Math.Clamp((clip.Duration - localSec) / clip.FadeOutSec, 0.0, 1.0);

                        double h = Math.Clamp(_project.WaveformPeaks[pIdx] * envGain * maxHalfH, 0.8, maxHalfH + 1.5);

                        ctx.BeginFigure(new Point(x, centerY - h), false, false);
                        ctx.LineTo(new Point(x, centerY + h), true, false);
                    }
                }
                waveGeo.Freeze();

                waveHost.Child = new System.Windows.Shapes.Path
                {
                    Data = waveGeo,
                    Opacity = (clip.IsMuted || origTrackMuted) ? 0.25 : 0.92,
                    Stroke = new SolidColorBrush(Color.FromRgb(180, 180, 192)),
                    StrokeThickness = 1.15
                };
            }
            Grid.SetRow(waveHost, 1);
            clipGrid.Children.Add(waveHost);

            // 2 tay nắm mép vàng mảnh khi đoạn clip đang được chọn
            if (isSelected && clipWidth >= 24)
            {
                var leftGrip = new Border
                {
                    Width = 4,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
                    IsHitTestVisible = false
                };
                Grid.SetRowSpan(leftGrip, 2);
                clipGrid.Children.Add(leftGrip);

                var rightGrip = new Border
                {
                    Width = 4,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
                    IsHitTestVisible = false
                };
                Grid.SetRowSpan(rightGrip, 2);
                clipGrid.Children.Add(rightGrip);
            }

            var clipBorder = new Border
            {
                Width = clipWidth,
                Height = 52,
                CornerRadius = new CornerRadius(3),
                BorderBrush = new SolidColorBrush(isSelected
                    ? Color.FromRgb(229, 184, 75)
                    : Color.FromRgb(56, 56, 68)),
                BorderThickness = new Thickness(isSelected ? 1.8 : 1),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = $"{clip.Label} #{clip.Id} ({clip.SourceStart:0.00}s–{clip.SourceEnd:0.00}s)\nClick chọn · Kéo 2 mép để cắt In/Out · Chuột phải mở menu chỉnh sửa",
                ContextMenu = BuildVideoClipContextMenu(clip),
                Child = clipGrid
            };

            clipBorder.MouseMove += (s, e) =>
            {
                if (_dragMode != DragMode.None) return;
                if (_isRazorMode)
                {
                    clipBorder.Cursor = Cursors.Cross;
                    return;
                }

                double localX = e.GetPosition(clipBorder).X;
                if (clipBorder.Width >= 20 && (localX <= EdgeHitWidth || localX >= clipBorder.Width - EdgeHitWidth))
                    clipBorder.Cursor = Cursors.SizeWE;
                else
                    clipBorder.Cursor = Cursors.Hand;
            };

            clipBorder.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                double hostX = e.GetPosition(TracksHostGrid).X;
                double clickSec = Math.Clamp(hostX / _pixelsPerSecond, 0, TotalDuration);

                // Chế độ Dao cắt (Phím B): click đâu cắt đôi ngay tại đó
                if (_isRazorMode)
                {
                    _selectedVideoClipId = clip.Id;
                    _selectedSegmentId = -1;
                    SeekToSeconds(clickSec);
                    RazorSplitAtRequested?.Invoke(this, clickSec);
                    return;
                }

                _selectedVideoClipId = clip.Id;
                _selectedSegmentId = -1;
                _selectedOverlayId = -1;
                VideoClipSelected?.Invoke(this, clip);

                double localX = e.GetPosition(clipBorder).X;
                if (clipBorder.Width >= 20 && localX <= EdgeHitWidth)
                {
                    StartClipTrimDrag(clip, clipBorder, DragMode.TrimClipLeft, hostX);
                    return;
                }
                if (clipBorder.Width >= 20 && localX >= clipBorder.Width - EdgeHitWidth)
                {
                    StartClipTrimDrag(clip, clipBorder, DragMode.TrimClipRight, hostX);
                    return;
                }

                // Click vào thân clip: cho phép kéo trái/phải đổi vị trí clip, hoặc click nhanh để chọn + nhảy Playhead
                clipBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(229, 184, 75));
                clipBorder.BorderThickness = new Thickness(1.8);
                _dragMode = DragMode.MoveVideoClip;
                _dragClip = clip;
                _dragClipBlock = clipBorder;
                _dragStartX = hostX;
                _dragOrigTimelineStart = clip.TimelineStart;
                _hasDragged = false;
                TracksHostGrid.CaptureMouse();
            };

            Canvas.SetLeft(clipBorder, clipLeft);
            Canvas.SetTop(clipBorder, 3);
            VideoTrackCanvas.Children.Add(clipBorder);
        }

        // ---------------------------------------------------------------------
        // TRACK 1 (PHỤ ĐỀ) & TRACK 4 (THUYẾT MINH AI)
        // ---------------------------------------------------------------------
        bool dubMuted = BtnMuteDub?.IsChecked == false;

        foreach (var seg in _project.Segments)
        {
            bool isSelected = seg.Id == _selectedSegmentId;
            double left = seg.Start * _pixelsPerSecond;
            double subWidth = Math.Max(10, seg.SlotDuration * _pixelsPerSecond);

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
                ToolTip = $"#{seg.Id} [{seg.TimeRangeDisplay}] — Kéo thân để dời, kéo 2 mép để co giãn\n{seg.TranslatedText}",
                ContextMenu = BuildSegmentContextMenu(seg),
                Child = subGrid
            };

            Canvas.SetLeft(subBlock, left);
            Canvas.SetTop(subBlock, 4);
            SubtitleTrackCanvas.Children.Add(subBlock);
            _subBlockMap[seg.Id] = subBlock;

            Border? audioBlock = null;
            bool hasValidAudio = !string.IsNullOrWhiteSpace(seg.AudioFile) &&
                                 File.Exists(System.IO.Path.Combine(_project.WorkspaceDir, seg.AudioFile));
            bool showMissingWarning = !hasValidAudio &&
                                      !_project.IsAiSubtitlesOnly &&
                                      !string.IsNullOrWhiteSpace(seg.TranslatedText);

            if (hasValidAudio || showMissingWarning)
            {
                bool isOverflow = hasValidAudio && seg.Status == "overflow";
                bool isMicRec = hasValidAudio && string.Equals(seg.VoiceId, "mic_recorded", StringComparison.OrdinalIgnoreCase);
                double audioDur = (hasValidAudio && seg.TtsDuration > 0) ? seg.TtsDuration : seg.SlotDuration;
                double audioWidth = Math.Max(8, audioDur * _pixelsPerSecond);

                string blockLabel = showMissingWarning
                    ? $"⚠ #{seg.Id} Thiếu giọng"
                    : isMicRec
                        ? $"🎙 #{seg.Id} Mic ({audioDur:0.1}s)"
                        : $"♪ #{seg.Id} ({seg.SpeedRatio:0.00}x)";

                Color bgCol = showMissingWarning
                    ? Color.FromArgb(110, 120, 53, 15)
                    : isOverflow
                        ? Color.FromRgb(127, 29, 29)
                        : isMicRec
                            ? Color.FromRgb(15, 118, 110)
                            : Color.FromRgb(91, 33, 182);

                Color borderCol = isSelected
                    ? Color.FromRgb(229, 184, 75)
                    : showMissingWarning
                        ? Color.FromRgb(245, 158, 11)
                        : isOverflow
                            ? Color.FromRgb(239, 68, 68)
                            : isMicRec
                                ? Color.FromRgb(45, 212, 191)
                                : Color.FromRgb(139, 92, 246);

                var audioGrid = new Grid();
                audioGrid.Children.Add(new TextBlock
                {
                    Text = blockLabel,
                    FontSize = 10,
                    Foreground = showMissingWarning
                        ? new SolidColorBrush(Color.FromRgb(253, 230, 138))
                        : Brushes.White,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(5, 0, 5, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsHitTestVisible = false
                });

                if (isSelected && !IsSubTrackLocked && audioWidth >= 22)
                {
                    audioGrid.Children.Add(new Border
                    {
                        Width = 3,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
                        CornerRadius = new CornerRadius(2, 0, 0, 2),
                        IsHitTestVisible = false
                    });
                    audioGrid.Children.Add(new Border
                    {
                        Width = 3,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Background = new SolidColorBrush(Color.FromRgb(229, 184, 75)),
                        CornerRadius = new CornerRadius(0, 2, 2, 0),
                        IsHitTestVisible = false
                    });
                }

                string blockTip = showMissingWarning
                    ? $"⚠ Câu #{seg.Id} chưa có tệp âm thanh thuyết minh\nNhấp đúp chuột để tạo giọng ngay cho câu này"
                    : $"Thuyết minh #{seg.Id} • {seg.DurationDisplay}\nKéo thân để dời, kéo 2 mép để co giãn · Double-click để nghe thử";

                audioBlock = new Border
                {
                    Width = audioWidth,
                    Height = 22,
                    Cursor = IsSubTrackLocked ? Cursors.Arrow : Cursors.SizeAll,
                    Opacity = dubMuted ? 0.42 : 1.0,
                    Background = new SolidColorBrush(bgCol),
                    BorderBrush = new SolidColorBrush(borderCol),
                    BorderThickness = new Thickness(isSelected ? 1.6 : 1),
                    CornerRadius = new CornerRadius(3),
                    ToolTip = blockTip,
                    ContextMenu = BuildSegmentContextMenu(seg),
                    Child = audioGrid
                };

                audioBlock.MouseMove += (s, e) =>
                {
                    if (_dragMode != DragMode.None) return;
                    if (IsSubTrackLocked) { audioBlock.Cursor = Cursors.Arrow; return; }
                    var hit = DetectBlockDragMode(audioBlock, e.GetPosition(audioBlock).X);
                    audioBlock.Cursor = hit is DragMode.ResizeLeft or DragMode.ResizeRight ? Cursors.SizeWE : Cursors.SizeAll;
                };

                audioBlock.MouseLeftButtonDown += (s, e) =>
                {
                    e.Handled = true;
                    _selectedSegmentId = seg.Id;
                    _selectedVideoClipId = -1;
                    _selectedOverlayId = -1;
                    SegmentSelected?.Invoke(this, seg);

                    if (e.ClickCount == 2)
                    {
                        RedrawTracksOnly();
                        SegmentActionRequested?.Invoke(this, (seg, showMissingWarning ? "regen" : "play"));
                        return;
                    }
                    if (IsSubTrackLocked)
                    {
                        RedrawTracksOnly();
                        SeekToSeconds(seg.Start);
                        return;
                    }

                    audioBlock.BorderBrush = new SolidColorBrush(Color.FromRgb(229, 184, 75));
                    audioBlock.BorderThickness = new Thickness(1.6);

                    var localX = e.GetPosition(audioBlock).X;
                    _dragMode = DetectBlockDragMode(audioBlock, localX);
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

            subBlock.MouseMove += (s, e) =>
            {
                if (_dragMode != DragMode.None) return;
                if (IsSubTrackLocked) { subBlock.Cursor = Cursors.Arrow; return; }
                var hit = DetectBlockDragMode(subBlock, e.GetPosition(subBlock).X);
                subBlock.Cursor = hit is DragMode.ResizeLeft or DragMode.ResizeRight ? Cursors.SizeWE : Cursors.SizeAll;
            };

            subBlock.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                _selectedSegmentId = seg.Id;
                _selectedVideoClipId = -1;
                _selectedOverlayId = -1;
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

    private void StartClipTrimDrag(VideoClipItem clip, Border clipBorder, DragMode mode, double startX)
    {
        clipBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(229, 184, 75));
        clipBorder.BorderThickness = new Thickness(1.8);

        _dragMode = mode;
        _dragClip = clip;
        _dragClipBlock = clipBorder;
        _dragStartX = startX;
        _dragOrigStart = clip.SourceStart;
        _dragOrigEnd = clip.SourceEnd;
        _dragOrigTimelineStart = clip.TimelineStart;
        _dragNewStart = clip.SourceStart;
        _dragNewEnd = clip.SourceEnd;
        _dragMinStart = 0;
        _dragMaxEnd = _project?.VideoDuration ?? TotalDuration;
        _hasDragged = false;
        TracksHostGrid.CaptureMouse();
    }

    private ContextMenu BuildVideoClipContextMenu(VideoClipItem clip)
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(27, 27, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 52, 64)),
            Foreground = Brushes.White,
            Padding = new Thickness(3)
        };

        void AddItem(string header, string action)
        {
            var item = new MenuItem { Header = header, Foreground = Brushes.White };
            item.Click += (_, _) => VideoClipActionRequested?.Invoke(this, (clip, action));
            menu.Items.Add(item);
        }
        

        AddItem("✂  Tách đoạn video tại Playhead", "split_clip");
        AddItem("⇥  Cắt bỏ bên trái Playhead", "trim_left");
        AddItem("⇤  Cắt bỏ bên phải Playhead", "trim_right");
        menu.Items.Add(new Separator());
        AddItem("❐  Nhân đôi đoạn này", "duplicate_clip");
        AddItem(clip.IsFlippedH ? "↔  Hủy lật ngang đoạn này" : "↔  Lật ngang gương đoạn này", "flip_clip");
        AddItem(clip.IsMuted ? "🔊  Bật lại tiếng đoạn này" : "🔇  Tắt tiếng riêng đoạn này", "mute_clip");

        var volMenu = new MenuItem { Header = $"🎚  Âm lượng đoạn này ({clip.Volume * 100:0}%)", Foreground = Brushes.White };
        foreach (var (lbl, act) in new[] { ("50% (Nhỏ)", "vol_50"), ("100% (Gốc)", "vol_100"), ("150% (To rõ)", "vol_150"), ("200% (Khuếch đại)", "vol_200") })
        {
            var sub = new MenuItem { Header = lbl, Foreground = Brushes.White };
            sub.Click += (_, _) => VideoClipActionRequested?.Invoke(this, (clip, act));
            volMenu.Items.Add(sub);
        }
        menu.Items.Add(volMenu);

        var fadeMenu = new MenuItem { Header = "🌗  Hiệu ứng rõ/mờ dần (Fade In/Out)", Foreground = Brushes.White };
        foreach (var (lbl, act) in new[] { ("Tắt Fade (0s)", "fade_0"), ("Chuyển mượt nhẹ (0.5s)", "fade_05"), ("Chuẩn (1.0s)", "fade_10"), ("Điện ảnh (1.5s)", "fade_15") })
        {
            var sub = new MenuItem { Header = lbl, Foreground = Brushes.White };
            sub.Click += (_, _) => VideoClipActionRequested?.Invoke(this, (clip, act));
            fadeMenu.Items.Add(sub);
        }
        menu.Items.Add(fadeMenu);

        AddItem("🔗  Gộp với đoạn liền kề phía sau", "merge_clip");
        menu.Items.Add(new Separator());
        AddItem("🗑  Xóa đoạn video này", "delete_clip");
        AddItem("↺  Khôi phục toàn bộ video gốc ban đầu", "reset_clips");
        return menu;
    }
    public bool IsRazorMode
    {
        get => _isRazorMode;
        set
        {
            _isRazorMode = value;
            TracksHostGrid.Cursor = value ? Cursors.Cross : Cursors.Arrow;
            RedrawTracksOnly();
        }
    }
    private bool _isRazorMode;

    public event EventHandler<double>? RazorSplitAtRequested;
    public event EventHandler<(VideoClipItem Clip, int NewIndex)>? VideoClipReordered;

    private ContextMenu BuildOverlayItemContextMenu(VideoOverlayItem ov)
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
            item.Click += (_, _) => OverlayActionRequested?.Invoke(this, (ov, action, _currentTime));
            menu.Items.Add(item);
        }

        AddAction("↔  Kéo dài phủ toàn bộ thời lượng video", "full_duration");
        AddAction("✂  Tách lớp phủ này tại Playhead", "split_overlay");
        AddAction("❐  Nhân đôi lớp phủ này", "duplicate_overlay");
        AddAction(ov.IsEnabled ? "👁  Tạm ẩn lớp phủ này" : "👁  Bật lại lớp phủ này", "toggle_overlay");
        menu.Items.Add(new Separator());
        AddAction("🗑  Xóa lớp phủ này", "delete_overlay");
        return menu;
    }

    private void FilterTrackCanvas_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_project == null || e.OriginalSource != FilterTrackCanvas) return;

        double clickSec = Math.Clamp(e.GetPosition(TracksHostGrid).X / _pixelsPerSecond, 0, TotalDuration);
        SeekToSeconds(clickSec);

        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(27, 27, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 52, 64)),
            Foreground = Brushes.White,
            Padding = new Thickness(3)
        };

        void AddCreateItem(string header, string action, Color fg)
        {
            var item = new MenuItem
            {
                Header = header,
                Foreground = new SolidColorBrush(fg)
            };
            item.Click += (_, _) => OverlayActionRequested?.Invoke(this, (null, action, clickSec));
            menu.Items.Add(item);
        }

        string tc = TimeSpan.FromSeconds(clickSec).ToString(@"mm\:ss\.f");
        AddCreateItem($"𝐓  Chèn chữ Tiêu đề / Tên kênh tại {tc}", "add_text", Color.FromRgb(110, 231, 183));
        AddCreateItem($"▓  Thêm khung làm mờ (Mosaic) tại {tc}", "add_blur", Color.FromRgb(253, 186, 116));
        AddCreateItem($"■  Thêm khối màu che chữ tại {tc}", "add_box", Color.FromRgb(216, 180, 254));
        AddCreateItem($"🖼  Chèn ảnh / Logo (.png) tại {tc}", "add_image", Color.FromRgb(125, 211, 252));

        if (_project.Overlays.Count > 0)
        {
            menu.Items.Add(new Separator());
            var toggleTrack = new MenuItem
            {
                Header = _project.OverlaysTrackVisible ? "👁  Tạm ẩn toàn bộ Track Lớp phủ" : "👁  Hiện lại toàn bộ Track Lớp phủ",
                Foreground = Brushes.White
            };
            toggleTrack.Click += (_, _) =>
            {
                bool next = !_project.OverlaysTrackVisible;
                if (BtnEyeBlur != null) BtnEyeBlur.IsChecked = next;
                BlurTrackToggled?.Invoke(this, next);
            };
            menu.Items.Add(toggleTrack);
        }

        menu.IsOpen = true;
        e.Handled = true;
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
        AddAction("🧲  Xóa & dồn sát các câu sau (Ripple)", "ripple_delete");
        return menu;
    }

    private void SubtitleTrackCanvas_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_project == null || e.OriginalSource != SubtitleTrackCanvas) return;

        double clickSec = Math.Clamp(e.GetPosition(TracksHostGrid).X / _pixelsPerSecond, 0, TotalDuration);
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
        maxEnd = TotalDuration;
        if (_project == null) return;

        foreach (var other in _project.Segments)
        {
            if (other.Id == target.Id) continue;
            if (other.End <= target.Start + 0.05 && other.End > minStart)
                minStart = other.End;
            if (other.Start >= target.End - 0.05 && other.Start < maxEnd)
                maxEnd = other.Start;
        }

        minStart = Math.Min(minStart, target.Start);
        maxEnd = Math.Max(maxEnd, target.End);
    }

    private double ApplySnap(double candidateSec, out double? snappedLineSec)
    {
        snappedLineSec = null;
        if (!IsSnapEnabled || (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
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

        if (_project != null)
        {
            foreach (var c in _project.VideoClips)
            {
                TryCandidate(c.TimelineStart);
                TryCandidate(c.TimelineEnd);
            }
            foreach (var s in _project.Segments)
            {
                if (_dragSegment != null && s.Id == _dragSegment.Id) continue;
                TryCandidate(s.Start);
                TryCandidate(s.End);
            }
            foreach (var o in _project.Overlays)
            {
                if (_dragOverlay != null && o.Id == _dragOverlay.Id) continue;
                TryCandidate(o.Start);
                TryCandidate(o.End);
            }
        }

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
        var sec = Math.Clamp(pos.X / _pixelsPerSecond, 0, TotalDuration);
        SeekToSeconds(sec);
    }

    private void SeekToSeconds(double sec)
    {
        CurrentTime = sec;
        SeekRequested?.Invoke(this, sec);
    }

    private void ScrollHost_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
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

        if (_dragMode == DragMode.MoveVideoClip && _dragClip != null && _dragClipBlock != null && _project != null && e.LeftButton == MouseButtonState.Pressed)
        {
            double dx = hostPos.X - _dragStartX;
            if (!_hasDragged && Math.Abs(dx) < 6.0) return;
            _hasDragged = true;

            double newLeftPx = Math.Max(0, _dragOrigTimelineStart * _pixelsPerSecond + dx);
            _dragClipBlock.Opacity = 0.72;
            Panel.SetZIndex(_dragClipBlock, 15);
            Canvas.SetLeft(_dragClipBlock, newLeftPx);

            // Hiện đường gióng vị trí thả giữa các clip
            double dropSec = newLeftPx / _pixelsPerSecond;
            ShowSnapGuide(dropSec);
            DragHintText.Text = $"Di chuyển đoạn #{_dragClip.Id} → {dropSec:0.00}s";
            Canvas.SetLeft(DragHintBorder, Math.Clamp(newLeftPx, ScrollHost.HorizontalOffset + 4, Math.Max(4, TracksHostGrid.Width - 160)));
            Canvas.SetTop(DragHintBorder, 2);
            DragHintBorder.Visibility = Visibility.Visible;
            return;
        }

        // Kéo co giãn 2 mép In/Out cho đoạn VideoClip trên Track 3
        if (_dragMode is DragMode.TrimClipLeft or DragMode.TrimClipRight && _dragClip != null && _dragClipBlock != null && _project != null && e.LeftButton == MouseButtonState.Pressed)
        {
            double dt = (hostPos.X - _dragStartX) / _pixelsPerSecond;
            double videoDur = _project.VideoDuration;
            _hasDragged = true;

            if (_dragMode == DragMode.TrimClipLeft)
            {
                double maxSrcStart = Math.Max(0, _dragOrigEnd - MinClipDuration);
                _dragNewStart = Math.Clamp(_dragOrigStart + dt, 0, maxSrcStart);
                _dragNewEnd = _dragOrigEnd;

                double deltaCut = _dragNewStart - _dragOrigStart;
                double previewLeftPx = Math.Max(0, (_dragOrigTimelineStart + deltaCut) * _pixelsPerSecond);
                double previewW = Math.Max(14, (_dragNewEnd - _dragNewStart) * _pixelsPerSecond);
                Canvas.SetLeft(_dragClipBlock, previewLeftPx);
                _dragClipBlock.Width = previewW;
                ShowDragHint(_dragNewStart, _dragNewEnd, previewLeftPx);
            }
            else
            {
                double minSrcEnd = Math.Min(videoDur, _dragOrigStart + MinClipDuration);
                _dragNewStart = _dragOrigStart;
                _dragNewEnd = Math.Clamp(_dragOrigEnd + dt, minSrcEnd, videoDur);

                double previewLeftPx = _dragOrigTimelineStart * _pixelsPerSecond;
                double previewW = Math.Max(14, (_dragNewEnd - _dragNewStart) * _pixelsPerSecond);
                _dragClipBlock.Width = previewW;
                ShowDragHint(_dragNewStart, _dragNewEnd, previewLeftPx + previewW - 110);
            }
            return;
        }

        // Kéo dời & co giãn Lớp phủ trên Track 2
        if (_dragMode is DragMode.MoveOverlay or DragMode.ResizeOverlayLeft or DragMode.ResizeOverlayRight &&
            _dragOverlay != null && _dragOverlayBlock != null && e.LeftButton == MouseButtonState.Pressed)
        {
            double dx = hostPos.X - _dragStartX;
            if (!_hasDragged && Math.Abs(dx) < 3.0) return;
            if (!_hasDragged)
            {
                _hasDragged = true;
                UndoSnapshotRequested?.Invoke(this, EventArgs.Empty);
            }

            double dt = dx / _pixelsPerSecond;
            double dur = Math.Max(MinSegmentDuration, _dragOrigEnd - _dragOrigStart);
            double? snapLine = null;

            if (_dragMode == DragMode.MoveOverlay)
            {
                double maxStart = Math.Max(0, _dragMaxEnd - dur);
                double rawStart = Math.Clamp(_dragOrigStart + dt, 0, Math.Max(maxStart, _dragOrigStart + dt));
                double snappedStart = ApplySnap(rawStart, out snapLine);
                if (!snapLine.HasValue)
                {
                    double snappedEnd = ApplySnap(rawStart + dur, out snapLine);
                    if (snapLine.HasValue) snappedStart = snappedEnd - dur;
                }
                _dragNewStart = Math.Max(0, snappedStart);
                _dragNewEnd = _dragNewStart + dur;
            }
            else if (_dragMode == DragMode.ResizeOverlayLeft)
            {
                double maxLeft = Math.Max(0, _dragOrigEnd - MinSegmentDuration);
                double rawStart = Math.Clamp(_dragOrigStart + dt, 0, maxLeft);
                _dragNewStart = Math.Clamp(ApplySnap(rawStart, out snapLine), 0, maxLeft);
                _dragNewEnd = _dragOrigEnd;
            }
            else if (_dragMode == DragMode.ResizeOverlayRight)
            {
                double minRight = _dragOrigStart + MinSegmentDuration;
                double rawEnd = Math.Max(minRight, _dragOrigEnd + dt);
                _dragNewStart = _dragOrigStart;
                _dragNewEnd = Math.Max(minRight, ApplySnap(rawEnd, out snapLine));
            }

            double newLeftPx = _dragNewStart * _pixelsPerSecond;
            double newWidthPx = Math.Max(12, (_dragNewEnd - _dragNewStart) * _pixelsPerSecond);
            _dragOverlayBlock.Width = newWidthPx;
            Canvas.SetLeft(_dragOverlayBlock, newLeftPx);

            ShowSnapGuide(snapLine);
            ShowDragHint(_dragNewStart, _dragNewEnd, newLeftPx);
            return;
        }

        // Kéo dời & co giãn Phụ đề (Track 1) / Âm thanh (Track 4)
        if (_dragSegment != null && e.LeftButton == MouseButtonState.Pressed)
        {
            double dx = hostPos.X - _dragStartX;
            if (!_hasDragged && Math.Abs(dx) < 3.0) return;
            if (!_hasDragged)
            {
                _hasDragged = true;
                UndoSnapshotRequested?.Invoke(this, EventArgs.Empty);
            }

            double dt = dx / _pixelsPerSecond;
            double dur = Math.Max(MinSegmentDuration, _dragOrigEnd - _dragOrigStart);
            double? snapLine = null;

            if (_dragMode == DragMode.MoveSegment)
            {
                double maxStart = Math.Max(_dragMinStart, _dragMaxEnd - dur);
                double rawStart = Math.Clamp(_dragOrigStart + dt, _dragMinStart, maxStart);

                double snappedStart = ApplySnap(rawStart, out snapLine);
                if (!snapLine.HasValue)
                {
                    double snappedEnd = ApplySnap(rawStart + dur, out snapLine);
                    if (snapLine.HasValue) snappedStart = snappedEnd - dur;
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
            double newWidthPx = Math.Max(10, (_dragNewEnd - _dragNewStart) * _pixelsPerSecond);

            if (_dragSubBlock != null)
            {
                _dragSubBlock.Width = newWidthPx;
                Canvas.SetLeft(_dragSubBlock, newLeftPx);
            }
            if (_dragAudioBlock != null)
            {
                Canvas.SetLeft(_dragAudioBlock, newLeftPx);
                if (_dragMode != DragMode.MoveSegment && _dragSegment.TtsDuration <= 0)
                    _dragAudioBlock.Width = newWidthPx;
            }

            ShowSnapGuide(snapLine);
            ShowDragHint(_dragNewStart, _dragNewEnd, newLeftPx);
        }
    }

    private void TracksHostGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None || _dragMode == DragMode.PanTimeline) return;

        var finishedMode = _dragMode;
        var seg = _dragSegment;
        var clip = _dragClip;
        var ov = _dragOverlay;
        bool dragged = _hasDragged;

        _dragMode = DragMode.None;
        _dragSegment = null;
        _dragClip = null;
        _dragOverlay = null;
        _dragClipBlock = null;
        _dragOverlayBlock = null;
        _dragSubBlock = null;
        _dragAudioBlock = null;
        _hasDragged = false;
        DragHintBorder.Visibility = Visibility.Collapsed;
        SnapGuideLine.Visibility = Visibility.Collapsed;
        TracksHostGrid.ReleaseMouseCapture();

        if (finishedMode is DragMode.MoveOverlay or DragMode.ResizeOverlayLeft or DragMode.ResizeOverlayRight && ov != null)
        {
            if (dragged)
            {
                ov.Start = Math.Round(_dragNewStart, 3);
                ov.End = Math.Round(Math.Max(ov.Start + MinSegmentDuration, _dragNewEnd), 3);
                RedrawAll();
                OverlayTimingChanged?.Invoke(this, ov);
            }
            else
            {
                RedrawTracksOnly();
            }
            return;
        }

        if (finishedMode == DragMode.MoveVideoClip && clip != null && _project != null)
        {
            if (dragged)
            {
                double dropCenterSec = Math.Clamp(e.GetPosition(TracksHostGrid).X / _pixelsPerSecond, 0, TotalDuration);
                var others = _project.VideoClips
                    .Where(c => c.Id != clip.Id)
                    .OrderBy(c => c.TimelineStart)
                    .ToList();

                int newIndex = others.Count(c => dropCenterSec > c.TimelineStart + c.Duration * 0.5);
                VideoClipReordered?.Invoke(this, (clip, newIndex));
            }
            else
            {
                RedrawTracksOnly();
                SeekToSeconds(Math.Clamp(_dragStartX / _pixelsPerSecond, 0, TotalDuration));
            }
            return;
        }

        if (finishedMode is DragMode.TrimClipLeft or DragMode.TrimClipRight && clip != null && dragged)
        {
            clip.SourceStart = Math.Round(_dragNewStart, 3);
            clip.SourceEnd = Math.Round(_dragNewEnd, 3);
            VideoClipChanged?.Invoke(this, clip);
            return;
        }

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
    }

    private void TracksHostGrid_MouseLeave(object sender, MouseEventArgs e) =>
        HoverLine.Visibility = Visibility.Collapsed;

    private void ScrollHost_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawAll();

    private void BtnEyeSub_Click(object sender, RoutedEventArgs e) =>
        SubtitleTrackToggled?.Invoke(this, BtnEyeSub.IsChecked == true);

    private void BtnLockSub_Click(object sender, RoutedEventArgs e) => RedrawTracksOnly();

    private void BtnLockOverlay_Click(object sender, RoutedEventArgs e) => RedrawTracksOnly();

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