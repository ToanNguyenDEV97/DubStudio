using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DubStudio.App.Audio;
using DubStudio.App.Views;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Pipelines;
using DubStudio.Engines.Providers;
using Microsoft.Win32;
using DubStudio.Engines.Exporters;
using DubStudio.Engines.Media;
using FlyleafLib;
using FlyleafLib.MediaPlayer;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DubStudio.App;

public partial class MainWindow : Window
{
    private readonly WorkspaceService _workspaceService = new();
    private readonly FlyleafAudioPlayer _audioPreviewPlayer = new();
    private readonly FlyleafAudioPlayer _liveDubPlayer = new();
    private readonly FlyleafAudioPlayer _liveSfxPlayer = new();
    private readonly HashSet<int> _playedLiveSfxIds = new();
    private int _activeLiveDubSegmentId = -1;
    private bool _liveDubEnded;
    private bool _dubTrackMuted;
    private int _lastAppliedOrigVol = -1;
    private readonly DispatcherTimer _playbackTimer;

    private AppConfig _config;
    private DubbingPipeline _pipeline;
    private ProjectData? _currentProject;
    private SubtitleStyle _activeStyle = new();
    private bool _isBusy;
    private bool _isPlaying;
    private bool _syncingSelection;
    private bool _compareOriginal;
    private double _maxDubSpeed = 1.5;
    private Config? _flyleafConfig;
    private Player? _flyleafPlayer;
    private bool _hasVideoLoaded;
    private int _videoZoomPercent = 100;
    private int _flyleafBaseZoom = 100;
    private bool _isPanningVideo;
    private Point _panStartPoint;
    private int _panStartX;
    private int _panStartY;
    private VideoClipItem? _selectedVideoClip;
    private VideoOverlayItem? _selectedOverlay;
    private bool _syncSubWithVideo = true;
    private bool _autoRippleEdit = true;
    private bool _origTrackMuted;
    private double _lastPlaybackTimelineSec;
    private readonly Stack<string> _undoStack = new();
    private readonly Stack<string> _redoStack = new();
    private bool _syncingQuickAi;
    private CropRect _lastAppliedFlyleafCrop = CropRect.Empty;
    private bool _syncingClipAudioPopup;
    private bool _clipAudioPopupPushedUndo;
    private bool _syncingCanvasPopup;
    private bool _canvasPopupPushedUndo;
    private bool _syncingOverlayPopup;
    private bool _overlayPopupPushedUndo;
    private bool _syncingColorSliders;
    private bool _colorSliderPushedUndo;
    private bool _syncingStyleControls;
    private bool _syncingInspectorClip;
    private bool _inspectorClipPushedUndo;
    private bool _syncingInspectorOverlay;
    private bool _inspectorOverlayPushedUndo;
    private bool _syncingWorkMode;
    private bool _syncingRightTab;

    private double _savedDubModeOrigVol = 0.20;
    private CancellationTokenSource? _activeTaskCts;
    private static readonly Regex ProgressPercentRegex = new(@"(?<!\d)(\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.Compiled);
    private static readonly Regex ProgressStepFractionRegex = new(@"(?:lô|giọng|câu|khung|đoạn)\s+(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private int _lastBlurFillThumbIndex = -2;
    private BitmapSource? _fallbackStageThumb;
    private bool _extractingFallbackThumb;
    private readonly Dictionary<string, BitmapSource> _overlayImageCache = new(StringComparer.OrdinalIgnoreCase);

    private enum StageOverlayDragKind { None, Move, NW, NE, SW, SE }
    private sealed class OverlayStageVisual
    {
        public required Border Root { get; init; }
        public required Border ContentBox { get; init; }
        public required Image ImageView { get; init; }
        public required TextBlock BannerTextView { get; init; }
        public required Grid ChromeGrid { get; init; }
        public required Border ChromeFrame { get; init; }
        public required TextBlock TagText { get; init; }
    }
    private readonly Dictionary<int, OverlayStageVisual> _stageOverlayVisuals = new();
    private StageOverlayDragKind _stageOvDragKind = StageOverlayDragKind.None;
    private VideoOverlayItem? _stageDragOverlay;
    private Point _stageDragStartMouse;
    private VideoOverlayItem? _stageDragStartSnap;
    private bool _stageDragPushedUndo;
    private string _activeQuickTemplateId = string.Empty;
    private bool _isPlayingVoiceSample;
    private string _playingVoiceSampleKey = string.Empty;
    private CancellationTokenSource? _voiceSampleCts;
    

    public MainWindow()
    {
        InitializeComponent();
        InitializeFlyleaf();

        _config = _workspaceService.LoadConfig();
        _config.EnsureProviderProfilesInitialized();
        _config.SyncActiveProfileToLegacyFields();
        if (!string.IsNullOrWhiteSpace(_config.GlobalPronunciationDictionary))
            TxtPronunciationDict.Text = _config.GlobalPronunciationDictionary;
        if (!string.IsNullOrWhiteSpace(_config.GlobalFilmGlossary) && TxtMovieProfileDesc != null)
            TxtMovieProfileDesc.Text = "Đang áp dụng sẵn Từ điển tên riêng toàn cục (dịch xong AI vẫn tự học thêm).";
        _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
        ReloadVoices();

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _playbackTimer.Tick += PlaybackTimer_Tick;

        _liveDubPlayer.PlaybackEnded += (_, _) => _liveDubEnded = true;
        _audioPreviewPlayer.Volume = 1.0;
        _audioPreviewPlayer.PlaybackEnded += (_, _) => Dispatcher.BeginInvoke(ResetVoiceSampleButtonUi);
        _audioPreviewPlayer.MediaFailed += (_, err) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                ResetVoiceSampleButtonUi();
                MessageBox.Show($"Lỗi phát audio: {err}");
            });
        };

        _liveDubPlayer.MediaFailed += (_, err) =>
            Dispatcher.BeginInvoke(() => TxtMiniStatus.Text = $"•  Lỗi phát thuyết minh: {err}");

        TimelineCtrl.SeekRequested += TimelineCtrl_SeekRequested;
        TimelineCtrl.SegmentSelected += TimelineCtrl_SegmentSelected;
        TimelineCtrl.SegmentTimingChanged += TimelineCtrl_SegmentTimingChanged;
        TimelineCtrl.SegmentActionRequested += TimelineCtrl_SegmentActionRequested;
        TimelineCtrl.VideoClipSelected += (s, clip) =>
        {
            _selectedVideoClip = clip;
            if (clip != null)
            {
                _selectedOverlay = null;
                _syncingSelection = true;
                ListSegments.SelectedItem = null;
                _syncingSelection = false;
                OpenOrSyncPropertySubTab("Clip");
            }
            SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
            UpdateSelectedElementBar();
        };
        TimelineCtrl.OverlaySelected += (s, ov) =>
        {
            _selectedOverlay = ov;
            if (ov != null)
            {
                _selectedVideoClip = null;
                _syncingSelection = true;
                ListSegments.SelectedItem = null;
                _syncingSelection = false;
                OpenOrSyncPropertySubTab("Overlay");
            }
            SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
            UpdateSelectedElementBar();
        };
        TimelineCtrl.OverlayTimingChanged += (s, ov) =>
        {
            if (_currentProject == null) return;
            SyncLegacyBlurFieldsFromOverlays();
            _workspaceService.SaveProject(_currentProject);
            SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
            UpdateSelectedElementBar();
            TxtMiniStatus.Text = $"•  Đã chỉnh thời gian lớp phủ #{ov.Id}: {ov.Start:0.00}s → {ov.End:0.00}s";
        };
        TimelineCtrl.OverlayActionRequested += TimelineCtrl_OverlayActionRequested;
        TimelineCtrl.UndoSnapshotRequested += (_, _) => PushUndoSnapshot();
        TimelineCtrl.RazorSplitAtRequested += (s, sec) => SplitSelectedVideoClipAtPlayhead();
        TimelineCtrl.VideoClipReordered += TimelineCtrl_VideoClipReordered;
        TimelineCtrl.VideoClipChanged += TimelineCtrl_VideoClipChanged;
        TimelineCtrl.VideoClipActionRequested += TimelineCtrl_VideoClipActionRequested;

        TimelineCtrl.DubAudioToggled += (s, on) =>
        {
            _dubTrackMuted = !on;
            if (_dubTrackMuted)
            {
                StopAudioPreview();
                StopLiveDubAudio();
            }
            else if (_isPlaying)
            {
                SyncLiveDubAudio(TimelineCtrl.CurrentTime, FindClipAtTimeline(TimelineCtrl.CurrentTime));
            }
            TxtMiniStatus.Text = on ? "•  Đã bật track thuyết minh" : "•  Đã tắt track thuyết minh";
        };

        TimelineCtrl.SubtitleTrackToggled += (s, on) => { _activeStyle.IsVisible = on; ChkShowLiveSub.IsChecked = on; ToolText.IsChecked = on; UpdateLiveSubtitle(TimelineCtrl.CurrentTime); };
        TimelineCtrl.BlurTrackToggled += (s, on) => ToggleOverlaysTrackVisibility(on);
        TimelineCtrl.OriginalAudioToggled += (s, on) =>
        {
            _origTrackMuted = !on;
            if (_flyleafPlayer != null) _flyleafPlayer.Audio.Mute = _origTrackMuted;
        };

        ApplySubtitleStyleToOverlay();
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        Loaded += MainWindow_Loaded;
        Closed += (_, _) => DisposeFlyleaf();
        SyncRecModelComboFromConfig();
        SyncStep2QuickApiUi();
        RefreshStep1ModelStates();
        RefreshAllCounters();
    }

    // =========================================================================
    // CUSTOM WINDOW CHROME HANDLERS
    // =========================================================================
    private void Window_StateChanged(object? sender, EventArgs e)
    {
        RootLayoutGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        BtnMaxRestore.Content = WindowState == WindowState.Maximized ? "❐" : "☐";
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMaxRestore_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        DisposeFlyleaf();
        Close();
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool isCtrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool isShift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool isTyping = Keyboard.FocusedElement is TextBoxBase or PasswordBox;

        // Ctrl+S: lưu nhanh dự án
        if (isCtrl && e.Key == Key.S)
        {
            if (_currentProject != null)
            {
                SyncInputsToProject();
                _workspaceService.SaveProject(_currentProject);
                TxtMiniStatus.Text = $"•  Đã lưu dự án ({DateTime.Now:HH:mm:ss})";
            }
            e.Handled = true;
            return;
        }

        // Ctrl+F: tìm phụ đề
        if (isCtrl && e.Key == Key.F)
        {
            TabBtnSubtitles.IsChecked = true;
            PanelRightSubtitles.Visibility = Visibility.Visible;
            PanelRightStyle.Visibility = Visibility.Collapsed;
            TxtSearchSub.Focus();
            TxtSearchSub.SelectAll();
            e.Handled = true;
            return;
        }

        // Ctrl+H: mở nhanh thanh Tìm & Thay thế hàng loạt
        if (isCtrl && e.Key == Key.H)
        {
            TabBtnSubtitles.IsChecked = true;
            PanelRightSubtitles.Visibility = Visibility.Visible;
            PanelRightStyle.Visibility = Visibility.Collapsed;
            if (PanelFindReplaceBar != null)
            {
                PanelFindReplaceBar.Visibility = Visibility.Visible;
                if (BtnToggleReplaceBar != null) BtnToggleReplaceBar.IsChecked = true;
            }
            TxtSearchSub.Focus();
            TxtSearchSub.SelectAll();
            e.Handled = true;
            return;
        }

        // Esc: rời khỏi ô gõ chữ hoặc thoát chế độ Dao cắt về Con trỏ
        if (e.Key == Key.Escape)
        {
            if (isTyping)
            {
                Keyboard.ClearFocus();
                FocusManager.SetFocusedElement(this, this);
            }
            else if (TimelineCtrl.IsRazorMode)
            {
                SetTimelineRazorMode(false);
            }
            e.Handled = true;
            return;
        }

        if (isTyping) return;

        // Ctrl+V (khi không đặt con trỏ trong ô chữ): Dán nhanh Link TikTok/Douyin/YouTube, Danh sách Link Batch hoặc Tệp từ Explorer!
        if (isCtrl && e.Key == Key.V && !_isBusy)
        {
            if (TryHandleSmartCtrlVPaste())
            {
                e.Handled = true;
                return;
            }
        }

        // Ctrl+Z / Ctrl+Y: Hoàn tác & Làm lại thao tác Timeline
        if (isCtrl && e.Key == Key.Z && !_isBusy)
        {
            if (isShift) RedoTimelineEdit();
            else UndoTimelineEdit();
            e.Handled = true;
            return;
        }
        if (isCtrl && e.Key == Key.Y && !_isBusy)
        {
            RedoTimelineEdit();
            e.Handled = true;
            return;
        }

        // Space: Phát / Tạm dừng
        if (e.Key == Key.Space && _hasVideoLoaded && _flyleafPlayer != null)
        {
            if (_isPlaying) PauseVideo();
            else PlayVideo();
            e.Handled = true;
            return;
        }

        // A / B: chuyển nhanh giữa chế độ Chọn (A) và Dao cắt (B) như CapCut
        if (!isCtrl && e.Key == Key.A) { SetTimelineRazorMode(false); e.Handled = true; return; }
        if (!isCtrl && e.Key == Key.B) { SetTimelineRazorMode(true); e.Handled = true; return; }

        // Ctrl+B / Ctrl+K: Tách thành phần đang chọn tại Playhead (Ctrl+Shift+B: tách tất cả)
        if (isCtrl && (e.Key == Key.B || e.Key == Key.K) && !_isBusy && _currentProject != null)
        {
            if (isShift) BtnTimelineSplitAll_Click(this, new RoutedEventArgs());
            else BtnTimelineSplit_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        // Q / W: Cắt bỏ phần bên trái / phải Playhead trên đoạn video đang chọn
        if (!isCtrl && e.Key == Key.Q && !_isBusy && _currentProject != null)
        {
            TrimSelectedVideoClipLeft();
            e.Handled = true;
            return;
        }
        if (!isCtrl && e.Key == Key.W && !_isBusy && _currentProject != null)
        {
            TrimSelectedVideoClipRight();
            e.Handled = true;
            return;
        }

        // Ctrl+D: Nhân đôi đoạn video đang chọn
        if (isCtrl && e.Key == Key.D && !_isBusy && _currentProject != null)
        {
            DuplicateSelectedVideoClip();
            e.Handled = true;
            return;
        }

        // F: Lật ngang đoạn video | M: Tắt/bật tiếng đoạn video | N: Bật/tắt Snap nam châm
        if (!isCtrl && e.Key == Key.F && !_isBusy && _currentProject != null)
        {
            ToggleFlipSelectedVideoClip();
            e.Handled = true;
            return;
        }
        if (!isCtrl && e.Key == Key.M && !_isBusy && _currentProject != null)
        {
            BtnQuickClipMute_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (!isCtrl && e.Key == Key.N)
        {
            BtnToggleSnap.IsChecked = !(BtnToggleSnap.IsChecked == true);
            BtnToggleSnap_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        // Left / Right: tua ±1s (Shift ±5s, Ctrl nhích từng frame)
        if ((e.Key == Key.Left || e.Key == Key.Right) && _currentProject != null && _hasVideoLoaded)
        {
            double step = isCtrl
                ? 1.0 / Math.Max(1.0, _currentProject.VideoFps)
                : (isShift ? 5.0 : 1.0);
            SeekRelativeSeconds((e.Key == Key.Right ? 1 : -1) * step);
            e.Handled = true;
            return;
        }

        // Home / End: về đầu hoặc cuối bản dựng
        if (e.Key == Key.Home && _currentProject != null && _hasVideoLoaded) { SeekVideoTo(0); e.Handled = true; return; }
        if (e.Key == Key.End && _currentProject != null && _hasVideoLoaded) { SeekVideoTo(Math.Max(0, GetEditedTotalDuration() - 0.1)); e.Handled = true; return; }

        // [ và ]: đặt nhanh Start / End cho câu phụ đề đang chọn
        if ((e.Key == Key.OemOpenBrackets || e.Key == Key.OemCloseBrackets)
            && _currentProject != null && !_isBusy
            && ListSegments.SelectedItem is SegmentItem activeSeg)
        {
            PushUndoSnapshot();
            double t = Math.Round(TimelineCtrl.CurrentTime, 3);
            if (e.Key == Key.OemOpenBrackets && t < activeSeg.End - 0.2) activeSeg.Start = t;
            else if (e.Key == Key.OemCloseBrackets && t > activeSeg.Start + 0.2) activeSeg.End = t;

            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject, activeSeg.Id);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
            e.Handled = true;
            return;
        }

        // Delete / Backspace: xóa đúng thành phần đang chọn (phụ đề hoặc đoạn video)
        if ((e.Key == Key.Delete || e.Key == Key.Back) && !_isBusy && _currentProject != null)
        {
            BtnTimelineDelete_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void SeekRelativeSeconds(double deltaSeconds)
    {
        if (_currentProject == null || !_hasVideoLoaded) return;
        SeekVideoTo(TimelineCtrl.CurrentTime + deltaSeconds);
    }

    // =========================================================================
    // TRẠNG THÁI CHUNG & BỘ ĐẾM CHIP LỌC
    // =========================================================================
    

    private CancellationToken BeginBusyTask(string message)
    {
        try { _activeTaskCts?.Dispose(); } catch { }
        _activeTaskCts = new CancellationTokenSource();
        SetBusy(true, message, cancellable: true);
        return _activeTaskCts.Token;
    }

    private void BtnCancelTask_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTaskCts == null || _activeTaskCts.IsCancellationRequested)
            return;

        if (BtnCancelTask != null)
            BtnCancelTask.IsEnabled = false;
        TxtMiniStatus.Text = "•  Đang dừng tác vụ hiện tại...";
        try { _activeTaskCts.Cancel(); } catch { }
    }

    private void HandleUserCancellation(string stageName)
    {
        if (_currentProject != null)
        {
            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        }
        TxtMiniStatus.Text = $"•  Đã hủy {stageName} theo yêu cầu (kết quả các bước/câu hoàn tất trước đó vẫn được giữ an toàn).";
    }

    private void SetBusy(bool busy, string? message = null, bool cancellable = false)
    {
        _isBusy = busy;
        BtnExport.IsEnabled = !busy;
        BtnTurbo.IsEnabled = !busy;
        BtnRunAuto.IsEnabled = !busy && _currentProject != null;
        BtnStep1Run.IsEnabled = !busy && _currentProject != null;
        BtnStep2Run.IsEnabled = !busy && _currentProject != null;
        BtnStep3Run.IsEnabled = !busy && _currentProject != null;
        BtnTranslateMissing.IsEnabled = !busy && _currentProject != null;
        BtnAudioMissing.IsEnabled = !busy && _currentProject != null;
        if (BtnProofreadSub != null)
            BtnProofreadSub.IsEnabled = !busy && _currentProject != null && _currentProject.Segments.Count > 0;
        BtnShortenOverflows.IsEnabled = !busy && _currentProject != null &&
            _currentProject.Segments.Any(s => s.Status == "overflow");
        BtnBatchQueue.IsEnabled = !busy;
        ChkBatchMode.IsEnabled = !busy;

        if (PanelTopProgress != null)
            PanelTopProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        TopProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        TopProgressBar.IsIndeterminate = busy;
        TopProgressBar.Value = 0;

        if (TxtTopProgressPct != null)
        {
            TxtTopProgressPct.Text = string.Empty;
            TxtTopProgressPct.Visibility = Visibility.Collapsed;
        }

        if (BtnCancelTask != null)
        {
            BtnCancelTask.Visibility = (busy && cancellable) ? Visibility.Visible : Visibility.Collapsed;
            BtnCancelTask.IsEnabled = busy && cancellable;
        }

        if (!busy && _activeTaskCts != null)
        {
            try { _activeTaskCts.Dispose(); } catch { }
            _activeTaskCts = null;
        }

        if (!string.IsNullOrWhiteSpace(message))
            TxtMiniStatus.Text = $"•  {message}";
    }

    private IProgress<string> CreateProgress() =>
        new Progress<string>(msg =>
        {
            TxtMiniStatus.Text = $"•  {msg}";
            if (!_isBusy || string.IsNullOrWhiteSpace(msg)) return;

            double? detectedPct = null;
            var mPct = ProgressPercentRegex.Match(msg);
            if (mPct.Success &&
                double.TryParse(mPct.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pctVal) &&
                pctVal >= 0.0 && pctVal <= 100.0)
            {
                detectedPct = pctVal;
            }
            else
            {
                var mFrac = ProgressStepFractionRegex.Match(msg);
                if (mFrac.Success &&
                    int.TryParse(mFrac.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cur) &&
                    int.TryParse(mFrac.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tot) &&
                    tot > 0 && cur >= 0 && cur <= tot)
                {
                    detectedPct = (cur / (double)tot) * 100.0;
                }
            }

            if (detectedPct.HasValue)
            {
                double clamped = Math.Clamp(detectedPct.Value, 0.0, 100.0);
                TopProgressBar.IsIndeterminate = false;
                TopProgressBar.Value = clamped;
                if (TxtTopProgressPct != null)
                {
                    TxtTopProgressPct.Text = $"{clamped:0}%";
                    TxtTopProgressPct.Visibility = Visibility.Visible;
                }
            }
        });
    private void RefreshAllCounters()
    {
        if (!IsLoaded) return;

        bool hasVideo = _currentProject != null;
        bool isSubOnly = _currentProject?.IsAiSubtitlesOnly == true || RadModeAiSubtitles?.IsChecked == true;

        BtnRunAuto.IsEnabled = !_isBusy && hasVideo;
        BtnStep1Run.IsEnabled = !_isBusy && hasVideo;
        BtnStep2Run.IsEnabled = !_isBusy && hasVideo;
        BtnStep3Run.IsEnabled = !_isBusy && hasVideo;
        BtnTranslateMissing.IsEnabled = !_isBusy && hasVideo;
        BtnAudioMissing.IsEnabled = !_isBusy && hasVideo;
        if (BtnProofreadSub != null)
            BtnProofreadSub.IsEnabled = !_isBusy && hasVideo && _currentProject!.Segments.Count > 0;

        int total = _currentProject?.Segments.Count ?? 0;
        int untranslated = _currentProject?.Segments.Count(s => string.IsNullOrWhiteSpace(s.TranslatedText)) ?? 0;
        int attention = isSubOnly
            ? 0
            : (_currentProject?.Segments.Count(s => s.Status == "overflow") ?? 0);
        int missingAudio = isSubOnly
            ? 0
            : (_currentProject?.Segments.Count(s =>
                string.IsNullOrWhiteSpace(s.AudioFile) ||
                (_currentProject != null && !File.Exists(Path.Combine(_currentProject.WorkspaceDir, s.AudioFile)))) ?? 0);

        TxtSearchPlaceholder.Text = total > 0 ? $"Tìm trong {total} câu..." : "Tìm phụ đề...";
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearchSub.Text) ? Visibility.Visible : Visibility.Collapsed;

        // Chip lọc thông minh: chỉ hiện các chip có số lỗi > 0, sạch lỗi thì ẩn cả thanh
        bool showUntrans = total > 0 && untranslated > 0;
        bool showAtt = total > 0 && attention > 0;
        bool showMissAudio = total > 0 && missingAudio > 0;
        bool hasAnyIssue = showUntrans || showAtt || showMissAudio;

        if (PanelSubtitleFilterChips != null)
            PanelSubtitleFilterChips.Visibility = hasAnyIssue ? Visibility.Visible : Visibility.Collapsed;

        ChipAll.Content = $"Tất cả ({total})";
        ChipUntranslated.Visibility = showUntrans ? Visibility.Visible : Visibility.Collapsed;
        ChipUntranslated.Content = $"Chưa dịch ({untranslated})";

        ChipAttention.Visibility = showAtt ? Visibility.Visible : Visibility.Collapsed;
        ChipAttention.Content = $"Câu dài ({attention})";

        ChipMissingAudio.Content = $"Thiếu tiếng ({missingAudio})";

        // Nếu chip đang lọc vừa về 0 -> tự trả về "Tất cả" để danh sách không bị trắng
        bool activeChipHidden =
            (ChipUntranslated.IsChecked == true && !showUntrans) ||
            (ChipAttention.IsChecked == true && !showAtt) ||
            (ChipMissingAudio.IsChecked == true && !showMissAudio);
        if (activeChipHidden)
        {
            ChipAll.IsChecked = true;
            ApplyFilterToList();
        }

        // Cụm 3 nút sửa lỗi ở đáy: tự ẩn hoàn toàn khi mọi câu đã sạch lỗi
        TxtMissingTransCount.Text = untranslated.ToString();
        TxtMissingAudioCount.Text = missingAudio.ToString();
        TxtOverflowCount.Text = attention.ToString();

        BtnTranslateMissing.Visibility = showUntrans ? Visibility.Visible : Visibility.Collapsed;
        BtnShortenOverflows.IsEnabled = !_isBusy && hasVideo && showAtt;

        if (RowRepairMissingButtons != null)
        {
            RowRepairMissingButtons.Visibility = (showUntrans || showMissAudio) ? Visibility.Visible : Visibility.Collapsed;
            RowRepairMissingButtons.Columns = (showUntrans && showMissAudio) ? 2 : 1;
            RowRepairMissingButtons.Margin = showAtt ? new Thickness(0, 0, 0, 5) : new Thickness(0);
        }

        if (PanelSubtitleRepairFooter != null)
            PanelSubtitleRepairFooter.Visibility = hasAnyIssue ? Visibility.Visible : Visibility.Collapsed;

        TxtStep1Status.Text = total == 0 ? "Chưa có phụ đề" : $"Đã tách {total} câu ({_currentProject?.SourceLang ?? "auto"})";
        TxtStep2Status.Text = total == 0 ? "Chờ phụ đề" : $"Đã dịch {total - untranslated}/{total} câu";
        TxtStep3Status.Text = total == 0 ? "Chờ phụ đề" : $"Sẵn sàng {total - missingAudio}/{total} audio";

        EmptySubtitlesState.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListSegments.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyFilterToList()
    {
        if (_currentProject == null) return;
        var view = CollectionViewSource.GetDefaultView(_currentProject.Segments);
        var q = TxtSearchSub.Text.Trim();

        view.Filter = obj =>
        {
            if (obj is not SegmentItem seg) return false;

            if (ChipUntranslated.IsChecked == true && !string.IsNullOrWhiteSpace(seg.TranslatedText))
                return false;
            if (ChipAttention.IsChecked == true && seg.Status != "overflow")
                return false;
            if (ChipMissingAudio.IsChecked == true &&
                !string.IsNullOrWhiteSpace(seg.AudioFile) &&
                File.Exists(Path.Combine(_currentProject.WorkspaceDir, seg.AudioFile)))
                return false;

            if (!string.IsNullOrWhiteSpace(q))
            {
                return seg.OriginalText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                       seg.TranslatedText.Contains(q, StringComparison.OrdinalIgnoreCase);
            }
            return true;
        };
    }

    private void BindSegmentsToUi(bool reloadTimelineCache = false)
    {
        if (_currentProject == null)
        {
            ListSegments.ItemsSource = null;
            TimelineCtrl.LoadProject(null);
            RefreshAllCounters();
            return;
        }

        ListSegments.ItemsSource = _currentProject.Segments;
        TimelineCtrl.LoadProject(_currentProject, reloadMediaCache: reloadTimelineCache);
        ApplyFilterToList();
        RefreshAllCounters();
    }

    private string? GetSelectedSourceLang()
    {
        var tag = (CmbSourceLang.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return string.IsNullOrWhiteSpace(tag) ? null : tag;
    }

    private string GetSelectedTargetLang()
    {
        var tag = (CmbTargetLang?.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return string.IsNullOrWhiteSpace(tag) ? "vi" : tag.Trim();
    }

    private void SyncInputsToProject()
    {
        if (_currentProject == null) return;
        _currentProject.TargetLang = GetSelectedTargetLang();
        _currentProject.WorkMode = RadModeAiSubtitles?.IsChecked == true ? "AiSubtitles" : "Dubbing";
        _currentProject.ContextNote = TxtContextNote.Text;
        _currentProject.FilmProfile = TxtMovieProfile.Text.Trim();
        _currentProject.PronunciationDictionary = TxtPronunciationDict.Text;
    }

    private void WorkModeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingWorkMode || !IsLoaded) return;
        bool isSubOnly = RadModeAiSubtitles?.IsChecked == true;

        if (_currentProject != null)
        {
            _currentProject.WorkMode = isSubOnly ? "AiSubtitles" : "Dubbing";
            _workspaceService.SaveProject(_currentProject);
        }

        ApplyWorkModeUi(isSubOnly, adjustVolumes: true);
    }

    private void ApplyWorkModeUi(bool isSubOnly, bool adjustVolumes)
    {
        if (CardStep3Dubbing == null) return;

        CardStep3Dubbing.Visibility = isSubOnly ? Visibility.Collapsed : Visibility.Visible;
        if (TxtBtnRunAuto != null)
            TxtBtnRunAuto.Text = isSubOnly ? "Tạo phụ đề" : "Bắt đầu xử lý";

        if (isSubOnly)
        {
            StopLiveDubAudio();
            if (!_activeStyle.IsVisible)
            {
                _activeStyle.IsVisible = true;
                SyncStyleSlidersFromModel();
            SyncCustomBgmUiFromProject();
            }
            if (adjustVolumes && SliderOrigVol != null)
            {
                if (SliderOrigVol.Value < 0.95)
                    _savedDubModeOrigVol = SliderOrigVol.Value;
                SliderOrigVol.Value = 1.0;
            }
            TxtMiniStatus.Text = "•  Chế độ Phụ đề AI: giữ 100% âm thanh gốc, chạy siêu tốc Nhận dạng → Dịch AI (bỏ qua TTS)";
        }
        else
        {
            if (adjustVolumes && SliderOrigVol != null && SliderOrigVol.Value >= 0.98)
                SliderOrigVol.Value = Math.Clamp(_savedDubModeOrigVol, 0.05, 0.80);

            TxtMiniStatus.Text = "•  Chế độ Thuyết minh AI: Nhận dạng → Dịch ngữ cảnh → Tạo giọng lồng tiếng";
        }

        ApplyOriginalAudioVolume(FindClipAtTimeline(TimelineCtrl.CurrentTime), isDubSpeaking: false);
        RefreshAllCounters();
    }

    private void SyncFilmProfileFromProject()
    {
        if (_currentProject == null) return;
        if (!string.IsNullOrWhiteSpace(_currentProject.FilmProfile))
        {
            if (TxtMovieProfile.Text != _currentProject.FilmProfile)
                TxtMovieProfile.Text = _currentProject.FilmProfile;
            if (TxtMovieProfileDesc != null)
                TxtMovieProfileDesc.Text = "✓ AI đã tự lập Hồ sơ cốt truyện & Xưng hô nhân vật (bấm Sửa để xem/chỉnh).";
        }
    }

    // =========================================================================
    // NẠP VIDEO (CLICK HOẶC KÉO THẢ)
    // =========================================================================
    private async Task LoadVideoFileAsync(string videoPath)
    {
        PauseVideo();
        StopAudioPreview();
        SetBusy(true, "Đang phân tích video, sóng âm & dải ảnh...");
        try
        {
            var voiceId = CmbVoice.SelectedValue?.ToString() ?? "vi-VN-NamMinhNeural";
            _currentProject = await _pipeline.PrepareProjectAsync(
                videoPath, TxtContextNote.Text, voiceId, CreateProgress());
            _currentProject.SourceLang = GetSelectedSourceLang();
            _currentProject.TargetLang = GetSelectedTargetLang();
            _currentProject.WorkMode = RadModeAiSubtitles?.IsChecked == true ? "AiSubtitles" : "Dubbing";
            _currentProject.SubtitleStyle = _activeStyle;

            if (!string.IsNullOrWhiteSpace(_activeQuickTemplateId))
            {
                QuickCreatorTemplateCatalog.ApplyVisualEffectsToProject(_activeQuickTemplateId, _currentProject, _activeStyle);
                _workspaceService.SaveProject(_currentProject);
            }

            EmptyVideoState.Visibility = Visibility.Collapsed;
            BtnHeaderImportEmpty.Visibility = Visibility.Collapsed;
            PanelVideoLoadedHeader.Visibility = Visibility.Visible;
            OpenVideoSource(_currentProject.SourceVideo);
            VideoOverlayCanvas.Visibility = Visibility.Visible;
            VideoInteractionLayer.Visibility = Visibility.Visible;

            TxtVideoFileName.Text = Path.GetFileName(_currentProject.SourceVideo);
            TxtVideoDurHeader.Text = TimeSpan.FromSeconds(_currentProject.VideoDuration).ToString(@"mm\:ss");
            RefreshVideoSpecsHeader();

            _selectedOverlay = null;
            _fallbackStageThumb = null;
            _lastBlurFillThumbIndex = -2;
            ClearStageOverlayVisuals();
            SyncCustomBgmUiFromProject();
            SyncSfxUiFromProject();
            SyncColorGradeSlidersFromProject();
            ApplyLiveColorGradeToFlyleaf();
            SyncOverlayToolbarStates();

            BindSegmentsToUi(reloadTimelineCache: true);
            UpdateTimecodeDisplay(0);
            SyncCropVisualFromProject();
            SyncActiveClipVisualEffects(0, FindClipAtTimeline(0));
            SyncOverlaysOnStage(0);
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                SyncCropVisualFromProject();
                SyncOverlaysOnStage(0);
            });
            _ = Task.Run(() => WhisperNetTranscriber.WarmUpAsync(_workspaceService.ModelsDir, _config.WhisperModel));
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi nạp video", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private async void BtnOpenVideo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn video cần lồng tiếng",
            Filter = "Video Files|*.mp4;*.mkv;*.mov;*.avi;*.webm|All Files|*.*"
        };
        if (dlg.ShowDialog() == true)
            await LoadVideoFileAsync(dlg.FileName);
    }

    private async void BtnImportUrl_Click(object sender, RoutedEventArgs e) =>
        await ImportUrlInteractiveAsync(initialText: null);

    private async Task ImportUrlInteractiveAsync(string? initialText)
    {
        if (_isBusy) return;

        var urlDlg = new UrlImportWindow(_config, _workspaceService.AppDataRoot, initialText) { Owner = this };
        if (urlDlg.ShowDialog() != true)
            return;

        _workspaceService.SaveConfig(_config);
        PauseVideo();
        StopAudioPreview();

        string ffExe = FfmpegService.ResolveExecutablePath(_config.FfmpegPath, "ffmpeg");
        var ct = BeginBusyTask("Đang kết nối & tải video từ Link URL...");
        UrlDownloadResult? dlResult = null;

        try
        {
            dlResult = await YtDlpVideoDownloader.DownloadVideoAsync(
                urlDlg.SelectedUrl,
                _workspaceService.AppDataRoot,
                ffExe,
                urlDlg.MaxQualityTag,
                urlDlg.FetchSourceSubtitle,
                CreateProgress(),
                ct,
                urlDlg.CookieBrowserTag);
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("tải video từ Link");
            SetBusy(false);
            return;
        }
        catch (Exception ex)
        {
            SetBusy(false);
            MessageBox.Show(ex.Message, "Lỗi tải video từ Link", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            SetBusy(false);
        }

        if (dlResult != null && File.Exists(dlResult.VideoFilePath))
        {
            await LoadVideoFileAsync(dlResult.VideoFilePath);

            // Nếu nguồn video có sẵn phụ đề mềm (.srt/.vtt), tự nạp làm phụ đề gốc để người dùng bấm Dịch AI ngay mà không tốn thời gian chạy Whisper!
            if (_currentProject != null &&
                !string.IsNullOrWhiteSpace(dlResult.SubtitleFilePath) &&
                File.Exists(dlResult.SubtitleFilePath))
            {
                try
                {
                    var voiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
                    var parsedSubs = SubtitleFileParser.ParseFile(dlResult.SubtitleFilePath, SubtitleImportMode.AsOriginal, voiceId);
                    if (parsedSubs.Count > 0)
                    {
                        _currentProject.Segments = new System.Collections.ObjectModel.ObservableCollection<SegmentItem>(parsedSubs);
                        _workspaceService.SaveProject(_currentProject);
                        BindSegmentsToUi();
                        UpdateLiveSubtitle(0);
                        TxtMiniStatus.Text = $"•  Đã tải video & nạp sẵn {parsedSubs.Count} câu phụ đề gốc từ Link — sẵn sàng bấm Dịch AI!";
                    }
                }
                catch { }
            }
        }
    }

    private async void EmptyVideoState_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isBusy) return;
        var dlg = new OpenFileDialog
        {
            Title = "Chọn video cần lồng tiếng",
            Filter = "Video Files|*.mp4;*.mkv;*.mov;*.avi;*.webm|All Files|*.*"
        };
        if (dlg.ShowDialog() == true)
            await LoadVideoFileAsync(dlg.FileName);
    }

    private void VideoArea_DragOver(object sender, DragEventArgs e)
    {
        bool canDrop = !_isBusy &&
                       (e.Data.GetDataPresent(DataFormats.FileDrop) ||
                        e.Data.GetDataPresent(DataFormats.UnicodeText) ||
                        e.Data.GetDataPresent(DataFormats.Text));
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void VideoArea_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_isBusy) return;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            await HandleSmartDroppedPathsAsync(files);
            return;
        }

        string? droppedText = e.Data.GetData(DataFormats.UnicodeText) as string
                           ?? e.Data.GetData(DataFormats.Text) as string;
        if (!string.IsNullOrWhiteSpace(droppedText))
            await HandlePastedOrDroppedUrlTextAsync(droppedText);
    }

    private void BtnCloseVideo_Click(object sender, RoutedEventArgs e)
    {
        PauseVideo();
        StopAudioPreview();
        _hasVideoLoaded = false;
        _flyleafPlayer?.Stop();
        VideoOverlayCanvas.Visibility = Visibility.Collapsed;
        VideoInteractionLayer.Visibility = Visibility.Collapsed;
        LiveSubContainer.Visibility = Visibility.Collapsed;
        CanvasBlurFillHost.Visibility = Visibility.Collapsed;
        ColorTemperatureVeil.Visibility = Visibility.Collapsed;
        ClipFadeVeil.Visibility = Visibility.Collapsed;
        ClearStageOverlayVisuals();
        _selectedOverlay = null;
        _fallbackStageThumb = null;
        _lastBlurFillThumbIndex = -2;
        if (BtnActiveCropBadge != null) BtnActiveCropBadge.Visibility = Visibility.Collapsed;
        if (BtnActiveCanvasBadge != null) BtnActiveCanvasBadge.Visibility = Visibility.Collapsed;
        if (BtnActiveColorBadge != null) BtnActiveColorBadge.Visibility = Visibility.Collapsed;
        ToolCrop.IsChecked = false;
        ToolMosaic.IsChecked = false;
        ToolRect.IsChecked = false;
        ToolImage.IsChecked = false;
        if (ToolTitleBanner != null) ToolTitleBanner.IsChecked = false;
        ToolColor.IsChecked = false;
        SyncCustomBgmUiFromProject();
        SyncSfxUiFromProject();
        ResetFlyleafColorFilters();
        VideoHost.Width = double.NaN;
        VideoHost.Height = double.NaN;
        VideoHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        VideoHost.VerticalAlignment = VerticalAlignment.Stretch;
        _lastAppliedFlyleafCrop = CropRect.Empty;
        if (_flyleafConfig != null)
        {
            try { _flyleafConfig.Video.Crop = CropRect.Empty; } catch { }
        }
        if (_flyleafPlayer != null)
        {
            try { _flyleafPlayer.HFlip = false; } catch { }
        }

        EmptyVideoState.Visibility = Visibility.Visible;
        BtnHeaderImportEmpty.Visibility = Visibility.Visible;
        PanelVideoLoadedHeader.Visibility = Visibility.Collapsed;

        _currentProject = null;
        BindSegmentsToUi();
        UpdateTimecodeDisplay(0);
        TxtMiniStatus.Text = "•  Sẵn sàng";
    }

    // =========================================================================
    // CÁC BƯỚC AI (NHẬN DẠNG -> DỊCH -> THUYẾT MINH -> XUẤT)
    // =========================================================================
    private async Task RunStep1RecognitionAsync(IProgress<string> progress, CancellationToken ct = default)
    {
        if (_currentProject == null) return;

        var recTag = (CmbRecModel.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "WhisperSmall";
        bool useOcr = recTag == "OcrLite";
        bool useDiarization = ChkDiarization.IsEnabled && ChkDiarization.IsChecked == true;
        bool mergeShort = ChkMergeSentences.IsEnabled && ChkMergeSentences.IsChecked == true;

        if (useOcr)
        {
            var srcLang = GetSelectedSourceLang();
            string ocrModelLang = string.Equals(srcLang, "en", StringComparison.OrdinalIgnoreCase)
                ? "EnglishV5"
                : "ChineseV5";

            double fps = ChkOcrEveryFrame.IsChecked == true
                ? 8.0
                : Math.Clamp(_config.OcrFrameRate > 0 ? _config.OcrFrameRate : 2.5, 1.0, 10.0);

            OcrRegionConfig region;
            if (ChkOcrManualRegion.IsChecked == true)
            {
                SyncLegacyBlurFieldsFromOverlays();
                double ocrLeft = _currentProject.BlurX;
                double ocrTop = _currentProject.BlurY;
                double ocrWidth = _currentProject.BlurW;
                double ocrHeight = _currentProject.BlurH;

                if (_currentProject.Canvas?.HasEffectiveCanvas == true)
                {
                    var (fnx, fny, fnw, fnh) = _currentProject.GetForegroundRectInCanvas();
                    if (fnw > 0.02 && fnh > 0.02)
                    {
                        double rRight = Math.Clamp((ocrLeft + ocrWidth - fnx) / fnw, 0.02, 1.0);
                        double rBottom = Math.Clamp((ocrTop + ocrHeight - fny) / fnh, 0.02, 1.0);
                        ocrLeft = Math.Clamp((ocrLeft - fnx) / fnw, 0.0, 0.96);
                        ocrTop = Math.Clamp((ocrTop - fny) / fnh, 0.0, 0.96);
                        ocrWidth = Math.Clamp(rRight - ocrLeft, 0.02, 1.0 - ocrLeft);
                        ocrHeight = Math.Clamp(rBottom - ocrTop, 0.02, 1.0 - ocrTop);
                    }
                }

                if (_currentProject.Crop?.HasEffectiveCrop == true)
                {
                    var c = _currentProject.Crop;
                    ocrLeft = Math.Clamp(c.X + ocrLeft * c.Width, 0.0, 0.98);
                    ocrTop = Math.Clamp(c.Y + ocrTop * c.Height, 0.0, 0.98);
                    ocrWidth = Math.Clamp(ocrWidth * c.Width, 0.02, 1.0 - ocrLeft);
                    ocrHeight = Math.Clamp(ocrHeight * c.Height, 0.02, 1.0 - ocrTop);
                }

                region = new OcrRegionConfig(
                    TopRatio: ocrTop,
                    HeightRatio: ocrHeight,
                    LeftRatio: ocrLeft,
                    WidthRatio: ocrWidth,
                    Fps: fps,
                    ModelLang: ocrModelLang);
            }
            else
            {
                region = new OcrRegionConfig(Fps: fps, ModelLang: ocrModelLang);
            }

            await _pipeline.ExtractSubtitlesByOcrAsync(
                _currentProject,
                _config.FfmpegPath,
                region,
                progress,
                ct,
                enableDiarization: useDiarization,
                mergeShortSentences: mergeShort);
        }
        else
        {
            await _pipeline.TranscribeAsync(
                _currentProject,
                progress,
                ct,
                mergeShortSentences: mergeShort,
                enableDiarization: useDiarization);
        }
    }

    private async void BtnTranscribe_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        bool isOcr = (CmbRecModel.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "OcrLite";
        var ct = BeginBusyTask(isOcr ? "Đang quét OCR phụ đề cứng trên video..." : "Đang chạy Whisper nhận dạng giọng nói...");
        try
        {
            _currentProject.SourceLang = GetSelectedSourceLang();
            _currentProject.DefaultVoice = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;

            await RunStep1RecognitionAsync(CreateProgress(), ct);

            BindSegmentsToUi();
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
            RefreshStep1ModelStates();
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("nhận dạng phụ đề");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, isOcr ? "Lỗi quét OCR phụ đề" : "Lỗi nhận dạng giọng nói",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private async void BtnTranslate_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        if (!EnsureTranslatorReadyOrFallback()) return;
        var ct = BeginBusyTask("Đang dịch toàn bộ theo ngữ cảnh...");
        try
        {
            SyncInputsToProject();
            if (string.Equals(_config.GetActiveTranslatorProfile().Id, "ollama", StringComparison.OrdinalIgnoreCase))
                await OllamaLocalManager.EnsureServerRunningAsync(CreateProgress(), ct);
            await _pipeline.TranslateAsync(_currentProject, onlyMissing: false, CreateProgress(), ct);
            SyncFilmProfileFromProject();
            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        }
        catch (OperationCanceledException)
        {
            SyncFilmProfileFromProject();
            HandleUserCancellation("dịch thuật");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi dịch thuật", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private async void BtnTranslateMissing_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        if (!EnsureTranslatorReadyOrFallback()) return;
        var ct = BeginBusyTask("Đang dịch các câu còn thiếu...");
        try
        {
            SyncInputsToProject();
            if (string.Equals(_config.GetActiveTranslatorProfile().Id, "ollama", StringComparison.OrdinalIgnoreCase))
                await OllamaLocalManager.EnsureServerRunningAsync(CreateProgress(), ct);
            await _pipeline.TranslateAsync(_currentProject, onlyMissing: true, CreateProgress(), ct);
            SyncFilmProfileFromProject();
            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        }
        catch (OperationCanceledException)
        {
            SyncFilmProfileFromProject();
            HandleUserCancellation("dịch câu thiếu");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi dịch thiếu", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }
    private void BtnProofreadSub_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _currentProject == null || _currentProject.Segments.Count == 0)
        {
            MessageBox.Show("Cần có phụ đề đã dịch trước khi chạy Rà soát AI (Vòng 2).", "Chưa có phụ đề", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int suspiciousCount = DubbingPipeline.FindSuspiciousTranslatedSegments(_currentProject, TxtContextNote.Text).Count;

        var menu = new ContextMenu
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1B1B22")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#343440")),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F4F4F5")),
            Padding = new Thickness(4)
        };

        var quickItem = new MenuItem
        {
            Header = $"🔍  Rà nhanh các câu nghi sai ({suspiciousCount} câu phát hiện)",
            IsEnabled = suspiciousCount > 0,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B")),
            FontWeight = FontWeights.SemiBold
        };
        quickItem.Click += async (_, _) => await RunProofreadPassAsync(onlySuspicious: true);
        menu.Items.Add(quickItem);

        var fullItem = new MenuItem
        {
            Header = $"✨  Rà soát & Hiệu đính toàn bộ kịch bản ({_currentProject.Segments.Count} câu)",
            Foreground = Brushes.White
        };
        fullItem.Click += async (_, _) => await RunProofreadPassAsync(onlySuspicious: false);
        menu.Items.Add(fullItem);

        menu.PlacementTarget = BtnProofreadSub;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async Task RunProofreadPassAsync(bool onlySuspicious)
    {
        if (_currentProject == null || _isBusy) return;
        if (!EnsureTranslatorReadyOrFallback()) return;

        PushUndoSnapshot();
        var ct = BeginBusyTask(onlySuspicious
            ? "Đang rà soát & sửa các câu nghi sai..."
            : "Đang rà soát & hiệu đính toàn bộ bản dịch (Vòng 2)...");
        try
        {
            SyncInputsToProject();
            if (string.Equals(_config.GetActiveTranslatorProfile().Id, "ollama", StringComparison.OrdinalIgnoreCase))
                await OllamaLocalManager.EnsureServerRunningAsync(CreateProgress(), ct);

            var (updated, checkedCount) = await _pipeline.ProofreadTranslationAsync(
                _currentProject,
                onlySuspicious,
                CreateProgress(),
                ct);

            ListSegments.Items.Refresh();
            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
            TxtMiniStatus.Text = updated > 0
                ? $"•  Vòng 2 đã hiệu đính {updated}/{checkedCount} câu (Ctrl+Z để hoàn tác · bấm 'Tạo tiếng thiếu' để đọc lại câu vừa sửa)."
                : $"•  Đã kiểm tra {checkedCount} câu — bản dịch hiện tại đã đạt chuẩn, không cần sửa thêm.";
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("rà soát bản dịch");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi rà soát bản dịch", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private void AssignVoicesForProject(string defaultVoiceId, bool onlyEmptyVoice = false)
    {
        if (_currentProject == null || _currentProject.Segments.Count == 0)
            return;

        _currentProject.TargetLang = GetSelectedTargetLang();
        bool isMultiVoice = RadMultiVoice.IsChecked == true;
        var availableVoices = AiProviderFactory.CreateTtsProvider(_config).GetAvailableVoices();
        string resolvedDefault = SpeakerVoiceAssigner.ResolveDefaultVoiceForLanguage(
            defaultVoiceId, availableVoices, _currentProject.TargetLang);

        if (!isMultiVoice)
        {
            foreach (var seg in _currentProject.Segments)
            {
                if (string.Equals(seg.VoiceId, "mic_recorded", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(seg.AudioFile) &&
                    File.Exists(Path.Combine(_currentProject.WorkspaceDir, seg.AudioFile)))
                {
                    continue;
                }

                if (!onlyEmptyVoice || string.IsNullOrWhiteSpace(seg.VoiceId))
                    seg.VoiceId = resolvedDefault;
            }
            return;
        }

        if (onlyEmptyVoice)
        {
            var targets = _currentProject.Segments
                .Where(s => string.IsNullOrWhiteSpace(s.VoiceId))
                .ToList();

            if (targets.Count > 0)
                SpeakerVoiceAssigner.AssignVoices(targets, availableVoices, resolvedDefault, multiVoiceMode: true, _currentProject.TargetLang);
        }
        else
        {
            var nonMicSegments = _currentProject.Segments
                .Where(s => !(string.Equals(s.VoiceId, "mic_recorded", StringComparison.OrdinalIgnoreCase) &&
                              !string.IsNullOrWhiteSpace(s.AudioFile) &&
                              File.Exists(Path.Combine(_currentProject.WorkspaceDir, s.AudioFile))))
                .ToList();

            var voiceMap = SpeakerVoiceAssigner.AssignVoices(
                nonMicSegments,
                availableVoices,
                resolvedDefault,
                multiVoiceMode: true,
                _currentProject.TargetLang);

            if (voiceMap.Count > 1)
                TxtMiniStatus.Text = $"•  Đa giọng đọc: đã phân {voiceMap.Count} nhân vật khớp giới tính & sắc thái giọng";
        }

        _workspaceService.SaveProject(_currentProject);
    }

    private async void BtnTtsAll_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        StopAudioPreview();
        var ct = BeginBusyTask("Đang tạo giọng đọc thuyết minh...");
        try
        {
            var voiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            AssignVoicesForProject(voiceId, onlyEmptyVoice: false);

            SyncInputsToProject();
            await _pipeline.SynthesizeAllAsync(_currentProject, onlyMissing: false, _maxDubSpeed, CreateProgress(), ct);
            if (_config.AutoShortenOverflowAfterTts && _currentProject.Segments.Any(s => s.Status == "overflow"))
                await _pipeline.AutoShortenOverflowsAsync(_currentProject, _maxDubSpeed, CreateProgress(), ct);
            TimelineCtrl.LoadProject(_currentProject);
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("tạo giọng đọc");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi tạo giọng đọc", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private async void BtnAudioMissing_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        StopAudioPreview();
        var ct = BeginBusyTask("Đang tạo giọng cho các câu còn thiếu...");
        try
        {
            var voiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            AssignVoicesForProject(voiceId, onlyEmptyVoice: true);

            SyncInputsToProject();
            await _pipeline.SynthesizeAllAsync(_currentProject, onlyMissing: true, _maxDubSpeed, CreateProgress(), ct);
            TimelineCtrl.LoadProject(_currentProject);
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("tạo giọng thiếu");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi tạo giọng thiếu", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }
    private async void BtnShortenOverflows_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        StopAudioPreview();
        var ct = BeginBusyTask("Đang rà soát và rút gọn các câu tràn khung...");
        try
        {
            SyncInputsToProject();
            int remaining = await _pipeline.AutoShortenOverflowsAsync(
                _currentProject,
                _maxDubSpeed,
                CreateProgress(),
                ct);

            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
            TxtMiniStatus.Text = remaining == 0
                ? "•  Đã rút gọn sạch các câu tràn khung!"
                : $"•  Đã rút gọn xong (còn {remaining} câu vẫn vượt tốc độ tối đa).";
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("rút gọn câu tràn khung");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi rút gọn câu tràn khung", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private async void BtnRunAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) { MessageBox.Show("Hãy nhập video trước."); return; }
        if (!EnsureTranslatorReadyOrFallback()) return;

        StopAudioPreview();
        bool isSubOnly = _currentProject.IsAiSubtitlesOnly;
        var ct = BeginBusyTask(isSubOnly ? "Đang tạo & dịch phụ đề AI..." : "Đang xử lý video trọn gói...");
        try
        {
            _currentProject.SourceLang = GetSelectedSourceLang();
            SyncInputsToProject();
            var voiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            _currentProject.DefaultVoice = voiceId;

            var progress = CreateProgress();
            await RunStep1RecognitionAsync(progress, ct);
            BindSegmentsToUi();

            if (string.Equals(_config.GetActiveTranslatorProfile().Id, "ollama", StringComparison.OrdinalIgnoreCase))
                await OllamaLocalManager.EnsureServerRunningAsync(progress, ct);

            await _pipeline.TranslateAsync(_currentProject, onlyMissing: false, progress, ct);
            SyncFilmProfileFromProject();
            RefreshAllCounters();

            if (!_currentProject.IsAiSubtitlesOnly)
            {
                // Phân giọng (1 giọng hoặc Đa giọng) trước khi chạy TTS
                AssignVoicesForProject(voiceId, onlyEmptyVoice: false);

                await _pipeline.SynthesizeAllAsync(_currentProject, onlyMissing: false, _maxDubSpeed, progress, ct);
                if (_config.AutoShortenOverflowAfterTts && _currentProject.Segments.Any(s => s.Status == "overflow"))
                    await _pipeline.AutoShortenOverflowsAsync(_currentProject, _maxDubSpeed, progress, ct);
            }

            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        }
        catch (OperationCanceledException)
        {
            SyncFilmProfileFromProject();
            HandleUserCancellation("xử lý tự động");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi xử lý tự động", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) { MessageBox.Show("Chưa có video để xuất."); return; }

        PauseVideo();
        StopAudioPreview();

        var exportDlg = new ExportVideoWindow(
            _currentProject,
            _config,
            _activeStyle,
            SliderOrigVol.Value,
            SliderDubVol.Value,
            GetEditedTotalDuration())
        {
            Owner = this
        };

        if (exportDlg.ShowDialog() != true)
            return;

        var opts = exportDlg.ResultOptions;

        // Đồng bộ lại 2 thanh âm lượng nếu người dùng chỉnh ngay trong hộp thoại xuất (chỉ khi xuất Video)
        if (string.Equals(opts.ExportTargetMode, "Video", StringComparison.OrdinalIgnoreCase))
        {
            SliderOrigVol.Value = opts.OrigVolume;
            SliderDubVol.Value = opts.DubVolume;
        }

        string busyLabel = opts.ExportTargetMode switch
        {
            "CapCutDraft" => "Đang đóng gói Dự án Nháp CapCut PC (Video + Audio TTS + Track Text)...",
            "SubtitlesOnly" => "Đang xuất nhanh cặp tệp phụ đề (.SRT & .ASS)...",
            "AudioOnly" => $"Đang xuất siêu tốc tệp âm thanh (.{opts.ContainerFormat.ToUpperInvariant()})...",
            _ => $"Đang xuất video ({opts.ContainerFormat.ToUpperInvariant()} · {opts.VideoCodec})..."
        };

        var ct = BeginBusyTask(busyLabel);
        try
        {
            var (outPrimary, outSrt) = await _pipeline.ExportVideoAsync(
                _currentProject,
                opts.OrigVolume,
                opts.DubVolume,
                CreateProgress(),
                ct: ct,
                subtitleStyle: _activeStyle,
                burnSubtitles: opts.BurnSubtitles,
                exportOptions: opts);

            if (opts.OpenFolderAfterExport)
            {
                if (Directory.Exists(outPrimary))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{outPrimary}\"")
                    {
                        UseShellExecute = true
                    });
                }
                else if (File.Exists(outPrimary))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{outPrimary}\"")
                    {
                        UseShellExecute = true
                    });
                }
            }

            if (string.Equals(opts.ExportTargetMode, "CapCutDraft", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(
                    $"Đã xuất thành công sang Dự án Nháp CapCut PC!\n\n" +
                    $"Thư mục nháp: {outPrimary}\n\n" +
                    "Mở ứng dụng CapCut PC lên là bạn sẽ thấy dự án mới với đầy đủ Track Video gốc, các câu Audio thuyết minh và Track Phụ đề Text sẵn sàng hậu kỳ.",
                    "DubStudio → CapCut PC — Hoàn tất",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            string primaryTag = opts.ExportTargetMode switch
            {
                "SubtitlesOnly" => "Phụ đề ASS",
                "AudioOnly" => "Âm thanh",
                _ => "Video"
            };
            var srtLine = !string.IsNullOrWhiteSpace(outSrt) && File.Exists(outSrt)
                ? $"\nPhụ đề SRT: {outSrt}"
                : string.Empty;

            MessageBox.Show(
                $"Xuất thành công!\n\n{primaryTag}: {outPrimary}{srtLine}",
                "DubStudio — Hoàn tất",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("xuất tệp");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi xuất video", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // =========================================================================
    // =========================================================================
    // THANH 4 TAB CỘT TRÁI CHUẨN CAPCUT & NGĂN KÉO TÙY CHỌN NÂNG CAO
    // =========================================================================
    private void LeftPrimaryTab_Changed(object sender, RoutedEventArgs e)
    {
        if (PanelLeftTabAi == null || PanelLeftTabAudio == null ||
            PanelLeftTabInsert == null || PanelLeftTabTemplates == null)
            return;

        bool isAi = LeftTabBtnAi?.IsChecked == true;
        bool isAudio = LeftTabBtnAudio?.IsChecked == true;
        bool isInsert = LeftTabBtnInsert?.IsChecked == true;
        bool isTemplates = LeftTabBtnTemplates?.IsChecked == true;

        PanelLeftTabAi.Visibility = isAi ? Visibility.Visible : Visibility.Collapsed;
        PanelLeftTabAudio.Visibility = isAudio ? Visibility.Visible : Visibility.Collapsed;
        PanelLeftTabInsert.Visibility = isInsert ? Visibility.Visible : Visibility.Collapsed;
        PanelLeftTabTemplates.Visibility = isTemplates ? Visibility.Visible : Visibility.Collapsed;

        if (PanelLeftStickyCta != null)
            PanelLeftStickyCta.Visibility = isAi ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnToggleStep1Adv_Click(object sender, RoutedEventArgs e)
    {
        if (PanelStep1Advanced == null) return;
        bool open = PanelStep1Advanced.Visibility != Visibility.Visible;
        PanelStep1Advanced.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (TxtStep1AdvToggle != null)
            TxtStep1AdvToggle.Text = open ? "Tùy chọn nâng cao ▴" : "Tùy chọn nâng cao ▾";
    }

    private void BtnToggleStep2Adv_Click(object sender, RoutedEventArgs e)
    {
        if (PanelStep2Advanced == null) return;
        bool open = PanelStep2Advanced.Visibility != Visibility.Visible;
        PanelStep2Advanced.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (TxtStep2AdvToggle != null)
            TxtStep2AdvToggle.Text = open ? "Mô hình AI & Từ điển tên riêng ▴" : "Mô hình AI & Từ điển tên riêng ▾";
    }

    private void BtnToggleStep3Adv_Click(object sender, RoutedEventArgs e)
    {
        if (PanelStep3Advanced == null) return;
        bool open = PanelStep3Advanced.Visibility != Visibility.Visible;
        PanelStep3Advanced.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (TxtStep3AdvToggle != null)
            TxtStep3AdvToggle.Text = open ? "Tốc độ đọc & Từ điển phát âm ▴" : "Tốc độ đọc & Từ điển phát âm ▾";
    }

    // ĐÓNG/MỞ NGĂN KÉO CẤU HÌNH STEP CARDS (CỘT TRÁI)
    // =========================================================================
    private void BtnToggleStep1Config_Click(object sender, RoutedEventArgs e)
    {
        bool willOpen = PanelStep1Config.Visibility != Visibility.Visible;
        PanelStep1Config.Visibility = willOpen ? Visibility.Visible : Visibility.Collapsed;
        Step1ChevronRotate.Angle = willOpen ? 90 : 0;
    }

    private void SyncRecModelComboFromConfig()
    {
        if (CmbRecModel == null || _config == null) return;
        var currentTag = (CmbRecModel.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (currentTag == "OcrLite") return;

        var targetTag = (_config.WhisperModel ?? "Small").ToLowerInvariant() switch
        {
            "base" => "WhisperBase",
            "medium" => "WhisperMedium",
            "largev3turbo" => "WhisperLargeV3Turbo",
            _ => "WhisperSmall"
        };

        foreach (ComboBoxItem item in CmbRecModel.Items)
        {
            if (string.Equals(item.Tag?.ToString(), targetTag, StringComparison.OrdinalIgnoreCase))
            {
                CmbRecModel.SelectedItem = item;
                break;
            }
        }
    }

    private void RefreshStep1ModelStates()
    {
        if (BoxStep1Warning == null || TxtStep1Warning == null || ChkDiarization == null || RowDiarization == null)
            return;

        var tag = (CmbRecModel.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "WhisperSmall";
        bool isOcr = tag == "OcrLite";

        bool hasDiarization = SpeakerDiarizationModelManager.IsInstalled(_workspaceService.ModelsDir);
        bool hasOcr = PaddleOcrSubtitleExtractor.IsModelInstalled(_workspaceService.ModelsDir);

        // Tự động mở khóa công tắc Phân biệt người nói ngay khi đã tải model Sherpa-ONNX
        ChkDiarization.IsEnabled = hasDiarization;
        RowDiarization.Opacity = hasDiarization ? 1.0 : 0.45;
        if (!hasDiarization)
            ChkDiarization.IsChecked = false;
        else if (_config != null)
        {
            ChkDiarization.IsChecked = _config.EnableSpeakerDiarization;
            if (_config.EnableSpeakerDiarization && RadMultiVoice != null)
                RadMultiVoice.IsChecked = true;
        }

        // Cập nhật hộp cảnh báo viền cam theo đúng mô hình còn thiếu (đủ hết thì ẩn luôn)
        var missingNotes = new List<string>();
        if (isOcr && !hasOcr)
            missingNotes.Add("PaddleOCR v5 (~18 MB)");
        if (!hasDiarization)
            missingNotes.Add("Phân biệt người nói (~41 MB)");

        if (missingNotes.Count == 0)
        {
            BoxStep1Warning.Visibility = Visibility.Collapsed;
        }
        else
        {
            BoxStep1Warning.Visibility = Visibility.Visible;
            TxtStep1Warning.Text =
                $"Chưa cài {string.Join(" & ", missingNotes)} (tải trong Cài đặt → Mô hình AI).";

            // Chỉ tự bung ngăn nâng cao khi người dùng chủ động chọn OCR mà chưa tải model OCR
            if (isOcr && !hasOcr && PanelStep1Advanced != null)
            {
                PanelStep1Advanced.Visibility = Visibility.Visible;
                if (TxtStep1AdvToggle != null)
                    TxtStep1AdvToggle.Text = "Tùy chọn nâng cao ▴";
            }
        }
    }

    private void ChkDiarization_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _config == null) return;
        bool on = ChkDiarization.IsChecked == true;
        _config.EnableSpeakerDiarization = on;
        _workspaceService.SaveConfig(_config);

        // Khi người dùng chủ động bật Phân biệt người nói ở Bước 1 -> tự chuyển Bước 3 sang Phân vai để khớp đúng giọng Nam/Nữ
        if (on && RadMultiVoice != null && RadMultiVoice.IsChecked != true)
        {
            RadMultiVoice.IsChecked = true;
            TxtMiniStatus.Text = "•  Đã bật Phân biệt người nói & tự động kích hoạt chế độ Phân vai đa giọng đọc Nam/Nữ";
        }
    }

    private void ChkOcrManualRegion_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _currentProject == null) return;
        if (ChkOcrManualRegion.IsChecked == true)
        {
            EnsureManualOcrBlurOverlay();
            TxtMiniStatus.Text = "•  Kéo chỉnh khung làm mờ màu cam trên video để chọn đúng vùng quét OCR phụ đề gốc";
        }
    }

    private void CmbRecModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtRecModelDesc == null || RowOcrEveryFrame == null || RowOcrManualRegion == null)
            return;

        var tag = (CmbRecModel.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "WhisperSmall";
        bool isOcr = tag == "OcrLite";

        RowOcrEveryFrame.Visibility = isOcr ? Visibility.Visible : Visibility.Collapsed;
        RowOcrManualRegion.Visibility = isOcr ? Visibility.Visible : Visibility.Collapsed;

        if (isOcr)
        {
            TxtRecModelDesc.Text = "Quét phụ đề cứng in trên video bằng PaddleOCR v5 · tự khử watermark & gộp câu";
            RowMergeSentences.Opacity = 1.0;
            ChkMergeSentences.IsEnabled = true;
        }
        else
        {
            TxtRecModelDesc.Text = "Nhận dạng lời thoại từ âm thanh bằng Whisper · chạy trên máy";
            RowMergeSentences.Opacity = 1.0;
            ChkMergeSentences.IsEnabled = true;

            var selectedWhisper = tag switch
            {
                "WhisperBase" => "Base",
                "WhisperMedium" => "Medium",
                "WhisperLargeV3Turbo" => "LargeV3Turbo",
                _ => "Small"
            };
            if (_config != null && _config.WhisperModel != selectedWhisper)
            {
                _config.WhisperModel = selectedWhisper;
                _workspaceService.SaveConfig(_config);
                _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
            }
        }

        RefreshStep1ModelStates();
    }
    private void BtnToggleStep2Config_Click(object sender, RoutedEventArgs e)
    {
        bool willOpen = PanelStep2Config.Visibility != Visibility.Visible;
        PanelStep2Config.Visibility = willOpen ? Visibility.Visible : Visibility.Collapsed;
        Step2ChevronRotate.Angle = willOpen ? 90 : 0;
    }
    private void SyncStep2QuickApiUi()
    {
        if (CmbQuickAiProvider == null || CmbQuickModel == null || _config == null) return;

        _syncingQuickAi = true;
        try
        {
            _config.EnsureProviderProfilesInitialized();
            var active = _config.GetActiveTranslatorProfile();

            // Chỉ hiện các hãng đã cấu hình sẵn sàng (hoặc đang được chọn làm mặc định)
            var readyProfiles = _config.AiProviderProfiles
                .Where(p => p.IsConfigured || string.Equals(p.Id, active.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();

            CmbQuickAiProvider.ItemsSource = readyProfiles;
            CmbQuickAiProvider.SelectedValue = active.Id;

            BindQuickModelsForProfile(active);
        }
        finally
        {
            _syncingQuickAi = false;
        }
    }

    private void BindQuickModelsForProfile(AiProviderProfile profile)
    {
        bool isFreeWeb = string.Equals(profile.Protocol, "FreeWeb", StringComparison.OrdinalIgnoreCase);
        CmbQuickModel.IsEnabled = !isFreeWeb;

        if (isFreeWeb)
        {
            CmbQuickModel.ItemsSource = new[] { "Edge + Google Web (Tự động)" };
            CmbQuickModel.SelectedIndex = 0;
            return;
        }

        var models = new List<string>(profile.CachedModels ?? new List<string>());
        if (!string.IsNullOrWhiteSpace(profile.Model) &&
            !models.Contains(profile.Model, StringComparer.OrdinalIgnoreCase))
            models.Insert(0, profile.Model);

        CmbQuickModel.ItemsSource = models;
        CmbQuickModel.Text = profile.Model;
    }

    private void CmbQuickAiProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingQuickAi || !IsLoaded || _config == null) return;
        if (CmbQuickAiProvider.SelectedItem is not AiProviderProfile chosen) return;

        _syncingQuickAi = true;
        try
        {
            _config.ActiveTranslatorProfileId = chosen.Id;
            _config.SyncActiveProfileToLegacyFields();
            BindQuickModelsForProfile(chosen);
            _workspaceService.SaveConfig(_config);
            _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
            TxtMiniStatus.Text = $"•  Đã chuyển nguồn dịch: {chosen.DisplayName}";
        }
        finally
        {
            _syncingQuickAi = false;
        }
    }

    private void CmbQuickModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingQuickAi || !IsLoaded || _config == null) return;
        if (CmbQuickModel.SelectedItem is string model && !string.IsNullOrWhiteSpace(model))
            ApplyQuickModelChange(model);
    }

    private void CmbQuickModel_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncingQuickAi || !IsLoaded || _config == null) return;
        ApplyQuickModelChange(CmbQuickModel.Text);
    }

    private void ApplyQuickModelChange(string? rawModel)
    {
        var active = _config.GetActiveTranslatorProfile();
        if (string.Equals(active.Protocol, "FreeWeb", StringComparison.OrdinalIgnoreCase)) return;

        var model = (rawModel ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(model) || string.Equals(active.Model, model, StringComparison.Ordinal))
            return;

        active.Model = model;
        if (!active.CachedModels.Contains(model, StringComparer.OrdinalIgnoreCase))
            active.CachedModels.Insert(0, model);

        _config.SyncActiveProfileToLegacyFields();
        _workspaceService.SaveConfig(_config);
        _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
        TxtMiniStatus.Text = $"•  Model dịch hiện tại: {model}";
    }

    private void CmbTargetLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _config == null || CmbVoice == null) return;
        string targetLang = GetSelectedTargetLang();
        if (_currentProject != null)
            _currentProject.TargetLang = targetLang;

        // Khi đổi ngôn ngữ đích trên Edge Neural TTS -> tự gợi ý chọn ngay giọng bản ngữ tương ứng (Thái, TBN, Pháp, Đức, Indo...)
        if (string.Equals(_config.TtsProviderType, "EdgeCli", StringComparison.OrdinalIgnoreCase) &&
            CmbVoice.ItemsSource is IEnumerable<DubStudio.Core.Interfaces.VoiceOption> voiceList)
        {
            string curVoice = CmbVoice.SelectedValue?.ToString() ?? string.Empty;
            var list = voiceList.ToList();
            string resolved = SpeakerVoiceAssigner.ResolveDefaultVoiceForLanguage(curVoice, list, targetLang);
            if (!string.Equals(resolved, curVoice, StringComparison.OrdinalIgnoreCase))
            {
                CmbVoice.SelectedValue = resolved;
                if (_currentProject != null)
                    _currentProject.DefaultVoice = resolved;
            }
        }
    }

    private void CmbTranslateStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || TxtContextNote == null) return;
        var tag = (CmbTranslateStyle.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "default";

        TxtContextNote.Text = tag switch
        {
            "review" => "Video review, chia sẻ kiến thức: tông thân thiện, tự nhiên, xưng mình - các bạn.",
            "recap_narrator" => "[CHẾ ĐỘ KỂ CHUYỆN REVIEW] Biên tập lời thoại thành lời dẫn chuyện tóm tắt diễn biến phim ở ngôi thứ 3 cuốn hút, liền mạch giữa các câu, giữ nhất quán tên nhân vật.",
            "historical" => "Phim cổ trang / tiên hiệp: văn phong Hán Việt vừa phải, xưng hô ta - ngươi, huynh - muội chuẩn bối cảnh.",
            "movie" => "Phim hiện đại: thoại ngắn gọn, tự nhiên đúng khẩu ngữ đời thường, bám sát cảm xúc nhân vật.",
            "custom" => TxtContextNote.Text,
            _ => "Dịch tự nhiên, mạch lạc như người thuyết minh thực tế, giữ nhất quán đại từ xưng hô."
        };

        if (tag == "custom")
            TxtContextNote.Visibility = Visibility.Visible;
    }

    private void BtnSaveGlobalGlossary_Click(object sender, RoutedEventArgs e)
    {
        string glossary = TxtMovieProfile.Text.Trim();
        _config.GlobalFilmGlossary = glossary;
        _workspaceService.SaveConfig(_config);
        _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);

        TxtMovieProfileDesc.Text = string.IsNullOrWhiteSpace(glossary)
            ? "Đã xóa Từ điển tên riêng toàn cục."
            : "✓ Đã lưu làm Từ điển tên riêng toàn cục cho mọi video tiếp theo.";
        TxtMiniStatus.Text = string.IsNullOrWhiteSpace(glossary)
            ? "•  Đã làm trống Từ điển tên riêng toàn cục"
            : "•  Đã lưu Hồ sơ phim hiện tại làm Từ điển tên riêng toàn cục cho mọi dự án sau!";
    }

    private void BtnOpenViralHook_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null)
        {
            MessageBox.Show("Hãy nhập video (và chạy Nhận dạng / Dịch phụ đề nếu có) trước khi tạo Câu Hook & Hashtag Viral.", "Chưa mở dự án", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SyncInputsToProject();
        var dlg = new ViralHookWindow(_currentProject, _config, ApplyViralHookToFirstSegment)
        {
            Owner = this
        };
        dlg.ShowDialog();
    }

    private void ApplyViralHookToFirstSegment(string hookText)
    {
        if (_currentProject == null || string.IsNullOrWhiteSpace(hookText)) return;

        PushUndoSnapshot();
        var first = _currentProject.Segments.OrderBy(s => s.Start).FirstOrDefault();
        if (first == null)
        {
            var newSeg = new SegmentItem
            {
                Id = 1,
                Start = 0.0,
                End = Math.Min(Math.Max(2.5, _currentProject.VideoDuration), 4.0),
                VoiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice,
                OriginalText = "(Hook 3 giây mở đầu)",
                TranslatedText = hookText.Trim(),
                Status = "translated"
            };
            _currentProject.Segments.Add(newSeg);
        }
        else
        {
            first.TranslatedText = hookText.Trim();
            first.TtsCacheHash = string.Empty;
            first.Status = "translated";
        }

        _workspaceService.SaveProject(_currentProject);
        BindSegmentsToUi();
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        TxtMiniStatus.Text = "•  Đã gắn Câu Hook 3s vào Câu #1! Bấm '↻ Tạo lại' ở Câu #1 hoặc 'Tạo giọng thiếu' để đọc câu Hook mới.";
    }

    private void BtnToggleContextBox_Click(object sender, RoutedEventArgs e)
    {
        TxtContextNote.Visibility = TxtContextNote.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void BtnEditMovieProfile_Click(object sender, RoutedEventArgs e)
    {
        TxtMovieProfile.Visibility = TxtMovieProfile.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (TxtMovieProfile.Visibility == Visibility.Visible)
            TxtMovieProfile.Focus();
    }

    private void BtnClearMovieProfile_Click(object sender, RoutedEventArgs e)
    {
        TxtMovieProfile.Text = string.Empty;
        TxtMovieProfile.Visibility = Visibility.Collapsed;
        TxtMovieProfileDesc.Text = "Chưa có — dịch xong AI sẽ tự lập danh sách tên riêng.";
        if (_currentProject != null)
        {
            _currentProject.FilmProfile = string.Empty;
            _workspaceService.SaveProject(_currentProject);
        }
    }

    private void TxtMovieProfile_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        TxtMovieProfileDesc.Text = string.IsNullOrWhiteSpace(TxtMovieProfile.Text)
            ? "Chưa có — dịch xong AI sẽ tự lập danh sách tên riêng."
            : "Đang áp dụng hồ sơ tên riêng & xưng hô tùy chỉnh.";
        if (_currentProject != null)
            _currentProject.FilmProfile = TxtMovieProfile.Text.Trim();
    }
    private void BtnToggleStep3Config_Click(object sender, RoutedEventArgs e)
    {
        bool willOpen = PanelStep3Config.Visibility != Visibility.Visible;
        PanelStep3Config.Visibility = willOpen ? Visibility.Visible : Visibility.Collapsed;
        Step3ChevronRotate.Angle = willOpen ? 90 : 0;
    }

    private void VoiceMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || TxtMultiVoiceHint == null) return;
        bool isMulti = RadMultiVoice.IsChecked == true;
        TxtMultiVoiceHint.Visibility = isMulti ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CardSelectedVoice_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!string.Equals(_config.TtsProviderType, "EdgeCli", StringComparison.OrdinalIgnoreCase))
        {
            if (CmbVoice.Items.Count == 0)
                ReloadVoices();

            bool willShow = CmbVoice.Visibility != Visibility.Visible;
            CmbVoice.Visibility = willShow ? Visibility.Visible : Visibility.Collapsed;
            if (willShow)
            {
                CmbVoice.Focus();
                CmbVoice.IsDropDownOpen = true;
            }
            return;
        }

        BtnOpenVoiceLibrary_Click(this, new RoutedEventArgs());
    }


    private void ReloadVoices()
    {
        if (CmbVoice == null) return;
        string? prevVoiceId = CmbVoice.SelectedValue?.ToString();
        var tts = AiProviderFactory.CreateTtsProvider(_config);
        var favSet = new HashSet<string>(_config.FavoriteVoiceIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        var voices = tts.GetAvailableVoices()
            .OrderByDescending(v => favSet.Contains(v.Id))
            .ToList();

        CmbVoice.ItemsSource = voices;
        if (voices.Count > 0)
        {
            var keep = !string.IsNullOrWhiteSpace(prevVoiceId)
                ? voices.FirstOrDefault(v => string.Equals(v.Id, prevVoiceId, StringComparison.OrdinalIgnoreCase))
                : null;
            CmbVoice.SelectedItem = keep ?? voices[0];
            if (TxtSelectedVoiceName != null)
                TxtSelectedVoiceName.Text = ExtractVoiceDisplayName(CmbVoice.SelectedItem);
        }
    }

    private void BtnOpenVoiceLibrary_Click(object sender, RoutedEventArgs e)
    {
        PauseVideo();
        StopAudioPreview();

        string? curVoice = CmbVoice.SelectedValue?.ToString() ?? _currentProject?.DefaultVoice;
        var dlg = new VoiceLibraryWindow(_config, _workspaceService, curVoice, GetSelectedTargetLang())
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true)
        {
            _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
            ReloadVoices();

            if (!string.IsNullOrWhiteSpace(dlg.SelectedVoiceId))
            {
                CmbVoice.SelectedValue = dlg.SelectedVoiceId;
                if (CmbVoice.SelectedItem != null && TxtSelectedVoiceName != null)
                    TxtSelectedVoiceName.Text = ExtractVoiceDisplayName(CmbVoice.SelectedItem);

                if (_currentProject != null)
                {
                    _currentProject.DefaultVoice = dlg.SelectedVoiceId;
                    _workspaceService.SaveProject(_currentProject);
                }

                TxtMiniStatus.Text = $"•  Đã chọn giọng thuyết minh: {TxtSelectedVoiceName?.Text ?? dlg.SelectedVoiceId}";
            }
        }
        else if (dlg.TtsConfigChanged)
        {
            _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
            ReloadVoices();
        }
    }

    private static string ExtractVoiceDisplayName(object? item)
    {
        if (item == null) return "Chưa chọn giọng";
        var prop = item.GetType().GetProperty("DisplayName")
                ?? item.GetType().GetProperty("Name")
                ?? item.GetType().GetProperty("Id");
        return prop?.GetValue(item)?.ToString() ?? item.ToString() ?? "Chưa chọn giọng";
    }

    private void CmbVoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtSelectedVoiceName == null || CmbVoice.SelectedItem == null) return;
        TxtSelectedVoiceName.Text = ExtractVoiceDisplayName(CmbVoice.SelectedItem);

        if (IsLoaded && _currentProject != null &&
            CmbVoice.SelectedValue is string voiceId &&
            !string.IsNullOrWhiteSpace(voiceId))
        {
            _currentProject.DefaultVoice = voiceId;
            _workspaceService.SaveProject(_currentProject);
        }

        CmbVoice.Visibility = Visibility.Collapsed;
    }

    private void BtnTogglePronunciationDict_Click(object sender, RoutedEventArgs e)
    {
        if (PanelPronunciationEditor == null) return;
        PanelPronunciationEditor.Visibility = PanelPronunciationEditor.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (PanelPronunciationEditor.Visibility == Visibility.Visible)
            TxtPronunciationDict.Focus();
    }

    private void BtnSaveGlobalPronunciation_Click(object sender, RoutedEventArgs e)
    {
        _config.GlobalPronunciationDictionary = TxtPronunciationDict.Text.Trim();
        _workspaceService.SaveConfig(_config);
        _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
        TxtMiniStatus.Text = string.IsNullOrWhiteSpace(_config.GlobalPronunciationDictionary)
            ? "•  Đã xóa Từ điển phát âm toàn cục"
            : "•  Đã lưu Từ điển phát âm làm mặc định toàn cục cho mọi dự án tiếp theo!";
    }
    private void BtnQuickVoiceSettings_Click(object sender, RoutedEventArgs e) =>
        PanelStep3Config.Visibility = Visibility.Visible;

    // =========================================================================
    // THANH CÔNG CỤ EDIT VIDEO (MOSAIC BLUR BOX, GỐC, PHỤ ĐỀ)
    // =========================================================================
    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender == ToolSelect)
        {
            ToolSelect.IsChecked = true;
            ToolHand.IsChecked = false;
            VideoInteractionLayer.Cursor = Cursors.Arrow;
        }
        else if (sender == ToolHand)
        {
            ToolHand.IsChecked = true;
            ToolSelect.IsChecked = false;
            VideoInteractionLayer.Cursor = Cursors.Hand;
        }
        else if (sender is ToggleButton comingSoonBtn)
        {
            comingSoonBtn.IsChecked = false;
            TxtMiniStatus.Text = "•  Công cụ này sẽ có trong bản cập nhật tới (hiện đã hỗ trợ Con trỏ, Kéo khung, Phụ đề và Mosaic)";
        }
    }

    private void BtnVideoZoomIn_Click(object sender, RoutedEventArgs e) =>
        ApplyVideoZoom(_videoZoomPercent + 15);

    private void BtnVideoZoomOut_Click(object sender, RoutedEventArgs e) =>
        ApplyVideoZoom(_videoZoomPercent - 15);

    private void BtnVideoZoomFit_Click(object sender, RoutedEventArgs e) =>
        ResetVideoViewport();

    private void VideoInteractionLayer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_hasVideoLoaded || _flyleafPlayer == null) return;

        // Giữ Ctrl + lăn chuột trên video để phóng to/thu nhỏ; lăn thường để tua nhanh ±1s
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            ApplyVideoZoom(_videoZoomPercent + (e.Delta > 0 ? 15 : -15));
        }
        else
        {
            SeekRelativeSeconds(e.Delta > 0 ? 1.0 : -1.0);
        }
        e.Handled = true;
    }

    private void VideoInteractionLayer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_hasVideoLoaded || _flyleafPlayer == null) return;

        // Chế độ bàn tay (ToolHand) hoặc đang phóng to: giữ chuột kéo dịch khung hình (Pan)
        if (ToolHand.IsChecked == true || _videoZoomPercent > 100)
        {
            _isPanningVideo = true;
            _panStartPoint = e.GetPosition(VideoStageBorder);
            _panStartX = _flyleafPlayer.PanXOffset;
            _panStartY = _flyleafPlayer.PanYOffset;
            VideoInteractionLayer.CaptureMouse();
            VideoInteractionLayer.Cursor = Cursors.ScrollAll;
            e.Handled = true;
            return;
        }

        // Chế độ con trỏ thường: nếu đang chọn lớp phủ thì bỏ chọn trước; nếu không thì Phát / Tạm dừng nhanh
        if (_selectedOverlay != null)
        {
            _selectedOverlay = null;
            TimelineCtrl.SelectOverlay(-1);
            SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
            UpdateSelectedElementBar();
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 1)
        {
            if (_isPlaying) PauseVideo();
            else PlayVideo();
            e.Handled = true;
        }
    }

    private void VideoInteractionLayer_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanningVideo || _flyleafPlayer == null) return;

        var pos = e.GetPosition(VideoStageBorder);
        _flyleafPlayer.PanXOffset = _panStartX + (int)(pos.X - _panStartPoint.X);
        _flyleafPlayer.PanYOffset = _panStartY + (int)(pos.Y - _panStartPoint.Y);
    }

    private void VideoInteractionLayer_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanningVideo) return;
        _isPanningVideo = false;
        VideoInteractionLayer.ReleaseMouseCapture();
        VideoInteractionLayer.Cursor = ToolHand.IsChecked == true ? Cursors.Hand : Cursors.Arrow;
    }

    private void ToolText_Click(object sender, RoutedEventArgs e)
    {
        _activeStyle.IsVisible = !_activeStyle.IsVisible;
        ChkShowLiveSub.IsChecked = _activeStyle.IsVisible;
        ToolText.IsChecked = _activeStyle.IsVisible;
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
    }

    private void ToolMosaic_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            ToolMosaic.IsChecked = false;
            MessageBox.Show("Hãy nhập video trước khi thêm khung làm mờ (Mosaic).");
            return;
        }
        AddOrSelectBlurOverlayAtPlayhead();
    }

    private void ToolRect_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            ToolRect.IsChecked = false;
            MessageBox.Show("Hãy nhập video trước khi thêm khối màu che chữ.");
            return;
        }
        AddSolidBoxOverlayAtPlayhead(TimelineCtrl.CurrentTime);
    }

    private void ToolImage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            ToolImage.IsChecked = false;
            MessageBox.Show("Hãy nhập video trước khi chèn ảnh / Logo.");
            return;
        }
        PromptAndAddImageOverlay(TimelineCtrl.CurrentTime);
    }

    private void ToolTitleBanner_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            if (ToolTitleBanner != null) ToolTitleBanner.IsChecked = false;
            MessageBox.Show("Hãy nhập video trước khi chèn chữ Tiêu đề / Tên kênh.");
            return;
        }
        AddTextBannerOverlayAtPlayhead(TimelineCtrl.CurrentTime);
    }

    private void AddTextBannerOverlayAtPlayhead(double atTime)
    {
        if (_currentProject == null) return;
        double totalDur = Math.Max(1.0, GetEditedTotalDuration());
        _currentProject.EnsureOverlaysInitialized(totalDur);

        PushUndoSnapshot();
        ResetVideoViewport();
        _currentProject.OverlaysTrackVisible = true;
        int nextId = _currentProject.Overlays.Count == 0 ? 1 : _currentProject.Overlays.Max(o => o.Id) + 1;
        bool isFirstText = !_currentProject.Overlays.Any(o => o.Type == "Text");
        var (st, en) = ComputeDefaultNewOverlaySpan(atTime, fullVideoByDefault: isFirstText);

        var (canvasW, canvasH) = _currentProject.GetOutputCanvasDimensions();
        bool isPortrait = canvasH > canvasW;
        var item = new VideoOverlayItem
        {
            Id = nextId,
            Type = "Text",
            Label = $"Tiêu đề #{nextId}",
            TextContent = isFirstText ? "TIÊU ĐỀ VIDEO" : $"Tiêu đề #{nextId}",
            TextColorHex = "#F5D06B",
            TextFontFamily = "Segoe UI",
            TextFontSize = isPortrait ? 28.0 : 24.0,
            TextBold = true,
            BackgroundOpacity = 0.72,
            FillColorHex = "#101014",
            IsEnabled = true,
            Start = st,
            End = en,
            X = 0.12,
            Y = isPortrait ? 0.08 : 0.06,
            W = 0.76,
            H = isPortrait ? 0.09 : 0.11,
            Opacity = 1.0
        };

        _currentProject.Overlays.Add(item);
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: item.Id);
        SelectOverlayItem(item);
        OpenOrSyncPropertySubTab("Overlay", forceOpenStyleTab: true);
        TxtInspectorOvTextContent?.Focus();
        TxtInspectorOvTextContent?.SelectAll();
        TxtMiniStatus.Text = $"•  Đã chèn chữ Tiêu đề #{item.Id} — nhập nội dung ở bảng Thuộc tính bên phải hoặc kéo đặt tự do trên khung hình";
    }

    private void ToggleOverlaysTrackVisibility(bool visible)
    {
        if (_currentProject != null)
        {
            _currentProject.OverlaysTrackVisible = visible;
            SyncLegacyBlurFieldsFromOverlays();
            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: _selectedOverlay?.Id ?? -1);
        }
        SyncOverlayToolbarStates();
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        TxtMiniStatus.Text = visible
            ? "•  Đã hiện toàn bộ các lớp phủ trên Track 2"
            : "•  Đã tạm ẩn toàn bộ các lớp phủ trên Track 2";
    }

    private void EnsureManualOcrBlurOverlay()
    {
        if (_currentProject == null) return;
        double totalDur = Math.Max(1.0, GetEditedTotalDuration());
        _currentProject.EnsureOverlaysInitialized(totalDur);
        _currentProject.OverlaysTrackVisible = true;

        var existingBlur = _currentProject.Overlays.FirstOrDefault(o => o.Type == "Blur" && o.IsEnabled);
        if (existingBlur == null)
        {
            AddOrSelectBlurOverlayAtPlayhead(forceFullVideo: true);
        }
        else
        {
            SelectOverlayItem(existingBlur);
            if (TimelineCtrl.CurrentTime < existingBlur.Start || TimelineCtrl.CurrentTime > existingBlur.End)
                SeekVideoTo(existingBlur.Start);
        }
    }

    private void SyncLegacyBlurFieldsFromOverlays()
    {
        if (_currentProject == null) return;
        var primaryBlur = (_selectedOverlay?.Type == "Blur" ? _selectedOverlay : null)
            ?? _currentProject.Overlays.FirstOrDefault(o => o.Type == "Blur" && o.IsEnabled);

        if (primaryBlur != null && _currentProject.OverlaysTrackVisible)
        {
            _currentProject.BlurEnabled = true;
            _currentProject.BlurX = Math.Round(primaryBlur.X, 4);
            _currentProject.BlurY = Math.Round(primaryBlur.Y, 4);
            _currentProject.BlurW = Math.Round(primaryBlur.W, 4);
            _currentProject.BlurH = Math.Round(primaryBlur.H, 4);
        }
        else
        {
            _currentProject.BlurEnabled = false;
        }
    }

    private void SyncOverlayToolbarStates()
    {
        if (ToolMosaic == null || ToolRect == null || ToolImage == null) return;
        if (_currentProject == null || !_currentProject.OverlaysTrackVisible)
        {
            ToolMosaic.IsChecked = false;
            ToolRect.IsChecked = false;
            ToolImage.IsChecked = false;
            return;
        }

        ToolMosaic.IsChecked = _currentProject.Overlays.Any(o => o.IsEnabled && o.Type == "Blur");
        ToolRect.IsChecked = _currentProject.Overlays.Any(o => o.IsEnabled && o.Type == "SolidBox");
        ToolImage.IsChecked = _currentProject.Overlays.Any(o => o.IsEnabled && o.Type == "Image");
        if (ToolTitleBanner != null)
            ToolTitleBanner.IsChecked = _currentProject.Overlays.Any(o => o.IsEnabled && o.Type == "Text");
    }

    private void SelectOverlayItem(VideoOverlayItem? ov)
    {
        _selectedOverlay = ov;
        if (ov != null)
        {
            _selectedVideoClip = null;
            _syncingSelection = true;
            ListSegments.SelectedItem = null;
            _syncingSelection = false;
            TimelineCtrl.SelectOverlay(ov.Id);
            OpenOrSyncPropertySubTab("Overlay");
        }
        else
        {
            TimelineCtrl.SelectOverlay(-1);
        }
        SyncOverlayToolbarStates();
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
    }

    private (double Start, double End) ComputeDefaultNewOverlaySpan(double atTime, bool fullVideoByDefault)
    {
        double totalDur = Math.Max(1.0, GetEditedTotalDuration());
        if (fullVideoByDefault)
            return (0.0, Math.Round(totalDur, 3));

        double s = Math.Clamp(Math.Round(atTime, 3), 0.0, Math.Max(0.0, totalDur - 0.5));
        double e = Math.Round(Math.Min(totalDur, s + 5.0), 3);
        if (e - s < 0.5)
        {
            s = Math.Max(0.0, totalDur - Math.Min(3.0, totalDur));
            e = Math.Round(totalDur, 3);
        }
        return (s, e);
    }

    private void AddOrSelectBlurOverlayAtPlayhead(double? atTimeOverride = null, bool forceFullVideo = false)
    {
        if (_currentProject == null) return;
        double totalDur = Math.Max(1.0, GetEditedTotalDuration());
        _currentProject.EnsureOverlaysInitialized(totalDur);
        double curT = atTimeOverride ?? TimelineCtrl.CurrentTime;

        // Nếu chưa có khung làm mờ nào, tạo khung phủ toàn bộ video để 1 chạm là xóa được phụ đề gốc; nếu đã có thì thêm lớp mờ mới
        bool firstBlur = !_currentProject.Overlays.Any(o => o.Type == "Blur");
        if (!atTimeOverride.HasValue && !forceFullVideo && _selectedOverlay?.Type == "Blur")
        {
            // Nếu đang chọn sẵn 1 khung làm mờ mà bấm tiếp nút Mosaic trên thanh trái -> tạo thêm khung mờ thứ 2
        }
        else if (!atTimeOverride.HasValue && !forceFullVideo && !firstBlur)
        {
            var activeAtCur = _currentProject.Overlays.FirstOrDefault(o =>
                o.Type == "Blur" && o.IsEnabled && curT >= o.Start - 0.05 && curT <= o.End + 0.05);
            if (activeAtCur != null)
            {
                _currentProject.OverlaysTrackVisible = true;
                SelectOverlayItem(activeAtCur);
                TxtMiniStatus.Text = $"•  Đang chọn khung làm mờ #{activeAtCur.Id} (bấm thêm lần nữa hoặc chuột phải lên Track 2 để tạo nhiều khung mờ)";
                return;
            }
        }

        PushUndoSnapshot();
        ResetVideoViewport();
        _currentProject.OverlaysTrackVisible = true;
        int nextId = _currentProject.Overlays.Count == 0 ? 1 : _currentProject.Overlays.Max(o => o.Id) + 1;
        var (st, en) = ComputeDefaultNewOverlaySpan(curT, fullVideoByDefault: firstBlur || forceFullVideo);
        double offsetShift = ((nextId - 1) % 4) * 0.03;

        var item = new VideoOverlayItem
        {
            Id = nextId,
            Type = "Blur",
            Label = firstBlur ? "Làm mờ sub gốc" : $"Làm mờ #{nextId}",
            IsEnabled = true,
            Start = st,
            End = en,
            X = Math.Clamp(0.14 + offsetShift, 0.05, 0.40),
            Y = firstBlur ? 0.78 : Math.Clamp(0.66 - offsetShift, 0.10, 0.80),
            W = 0.72,
            H = 0.13,
            Opacity = 1.0,
            BlurStrength = 14
        };

        _currentProject.Overlays.Add(item);
        SyncLegacyBlurFieldsFromOverlays();
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: item.Id);
        SelectOverlayItem(item);
        TxtMiniStatus.Text = $"•  Đã thêm khung làm mờ #{item.Id} ({item.Start:0.00}s → {item.End:0.00}s) — kéo trực tiếp trên video hoặc chỉnh thời gian ở Track 2";
    }

    private void AddSolidBoxOverlayAtPlayhead(double atTime)
    {
        if (_currentProject == null) return;
        double totalDur = Math.Max(1.0, GetEditedTotalDuration());
        _currentProject.EnsureOverlaysInitialized(totalDur);

        PushUndoSnapshot();
        ResetVideoViewport();
        _currentProject.OverlaysTrackVisible = true;
        int nextId = _currentProject.Overlays.Count == 0 ? 1 : _currentProject.Overlays.Max(o => o.Id) + 1;
        bool isFirstBox = !_currentProject.Overlays.Any(o => o.Type == "SolidBox");
        var (st, en) = ComputeDefaultNewOverlaySpan(atTime, fullVideoByDefault: isFirstBox);
        double offsetShift = ((nextId - 1) % 4) * 0.03;

        var item = new VideoOverlayItem
        {
            Id = nextId,
            Type = "SolidBox",
            Label = $"Khối che #{nextId}",
            IsEnabled = true,
            Start = st,
            End = en,
            X = Math.Clamp(0.15 + offsetShift, 0.05, 0.45),
            Y = Math.Clamp(0.76 - offsetShift, 0.08, 0.82),
            W = 0.70,
            H = 0.13,
            Opacity = 0.94,
            FillColorHex = "#101014"
        };

        _currentProject.Overlays.Add(item);
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: item.Id);
        SelectOverlayItem(item);
        TxtMiniStatus.Text = $"•  Đã thêm khối màu che chữ #{item.Id} — chọn màu nhanh ở thanh dưới hoặc kéo thời gian trên Track 2";
    }

    private void PromptAndAddImageOverlay(double atTime, VideoOverlayItem? replaceExisting = null)
    {
        if (_currentProject == null) return;

        var dlg = new OpenFileDialog
        {
            Title = replaceExisting != null ? "Chọn ảnh / Logo thay thế" : "Chọn ảnh / Logo chèn lên video (.png trong suốt khuyên dùng)",
            Filter = "Tệp hình ảnh|*.png;*.jpg;*.jpeg;*.webp;*.bmp|Tất cả tệp|*.*"
        };

        if (dlg.ShowDialog(this) != true)
        {
            SyncOverlayToolbarStates();
            return;
        }

        InsertImageOverlayFromPath(dlg.FileName, atTime, replaceExisting);
    }

    private void InsertImageOverlayFromPath(string imageFilePath, double atTime, VideoOverlayItem? replaceExisting = null)
    {
        if (_currentProject == null) return;

        try
        {
            var overlaysDir = Path.Combine(_currentProject.WorkspaceDir, "overlays");
            Directory.CreateDirectory(overlaysDir);

            string ext = Path.GetExtension(imageFilePath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
            string safeBase = Path.GetFileNameWithoutExtension(imageFilePath);
            foreach (var ch in Path.GetInvalidFileNameChars())
                safeBase = safeBase.Replace(ch, '_');

            string destFileName = $"{safeBase}_{DateTime.Now:HHmmssfff}{ext}";
            string destFull = Path.Combine(overlaysDir, destFileName);
            File.Copy(imageFilePath, destFull, overwrite: true);

            var bmp = LoadFrozenBitmap(destFull);
            double nativeAspect = (bmp != null && bmp.PixelHeight > 0)
                ? (double)bmp.PixelWidth / bmp.PixelHeight
                : 1.0;

            string relPath = Path.Combine("overlays", destFileName);
            if (bmp != null)
                _overlayImageCache[destFull] = bmp;

            var (canvasW, canvasH) = _currentProject.GetOutputCanvasDimensions();
            double canvasAspect = (double)Math.Max(2, canvasW) / Math.Max(2, canvasH);

            PushUndoSnapshot();
            ResetVideoViewport();
            _currentProject.OverlaysTrackVisible = true;

            if (replaceExisting != null)
            {
                replaceExisting.ImagePath = relPath;
                replaceExisting.Label = Path.GetFileName(imageFilePath);
                replaceExisting.NativeAspect = nativeAspect;
                if (replaceExisting.LockAspect)
                {
                    double normRatio = nativeAspect / canvasAspect;
                    replaceExisting.H = Math.Clamp(replaceExisting.W / Math.Max(0.05, normRatio), 0.04, 0.90);
                    if (replaceExisting.Y + replaceExisting.H > 1.0)
                        replaceExisting.Y = Math.Max(0.0, 1.0 - replaceExisting.H);
                }
                _workspaceService.SaveProject(_currentProject);
                TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: replaceExisting.Id);
                SelectOverlayItem(replaceExisting);
                TxtMiniStatus.Text = $"•  Đã cập nhật ảnh cho lớp phủ #{replaceExisting.Id}: {replaceExisting.Label}";
                return;
            }

            double totalDur = Math.Max(1.0, GetEditedTotalDuration());
            _currentProject.EnsureOverlaysInitialized(totalDur);
            int nextId = _currentProject.Overlays.Count == 0 ? 1 : _currentProject.Overlays.Max(o => o.Id) + 1;

            double initW = canvasH > canvasW ? 0.24 : 0.16;
            double normImgRatio = nativeAspect / canvasAspect;
            double initH = Math.Clamp(initW / Math.Max(0.08, normImgRatio), 0.05, 0.55);
            initW = Math.Clamp(initH * normImgRatio, 0.05, 0.70);

            var item = new VideoOverlayItem
            {
                Id = nextId,
                Type = "Image",
                Label = Path.GetFileName(imageFilePath),
                IsEnabled = true,
                Start = 0.0,
                End = Math.Round(totalDur, 3),
                X = Math.Clamp(0.96 - initW, 0.04, 0.92),
                Y = 0.05,
                W = Math.Round(initW, 4),
                H = Math.Round(initH, 4),
                Opacity = 1.0,
                ImagePath = relPath,
                LockAspect = true,
                NativeAspect = nativeAspect
            };

            _currentProject.Overlays.Add(item);
            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: item.Id);
            SelectOverlayItem(item);
            TxtMiniStatus.Text = $"•  Đã chèn ảnh / Logo '{item.Label}' — kéo góc để thu phóng hoặc kéo Track 2 để chỉnh thời lượng xuất hiện";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể nạp tệp hình ảnh:\n{ex.Message}", "Lỗi chèn ảnh", MessageBoxButton.OK, MessageBoxImage.Error);
            SyncOverlayToolbarStates();
        }
    }

    private void RefreshVideoSpecsHeader()
    {
        if (_currentProject == null || TxtVideoSpecsHeader == null) return;
        bool hasCrop = _currentProject.Crop?.HasEffectiveCrop == true;
        bool hasCanvas = _currentProject.Canvas?.HasEffectiveCanvas == true;
        TxtVideoSpecsHeader.Text =
            $"{_currentProject.VideoWidth}×{_currentProject.VideoHeight} · {_currentProject.VideoFps:0.##} fps";

        if (BtnActiveCropBadge != null && TxtActiveCropBadge != null)
        {
            if (hasCrop)
            {
                var (cw, ch) = _currentProject.GetEffectiveVideoDimensions();
                string preset = _currentProject.Crop!.AspectPreset;
                string ratioLabel = string.Equals(preset, "Free", StringComparison.OrdinalIgnoreCase)
                    ? "Tự do"
                    : preset;
                TxtActiveCropBadge.Text = $"{ratioLabel} · {cw}×{ch}";
                BtnActiveCropBadge.Visibility = Visibility.Visible;
            }
            else
            {
                BtnActiveCropBadge.Visibility = Visibility.Collapsed;
            }
        }

        if (BtnActiveCanvasBadge != null && TxtActiveCanvasBadge != null && TxtCanvasBlurFillBtn != null)
        {
            if (hasCanvas && _currentProject.Canvas != null)
            {
                string rTag = _currentProject.Canvas.HasCustomRatio
                    ? _currentProject.Canvas.AspectRatio
                    : $"{_currentProject.Canvas.ForegroundScale * 100:0}%";
                string fillLabel = _currentProject.Canvas.IsBlurFillEnabled ? $"{rTag} Mờ" : rTag;
                TxtActiveCanvasBadge.Text = fillLabel;
                BtnActiveCanvasBadge.Visibility = Visibility.Visible;

                TxtCanvasBlurFillBtn.Text = fillLabel;
                TxtCanvasBlurFillBtn.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"));
                BtnCanvasBlurFill.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#594820"));
            }
            else
            {
                BtnActiveCanvasBadge.Visibility = Visibility.Collapsed;
                TxtCanvasBlurFillBtn.Text = "Gốc";
                TxtCanvasBlurFillBtn.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C4C4CC"));
                BtnCanvasBlurFill.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#282833"));
            }
        }

        bool hasColor = _currentProject.ColorGrade?.HasEffectiveColorGrade == true;
        if (ToolColor != null)
            ToolColor.IsChecked = hasColor;

        if (BtnActiveColorBadge != null && TxtActiveColorBadge != null)
        {
            if (hasColor && _currentProject.ColorGrade != null)
            {
                TxtActiveColorBadge.Text = $"Màu: {_currentProject.ColorGrade.GetDisplayLabel()}";
                BtnActiveColorBadge.Visibility = Visibility.Visible;
            }
            else
            {
                BtnActiveColorBadge.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ToolColor_Click(object sender, RoutedEventArgs e)
    {
        OpenOrSyncPropertySubTab("Color", forceOpenStyleTab: true);
        ToolColor.IsChecked = _currentProject?.ColorGrade?.HasEffectiveColorGrade == true;
        TxtMiniStatus.Text = "•  Bảng Chỉnh màu & Ánh sáng: chọn 1 bộ lọc mẫu hoặc kéo thanh trượt để xem màu thay đổi trực tiếp";
    }

    private void ToolCrop_Click(object sender, RoutedEventArgs e) => OpenCropDialog();

    private void OpenCropDialog()
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            ToolCrop.IsChecked = false;
            MessageBox.Show("Hãy nhập video trước khi cắt khung hình (Crop).");
            return;
        }

        PauseVideo();
        StopAudioPreview();

        var clip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
        double sourceSec = clip != null
            ? Math.Clamp(
                clip.SourceStart + Math.Max(0, TimelineCtrl.CurrentTime - clip.TimelineStart) * Math.Max(0.25, clip.Speed),
                clip.SourceStart,
                clip.SourceEnd)
            : Math.Clamp(TimelineCtrl.CurrentTime, 0, Math.Max(0, _currentProject.VideoDuration));

        var dlg = new CropVideoWindow(_currentProject, _config.FfmpegPath, sourceSec)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true)
        {
            PushUndoSnapshot();
            _currentProject.Crop = dlg.ResultCrop;
            _workspaceService.SaveProject(_currentProject);

            if (_compareOriginal)
            {
                _compareOriginal = false;
                BtnCompareOrig.IsChecked = false;
            }

            ResetVideoViewport();
            SyncCropVisualFromProject();
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);

            if (_currentProject.Crop.HasEffectiveCrop)
            {
                var (cw, ch) = _currentProject.GetEffectiveVideoDimensions();
                string ratioLabel = string.Equals(_currentProject.Crop.AspectPreset, "Free", StringComparison.OrdinalIgnoreCase)
                    ? "Tự do"
                    : _currentProject.Crop.AspectPreset;
                TxtMiniStatus.Text = $"•  Đã cắt khung hình {cw}×{ch} ({ratioLabel}) — hiển thị trực tiếp trên màn hình xem trước";
            }
            else
            {
                TxtMiniStatus.Text = "•  Đã khôi phục toàn bộ khung hình gốc (100%)";
            }
        }
        else
        {
            ToolCrop.IsChecked = _currentProject.Crop?.HasEffectiveCrop == true;
        }
    }

    private void ApplyLiveCropToFlyleaf(VideoClipItem? activeClip = null)
    {
        if (_flyleafConfig == null) return;

        if (_compareOriginal ||
            !_hasVideoLoaded ||
            _currentProject == null ||
            _currentProject.VideoWidth <= 32 ||
            _currentProject.VideoHeight <= 32 ||
            _currentProject.Crop == null ||
            !_currentProject.Crop.HasEffectiveCrop)
        {
            if (_lastAppliedFlyleafCrop != CropRect.Empty || _flyleafConfig.Video.Crop != CropRect.Empty)
            {
                _lastAppliedFlyleafCrop = CropRect.Empty;
                try { _flyleafConfig.Video.Crop = CropRect.Empty; } catch { }
            }
            return;
        }

        int srcW = _currentProject.VideoWidth;
        int srcH = _currentProject.VideoHeight;
        var c = _currentProject.Crop;

        int cx = Math.Clamp((int)Math.Round(c.X * srcW), 0, Math.Max(0, srcW - 32));
        int cy = Math.Clamp((int)Math.Round(c.Y * srcH), 0, Math.Max(0, srcH - 32));
        int cw = Math.Clamp((int)Math.Round(c.Width * srcW), 32, srcW - cx);
        int ch = Math.Clamp((int)Math.Round(c.Height * srcH), 32, srcH - cy);
        cw = Math.Max(2, (cw / 2) * 2);
        ch = Math.Max(2, (ch / 2) * 2);
        cx = Math.Max(0, (cx / 2) * 2);
        cy = Math.Max(0, (cy / 2) * 2);

        uint top = (uint)Math.Max(0, cy);
        uint left = (uint)Math.Max(0, cx);
        uint right = (uint)Math.Max(0, srcW - (cx + cw));
        uint bottom = (uint)Math.Max(0, srcH - (cy + ch));

        activeClip ??= FindClipAtTimeline(TimelineCtrl.CurrentTime);
        bool isFlippedH = !_compareOriginal && activeClip?.IsFlippedH == true;
        // Flyleaf lật ngang ma trận đỉnh sau khi lấy mẫu UV CropRect -> đảo biên Trái/Phải khi clip đang bật HFlip
        var targetRect = isFlippedH
            ? new CropRect(top, right, bottom, left)
            : new CropRect(top, left, bottom, right);

        if (_lastAppliedFlyleafCrop != targetRect || _flyleafConfig.Video.Crop != targetRect)
        {
            _lastAppliedFlyleafCrop = targetRect;
            try { _flyleafConfig.Video.Crop = targetRect; } catch { }
        }
    }

    private void SyncCropVisualFromProject()
    {
        bool hasCrop = _currentProject?.Crop?.HasEffectiveCrop == true;
        if (ToolCrop != null)
            ToolCrop.IsChecked = hasCrop;

        ApplyLiveCropToFlyleaf();
        SyncCanvasBlurFillLayout();
        ApplyLiveColorGradeToFlyleaf();
        SyncColorGradeSlidersFromProject();
        RefreshVideoSpecsHeader();
        SyncOverlayToolbarStates();

        var vp = GetRenderedVideoViewport();
        if (LiveSubText != null && vp.Width > 80)
            LiveSubText.MaxWidth = Math.Clamp(vp.Width - 28, 160, 620);

        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
    }

    /// <summary>
    /// Tính vùng hình chữ nhật thực tế của khung hình đầu ra bên trong sân khấu.
    /// Khi bật Nền mờ lấp đầy (Canvas), VideoHost co giãn vừa khít tỉ lệ Canvas đầu ra nên toàn bộ vùng Canvas là [0..stageW, 0..stageH].
    /// </summary>
    private Rect GetRenderedVideoViewport()
    {
        double outerW = Math.Max(0, VideoStageBorder.ActualWidth - 2);
        double outerH = Math.Max(0, VideoStageBorder.ActualHeight - 2);

        bool hasCanvas = !_compareOriginal && _hasVideoLoaded && _currentProject?.Canvas?.HasEffectiveCanvas == true;
        if (hasCanvas && _currentProject != null && outerW >= 40 && outerH >= 40)
        {
            var (outW, outH) = _currentProject.GetOutputCanvasDimensions();
            double cScale = Math.Min(outerW / Math.Max(2, outW), outerH / Math.Max(2, outH));
            double cW = Math.Max(60, Math.Round(outW * cScale));
            double cH = Math.Max(60, Math.Round(outH * cScale));
            return new Rect(0, 0, cW, cH);
        }

        double stageW = VideoOverlayCanvas.ActualWidth > 10
            ? VideoOverlayCanvas.ActualWidth
            : outerW;
        double stageH = VideoOverlayCanvas.ActualHeight > 10
            ? VideoOverlayCanvas.ActualHeight
            : outerH;

        if (_currentProject == null ||
            _currentProject.VideoWidth <= 0 ||
            _currentProject.VideoHeight <= 0 ||
            stageW < 40 ||
            stageH < 40)
        {
            return new Rect(0, 0, stageW, stageH);
        }

        var (effW, effH) = (!_compareOriginal && _currentProject.Crop?.HasEffectiveCrop == true)
            ? _currentProject.GetEffectiveVideoDimensions()
            : (_currentProject.VideoWidth, _currentProject.VideoHeight);

        double scale = Math.Min(stageW / Math.Max(2, effW), stageH / Math.Max(2, effH));
        double renderW = Math.Max(40, effW * scale);
        double renderH = Math.Max(24, effH * scale);
        double offsetX = Math.Max(0, (stageW - renderW) / 2.0);
        double offsetY = Math.Max(0, (stageH - renderH) / 2.0);
        return new Rect(offsetX, offsetY, renderW, renderH);
    }

    // =========================================================================
    // NỀN MỜ LẤP ĐẦY KHUNG HÌNH (CAPCUT CANVAS BLUR FILL)
    // =========================================================================
    private void SyncCanvasBlurFillLayout()
    {
        if (VideoHost == null || CanvasBlurFillHost == null) return;

        double outerW = Math.Max(0, VideoStageBorder.ActualWidth - 2);
        double outerH = Math.Max(0, VideoStageBorder.ActualHeight - 2);
        bool hasCanvas = !_compareOriginal && _hasVideoLoaded && _currentProject?.Canvas?.HasEffectiveCanvas == true;

        if (!hasCanvas || _currentProject == null || outerW < 40 || outerH < 40)
        {
            VideoHost.Width = double.NaN;
            VideoHost.Height = double.NaN;
            VideoHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            VideoHost.VerticalAlignment = VerticalAlignment.Stretch;
            CanvasBlurFillHost.Visibility = Visibility.Collapsed;
            ApplyEffectiveFlyleafZoom();
            return;
        }

        var (outW, outH) = _currentProject.GetOutputCanvasDimensions();
        double scale = Math.Min(outerW / Math.Max(2, outW), outerH / Math.Max(2, outH));
        double canvasW = Math.Max(60, Math.Round(outW * scale));
        double canvasH = Math.Max(60, Math.Round(outH * scale));

        VideoHost.Width = canvasW;
        VideoHost.Height = canvasH;
        VideoHost.HorizontalAlignment = HorizontalAlignment.Center;
        VideoHost.VerticalAlignment = VerticalAlignment.Center;

        ApplyEffectiveFlyleafZoom();

        var canvasCfg = _currentProject.Canvas!;
        if (!canvasCfg.IsBlurFillEnabled)
        {
            CanvasBlurFillHost.Visibility = Visibility.Collapsed;
            return;
        }

        var (fnx, fny, fnw, fnh) = _currentProject.GetForegroundRectInCanvas();
        var fullRect = new Rect(0, 0, canvasW, canvasH);
        var fgRect = new Rect(
            fnx * canvasW,
            fny * canvasH,
            Math.Max(8, fnw * canvasW),
            Math.Max(8, fnh * canvasH));

        CanvasBlurFillHost.Width = canvasW;
        CanvasBlurFillHost.Height = canvasH;
        CanvasBlurFillClipGrid.Clip = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(fullRect),
            new RectangleGeometry(fgRect));

        CanvasBlurFillEffect.Radius = Math.Clamp(canvasCfg.BlurStrength * 1.15, 8, 68);
        CanvasBlurDimVeil.Opacity = Math.Clamp(canvasCfg.BackgroundDim, 0.0, 0.65);

        double borderX = Math.Max(0, fgRect.X);
        double borderY = Math.Max(0, fgRect.Y);
        double borderW = Math.Max(0, Math.Min(canvasW, fgRect.Right) - borderX);
        double borderH = Math.Max(0, Math.Min(canvasH, fgRect.Bottom) - borderY);
        CanvasForegroundFrameBorder.Margin = new Thickness(borderX, borderY, 0, 0);
        CanvasForegroundFrameBorder.Width = borderW;
        CanvasForegroundFrameBorder.Height = borderH;
        CanvasForegroundFrameBorder.Visibility = (borderW < canvasW - 1.5 || borderH < canvasH - 1.5)
            ? Visibility.Visible
            : Visibility.Collapsed;

        CanvasBlurFillHost.Visibility = Visibility.Visible;
        UpdateCanvasBlurFillFrame(forceRefresh: true);
    }

    private void UpdateCanvasBlurFillFrame(double? sourceSecOverride = null, bool forceRefresh = false)
    {
        if (_currentProject == null ||
            _compareOriginal ||
            _currentProject.Canvas == null ||
            !_currentProject.Canvas.HasEffectiveCanvas ||
            !_currentProject.Canvas.IsBlurFillEnabled)
        {
            return;
        }

        var thumbs = TimelineCtrl.CachedFilmstripThumbs;
        if (thumbs.Count > 0)
        {
            double srcSec;
            if (sourceSecOverride.HasValue)
            {
                srcSec = sourceSecOverride.Value;
            }
            else
            {
                var clip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
                srcSec = clip != null
                    ? clip.SourceStart + Math.Max(0, TimelineCtrl.CurrentTime - clip.TimelineStart) * Math.Max(0.25, clip.Speed)
                    : TimelineCtrl.CurrentTime;
            }

            double ratio = Math.Clamp(srcSec / Math.Max(0.1, _currentProject.VideoDuration), 0.0, 0.9999);
            int idx = Math.Clamp((int)Math.Floor(ratio * thumbs.Count), 0, thumbs.Count - 1);
            if (!forceRefresh && idx == _lastBlurFillThumbIndex && CanvasBlurFillImage.Source != null)
                return;

            _lastBlurFillThumbIndex = idx;
            CanvasBlurFillImage.Source = CropThumbIfNeeded(thumbs[idx]);
            return;
        }

        if (_fallbackStageThumb != null)
        {
            if (forceRefresh || CanvasBlurFillImage.Source == null)
                CanvasBlurFillImage.Source = CropThumbIfNeeded(_fallbackStageThumb);
            return;
        }

        if (!_extractingFallbackThumb && File.Exists(_currentProject.SourceVideo))
        {
            _extractingFallbackThumb = true;
            string videoPath = _currentProject.SourceVideo;
            string ffExe = FfmpegService.ResolveExecutablePath(_config.FfmpegPath, "ffmpeg");
            _ = Task.Run(() =>
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = ffExe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    foreach (var a in new[] { "-nostdin", "-ss", "0.2", "-i", videoPath, "-frames:v", "1", "-vf", "scale=240:-2", "-q:v", "5", "-f", "image2pipe", "-vcodec", "mjpeg", "-" })
                        psi.ArgumentList.Add(a);
                    using var p = Process.Start(psi);
                    if (p == null) return;
                    _ = p.StandardError.ReadToEndAsync();
                    using var ms = new MemoryStream();
                    p.StandardOutput.BaseStream.CopyTo(ms);
                    p.WaitForExit(3000);
                    if (ms.Length < 100) return;
                    ms.Position = 0;
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    Dispatcher.BeginInvoke(() =>
                    {
                        _fallbackStageThumb = bmp;
                        UpdateCanvasBlurFillFrame(forceRefresh: true);
                    });
                }
                catch { }
                finally { _extractingFallbackThumb = false; }
            });
        }
    }

    private BitmapSource CropThumbIfNeeded(BitmapSource src)
    {
        BitmapSource result = src;
        if (_currentProject?.Crop?.HasEffectiveCrop == true)
        {
            try
            {
                var c = _currentProject.Crop;
                int x = Math.Clamp((int)Math.Round(c.X * src.PixelWidth), 0, Math.Max(0, src.PixelWidth - 8));
                int y = Math.Clamp((int)Math.Round(c.Y * src.PixelHeight), 0, Math.Max(0, src.PixelHeight - 8));
                int w = Math.Clamp((int)Math.Round(c.Width * src.PixelWidth), 8, src.PixelWidth - x);
                int h = Math.Clamp((int)Math.Round(c.Height * src.PixelHeight), 8, src.PixelHeight - y);
                var cropped = new CroppedBitmap(src, new Int32Rect(x, y, w, h));
                cropped.Freeze();
                result = cropped;
            }
            catch
            {
                result = src;
            }
        }

        // Khi bật bộ lọc Đen trắng (Saturation gần 0), đồng bộ luôn nền mờ xung quanh sang Đen trắng
        if (!_compareOriginal && _currentProject?.ColorGrade != null && _currentProject.ColorGrade.Saturation <= 0.08)
        {
            try
            {
                var gray = new FormatConvertedBitmap(result, PixelFormats.Gray8, null, 0);
                gray.Freeze();
                return gray;
            }
            catch { }
        }

        return result;
    }

    private void BtnCanvasBlurFill_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            MessageBox.Show("Hãy nhập video trước khi thiết lập nền mờ lấp đầy khung hình.");
            return;
        }

        _currentProject.Canvas ??= new VideoCanvasConfig();
        SyncCanvasPopupControls();
        _canvasPopupPushedUndo = false;
        PopupCanvasBlurFill.IsOpen = !PopupCanvasBlurFill.IsOpen;
    }

    private void SyncCanvasPopupControls()
    {
        if (_currentProject == null) return;
        var cfg = _currentProject.Canvas ??= new VideoCanvasConfig();

        _syncingCanvasPopup = true;
        ChkCanvasBlurEnabled.IsChecked = cfg.IsBlurFillEnabled;
        SliderCanvasBlurStrength.Value = Math.Clamp(cfg.BlurStrength, 8, 55);
        SliderCanvasFgScale.Value = Math.Clamp(cfg.ForegroundScale, 0.65, 1.05);
        SliderCanvasBgDim.Value = Math.Clamp(cfg.BackgroundDim, 0.0, 0.50);

        TxtCanvasBlurStrengthVal.Text = $"{cfg.BlurStrength}";
        TxtCanvasFgScaleVal.Text = $"{cfg.ForegroundScale * 100:0}%";
        TxtCanvasBgDimVal.Text = $"{cfg.BackgroundDim * 100:0}%";

        string activeRatio = string.IsNullOrWhiteSpace(cfg.AspectRatio) ? "Original" : cfg.AspectRatio;
        foreach (var btn in new[] { BtnCanvasOrig, BtnCanvas9x16, BtnCanvas16x9, BtnCanvas1x1, BtnCanvas4x3, BtnCanvas3x4 })
        {
            if (btn == null) continue;
            bool sel = string.Equals(btn.Tag?.ToString(), activeRatio, StringComparison.OrdinalIgnoreCase);
            btn.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#1A2E38" : "#202026"));
            btn.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#67E8F9" : "#2E2E37"));
            btn.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#67E8F9" : "#E4E4E7"));
        }
        _syncingCanvasPopup = false;
    }

    private void ApplyCanvasConfigChange(string statusMsg)
    {
        if (_currentProject == null) return;
        if (_compareOriginal)
        {
            _compareOriginal = false;
            BtnCompareOrig.IsChecked = false;
        }
        _workspaceService.SaveProject(_currentProject);
        SyncCanvasPopupControls();
        SyncCropVisualFromProject();
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        if (!string.IsNullOrWhiteSpace(statusMsg))
            TxtMiniStatus.Text = statusMsg;
    }

    private void BtnCanvasQuickPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || (sender as FrameworkElement)?.Tag is not string tag) return;
        PushUndoSnapshot();
        var cfg = _currentProject.Canvas ??= new VideoCanvasConfig();

        switch (tag)
        {
            case "Preset_9:16":
                cfg.AspectRatio = "9:16";
                cfg.IsBlurFillEnabled = true;
                cfg.ForegroundScale = 1.0;
                break;
            case "Preset_16:9":
                cfg.AspectRatio = "16:9";
                cfg.IsBlurFillEnabled = true;
                cfg.ForegroundScale = 1.0;
                break;
            case "Preset_1:1":
                cfg.AspectRatio = "1:1";
                cfg.IsBlurFillEnabled = true;
                cfg.ForegroundScale = 1.0;
                break;
            case "Preset_Border88":
                cfg.AspectRatio = "Original";
                cfg.IsBlurFillEnabled = true;
                cfg.ForegroundScale = 0.88;
                break;
        }

        var (outW, outH) = _currentProject.GetOutputCanvasDimensions();
        ApplyCanvasConfigChange($"•  Đã bật Nền mờ lấp đầy khung hình ({outW}×{outH})");
    }

    private void BtnCanvasRatio_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || (sender as FrameworkElement)?.Tag is not string ratio) return;
        PushUndoSnapshot();
        var cfg = _currentProject.Canvas ??= new VideoCanvasConfig();
        cfg.AspectRatio = ratio;

        if (!string.Equals(ratio, "Original", StringComparison.OrdinalIgnoreCase))
        {
            // Giống CapCut: khi chọn sang tỉ lệ mới để chuyển ngang <-> dọc, tự bật sẵn nền mờ lấp đầy
            cfg.IsBlurFillEnabled = true;
            if (cfg.ForegroundScale < 0.99)
                cfg.ForegroundScale = 1.0;
        }
        else if (cfg.ForegroundScale >= 0.995)
        {
            cfg.IsBlurFillEnabled = false;
        }

        var (outW, outH) = _currentProject.GetOutputCanvasDimensions();
        string msg = cfg.HasEffectiveCanvas
            ? $"•  Đã đổi khung hình sang {ratio} ({outW}×{outH}) kèm nền mờ lấp đầy"
            : "•  Đã đưa khung hình về tỉ lệ gốc";
        ApplyCanvasConfigChange(msg);
    }

    private void ChkCanvasBlurEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingCanvasPopup || !IsLoaded || _currentProject == null) return;
        PushUndoSnapshot();
        var cfg = _currentProject.Canvas ??= new VideoCanvasConfig();
        cfg.IsBlurFillEnabled = ChkCanvasBlurEnabled.IsChecked == true;

        // Nếu đang ở tỉ lệ Gốc và 100% mà người dùng bật Nền mờ -> tự thu khung chính về 88% để tạo viền mờ 4 cạnh thấy ngay
        if (cfg.IsBlurFillEnabled && !cfg.HasCustomRatio && cfg.ForegroundScale >= 0.995)
            cfg.ForegroundScale = 0.88;
        else if (!cfg.IsBlurFillEnabled && !cfg.HasCustomRatio)
            cfg.ForegroundScale = 1.0;

        ApplyCanvasConfigChange(cfg.IsBlurFillEnabled
            ? "•  Đã bật làm mờ vùng xung quanh để lấp đầy khung hình"
            : "•  Đã tắt nền mờ xung quanh");
    }

    private void SliderCanvasParam_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingCanvasPopup || !IsLoaded || _currentProject == null) return;
        if (!_canvasPopupPushedUndo)
        {
            PushUndoSnapshot();
            _canvasPopupPushedUndo = true;
        }

        var cfg = _currentProject.Canvas ??= new VideoCanvasConfig();
        cfg.BlurStrength = (int)Math.Round(SliderCanvasBlurStrength.Value);
        cfg.ForegroundScale = Math.Round(SliderCanvasFgScale.Value, 2);
        cfg.BackgroundDim = Math.Round(SliderCanvasBgDim.Value, 2);

        if (cfg.ForegroundScale < 0.995 && !cfg.IsBlurFillEnabled)
            cfg.IsBlurFillEnabled = true;

        ApplyCanvasConfigChange(string.Empty);
    }

    private void BtnResetCanvasBlur_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        PushUndoSnapshot();
        _currentProject.Canvas = new VideoCanvasConfig();
        ApplyCanvasConfigChange("•  Đã tắt Nền mờ lấp đầy và khôi phục khung hình gốc");
    }

    // =========================================================================
    // ĐA LỚP PHỦ TRÊN SÂN KHẤU VIDEO (MOSAIC BLUR, KHỐI MÀU CHE CHỮ, ẢNH / LOGO)
    // =========================================================================
    private void ClearStageOverlayVisuals()
    {
        _stageOverlayVisuals.Clear();
        VideoOverlayCanvas?.Children.Clear();
        _stageOvDragKind = StageOverlayDragKind.None;
        _stageDragOverlay = null;
    }

    private static BitmapImage? LoadFrozenBitmap(string fullPath)
    {
        if (!File.Exists(fullPath)) return null;
        using var fs = File.OpenRead(fullPath);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = fs;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private BitmapSource? GetOrLoadOverlayBitmap(VideoOverlayItem ov)
    {
        if (_currentProject == null || string.IsNullOrWhiteSpace(ov.ImagePath)) return null;
        string full = Path.IsPathRooted(ov.ImagePath)
            ? ov.ImagePath
            : Path.Combine(_currentProject.WorkspaceDir, ov.ImagePath);

        if (_overlayImageCache.TryGetValue(full, out var cached))
            return cached;

        try
        {
            var bmp = LoadFrozenBitmap(full);
            if (bmp != null)
            {
                _overlayImageCache[full] = bmp;
                return bmp;
            }
        }
        catch { }
        return null;
    }

    private static Brush CreateSolidOverlayBrush(string hex, double opacity)
    {
        Color c;
        try { c = (Color)ColorConverter.ConvertFromString(hex); }
        catch { c = Color.FromRgb(16, 16, 20); }
        byte a = (byte)Math.Clamp(Math.Round(opacity * 255.0), 15, 255);
        return new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
    }

    private static DrawingBrush CreateMosaicPreviewBrush(double opacity)
    {
        byte a1 = (byte)Math.Clamp(Math.Round(95 * opacity), 25, 160);
        byte a2 = (byte)Math.Clamp(Math.Round(55 * opacity), 15, 120);
        var dg = new DrawingGroup();
        dg.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromArgb(a2, 234, 88, 12)),
            null,
            new RectangleGeometry(new Rect(0, 0, 16, 16))));
        var checker = new GeometryGroup();
        checker.Children.Add(new RectangleGeometry(new Rect(0, 0, 8, 8)));
        checker.Children.Add(new RectangleGeometry(new Rect(8, 8, 8, 8)));
        dg.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromArgb(a1, 255, 237, 213)),
            null,
            checker));

        return new DrawingBrush(dg)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 14, 14),
            ViewportUnits = BrushMappingMode.Absolute
        };
    }

    private OverlayStageVisual CreateStageVisualForOverlay(VideoOverlayItem ov)
    {
        var contentBox = new Border
        {
            CornerRadius = new CornerRadius(ov.Type == "Image" ? 0 : (ov.Type == "Text" ? 6 : 3)),
            Padding = new Thickness(ov.Type == "Text" ? 8 : 0, ov.Type == "Text" ? 4 : 0, ov.Type == "Text" ? 8 : 0, ov.Type == "Text" ? 4 : 0),
            IsHitTestVisible = false
        };
        var bannerTextView = new TextBlock
        {
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 4, ShadowDepth = 1.2, Opacity = 0.9 }
        };
        contentBox.Child = bannerTextView;

        var imgView = new Image
        {
            Stretch = Stretch.Fill,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(imgView, BitmapScalingMode.HighQuality);

        var chromeFrame = new Border
        {
            BorderThickness = new Thickness(1.8),
            CornerRadius = new CornerRadius(3),
            IsHitTestVisible = false
        };

        var tagText = new TextBlock
        {
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White
        };
        var tagPill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(210, 16, 16, 22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, 229, 184, 75)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4, 4, 0, 0),
            IsHitTestVisible = false,
            Child = tagText
        };

        var chromeGrid = new Grid { ClipToBounds = false };
        chromeGrid.Children.Add(chromeFrame);
        chromeGrid.Children.Add(tagPill);

        Border MakeCornerHandle(HorizontalAlignment ha, VerticalAlignment va, Cursor cur, StageOverlayDragKind kind)
        {
            var h = new Border
            {
                Width = 12,
                Height = 12,
                HorizontalAlignment = ha,
                VerticalAlignment = va,
                Margin = new Thickness(
                    ha == HorizontalAlignment.Left ? -5 : 0,
                    va == VerticalAlignment.Top ? -5 : 0,
                    ha == HorizontalAlignment.Right ? -5 : 0,
                    va == VerticalAlignment.Bottom ? -5 : 0),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(20, 20, 26)),
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(2.5),
                Cursor = cur
            };
            h.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                BeginStageOverlayDrag(ov, kind, h, e);
            };
            h.MouseMove += (s, e) =>
            {
                if (_stageOvDragKind != StageOverlayDragKind.None && _stageDragOverlay?.Id == ov.Id)
                {
                    e.Handled = true;
                    UpdateStageOverlayDrag(e);
                }
            };
            h.MouseLeftButtonUp += (s, e) =>
            {
                if (_stageOvDragKind != StageOverlayDragKind.None)
                {
                    e.Handled = true;
                    EndStageOverlayDrag(h);
                }
            };
            return h;
        }

        chromeGrid.Children.Add(MakeCornerHandle(HorizontalAlignment.Left, VerticalAlignment.Top, Cursors.SizeNWSE, StageOverlayDragKind.NW));
        chromeGrid.Children.Add(MakeCornerHandle(HorizontalAlignment.Right, VerticalAlignment.Top, Cursors.SizeNESW, StageOverlayDragKind.NE));
        chromeGrid.Children.Add(MakeCornerHandle(HorizontalAlignment.Left, VerticalAlignment.Bottom, Cursors.SizeNESW, StageOverlayDragKind.SW));
        chromeGrid.Children.Add(MakeCornerHandle(HorizontalAlignment.Right, VerticalAlignment.Bottom, Cursors.SizeNWSE, StageOverlayDragKind.SE));

        var innerGrid = new Grid { ClipToBounds = false };
        innerGrid.Children.Add(contentBox);
        innerGrid.Children.Add(imgView);
        innerGrid.Children.Add(chromeGrid);

        var root = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(3, 255, 255, 255)),
            Cursor = Cursors.SizeAll,
            Child = innerGrid
        };

        root.MouseLeftButtonDown += (s, e) =>
        {
            e.Handled = true;
            SelectOverlayItem(ov);
            BeginStageOverlayDrag(ov, StageOverlayDragKind.Move, root, e);
        };
        root.MouseMove += (s, e) =>
        {
            if (_stageOvDragKind != StageOverlayDragKind.None && _stageDragOverlay?.Id == ov.Id)
            {
                e.Handled = true;
                UpdateStageOverlayDrag(e);
            }
        };
        root.MouseLeftButtonUp += (s, e) =>
        {
            if (_stageOvDragKind != StageOverlayDragKind.None)
            {
                e.Handled = true;
                EndStageOverlayDrag(root);
            }
        };

        return new OverlayStageVisual
        {
            Root = root,
            ContentBox = contentBox,
            ImageView = imgView,
            BannerTextView = bannerTextView,
            ChromeGrid = chromeGrid,
            ChromeFrame = chromeFrame,
            TagText = tagText
        };
    }

    private void BeginStageOverlayDrag(VideoOverlayItem ov, StageOverlayDragKind kind, UIElement captureTarget, MouseButtonEventArgs e)
    {
        _stageOvDragKind = kind;
        _stageDragOverlay = ov;
        _stageDragStartMouse = e.GetPosition(VideoOverlayCanvas);
        _stageDragStartSnap = ov.Clone();
        _stageDragPushedUndo = false;
        captureTarget.CaptureMouse();
    }

    private void UpdateStageOverlayDrag(MouseEventArgs e)
    {
        if (_stageOvDragKind == StageOverlayDragKind.None ||
            _stageDragOverlay == null ||
            _stageDragStartSnap == null ||
            _currentProject == null)
        {
            return;
        }

        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 24) return;

        var cur = e.GetPosition(VideoOverlayCanvas);
        double dxPx = cur.X - _stageDragStartMouse.X;
        double dyPx = cur.Y - _stageDragStartMouse.Y;
        if (!_stageDragPushedUndo && (Math.Abs(dxPx) > 2.0 || Math.Abs(dyPx) > 2.0))
        {
            PushUndoSnapshot();
            _stageDragPushedUndo = true;
        }
        if (!_stageDragPushedUndo) return;

        double dnx = dxPx / vp.Width;
        double dny = dyPx / vp.Height;
        var s = _stageDragStartSnap;
        var ov = _stageDragOverlay;

        if (_stageOvDragKind == StageOverlayDragKind.Move)
        {
            ov.X = Math.Round(Math.Clamp(s.X + dnx, 0.0, Math.Max(0.0, 1.0 - s.W)), 4);
            ov.Y = Math.Round(Math.Clamp(s.Y + dny, 0.0, Math.Max(0.0, 1.0 - s.H)), 4);
        }
        else
        {
            bool anchorRight = _stageOvDragKind is StageOverlayDragKind.NW or StageOverlayDragKind.SW;
            bool anchorBottom = _stageOvDragKind is StageOverlayDragKind.NW or StageOverlayDragKind.NE;

            double minW = Math.Min(0.25, 28.0 / vp.Width);
            double minH = Math.Min(0.25, 20.0 / vp.Height);
            double anchorX = anchorRight ? (s.X + s.W) : s.X;
            double anchorY = anchorBottom ? (s.Y + s.H) : s.Y;
            double maxW = Math.Max(minW, anchorRight ? anchorX : (1.0 - anchorX));
            double maxH = Math.Max(minH, anchorBottom ? anchorY : (1.0 - anchorY));

            double rawW = anchorRight ? (s.W - dnx) : (s.W + dnx);
            double rawH = anchorBottom ? (s.H - dny) : (s.H + dny);

            bool lockRatio = ov.Type == "Image" && ov.LockAspect && (Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.Shift;
            double newW, newH;

            if (lockRatio && s.H > 0.01)
            {
                double r = s.W / s.H;
                double desiredW = Math.Abs(rawW - s.W) >= Math.Abs(rawH - s.H) * r ? rawW : rawH * r;
                double maxAllowedW = Math.Min(maxW, maxH * r);
                double minAllowedW = Math.Max(minW, minH * r);
                newW = Math.Clamp(desiredW, Math.Min(minAllowedW, maxAllowedW), maxAllowedW);
                newH = newW / Math.Max(0.05, r);
            }
            else
            {
                newW = Math.Clamp(rawW, minW, maxW);
                newH = Math.Clamp(rawH, minH, maxH);
            }

            ov.W = Math.Round(newW, 4);
            ov.H = Math.Round(newH, 4);
            ov.X = Math.Round(Math.Clamp(anchorRight ? (anchorX - newW) : anchorX, 0.0, Math.Max(0.0, 1.0 - newW)), 4);
            ov.Y = Math.Round(Math.Clamp(anchorBottom ? (anchorY - newH) : anchorY, 0.0, Math.Max(0.0, 1.0 - newH)), 4);
        }

        SyncLegacyBlurFieldsFromOverlays();
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
    }

    private void EndStageOverlayDrag(UIElement captureTarget)
    {
        captureTarget.ReleaseMouseCapture();
        bool changed = _stageDragPushedUndo;
        _stageOvDragKind = StageOverlayDragKind.None;
        _stageDragOverlay = null;
        _stageDragStartSnap = null;
        _stageDragPushedUndo = false;

        if (changed && _currentProject != null)
        {
            SyncLegacyBlurFieldsFromOverlays();
            _workspaceService.SaveProject(_currentProject);
        }
    }

    private void SyncOverlaysOnStage(double timelineSec)
    {
        if (VideoOverlayCanvas == null) return;
        if (_currentProject == null || !_hasVideoLoaded || _compareOriginal || !_currentProject.OverlaysTrackVisible)
        {
            foreach (var entry in _stageOverlayVisuals.Values)
                entry.Root.Visibility = Visibility.Collapsed;
            return;
        }

        _currentProject.EnsureOverlaysInitialized(GetEditedTotalDuration());
        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 24) return;

        // Xóa các visual của lớp phủ đã bị xóa
        var validIds = _currentProject.Overlays.Select(o => o.Id).ToHashSet();
        var staleIds = _stageOverlayVisuals.Keys.Where(id => !validIds.Contains(id)).ToList();
        foreach (var stale in staleIds)
        {
            if (_stageOverlayVisuals.TryGetValue(stale, out var vis))
                VideoOverlayCanvas.Children.Remove(vis.Root);
            _stageOverlayVisuals.Remove(stale);
        }

        int zOrder = 1;
        foreach (var ov in _currentProject.Overlays)
        {
            if (!_stageOverlayVisuals.TryGetValue(ov.Id, out var vis))
            {
                vis = CreateStageVisualForOverlay(ov);
                _stageOverlayVisuals[ov.Id] = vis;
                VideoOverlayCanvas.Children.Add(vis.Root);
            }

            bool isSelected = _selectedOverlay?.Id == ov.Id;
            bool activeAtTime = ov.IsEnabled && timelineSec >= ov.Start - 0.03 && timelineSec <= ov.End + 0.03;
            bool mutedByNoDialogue = false;
            if (activeAtTime && ov.SyncWithSubtitlesOnly && _currentProject.Segments.Count > 0)
            {
                bool hasSubNow = _currentProject.Segments.Any(s =>
                    (!string.IsNullOrWhiteSpace(s.OriginalText) || !string.IsNullOrWhiteSpace(s.TranslatedText)) &&
                    timelineSec >= s.Start - 0.08 &&
                    timelineSec <= s.End + 0.08);
                if (!hasSubNow)
                {
                    // Khi đang phát hoặc không chọn khung này -> ẩn hoàn toàn ở cảnh không thoại; khi đang chọn lúc tạm dừng -> giữ khung mờ nhạt để dễ kéo vị trí
                    if (_isPlaying || !isSelected)
                    {
                        vis.Root.Visibility = Visibility.Collapsed;
                        continue;
                    }
                    mutedByNoDialogue = true;
                }
            }

            if (!activeAtTime)
            {
                vis.Root.Visibility = Visibility.Collapsed;
                continue;
            }

            double minW = Math.Min(28, vp.Width * 0.5);
            double minH = Math.Min(20, vp.Height * 0.5);
            double w = Math.Clamp(ov.W * vp.Width, minW, vp.Width);
            double h = Math.Clamp(ov.H * vp.Height, minH, vp.Height);
            double left = Math.Clamp(vp.X + ov.X * vp.Width, vp.X, vp.Right - w);
            double top = Math.Clamp(vp.Y + ov.Y * vp.Height, vp.Y, vp.Bottom - h);

            vis.Root.Width = w;
            vis.Root.Height = h;
            Canvas.SetLeft(vis.Root, left);
            Canvas.SetTop(vis.Root, top);
            Panel.SetZIndex(vis.Root, isSelected ? 30 : zOrder++);

            Color frameCol;
            switch (ov.Type)
            {
                case "Text":
                    vis.ImageView.Visibility = Visibility.Collapsed;
                    vis.ContentBox.Visibility = Visibility.Visible;
                    vis.BannerTextView.Visibility = Visibility.Visible;
                    double effBoxAlpha = Math.Clamp(ov.BackgroundOpacity * ov.Opacity, 0.0, 1.0);
                    vis.ContentBox.Background = effBoxAlpha > 0.02
                        ? CreateSolidOverlayBrush(ov.FillColorHex, effBoxAlpha)
                        : Brushes.Transparent;
                    vis.ContentBox.BorderThickness = new Thickness(0);
                    vis.ContentBox.CornerRadius = new CornerRadius(6);

                    vis.BannerTextView.Text = string.IsNullOrWhiteSpace(ov.TextContent) ? "Tiêu đề" : ov.TextContent;
                    try { vis.BannerTextView.FontFamily = new FontFamily(string.IsNullOrWhiteSpace(ov.TextFontFamily) ? "Segoe UI" : ov.TextFontFamily); }
                    catch { vis.BannerTextView.FontFamily = new FontFamily("Segoe UI"); }
                    double stageTextScale = Math.Clamp(vp.Height / 450.0, 0.55, 2.2);
                    vis.BannerTextView.FontSize = Math.Clamp(ov.TextFontSize * stageTextScale, 10.0, 72.0);
                    vis.BannerTextView.FontWeight = ov.TextBold ? FontWeights.Bold : FontWeights.Normal;
                    vis.BannerTextView.Opacity = Math.Clamp(ov.Opacity, 0.1, 1.0);
                    try { vis.BannerTextView.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ov.TextColorHex)); }
                    catch { vis.BannerTextView.Foreground = Brushes.Gold; }

                    frameCol = Color.FromRgb(52, 211, 153);
                    string previewShort = (ov.TextContent ?? "").Replace("\r", " ").Replace("\n", " ");
                    if (previewShort.Length > 18) previewShort = previewShort[..18] + "…";
                    vis.TagText.Text = $"𝐓 {(string.IsNullOrWhiteSpace(previewShort) ? $"Tiêu đề #{ov.Id}" : previewShort)}";
                    break;
                case "Image":
                    vis.BannerTextView.Visibility = Visibility.Collapsed;
                    vis.ContentBox.Visibility = Visibility.Collapsed;
                    vis.ImageView.Visibility = Visibility.Visible;
                    vis.ImageView.Source = GetOrLoadOverlayBitmap(ov);
                    vis.ImageView.Opacity = Math.Clamp(ov.Opacity, 0.08, 1.0);
                    frameCol = Color.FromRgb(56, 189, 248);
                    vis.TagText.Text = $"🖼 {(string.IsNullOrWhiteSpace(ov.Label) ? $"Logo #{ov.Id}" : ov.Label)}";
                    break;
                case "SolidBox":
                    vis.BannerTextView.Visibility = Visibility.Collapsed;
                    vis.ImageView.Visibility = Visibility.Collapsed;
                    vis.ContentBox.Visibility = Visibility.Visible;
                    vis.ContentBox.Effect = null;
                    vis.ContentBox.CornerRadius = new CornerRadius(0);
                    vis.ContentBox.Background = CreateSolidOverlayBrush(ov.FillColorHex, mutedByNoDialogue ? ov.Opacity * 0.35 : ov.Opacity);
                    vis.ContentBox.BorderThickness = new Thickness(0);
                    frameCol = Color.FromRgb(229, 184, 75);
                    vis.TagText.Text = $"■ {(string.IsNullOrWhiteSpace(ov.Label) ? $"Khối che #{ov.Id}" : ov.Label)}{(ov.SyncWithSubtitlesOnly ? " · Theo thoại" : "")}";
                    break;
                default:
                    vis.BannerTextView.Visibility = Visibility.Collapsed;
                    vis.ImageView.Visibility = Visibility.Collapsed;
                    vis.ContentBox.Visibility = Visibility.Visible;
                    vis.ContentBox.Background = CreateMosaicPreviewBrush(mutedByNoDialogue ? ov.Opacity * 0.35 : ov.Opacity);
                    vis.ContentBox.CornerRadius = ov.FeatherEdges ? new CornerRadius(10) : new CornerRadius(0);
                    vis.ContentBox.Effect = ov.FeatherEdges ? new BlurEffect { Radius = 4.5 } : null;
                    vis.ContentBox.BorderBrush = !_isPlaying && !isSelected
                        ? new SolidColorBrush(Color.FromArgb(120, 249, 115, 22))
                        : null;
                    vis.ContentBox.BorderThickness = !_isPlaying && !isSelected
                        ? new Thickness(1)
                        : new Thickness(0);
                    frameCol = Color.FromRgb(249, 115, 22);
                    vis.TagText.Text = $"▓ {(string.IsNullOrWhiteSpace(ov.Label) ? $"Làm mờ #{ov.Id}" : ov.Label)}{(ov.SyncWithSubtitlesOnly ? " · Theo thoại" : "")}";
                    break;
            }

            vis.ChromeFrame.BorderBrush = new SolidColorBrush(frameCol);
            vis.ChromeGrid.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
            vis.Root.Visibility = Visibility.Visible;
        }
    }

    private void TimelineCtrl_OverlayActionRequested(object? sender, (VideoOverlayItem? Overlay, string Action, double ClickTime) e)
    {
        if (_currentProject == null || _isBusy) return;
        var (ov, action, clickSec) = e;

        switch (action)
        {
            case "add_text":
                AddTextBannerOverlayAtPlayhead(clickSec);
                return;
            case "add_blur":
                AddOrSelectBlurOverlayAtPlayhead(clickSec);
                return;
            case "add_box":
                AddSolidBoxOverlayAtPlayhead(clickSec);
                return;
            case "add_image":
                PromptAndAddImageOverlay(clickSec);
                return;
        }

        if (ov == null) return;
        SelectOverlayItem(ov);

        switch (action)
        {
            case "full_duration":
                ExpandSelectedOverlayToFullDuration();
                break;
            case "split_overlay":
                SplitSelectedOverlayAtTime(clickSec);
                break;
            case "duplicate_overlay":
                DuplicateSelectedOverlay();
                break;
            case "toggle_overlay":
                PushUndoSnapshot();
                ov.IsEnabled = !ov.IsEnabled;
                SyncLegacyBlurFieldsFromOverlays();
                _workspaceService.SaveProject(_currentProject);
                TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: ov.Id);
                SyncOverlayToolbarStates();
                SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
                TxtMiniStatus.Text = ov.IsEnabled
                    ? $"•  Đã bật lại lớp phủ #{ov.Id}"
                    : $"•  Đã tạm ẩn lớp phủ #{ov.Id}";
                break;
            case "delete_overlay":
                DeleteSelectedOverlay();
                break;
        }
    }

    private void ExpandSelectedOverlayToFullDuration()
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        PushUndoSnapshot();
        _selectedOverlay.Start = 0.0;
        _selectedOverlay.End = Math.Round(Math.Max(0.5, GetEditedTotalDuration()), 3);
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: _selectedOverlay.Id);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
        TxtMiniStatus.Text = $"•  Đã kéo dài lớp phủ #{_selectedOverlay.Id} phủ toàn bộ video (0.00s → {_selectedOverlay.End:0.00}s)";
    }

    private void SplitSelectedOverlayAtTime(double splitTime)
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        var ov = _selectedOverlay;
        if (splitTime <= ov.Start + 0.25 || splitTime >= ov.End - 0.25)
        {
            TxtMiniStatus.Text = "•  Đặt kim Playhead vào bên trong khoảng thời gian của lớp phủ để tách đôi.";
            return;
        }

        PushUndoSnapshot();
        int nextId = _currentProject.Overlays.Max(o => o.Id) + 1;
        var second = ov.Clone();
        second.Id = nextId;
        second.Start = Math.Round(splitTime, 3);
        ov.End = Math.Round(splitTime, 3);

        int idx = _currentProject.Overlays.IndexOf(ov);
        _currentProject.Overlays.Insert(idx + 1, second);
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: second.Id);
        SelectOverlayItem(second);
        TxtMiniStatus.Text = $"•  Đã tách lớp phủ tại {splitTime:0.00}s thành #{ov.Id} và #{second.Id}";
    }

    private void DuplicateSelectedOverlay()
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        PushUndoSnapshot();
        int nextId = _currentProject.Overlays.Max(o => o.Id) + 1;
        var clone = _selectedOverlay.Clone();
        clone.Id = nextId;
        clone.Label = $"{(string.IsNullOrWhiteSpace(clone.Label) ? $"Lớp phủ #{_selectedOverlay.Id}" : clone.Label)} (Copy)";
        clone.X = Math.Round(Math.Clamp(clone.X + 0.03, 0.0, Math.Max(0.0, 1.0 - clone.W)), 4);
        clone.Y = Math.Round(Math.Clamp(clone.Y - 0.03, 0.0, Math.Max(0.0, 1.0 - clone.H)), 4);

        _currentProject.Overlays.Add(clone);
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: clone.Id);
        SelectOverlayItem(clone);
        TxtMiniStatus.Text = $"•  Đã nhân đôi lớp phủ #{_selectedOverlay.Id} thành #{clone.Id}";
    }

    private void DeleteSelectedOverlay()
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        PushUndoSnapshot();
        int oldId = _selectedOverlay.Id;
        _currentProject.Overlays.Remove(_selectedOverlay);
        _selectedOverlay = null;
        SyncLegacyBlurFieldsFromOverlays();
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: -1);
        SyncOverlayToolbarStates();
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
        TxtMiniStatus.Text = $"•  Đã xóa lớp phủ #{oldId}";
    }

    private void BtnQuickOverlayColor_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        if ((sender as FrameworkElement)?.Tag is not string hex) return;

        PushUndoSnapshot();
        _selectedOverlay.FillColorHex = hex;
        _workspaceService.SaveProject(_currentProject);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
        TxtMiniStatus.Text = $"•  Đã đổi màu khối che #{_selectedOverlay.Id} → {hex}";
    }

    private void BtnReplaceOverlayImage_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedOverlay?.Type != "Image") return;
        PromptAndAddImageOverlay(TimelineCtrl.CurrentTime, replaceExisting: _selectedOverlay);
    }

    private void BtnQuickLockImageAspect_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        _selectedOverlay.LockAspect = BtnQuickLockImageAspect.IsChecked == true;
        _workspaceService.SaveProject(_currentProject);
        TxtMiniStatus.Text = _selectedOverlay.LockAspect
            ? "•  Đã khóa giữ nguyên tỉ lệ gốc của ảnh khi kéo góc"
            : "•  Đã mở khóa co giãn tự do 2 chiều cho ảnh";
    }

    private void BtnQuickOverlayStyle_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedOverlay == null) return;
        _syncingOverlayPopup = true;
        _overlayPopupPushedUndo = false;

        TxtPopupOverlayTitle.Text = $"THUỘC TÍNH LỚP PHỦ #{_selectedOverlay.Id}";
        SliderOverlayOpacity.Value = Math.Clamp(_selectedOverlay.Opacity, 0.10, 1.0);
        TxtOverlayOpacityVal.Text = $"{_selectedOverlay.Opacity * 100:0}%";

        bool isBlur = _selectedOverlay.Type == "Blur";
        RowPopupBlurStrength.Visibility = isBlur ? Visibility.Visible : Visibility.Collapsed;
        SliderOverlayBlurStrength.Value = Math.Clamp(_selectedOverlay.BlurStrength, 4, 36);
        TxtOverlayBlurStrengthVal.Text = $"{_selectedOverlay.BlurStrength}";

        _syncingOverlayPopup = false;
        PopupOverlayStyle.IsOpen = !PopupOverlayStyle.IsOpen;
    }

    private void SliderOverlayParam_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingOverlayPopup || !IsLoaded || _currentProject == null || _selectedOverlay == null) return;
        if (!_overlayPopupPushedUndo)
        {
            PushUndoSnapshot();
            _overlayPopupPushedUndo = true;
        }

        _selectedOverlay.Opacity = Math.Round(SliderOverlayOpacity.Value, 2);
        if (_selectedOverlay.Type == "Blur")
            _selectedOverlay.BlurStrength = (int)Math.Round(SliderOverlayBlurStrength.Value);

        TxtOverlayOpacityVal.Text = $"{_selectedOverlay.Opacity * 100:0}%";
        TxtOverlayBlurStrengthVal.Text = $"{_selectedOverlay.BlurStrength}";

        _workspaceService.SaveProject(_currentProject);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
    }

    private void BtnOverlayFullDuration_Click(object sender, RoutedEventArgs e) => ExpandSelectedOverlayToFullDuration();
    private void BtnOverlayDuplicate_Click(object sender, RoutedEventArgs e) => DuplicateSelectedOverlay();

    private void VideoStageBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SyncCropVisualFromProject();
    }

    private void BtnCompareOrig_Click(object sender, RoutedEventArgs e)
    {
        _compareOriginal = BtnCompareOrig.IsChecked == true;

        SyncCropVisualFromProject();
        var activeClip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
        SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, activeClip);
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        SyncLiveDubAudio(TimelineCtrl.CurrentTime, activeClip);
    }

    // =========================================================================
    // EDIT CÂU PHỤ ĐỀ (THÊM, TÁCH TẠI PLAYHEAD, XÓA, NGHE, TẠO LẠI)
    // =========================================================================
    private void BtnAddManualSub_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) { MessageBox.Show("Hãy nhập video trước."); return; }

        double start = Math.Round(TimelineCtrl.CurrentTime, 2);
        double end = Math.Min(_currentProject.VideoDuration, Math.Round(start + 3.0, 2));
        if (end <= start + 0.2) end = start + 2.0;

        int nextId = _currentProject.Segments.Count == 0 ? 1 : _currentProject.Segments.Max(s => s.Id) + 1;
        var seg = new SegmentItem
        {
            Id = nextId,
            Start = start,
            End = end,
            VoiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice,
            OriginalText = "(Phụ đề thêm thủ công)",
            TranslatedText = "Nhập lời thuyết minh tại đây",
            Status = "translated"
        };
        _currentProject.Segments.Add(seg);
        _workspaceService.SaveProject(_currentProject);
        BindSegmentsToUi();
        ListSegments.SelectedItem = seg;
        ListSegments.ScrollIntoView(seg);
    }

    private void BtnSplitSegment_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        double t = TimelineCtrl.CurrentTime;
        var seg = _currentProject.Segments.FirstOrDefault(s => t > s.Start + 0.3 && t < s.End - 0.3);
        if (seg == null)
        {
            TxtMiniStatus.Text = "•  Đặt kim Playhead vào giữa một câu để tách.";
            return;
        }

        int insertIdx = _currentProject.Segments.IndexOf(seg) + 1;
        int nextId = _currentProject.Segments.Max(s => s.Id) + 1;
        var second = new SegmentItem
        {
            Id = nextId,
            Start = Math.Round(t, 3),
            End = seg.End,
            Speaker = seg.Speaker,
            SpeakerGender = seg.SpeakerGender,
            VoiceId = string.Equals(seg.VoiceId, "mic_recorded", StringComparison.OrdinalIgnoreCase)
                ? (CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice)
                : seg.VoiceId,
            OriginalText = seg.OriginalText,
            TranslatedText = "",
            Status = "pending"
        };
        seg.End = Math.Round(t, 3);
        seg.Status = "translated";
        _currentProject.Segments.Insert(insertIdx, second);
        _workspaceService.SaveProject(_currentProject);
        BindSegmentsToUi();
    }

    private void BtnDeleteSegment_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || ListSegments.SelectedItem is not SegmentItem seg) return;
        _currentProject.Segments.Remove(seg);
        _workspaceService.SaveProject(_currentProject);
        BindSegmentsToUi();
    }

    private void BtnSyncPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        var t = TimelineCtrl.CurrentTime;
        var seg = _currentProject.Segments.FirstOrDefault(s => t >= s.Start && t <= s.End);
        if (seg != null)
        {
            ListSegments.SelectedItem = seg;
            ListSegments.ScrollIntoView(seg);
        }
    }

    private void BtnPlaySegment_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        if ((sender as FrameworkElement)?.DataContext is not SegmentItem seg) return;
        if (string.IsNullOrWhiteSpace(seg.AudioFile))
        {
            MessageBox.Show("Câu này chưa có audio. Hãy bấm '↻ Tạo lại' hoặc 'Tạo giọng thiếu'.");
            return;
        }

        var fullPath = Path.Combine(_currentProject.WorkspaceDir, seg.AudioFile);
        if (!File.Exists(fullPath)) return;

        PauseVideo();
        StopAudioPreview();
        _audioPreviewPlayer.PlayFile(fullPath, volume: Math.Clamp(SliderDubVol.Value, 0.2, 1.5));
    }

    private async void BtnRegenSegment_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _currentProject == null) return;
        if ((sender as FrameworkElement)?.DataContext is not SegmentItem seg) return;

        StopAudioPreview();
        SetBusy(true, $"Đang tạo lại giọng câu #{seg.Id}...");
        try
        {
            if (string.IsNullOrWhiteSpace(seg.VoiceId) || string.Equals(seg.VoiceId, "mic_recorded", StringComparison.OrdinalIgnoreCase))
                seg.VoiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            SyncInputsToProject();
            await _pipeline.SynthesizeSingleSegmentAsync(_currentProject, seg, _maxDubSpeed, forceRegenerate: true);
            TimelineCtrl.LoadProject(_currentProject, seg.Id);
            TxtMiniStatus.Text = $"•  Đã tạo lại câu #{seg.Id} [{SegmentItem.FormatShortVoiceName(seg.VoiceId)}] ({seg.DurationDisplay})";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi tạo lại câu", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private void BtnRecordMicSegment_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _currentProject == null) return;
        if ((sender as FrameworkElement)?.DataContext is not SegmentItem seg) return;

        PauseVideo();
        StopAudioPreview();

        var ttsDir = Path.Combine(_currentProject.WorkspaceDir, "tts_segments");
        Directory.CreateDirectory(ttsDir);
        string micWav = Path.Combine(ttsDir, $"seg_{seg.Id:D4}_mic.wav");

        var dlg = new MicRecordWindow(seg, micWav, Math.Clamp(SliderDubVol.Value, 0.4, 1.5))
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && File.Exists(dlg.SavedWavPath))
        {
            PushUndoSnapshot();
            if (!string.IsNullOrWhiteSpace(dlg.RecordedScriptText))
                seg.TranslatedText = dlg.RecordedScriptText;

            seg.AudioFile = Path.Combine("tts_segments", Path.GetFileName(dlg.SavedWavPath));
            seg.VoiceId = "mic_recorded";
            seg.TtsDuration = Math.Round(dlg.RecordedDurationSec, 3);
            seg.SpeedRatio = 1.0;
            seg.Status = dlg.RecordedDurationSec > seg.SlotDuration * 1.15 ? "overflow" : "ready";
            seg.TtsCacheHash = $"mic_{DateTime.UtcNow.Ticks}";

            _workspaceService.SaveProject(_currentProject);
            ListSegments.Items.Refresh();
            TimelineCtrl.LoadProject(_currentProject, seg.Id);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
            RefreshAllCounters();
            TxtMiniStatus.Text = $"•  Đã lưu bản thu Microphone giọng thật cho câu #{seg.Id} ({dlg.RecordedDurationSec:0.1}s)!";
        }
    }

    // =========================================================================
    // VIDEO PLAYBACK, TIMELINE & LIVE SUBTITLE
    // =========================================================================
    private void StopAudioPreview()
    {
        try { _voiceSampleCts?.Cancel(); } catch { }
        _audioPreviewPlayer.Stop();
        ResetVoiceSampleButtonUi();
        StopLiveDubAudio();
    }
    private void StopLiveDubAudio()
    {
        _activeLiveDubSegmentId = -1;
        _liveDubEnded = false;
        _liveDubPlayer.Stop();
        _liveSfxPlayer.Stop();
        _playedLiveSfxIds.Clear();
    }
    private static double ComputeClipFadeGain(double timelineSec, VideoClipItem? clip)
    {
        if (clip == null) return 1.0;
        double dur = clip.Duration;
        if (dur <= 0.05) return 1.0;

        double localSec = Math.Clamp(timelineSec - clip.TimelineStart, 0, dur);
        double fadeIn = Math.Clamp(clip.FadeInSec, 0, dur * 0.5);
        double fadeOut = Math.Clamp(clip.FadeOutSec, 0, dur * 0.5);
        double gain = 1.0;

        if (fadeIn > 0.02 && localSec < fadeIn)
            gain = Math.Min(gain, localSec / fadeIn);
        if (fadeOut > 0.02 && localSec > dur - fadeOut)
            gain = Math.Min(gain, (dur - localSec) / fadeOut);

        return Math.Clamp(gain, 0.0, 1.0);
    }

    private void SyncActiveClipVisualEffects(double timelineSec, VideoClipItem? activeClip)
    {
        if (_flyleafPlayer != null)
        {
            bool wantFlip = !_compareOriginal && activeClip?.IsFlippedH == true;
            if (_flyleafPlayer.HFlip != wantFlip)
            {
                try { _flyleafPlayer.HFlip = wantFlip; } catch { }
                ApplyLiveCropToFlyleaf(activeClip);
            }
        }

        if (ClipFadeVeil != null)
        {
            if (_compareOriginal || activeClip == null || !_hasVideoLoaded)
            {
                ClipFadeVeil.Visibility = Visibility.Collapsed;
            }
            else
            {
                double fadeGain = ComputeClipFadeGain(timelineSec, activeClip);
                if (fadeGain < 0.985)
                {
                    ClipFadeVeil.Opacity = Math.Clamp(1.0 - fadeGain, 0.0, 1.0);
                    ClipFadeVeil.Visibility = Visibility.Visible;
                }
                else
                {
                    ClipFadeVeil.Visibility = Visibility.Collapsed;
                }
            }
        }
    }

    private void ApplyOriginalAudioVolume(VideoClipItem? activeClip, bool isDubSpeaking, double? timelineSec = null)
    {
        if (_flyleafPlayer == null) return;

        bool muteOrig = !_compareOriginal && (_origTrackMuted || activeClip?.IsMuted == true || (activeClip != null && activeClip.Volume <= 0.005));
        _flyleafPlayer.Audio.Mute = muteOrig;

        int targetVol;
        if (_compareOriginal)
        {
            targetVol = 100;
        }
        else
        {
            double baseSlider = SliderOrigVol?.Value ?? 0.2;
            double clipVol = activeClip != null ? Math.Clamp(activeClip.Volume, 0.0, 2.0) : 1.0;
            double fadeGain = ComputeClipFadeGain(timelineSec ?? TimelineCtrl.CurrentTime, activeClip);
            // Khi có giọng thuyết minh đang đọc, tự hạ thêm âm lượng nền gốc (Live Ducking)
            double duckFactor = isDubSpeaking ? 0.45 : 1.0;
            targetVol = Math.Clamp((int)Math.Round(baseSlider * clipVol * fadeGain * 100.0 * duckFactor), 0, 150);
        }

        if (_lastAppliedOrigVol != targetVol)
        {
            _flyleafPlayer.Audio.Volume = targetVol;
            _lastAppliedOrigVol = targetVol;
        }
    }
    private void SyncLiveDubAudio(double timelineSec, VideoClipItem? activeClip)
    {
        if (!_isPlaying || _currentProject == null || _compareOriginal || _dubTrackMuted || _currentProject.IsAiSubtitlesOnly)
        {
            if (_activeLiveDubSegmentId != -1)
                StopLiveDubAudio();
            ApplyOriginalAudioVolume(activeClip, isDubSpeaking: false, timelineSec);
            return;
        }

        // Tìm câu thuyết minh đang phủ tại vị trí Playhead
        var activeSeg = _currentProject.Segments.FirstOrDefault(s =>
        {
            if (string.IsNullOrWhiteSpace(s.AudioFile)) return false;
            double audioDur = s.TtsDuration > 0 ? s.TtsDuration : s.SlotDuration;
            return timelineSec >= s.Start - 0.02 && timelineSec < s.Start + audioDur - 0.02;
        });
        
        bool insideOriginalSlot = _currentProject.Segments.Any(s =>
            timelineSec >= s.Start - 0.05 && timelineSec <= s.End + 0.08);

        if (activeSeg == null)
        {
            if (_activeLiveDubSegmentId != -1)
                StopLiveDubAudio();
            ApplyOriginalAudioVolume(activeClip, isDubSpeaking: insideOriginalSlot, timelineSec);
            return;
        }

        ApplyOriginalAudioVolume(activeClip, isDubSpeaking: true, timelineSec);

        double targetSpeed = Math.Round(SliderPlaySpeed.Value, 1);
        double targetVol = Math.Clamp(SliderDubVol.Value, 0.0, 1.5);

        if (activeSeg.Id != _activeLiveDubSegmentId)
        {
            var fullPath = Path.Combine(_currentProject.WorkspaceDir, activeSeg.AudioFile!);
            if (!File.Exists(fullPath))
            {
                StopLiveDubAudio();
                return;
            }

            StopLiveDubAudio();
            _activeLiveDubSegmentId = activeSeg.Id;
            _liveDubEnded = false;
            double startOffset = Math.Max(0, timelineSec - activeSeg.Start);
            _liveDubPlayer.PlayFile(fullPath, targetVol, targetSpeed, startOffset);
            return;
        }

        // Đang phát đúng câu hiện tại: đồng bộ âm lượng, tốc độ và chống trôi nhịp
        _liveDubPlayer.Volume = targetVol;
        if (Math.Abs(_liveDubPlayer.SpeedRatio - targetSpeed) > 0.05)
            _liveDubPlayer.SpeedRatio = targetSpeed;

        if (!_liveDubEnded && _liveDubPlayer.IsPlaying && _liveDubPlayer.HasDuration)
        {
            double expectedOffset = Math.Max(0, timelineSec - activeSeg.Start);
            double actualOffset = _liveDubPlayer.PositionSeconds;
            double maxOffset = Math.Max(0, _liveDubPlayer.DurationSeconds - 0.08);

            if (Math.Abs(expectedOffset - actualOffset) > 0.40 && expectedOffset < maxOffset)
                _liveDubPlayer.SeekSeconds(expectedOffset);
        }
    }

    private void PauseVideo()
    {
        _isPlaying = false;
        _playbackTimer.Stop();
        StopLiveDubAudio();
        try { _flyleafPlayer?.Pause(); } catch { }
        IconPlayPause.Data = (Geometry)FindResource("IconPlay");
    }
    private double GetEditedTotalDuration()
    {
        if (_currentProject == null) return 0;
        _currentProject.EnsureVideoClipsInitialized();
        return _currentProject.VideoClips.Count > 0
            ? _currentProject.VideoClips.Max(c => c.TimelineEnd)
            : _currentProject.VideoDuration;
    }

    private VideoClipItem? FindClipAtTimeline(double timelineSec)
    {
        if (_currentProject == null) return null;
        _currentProject.EnsureVideoClipsInitialized();
        return _currentProject.VideoClips
            .OrderBy(c => c.TimelineStart)
            .FirstOrDefault(c => timelineSec >= c.TimelineStart - 0.02 && timelineSec <= c.TimelineEnd + 0.02)
            ?? _currentProject.VideoClips.OrderBy(c => c.TimelineStart).FirstOrDefault();
    }

    private void PlayVideo()
    {
        if (_flyleafPlayer == null || _currentProject == null || !_hasVideoLoaded) return;

        StopAudioPreview();
        double totalDur = GetEditedTotalDuration();
        if (TimelineCtrl.CurrentTime >= totalDur - 0.05)
            SeekVideoTo(0);
        else
            SeekVideoTo(TimelineCtrl.CurrentTime);

        var startClip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
        PreMarkPastLiveSfxCues(TimelineCtrl.CurrentTime);
        double clipSpeed = startClip?.Speed ?? 1.0;
        _flyleafPlayer.Speed = Math.Clamp(Math.Round(SliderPlaySpeed.Value * clipSpeed, 2), 0.25, 4.0);
        _flyleafPlayer.Play();
        _isPlaying = true;
        _playbackTimer.Start();
        IconPlayPause.Data = (Geometry)FindResource("IconPause");

        SyncLiveDubAudio(TimelineCtrl.CurrentTime, FindClipAtTimeline(TimelineCtrl.CurrentTime));
    }

    private void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        if (_currentProject == null || _flyleafPlayer == null || !_isPlaying) return;

        if (_flyleafPlayer.Status == Status.Ended)
        {
            PauseVideo();
            return;
        }

        double sourcePos = Math.Max(0, TimeSpan.FromTicks(_flyleafPlayer.CurTime).TotalSeconds);
        var ordered = _currentProject.VideoClips.OrderBy(c => c.TimelineStart).ToList();
        if (ordered.Count == 0) return;

        // Tìm đoạn clip đang phát ứng với mốc nguồn hiện tại
        var activeClip = ordered.FirstOrDefault(c =>
            _lastPlaybackTimelineSec >= c.TimelineStart - 0.08 &&
            _lastPlaybackTimelineSec <= c.TimelineEnd + 0.08)
            ?? ordered.FirstOrDefault(c => sourcePos >= c.SourceStart - 0.1 && sourcePos <= c.SourceEnd + 0.1)
            ?? ordered[0];

        // Khi chạy chạm cuối đoạn clip hiện tại -> tự nhảy sang đoạn kế tiếp hoặc dừng
        if (sourcePos >= activeClip.SourceEnd - 0.04)
        {
            int idx = ordered.IndexOf(activeClip);
            if (idx + 1 < ordered.Count)
            {
                var nextClip = ordered[idx + 1];
                _lastPlaybackTimelineSec = nextClip.TimelineStart;
                TimelineCtrl.CurrentTime = nextClip.TimelineStart;
                UpdateTimecodeDisplay(nextClip.TimelineStart);
                UpdateLiveSubtitle(nextClip.TimelineStart);
                _flyleafPlayer.Seek((int)Math.Round(nextClip.SourceStart * 1000.0));
                return;
            }

            PauseVideo();
            double endDur = GetEditedTotalDuration();
            _lastPlaybackTimelineSec = endDur;
            TimelineCtrl.CurrentTime = endDur;
            UpdateTimecodeDisplay(endDur);
            return;
        }

        double desiredVideoSpeed = Math.Clamp(Math.Round(SliderPlaySpeed.Value * Math.Max(0.25, activeClip.Speed), 2), 0.25, 4.0);
        if (Math.Abs(_flyleafPlayer.Speed - desiredVideoSpeed) > 0.03)
        {
            try { _flyleafPlayer.Speed = desiredVideoSpeed; } catch { }
        }

        double timelinePos = activeClip.TimelineStart + Math.Max(0, sourcePos - activeClip.SourceStart) / Math.Max(0.25, activeClip.Speed);
        timelinePos = Math.Clamp(timelinePos, activeClip.TimelineStart, activeClip.TimelineEnd);
        _lastPlaybackTimelineSec = timelinePos;

        TimelineCtrl.CurrentTime = timelinePos;
        UpdateTimecodeDisplay(timelinePos);
        UpdateLiveSubtitle(timelinePos);
        SyncActiveClipVisualEffects(timelinePos, activeClip);
        SyncOverlaysOnStage(timelinePos);
        UpdateCanvasBlurFillFrame(sourcePos);

        SyncLiveDubAudio(timelinePos, activeClip);
        SyncLiveSfxCues(timelinePos);
    }

    private void UpdateTimecodeDisplay(double currentSec)
    {
        var totalSec = GetEditedTotalDuration();
        TxtCurrentTime.Text = TimeSpan.FromSeconds(Math.Max(0, currentSec)).ToString(@"mm\:ss\.ff");
        TxtTotalTime.Text = TimeSpan.FromSeconds(Math.Max(0, totalSec)).ToString(@"mm\:ss\.ff");
    }

    private void UpdateLiveSubtitle(double currentSec)
    {
        if (_compareOriginal || !_activeStyle.IsVisible || _currentProject == null || _currentProject.Segments.Count == 0)
        {
            LiveSubContainer.Visibility = Visibility.Collapsed;
            return;
        }

        var activeSeg = _currentProject.Segments.FirstOrDefault(s => currentSec >= s.Start && currentSec <= s.End);
        if (activeSeg == null)
        {
            LiveSubContainer.Visibility = Visibility.Collapsed;
            return;
        }

        var primary = string.IsNullOrWhiteSpace(activeSeg.TranslatedText)
            ? activeSeg.OriginalText
            : activeSeg.TranslatedText;

        if (string.IsNullOrWhiteSpace(primary))
        {
            LiveSubContainer.Visibility = Visibility.Collapsed;
            return;
        }

        bool showSecondLine = _activeStyle.IsBilingual &&
                              !string.IsNullOrWhiteSpace(activeSeg.TranslatedText) &&
                              !string.IsNullOrWhiteSpace(activeSeg.OriginalText) &&
                              !string.Equals(activeSeg.TranslatedText.Trim(), activeSeg.OriginalText.Trim(), StringComparison.OrdinalIgnoreCase);

        bool isKaraoke = string.Equals(_activeStyle.AnimationMode, "Karaoke", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(_activeStyle.AnimationMode, "KaraokePop", StringComparison.OrdinalIgnoreCase);

        LiveSubText.Inlines.Clear();
        if (!showSecondLine && !isKaraoke)
        {
            LiveSubText.Text = primary;
        }
        else
        {
            double segProgress = (currentSec - activeSeg.Start) / Math.Max(0.12, activeSeg.End - activeSeg.Start);
            void AppendPrimaryLineRuns(string lineText)
            {
                if (!isKaraoke)
                {
                    LiveSubText.Inlines.Add(new Run(lineText));
                    return;
                }

                Brush hiBrush;
                try { hiBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_activeStyle.HighlightColorHex)); }
                catch { hiBrush = new SolidColorBrush(Color.FromRgb(250, 204, 21)); }

                var (spoken, upcoming) = ShortCaptionSplitter.SplitKaraokeProgress(lineText, segProgress);
                if (!string.IsNullOrEmpty(spoken))
                    LiveSubText.Inlines.Add(new Run(spoken) { Foreground = hiBrush });
                if (!string.IsNullOrEmpty(upcoming))
                    LiveSubText.Inlines.Add(new Run(upcoming));
            }

            if (!showSecondLine)
            {
                AppendPrimaryLineRuns(primary.Trim());
            }
            else
            {
                Brush secBrush;
                try { secBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_activeStyle.SecondaryTextColorHex)); }
                catch { secBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)); }

                var secondaryRun = new Run(activeSeg.OriginalText.Trim())
                {
                    FontSize = Math.Max(11.0, Math.Round(_activeStyle.FontSize * 0.74, 1)),
                    FontWeight = FontWeights.Normal,
                    Foreground = secBrush
                };

                if (_activeStyle.BilingualOriginalOnTop)
                {
                    LiveSubText.Inlines.Add(secondaryRun);
                    LiveSubText.Inlines.Add(new LineBreak());
                    AppendPrimaryLineRuns(activeSeg.TranslatedText.Trim());
                }
                else
                {
                    AppendPrimaryLineRuns(activeSeg.TranslatedText.Trim());
                    LiveSubText.Inlines.Add(new LineBreak());
                    LiveSubText.Inlines.Add(secondaryRun);
                }
            }
        }

        LiveSubContainer.Visibility = Visibility.Visible;
    }

    // =========================================================================
    // NHẬP / XUẤT NHANH TỆP PHỤ ĐỀ (.SRT / .ASS / .VTT) & ĐỔI GIỌNG TỪNG THẺ THOẠI
    // =========================================================================
    private void BtnSubFileMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1B1B22")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#343440")),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F4F4F5")),
            Padding = new Thickness(4)
        };

        menu.Items.Add(new MenuItem
        {
            Header = "NHẬP TỆP PHỤ ĐỀ CÓ SẴN (.SRT / .ASS / .VTT)",
            IsEnabled = false,
            FontSize = 10.2,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#67E8F9"))
        });

        var importOrig = new MenuItem { Header = "📥  Nhập làm Phụ đề gốc (để chạy AI Dịch thuật)", Foreground = Brushes.White };
        importOrig.Click += (_, _) => ImportExternalSubtitleFile(SubtitleImportMode.AsOriginal);
        menu.Items.Add(importOrig);

        var importTrans = new MenuItem { Header = "🎙  Nhập làm Bản dịch / Lời thuyết minh (đọc TTS hoặc đóng Sub ngay)", Foreground = Brushes.White };
        importTrans.Click += (_, _) => ImportExternalSubtitleFile(SubtitleImportMode.AsTranslated);
        menu.Items.Add(importTrans);

        var importBi = new MenuItem { Header = "🌐  Nhập phụ đề Song ngữ 2 dòng (Dòng 1: Dịch · Dòng 2: Gốc)", Foreground = Brushes.White };
        importBi.Click += (_, _) => ImportExternalSubtitleFile(SubtitleImportMode.BilingualTwoLine);
        menu.Items.Add(importBi);

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = "XUẤT NHANH TỨC THÌ (KHÔNG MÃ HÓA VIDEO)",
            IsEnabled = false,
            FontSize = 10.2,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"))
        });

        bool hasSubs = _currentProject != null && _currentProject.Segments.Count > 0;
        var cleanMergeItem = new MenuItem
        {
            Header = "🧹  Làm sạch rác OCR / Watermark & Gộp mảnh thoại vụn",
            IsEnabled = hasSubs,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6EE7B7")),
            FontWeight = FontWeights.SemiBold
        };
        cleanMergeItem.Click += (_, _) => RunManualCleanAndMergeSubtitles();
        menu.Items.Add(cleanMergeItem);
        menu.Items.Add(new Separator());

        var expSrt = new MenuItem { Header = "📄  Xuất nhanh tệp phụ đề .SRT...", IsEnabled = hasSubs, Foreground = Brushes.White };
        expSrt.Click += async (_, _) => await QuickExportSubtitleFileAsync(asAss: false);
        menu.Items.Add(expSrt);

        var expAss = new MenuItem { Header = "🎨  Xuất nhanh tệp .ASS (giữ Font, Màu, Viền & Song ngữ)...", IsEnabled = hasSubs, Foreground = Brushes.White };
        expAss.Click += async (_, _) => await QuickExportSubtitleFileAsync(asAss: true);
        menu.Items.Add(expAss);

        bool hasDubAudio = _currentProject != null && _currentProject.Segments.Any(s => !string.IsNullOrWhiteSpace(s.AudioFile));
        var expAudio = new MenuItem { Header = "🔊  Xuất nhanh Audio Thuyết minh (.MP3 / .WAV)...", IsEnabled = hasDubAudio, Foreground = Brushes.White };
        expAudio.Click += async (_, _) => await QuickExportVoiceoverAudioAsync();
        menu.Items.Add(expAudio);

        bool hasVideoProj = _currentProject != null && File.Exists(_currentProject.SourceVideo);
        var expCapCut = new MenuItem
        {
            Header = "✂  Xuất 1 chạm sang Dự án Nháp CapCut PC",
            IsEnabled = hasVideoProj,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F0ABFC")),
            FontWeight = FontWeights.SemiBold
        };
        expCapCut.Click += async (_, _) => await QuickExportCapCutDraftAsync();
        menu.Items.Add(expCapCut);

        menu.PlacementTarget = sender as UIElement ?? BtnSubFileMenu;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void RunManualCleanAndMergeSubtitles()
    {
        if (_currentProject == null || _currentProject.Segments.Count == 0) return;

        int beforeCount = _currentProject.Segments.Count;
        var (cleaned, _) = SubtitleSourceCleaner.CleanAndDeduplicateSegments(_currentProject.Segments);
        var merged = SubtitleMerger.MergeShortSegments(cleaned);

        PushUndoSnapshot();
        foreach (var s in merged)
        {
            if (string.IsNullOrWhiteSpace(s.VoiceId))
                s.VoiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
        }

        _currentProject.Segments = new System.Collections.ObjectModel.ObservableCollection<SegmentItem>(merged);
        _workspaceService.SaveProject(_currentProject);
        BindSegmentsToUi();
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        TxtMiniStatus.Text = $"•  Đã làm sạch watermark/chữ rác & gộp mượt từ {beforeCount} mảnh → {merged.Count} câu hoàn chỉnh (Ctrl+Z để hoàn tác · bấm Dịch lại nếu cần)";
    }

    private void ImportExternalSubtitleFile(SubtitleImportMode mode)
    {
        if (_currentProject == null)
        {
            MessageBox.Show("Hãy nhập video vào dự án trước khi nạp tệp phụ đề.", "Chưa có video", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Chọn tệp phụ đề (.srt, .ass, .ssa, .vtt)",
            Filter = "Tệp phụ đề (*.srt;*.ass;*.ssa;*.vtt)|*.srt;*.ass;*.ssa;*.vtt|Tất cả tệp (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) != true)
            return;

        ImportExternalSubtitleFromPath(dlg.FileName, mode);
    }

    private void ImportExternalSubtitleFromPath(string subtitleFilePath, SubtitleImportMode mode)
    {
        if (_currentProject == null) return;

        try
        {
            string defaultVoice = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            var imported = SubtitleFileParser.ParseFile(
                subtitleFilePath,
                mode,
                defaultVoice,
                bilingualOriginalOnTop: _activeStyle.BilingualOriginalOnTop);

            if (imported.Count == 0)
            {
                MessageBox.Show("Không tìm thấy dòng phụ đề hợp lệ nào trong tệp đã chọn.", "Tệp phụ đề trống", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            PushUndoSnapshot();
            _currentProject.Segments = new System.Collections.ObjectModel.ObservableCollection<SegmentItem>(imported);
            if (mode == SubtitleImportMode.BilingualTwoLine && !_activeStyle.IsBilingual)
            {
                _activeStyle.IsBilingual = true;
                SyncStyleSlidersFromModel();
                SyncCustomBgmUiFromProject();
            }

            _workspaceService.SaveProject(_currentProject);
            BindSegmentsToUi();
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);

            string modeDesc = mode switch
            {
                SubtitleImportMode.AsTranslated => "bản dịch / thuyết minh sẵn sàng đọc TTS",
                SubtitleImportMode.BilingualTwoLine => "phụ đề song ngữ 2 dòng",
                _ => "phụ đề gốc sẵn sàng Dịch AI"
            };
            TxtMiniStatus.Text = $"•  Đã nhập {imported.Count} câu từ '{Path.GetFileName(subtitleFilePath)}' ({modeDesc})";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể đọc tệp phụ đề:\n{ex.Message}", "Lỗi nhập phụ đề", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task QuickExportSubtitleFileAsync(bool asAss)
    {
        if (_currentProject == null || _currentProject.Segments.Count == 0) return;

        string baseName = Path.GetFileNameWithoutExtension(_currentProject.SourceVideo);
        string ext = asAss ? "ass" : "srt";
        var dlg = new SaveFileDialog
        {
            Title = asAss ? "Lưu tệp phụ đề định dạng .ASS" : "Lưu tệp phụ đề .SRT",
            FileName = $"{baseName}.{ext}",
            Filter = asAss ? "SubStation Alpha (*.ass)|*.ass" : "SubRip Subtitle (*.srt)|*.srt",
            InitialDirectory = !string.IsNullOrWhiteSpace(_config.CustomExportDirectory) && Directory.Exists(_config.CustomExportDirectory)
                ? _config.CustomExportDirectory
                : _currentProject.WorkspaceDir
        };

        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            if (asAss)
            {
                var (cw, ch) = _currentProject.GetOutputCanvasDimensions();
                await AssSubtitleGenerator.WriteFromSegmentsAsync(_currentProject.Segments, dlg.FileName, cw, ch, _activeStyle);
            }
            else
            {
                await FfmpegService.ExportSrtAsync(_currentProject.Segments, dlg.FileName, subtitleStyle: _activeStyle);
            }
            TxtMiniStatus.Text = $"•  Đã xuất nhanh phụ đề: {dlg.FileName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi xuất phụ đề", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task QuickExportVoiceoverAudioAsync()
    {
        if (_currentProject == null || _isBusy) return;

        string baseName = Path.GetFileNameWithoutExtension(_currentProject.SourceVideo);
        var dlg = new SaveFileDialog
        {
            Title = "Lưu tệp Âm thanh Thuyết minh (.mp3 hoặc .wav)",
            FileName = $"{baseName}_voiceover.mp3",
            Filter = "MP3 Audio (*.mp3)|*.mp3|WAV Lossless PCM (*.wav)|*.wav",
            InitialDirectory = !string.IsNullOrWhiteSpace(_config.CustomExportDirectory) && Directory.Exists(_config.CustomExportDirectory)
                ? _config.CustomExportDirectory
                : _currentProject.WorkspaceDir
        };

        if (dlg.ShowDialog(this) != true)
            return;

        string fmt = Path.GetExtension(dlg.FileName).TrimStart('.').ToLowerInvariant();
        if (fmt is not ("mp3" or "wav")) fmt = "mp3";

        var opts = new ExportOptions
        {
            ExportTargetMode = "AudioOnly",
            OutputDirectory = Path.GetDirectoryName(dlg.FileName) ?? _currentProject.WorkspaceDir,
            OutputFileName = Path.GetFileNameWithoutExtension(dlg.FileName),
            ContainerFormat = fmt,
            OrigVolume = 0.0,
            DubVolume = SliderDubVol.Value > 0.05 ? SliderDubVol.Value : 1.0,
            ExportSrt = false
        };

        var ct = BeginBusyTask($"Đang xuất nhanh tệp âm thanh .{fmt.ToUpperInvariant()}...");
        try
        {
            var (outAudio, _) = await _pipeline.ExportVideoAsync(
                _currentProject,
                0.0,
                opts.DubVolume,
                CreateProgress(),
                ct: ct,
                subtitleStyle: _activeStyle,
                burnSubtitles: false,
                exportOptions: opts);
            TxtMiniStatus.Text = $"•  Đã xuất xong âm thanh thuyết minh: {outAudio}";
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("xuất âm thanh");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi xuất âm thanh", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BtnSegmentVoiceBadge_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        if ((sender as FrameworkElement)?.DataContext is not SegmentItem seg) return;

        var favSet = new HashSet<string>(_config.FavoriteVoiceIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        string targetLang = GetSelectedTargetLang();
        bool isVieNeu = string.Equals(_config.TtsProviderType, "VieNeuSidecar", StringComparison.OrdinalIgnoreCase);
        bool isEdge = string.Equals(_config.TtsProviderType, "EdgeCli", StringComparison.OrdinalIgnoreCase);

        var allVoices = AiProviderFactory.CreateTtsProvider(_config, _workspaceService.AppDataRoot).GetAvailableVoices();
        // VieNeu có 25 giọng -> hiện đủ hết; Edge 416 giọng -> lọc gọn 18 giọng ưu tiên
        var voices = allVoices
            .OrderByDescending(v => string.Equals(v.Id, seg.VoiceId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(v => favSet.Contains(v.Id))
            .ThenByDescending(v => isEdge && v.Id.StartsWith($"{targetLang}-", StringComparison.OrdinalIgnoreCase))
            .Take(isVieNeu ? 30 : 18)
            .ToList();

        var menu = new ContextMenu
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1B1B22")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#343440")),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F4F4F5")),
            Padding = new Thickness(4)
        };

        var openLibItem = new MenuItem
        {
            Header = isVieNeu
                ? $"🎙  Mở Thư viện 25 Giọng VieNeu-TTS v3 Offline cho Câu #{seg.Id}..."
                : $"🌐  Mở Kho 370+ Giọng Đa Quốc Gia & Giọng Clone cho Câu #{seg.Id}...",
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isVieNeu ? "#F5D06B" : "#67E8F9")),
            FontWeight = FontWeights.SemiBold
        };
        openLibItem.Click += (_, _) =>
        {
            var libDlg = new VoiceLibraryWindow(_config, _workspaceService, seg.VoiceId, targetLang) { Owner = this };
            if (libDlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(libDlg.SelectedVoiceId))
            {
                if (libDlg.TtsConfigChanged)
                {
                    _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
                    ReloadVoices();
                }
                ApplyVoiceToSegmentOrSpeaker(seg, libDlg.SelectedVoiceId, applyToWholeSpeaker: false);
            }
        };
        menu.Items.Add(openLibItem);

        var recMicItem = new MenuItem
        {
            Header = $"🎙  Thu âm giọng thật bằng Microphone cho Câu #{seg.Id}...",
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FCA5A5"))
        };
        recMicItem.Click += (_, _) =>
        {
            var fakeBtn = new FrameworkElement { DataContext = seg };
            BtnRecordMicSegment_Click(fakeBtn, new RoutedEventArgs());
        };
        menu.Items.Add(recMicItem);
        menu.Items.Add(new Separator());

        menu.Items.Add(new MenuItem
        {
            Header = $"ĐỔI NHANH GIỌNG CHO CÂU #{seg.Id}",
            IsEnabled = false,
            FontSize = 10.2,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"))
        });

        foreach (var v in voices)
        {
            bool isCur = string.Equals(v.Id, seg.VoiceId, StringComparison.OrdinalIgnoreCase);
            var item = new MenuItem
            {
                Header = $"{(isCur ? "● " : "   ")}{v.DisplayName}",
                Foreground = isCur
                    ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"))
                    : Brushes.White
            };
            string targetVoiceId = v.Id;
            item.Click += (_, _) => ApplyVoiceToSegmentOrSpeaker(seg, targetVoiceId, applyToWholeSpeaker: false);
            menu.Items.Add(item);
        }

        if (!string.IsNullOrWhiteSpace(seg.Speaker))
        {
            string spkCode = seg.Speaker.Trim();
            string friendlySpk = SegmentItem.FormatFriendlySpeakerName(spkCode);
            int sameSpkCount = _currentProject.Segments.Count(s => string.Equals(s.Speaker?.Trim(), spkCode, StringComparison.OrdinalIgnoreCase));

            if (sameSpkCount > 1)
            {
                menu.Items.Add(new Separator());
                var allSpkMenu = new MenuItem
                {
                    Header = $"👥  Đổi giọng toàn bộ '{friendlySpk}' ({sameSpkCount} câu) ▸",
                    Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C4B5FD"))
                };

                foreach (var v in voices)
                {
                    var subItem = new MenuItem
                    {
                        Header = v.DisplayName,
                        Foreground = Brushes.White,
                        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1B1B22"))
                    };
                    string targetVoiceId = v.Id;
                    subItem.Click += (_, _) => ApplyVoiceToSegmentOrSpeaker(seg, targetVoiceId, applyToWholeSpeaker: true);
                    allSpkMenu.Items.Add(subItem);
                }
                menu.Items.Add(allSpkMenu);
            }
        }

        // Menu con gán / đổi vai Nhân vật (Speaker) cho câu này
        menu.Items.Add(new Separator());
        var roleMenu = new MenuItem
        {
            Header = "🎭  Gán vai nhân vật cho câu này ▸",
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#67E8F9"))
        };

        var existingSpeakers = _currentProject.Segments
            .Where(s => !string.IsNullOrWhiteSpace(s.Speaker))
            .Select(s => s.Speaker.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s)
            .ToList();

        for (int r = 0; r < 4; r++)
        {
            string stdCode = $"SPEAKER_{r:D2}";
            if (!existingSpeakers.Contains(stdCode, StringComparer.OrdinalIgnoreCase))
                existingSpeakers.Add(stdCode);
        }

        foreach (var spkCode in existingSpeakers.Take(8))
        {
            bool isCurSpk = string.Equals(seg.Speaker?.Trim(), spkCode, StringComparison.OrdinalIgnoreCase);
            var existingVoice = _currentProject.Segments
                .FirstOrDefault(s => string.Equals(s.Speaker?.Trim(), spkCode, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.VoiceId))
                ?.VoiceId;
            string voiceHint = !string.IsNullOrWhiteSpace(existingVoice)
                ? $" ({SegmentItem.FormatShortVoiceName(existingVoice)})"
                : string.Empty;

            var roleItem = new MenuItem
            {
                Header = $"{(isCurSpk ? "● " : "   ")}{SegmentItem.FormatFriendlySpeakerName(spkCode)}{voiceHint}",
                Foreground = isCurSpk
                    ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#67E8F9"))
                    : Brushes.White,
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1B1B22"))
            };
            string targetSpk = spkCode;
            roleItem.Click += (_, _) => AssignSpeakerRoleToSegment(seg, targetSpk, existingVoice);
            roleMenu.Items.Add(roleItem);
        }
        menu.Items.Add(roleMenu);

        menu.PlacementTarget = sender as UIElement;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ApplyVoiceToSegmentOrSpeaker(SegmentItem targetSeg, string newVoiceId, bool applyToWholeSpeaker)
    {
        if (_currentProject == null) return;
        PushUndoSnapshot();

        int changedCount = 0;
        if (applyToWholeSpeaker && !string.IsNullOrWhiteSpace(targetSeg.Speaker))
        {
            string spk = targetSeg.Speaker.Trim();
            foreach (var s in _currentProject.Segments.Where(x => string.Equals(x.Speaker?.Trim(), spk, StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.Equals(s.VoiceId, newVoiceId, StringComparison.OrdinalIgnoreCase))
                {
                    s.VoiceId = newVoiceId;
                    s.TtsCacheHash = string.Empty;
                    if (!string.IsNullOrWhiteSpace(s.TranslatedText))
                        s.Status = "translated";
                }
                changedCount++;
            }
            TxtMiniStatus.Text = $"•  Đã gán giọng '{SegmentItem.FormatShortVoiceName(newVoiceId)}' cho toàn bộ {SegmentItem.FormatFriendlySpeakerName(spk)} ({changedCount} câu — bấm 'Tạo giọng thiếu' để cập nhật audio)";
        }
        else
        {
            targetSeg.VoiceId = newVoiceId;
            targetSeg.TtsCacheHash = string.Empty;
            if (!string.IsNullOrWhiteSpace(targetSeg.TranslatedText))
                targetSeg.Status = "translated";
            TxtMiniStatus.Text = $"•  Đã đổi giọng câu #{targetSeg.Id} → '{SegmentItem.FormatShortVoiceName(newVoiceId)}' (bấm '↻ Tạo lại' hoặc 'Tạo giọng thiếu' để đọc lại)";
        }

        _workspaceService.SaveProject(_currentProject);
        RefreshAllCounters();
    }

    private void AssignSpeakerRoleToSegment(SegmentItem seg, string newSpeakerCode, string? speakerExistingVoice)
    {
        if (_currentProject == null) return;
        PushUndoSnapshot();

        seg.Speaker = newSpeakerCode;
        var peerGender = _currentProject.Segments
            .FirstOrDefault(s => s.Id != seg.Id && string.Equals(s.Speaker?.Trim(), newSpeakerCode, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.SpeakerGender))
            ?.SpeakerGender;
        if (!string.IsNullOrWhiteSpace(peerGender))
            seg.SpeakerGender = peerGender;

        if (!string.IsNullOrWhiteSpace(speakerExistingVoice) &&
            !string.Equals(seg.VoiceId, speakerExistingVoice, StringComparison.OrdinalIgnoreCase))
        {
            seg.VoiceId = speakerExistingVoice;
            seg.TtsCacheHash = string.Empty;
            if (!string.IsNullOrWhiteSpace(seg.TranslatedText))
                seg.Status = "translated";
        }

        _workspaceService.SaveProject(_currentProject);
        RefreshAllCounters();
        TxtMiniStatus.Text = $"•  Đã chuyển câu #{seg.Id} sang {SegmentItem.FormatFriendlySpeakerName(newSpeakerCode)} ({SegmentItem.FormatShortVoiceName(seg.VoiceId)})";
    }

   private void InitializeFlyleaf()
    {
        _flyleafConfig = new Config();
        _flyleafConfig.Player.AutoPlay = false;
        _flyleafConfig.Player.SeekAccurate = true;
        _flyleafConfig.Subtitles.Enabled = false;

        // Giữ cấu hình SDR mặc định, không ép HDRtoSDR trên video bt709
        _flyleafConfig.Video.VideoAcceleration = true;
        _flyleafConfig.Video.VideoProcessor = VideoProcessors.Flyleaf;

        _flyleafPlayer = new Player(_flyleafConfig);
        _flyleafBaseZoom = _flyleafPlayer.Zoom;

        _flyleafPlayer.OpenCompleted += (_, e) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!e.Success)
                {
                    TxtMiniStatus.Text = $"•  Lỗi mở video: {e.Error}";
                    return;
                }

                var v = _flyleafPlayer.Video;
                TxtMiniStatus.Text = $"•  VP: {_flyleafConfig.Video.VideoProcessor} | {v.Codec} {v.PixelFormat} | Zoom gốc: {_flyleafBaseZoom}";
                _lastAppliedOrigVol = -1;
                var curClip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
                SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, curClip);
                ApplyLiveCropToFlyleaf(curClip);
                ApplyLiveColorGradeToFlyleaf();
                ApplyEffectiveFlyleafZoom();
                ApplyOriginalAudioVolume(curClip, false);
            });
        };

        _flyleafPlayer.PlaybackStopped += (_, _) =>
            Dispatcher.BeginInvoke(() =>
            {
                if (_isPlaying) PauseVideo();
            });

        VideoHost.Player = _flyleafPlayer;
    }

    private void ApplyEffectiveFlyleafZoom()
    {
        if (_flyleafPlayer == null) return;
        double fgScale = (!_compareOriginal && _currentProject?.Canvas?.HasEffectiveCanvas == true)
            ? Math.Clamp(_currentProject.Canvas.ForegroundScale, 0.55, 1.25)
            : 1.0;

        int effectivePercent = Math.Clamp((int)Math.Round(_videoZoomPercent * fgScale), 35, 320);
        _flyleafPlayer.Zoom = _flyleafBaseZoom >= 100
            ? effectivePercent
            : (effectivePercent - 100) * 4;
    }

    private void ApplyVideoZoom(int targetPercent)
    {
        if (_flyleafPlayer == null) return;
        _videoZoomPercent = Math.Clamp(targetPercent, 50, 300);
        ApplyEffectiveFlyleafZoom();

        if (_videoZoomPercent == 100)
        {
            _flyleafPlayer.PanXOffset = 0;
            _flyleafPlayer.PanYOffset = 0;
        }
        if (TxtVideoZoomVal != null) TxtVideoZoomVal.Text = $"{_videoZoomPercent}%";
    }

    private void ResetVideoViewport()
    {
        if (_flyleafPlayer == null) return;
        _videoZoomPercent = 100;
        ApplyEffectiveFlyleafZoom();
        _flyleafPlayer.PanXOffset = 0;
        _flyleafPlayer.PanYOffset = 0;
        if (TxtVideoZoomVal != null) TxtVideoZoomVal.Text = "100%";
    }

    private void OpenVideoSource(string filePath)
    {
        if (_flyleafPlayer == null) return;

        var fullPath = Path.GetFullPath(filePath);
        _hasVideoLoaded = true;
        _isPlaying = false;
        _playbackTimer.Stop();
        IconPlayPause.Data = (Geometry)FindResource("IconPlay");

        _lastAppliedFlyleafCrop = CropRect.Empty;
        if (_flyleafConfig != null)
        {
            try { _flyleafConfig.Video.Crop = CropRect.Empty; } catch { }
        }

        _flyleafPlayer.Speed = Math.Round(SliderPlaySpeed.Value, 1);
        _flyleafPlayer.OpenAsync(fullPath);

        TxtMiniStatus.Text = $"•  Đã nạp video (Flyleaf D3D11): {Path.GetFileName(fullPath)}";
    }

    private void DisposeFlyleaf()
    {
        try { _activeTaskCts?.Cancel(); _activeTaskCts?.Dispose(); _activeTaskCts = null; } catch { }
        _playbackTimer.Stop();
        StopLiveDubAudio();
        _liveDubPlayer.Dispose();
        _liveSfxPlayer.Dispose();
        _audioPreviewPlayer.Dispose();
        VieNeuSidecarManager.Shutdown();
        OllamaLocalManager.Shutdown();
        WhisperNetTranscriber.ReleaseCachedModel();
        try
        {
            if (_flyleafPlayer != null)
            {
                _flyleafPlayer.Stop();
                VideoHost.Player = null;
                _flyleafPlayer.Dispose();
                _flyleafPlayer = null;
            }
        }
        catch { }
    }

    private void SeekVideoTo(double seconds)
    {
        if (_currentProject == null || _flyleafPlayer == null || !_hasVideoLoaded) return;
        StopLiveDubAudio();
        double totalDur = GetEditedTotalDuration();
        double clamped = Math.Clamp(seconds, 0, Math.Max(0, totalDur));

        _lastPlaybackTimelineSec = clamped;
        TimelineCtrl.CurrentTime = clamped;
        UpdateTimecodeDisplay(clamped);
        UpdateLiveSubtitle(clamped);

        var clip = FindClipAtTimeline(clamped);
        SyncActiveClipVisualEffects(clamped, clip);
        SyncOverlaysOnStage(clamped);
        ApplyOriginalAudioVolume(clip, isDubSpeaking: false, clamped);
        if (clip != null)
        {
            double sourceSec = clip.SourceStart + Math.Max(0, clamped - clip.TimelineStart) * Math.Max(0.25, clip.Speed);
            sourceSec = Math.Clamp(sourceSec, clip.SourceStart, clip.SourceEnd);
            UpdateCanvasBlurFillFrame(sourceSec);
            _flyleafPlayer.Audio.Mute = _origTrackMuted || clip.IsMuted;
            _flyleafPlayer.Seek((int)Math.Round(sourceSec * 1000.0));
        }
        else
        {
            UpdateCanvasBlurFillFrame(clamped);
            _flyleafPlayer.Seek((int)Math.Round(clamped * 1000.0));
        }
    }

    private void BtnTogglePlay_Click(object sender, RoutedEventArgs e)
    {
        if (_isPlaying) PauseVideo();
        else PlayVideo();
    }

    private void TimelineCtrl_SeekRequested(object? sender, double seconds)
    {
        SeekVideoTo(seconds);
    }

    private void TimelineCtrl_SegmentSelected(object? sender, SegmentItem seg)
    {
        _syncingSelection = true;
        ListSegments.SelectedItem = seg;
        ListSegments.ScrollIntoView(seg);
        _syncingSelection = false;
        _selectedVideoClip = null;
        _selectedOverlay = null;
        OpenOrSyncPropertySubTab("Subtitle");
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
    }
    private void TimelineCtrl_SegmentTimingChanged(object? sender, SegmentItem seg)
    {
        if (_currentProject == null) return;
        _workspaceService.SaveProject(_currentProject);
        ListSegments.Items.Refresh();
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        TxtMiniStatus.Text = $"•  Đã chỉnh câu #{seg.Id}: {seg.Start:0.00}s → {seg.End:0.00}s";
    }

    private async void TimelineCtrl_SegmentActionRequested(object? sender, (SegmentItem? Segment, string Action) e)
    {
        if (_currentProject == null || _isBusy) return;
        var (seg, action) = e;

        if (action == "add")
        {
            BtnAddManualSub_Click(this, new RoutedEventArgs());
            return;
        }
        if (action == "split" && seg == null)
        {
            BtnSplitSegment_Click(this, new RoutedEventArgs());
            return;
        }
        if (action == "reload_media")
        {
            TimelineCtrl.LoadProject(_currentProject, reloadMediaCache: true);
            return;
        }
        if (action == "reset_blur")
        {
            if (_selectedOverlay != null)
            {
                _selectedOverlay.X = 0.15;
                _selectedOverlay.Y = 0.80;
                _selectedOverlay.W = 0.70;
                _selectedOverlay.H = 0.14;
            }
            SyncLegacyBlurFieldsFromOverlays();
            _workspaceService.SaveProject(_currentProject);
            SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
            return;
        }
        if (action == "trim_in")
        {
            double end = _currentProject.TrimEnd > 0 ? _currentProject.TrimEnd : _currentProject.VideoDuration;
            double t = Math.Clamp(TimelineCtrl.CurrentTime, 0, Math.Max(0, end - 0.5));
            _currentProject.TrimStart = Math.Round(t, 3);
            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject);
            TxtMiniStatus.Text = $"•  Đã đặt điểm đầu video (In) tại {t:0.00}s";
            return;
        }
        if (action == "trim_out")
        {
            double t = Math.Clamp(TimelineCtrl.CurrentTime, _currentProject.TrimStart + 0.5, _currentProject.VideoDuration);
            _currentProject.TrimEnd = Math.Round(t, 3);
            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject);
            TxtMiniStatus.Text = $"•  Đã đặt điểm cuối video (Out) tại {t:0.00}s";
            return;
        }
        if (action == "reset_trim")
        {
            _currentProject.TrimStart = 0;
            _currentProject.TrimEnd = 0;
            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject);
            TxtMiniStatus.Text = "•  Đã khôi phục toàn bộ độ dài video gốc";
            return;
        }
        if (action == "ripple_delete" && seg != null)
        {
            double removedDur = Math.Max(0, seg.End - seg.Start);
            double removedStart = seg.Start;
            _currentProject.Segments.Remove(seg);

            if (removedDur > 0.001)
            {
                foreach (var later in _currentProject.Segments.Where(x => x.Start >= removedStart - 0.01))
                {
                    later.Start = Math.Round(Math.Max(0, later.Start - removedDur), 3);
                    later.End = Math.Round(Math.Max(later.Start + 0.25, later.End - removedDur), 3);
                }
            }

            _workspaceService.SaveProject(_currentProject);
            BindSegmentsToUi();
            TxtMiniStatus.Text = $"•  Đã xóa & dồn sát câu #{seg.Id} ({removedDur:0.00}s)";
            return;
        }

        if (seg == null) return;

        _syncingSelection = true;
        ListSegments.SelectedItem = seg;
        ListSegments.ScrollIntoView(seg);
        _syncingSelection = false;

        switch (action)
        {
            case "jump":
                SeekVideoTo(seg.Start);
                break;
            case "play":
                if (!string.IsNullOrWhiteSpace(seg.AudioFile))
                {
                    var fullPath = Path.Combine(_currentProject.WorkspaceDir, seg.AudioFile);
                    if (File.Exists(fullPath))
                    {
                        PauseVideo();
                        StopAudioPreview();
                        _audioPreviewPlayer.PlayFile(fullPath, volume: Math.Clamp(SliderDubVol.Value, 0.2, 1.5));
                    }
                }
                break;
            case "regen":
                StopAudioPreview();
                SetBusy(true, $"Đang tạo lại giọng câu #{seg.Id}...");
                try
                {
                    seg.VoiceId = CmbVoice.SelectedValue?.ToString() ?? seg.VoiceId;
                    SyncInputsToProject();
                    await _pipeline.SynthesizeSingleSegmentAsync(_currentProject, seg, _maxDubSpeed);
                    TimelineCtrl.LoadProject(_currentProject, seg.Id);
                    TxtMiniStatus.Text = $"•  Đã tạo lại câu #{seg.Id} ({seg.DurationDisplay})";
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "Lỗi tạo lại câu", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    SetBusy(false);
                    RefreshAllCounters();
                }
                break;
            case "split":
                BtnSplitSegment_Click(this, new RoutedEventArgs());
                break;
            case "delete":
                BtnDeleteSegment_Click(this, new RoutedEventArgs());
                break;
        }
    }
    private void TimelineCtrl_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            double step = e.Delta > 0 ? 12 : -12;
            SliderZoom.Value = Math.Clamp(SliderZoom.Value + step, SliderZoom.Minimum, SliderZoom.Maximum);
            e.Handled = true;
        }
    }
    // =========================================================================
    // THAO TÁC ĐOẠN VIDEO TRÊN TIMELINE (SPLIT, TRIM L/R, DUPLICATE, FLIP, MERGE, RIPPLE)
    // =========================================================================
    private VideoClipItem? GetActiveVideoClip()
    {
        if (_currentProject == null) return null;
        _currentProject.EnsureVideoClipsInitialized();

        if (_selectedVideoClip != null && _currentProject.VideoClips.Any(c => c.Id == _selectedVideoClip.Id))
            return _selectedVideoClip;

        int id = TimelineCtrl.SelectedVideoClipId;
        return _currentProject.VideoClips.FirstOrDefault(c => c.Id == id)
            ?? FindClipAtTimeline(TimelineCtrl.CurrentTime);
    }

    private void RepackVideoClips(bool forceRipple = false)
    {
        if (_currentProject == null) return;
        var ordered = _currentProject.VideoClips.OrderBy(c => c.TimelineStart).ThenBy(c => c.Id).ToList();

        if (_autoRippleEdit || forceRipple)
        {
            double cursor = 0;
            foreach (var c in ordered)
            {
                c.TimelineStart = Math.Round(cursor, 3);
                cursor += c.Duration;
            }
        }

        // Đồng bộ ngược TrimStart/TrimEnd khi chỉ còn 1 clip
        if (ordered.Count == 1)
        {
            _currentProject.TrimStart = ordered[0].SourceStart;
            _currentProject.TrimEnd = ordered[0].SourceEnd;
        }
        else
        {
            _currentProject.TrimStart = 0;
            _currentProject.TrimEnd = 0;
        }

        _currentProject.VideoClips = ordered;
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedClipId: _selectedVideoClip?.Id ?? ordered.FirstOrDefault()?.Id ?? -1);
        UpdateTimecodeDisplay(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
    }

    private void ShiftSubtitlesForRemovedRange(double cutStart, double cutEnd)
    {
        if (!_syncSubWithVideo || _currentProject == null) return;
        double removed = cutEnd - cutStart;
        if (removed <= 0.005) return;

        var toRemove = new List<SegmentItem>();
        foreach (var s in _currentProject.Segments)
        {
            if (s.End <= cutStart) continue;
            if (s.Start >= cutStart && s.End <= cutEnd)
            {
                toRemove.Add(s);
            }
            else if (s.Start >= cutEnd)
            {
                s.Start = Math.Round(Math.Max(0, s.Start - removed), 3);
                s.End = Math.Round(Math.Max(s.Start + 0.25, s.End - removed), 3);
            }
            else if (s.Start < cutStart && s.End > cutStart)
            {
                s.End = Math.Round(Math.Max(s.Start + 0.25, cutStart), 3);
            }
        }
        foreach (var r in toRemove) _currentProject.Segments.Remove(r);
        ListSegments.Items.Refresh();
    }

    private void TimelineCtrl_VideoClipChanged(object? sender, VideoClipItem clip)
    {
        _selectedVideoClip = clip;
        RepackVideoClips();
        TxtMiniStatus.Text = $"•  Đã chỉnh đoạn #{clip.Id}: nguồn {clip.SourceStart:0.00}s → {clip.SourceEnd:0.00}s (dài {clip.Duration:0.00}s)";
    }

    private void TimelineCtrl_VideoClipActionRequested(object? sender, (VideoClipItem Clip, string Action) e)
    {
        if (_currentProject == null || _isBusy) return;
        _selectedVideoClip = e.Clip;
        TimelineCtrl.SelectVideoClip(e.Clip.Id);

        switch (e.Action)
        {
            case "split_clip": SplitSelectedVideoClipAtPlayhead(); break;
            case "trim_left": TrimSelectedVideoClipLeft(); break;
            case "trim_right": TrimSelectedVideoClipRight(); break;
            case "duplicate_clip": DuplicateSelectedVideoClip(); break;
            case "flip_clip": ToggleFlipSelectedVideoClip(); break;
            case "mute_clip":
                PushUndoSnapshot();
                e.Clip.IsMuted = !e.Clip.IsMuted;
                RepackVideoClips(forceRipple: false);
                ApplyOriginalAudioVolume(FindClipAtTimeline(TimelineCtrl.CurrentTime), _activeLiveDubSegmentId != -1);
                TxtMiniStatus.Text = e.Clip.IsMuted ? $"•  Đã tắt tiếng đoạn video #{e.Clip.Id}" : $"•  Đã bật lại tiếng đoạn video #{e.Clip.Id}";
                break;
            case "vol_50":
            case "vol_100":
            case "vol_150":
            case "vol_200":
                PushUndoSnapshot();
                e.Clip.IsMuted = false;
                e.Clip.Volume = e.Action switch { "vol_50" => 0.5, "vol_150" => 1.5, "vol_200" => 2.0, _ => 1.0 };
                RepackVideoClips(forceRipple: false);
                ApplyOriginalAudioVolume(FindClipAtTimeline(TimelineCtrl.CurrentTime), _activeLiveDubSegmentId != -1);
                TxtMiniStatus.Text = $"•  Âm lượng đoạn video #{e.Clip.Id}: {e.Clip.Volume * 100:0}%";
                break;
            case "fade_0":
            case "fade_05":
            case "fade_10":
            case "fade_15":
                PushUndoSnapshot();
                double fSec = e.Action switch { "fade_05" => 0.5, "fade_10" => 1.0, "fade_15" => 1.5, _ => 0.0 };
                e.Clip.FadeInSec = fSec;
                e.Clip.FadeOutSec = fSec;
                RepackVideoClips(forceRipple: false);
                SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, FindClipAtTimeline(TimelineCtrl.CurrentTime));
                TxtMiniStatus.Text = fSec <= 0.01
                    ? $"•  Đã tắt Fade cho đoạn video #{e.Clip.Id}"
                    : $"•  Đã bật Fade In/Out {fSec:0.0}s cho đoạn video #{e.Clip.Id}";
                break;
            case "merge_clip": MergeSelectedVideoClipWithNext(); break;
            case "delete_clip": DeleteSelectedVideoClip(); break;
            case "reset_clips":
                _currentProject.VideoClips.Clear();
                _currentProject.TrimStart = 0;
                _currentProject.TrimEnd = 0;
                _currentProject.EnsureVideoClipsInitialized();
                _selectedVideoClip = _currentProject.VideoClips.FirstOrDefault();
                RepackVideoClips(forceRipple: true);
                TxtMiniStatus.Text = "•  Đã khôi phục toàn bộ đoạn video gốc";
                break;
        }
    }

    private void SplitSelectedVideoClipAtPlayhead()
    {
        PushUndoSnapshot();
        if (_currentProject == null) return;
        double t = TimelineCtrl.CurrentTime;
        var clip = _currentProject.VideoClips.FirstOrDefault(c => t > c.TimelineStart + 0.3 && t < c.TimelineEnd - 0.3);
        if (clip == null)
        {
            TxtMiniStatus.Text = "•  Đặt kim Playhead vào giữa một đoạn video để tách.";
            return;
        }

        double splitSrc = Math.Round(clip.SourceStart + (t - clip.TimelineStart) * clip.Speed, 3);
        int nextId = _currentProject.VideoClips.Max(c => c.Id) + 1;
        var second = new VideoClipItem
        {
            Id = nextId,
            Label = clip.Label,
            SourceStart = splitSrc,
            SourceEnd = clip.SourceEnd,
            TimelineStart = Math.Round(t, 3),
            Speed = clip.Speed,
            IsFlippedH = clip.IsFlippedH,
            IsMuted = clip.IsMuted,
            Volume = clip.Volume,
            FadeInSec = 0,
            FadeOutSec = clip.FadeOutSec
        };

        clip.SourceEnd = splitSrc;
        clip.FadeOutSec = 0;
        int idx = _currentProject.VideoClips.IndexOf(clip);
        _currentProject.VideoClips.Insert(idx + 1, second);
        _selectedVideoClip = second;
        RepackVideoClips(forceRipple: true);
        TxtMiniStatus.Text = $"•  Đã tách video tại {t:0.00}s thành đoạn #{clip.Id} và #{second.Id}";
    }

    private void TrimSelectedVideoClipLeft()
    {
        PushUndoSnapshot();
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        double t = TimelineCtrl.CurrentTime;
        if (t <= clip.TimelineStart + 0.1 || t >= clip.TimelineEnd - 0.3)
        {
            TxtMiniStatus.Text = "•  Đặt kim Playhead bên trong đoạn video để cắt phần bên trái.";
            return;
        }

        double cutStart = clip.TimelineStart;
        double newSrcStart = Math.Round(clip.SourceStart + (t - clip.TimelineStart) * clip.Speed, 3);
        clip.SourceStart = newSrcStart;
        if (_autoRippleEdit) ShiftSubtitlesForRemovedRange(cutStart, t);

        RepackVideoClips();
        SeekVideoTo(clip.TimelineStart);
        TxtMiniStatus.Text = $"•  Đã cắt bỏ phần bên trái Playhead của đoạn #{clip.Id}";
    }

    private void TrimSelectedVideoClipRight()
    {
        PushUndoSnapshot();
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        double t = TimelineCtrl.CurrentTime;
        if (t <= clip.TimelineStart + 0.3 || t >= clip.TimelineEnd - 0.1)
        {
            TxtMiniStatus.Text = "•  Đặt kim Playhead bên trong đoạn video để cắt phần bên phải.";
            return;
        }

        double oldEnd = clip.TimelineEnd;
        double newSrcEnd = Math.Round(clip.SourceStart + (t - clip.TimelineStart) * clip.Speed, 3);
        clip.SourceEnd = newSrcEnd;
        if (_autoRippleEdit) ShiftSubtitlesForRemovedRange(t, oldEnd);

        RepackVideoClips();
        TxtMiniStatus.Text = $"•  Đã cắt bỏ phần bên phải Playhead của đoạn #{clip.Id}";
    }

    private void DuplicateSelectedVideoClip()
    {
        PushUndoSnapshot();
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        int nextId = _currentProject.VideoClips.Max(c => c.Id) + 1;
        var clone = new VideoClipItem
        {
            Id = nextId,
            Label = $"{clip.Label} (Copy)",
            SourceStart = clip.SourceStart,
            SourceEnd = clip.SourceEnd,
            TimelineStart = clip.TimelineEnd,
            Speed = clip.Speed,
            IsFlippedH = clip.IsFlippedH,
            IsMuted = clip.IsMuted,
            Volume = clip.Volume,
            FadeInSec = clip.FadeInSec,
            FadeOutSec = clip.FadeOutSec
        };

        int idx = _currentProject.VideoClips.IndexOf(clip);
        _currentProject.VideoClips.Insert(idx + 1, clone);
        _selectedVideoClip = clone;
        RepackVideoClips(forceRipple: true);
        TxtMiniStatus.Text = $"•  Đã nhân đôi đoạn #{clip.Id} thành #{clone.Id}";
    }

    private void ToggleFlipSelectedVideoClip()
    {
        PushUndoSnapshot();
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        clip.IsFlippedH = !clip.IsFlippedH;
        RepackVideoClips(forceRipple: false);
        SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, FindClipAtTimeline(TimelineCtrl.CurrentTime));
        TxtMiniStatus.Text = clip.IsFlippedH
            ? $"•  Đã bật lật ngang (Mirror) cho đoạn #{clip.Id}"
            : $"•  Đã tắt lật ngang cho đoạn #{clip.Id}";
    }

    private void MergeSelectedVideoClipWithNext()
    {
        PushUndoSnapshot();
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        var ordered = _currentProject.VideoClips.OrderBy(c => c.TimelineStart).ToList();
        int idx = ordered.IndexOf(clip);
        if (idx < 0 || idx + 1 >= ordered.Count)
        {
            TxtMiniStatus.Text = "•  Không có đoạn video liền kề phía sau để gộp.";
            return;
        }

        var next = ordered[idx + 1];
        clip.SourceStart = Math.Min(clip.SourceStart, next.SourceStart);
        clip.SourceEnd = Math.Max(clip.SourceEnd, next.SourceEnd);
        _currentProject.VideoClips.Remove(next);
        RepackVideoClips(forceRipple: true);
        TxtMiniStatus.Text = $"•  Đã gộp đoạn #{clip.Id} và #{next.Id} thành 1 đoạn";
    }

    private void DeleteSelectedVideoClip()
    {
        PushUndoSnapshot();
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        if (_currentProject.VideoClips.Count <= 1)
        {
            TxtMiniStatus.Text = "•  Không thể xóa đoạn video cuối cùng. Hãy tách thành nhiều đoạn trước.";
            return;
        }

        double oldStart = clip.TimelineStart;
        double oldEnd = clip.TimelineEnd;
        _currentProject.VideoClips.Remove(clip);
        if (_autoRippleEdit) ShiftSubtitlesForRemovedRange(oldStart, oldEnd);

        _selectedVideoClip = _currentProject.VideoClips.FirstOrDefault();
        RepackVideoClips();
        SeekVideoTo(Math.Min(oldStart, GetEditedTotalDuration()));
        TxtMiniStatus.Text = $"•  Đã xóa đoạn video #{clip.Id}";
    }

    // Các sự kiện Click cho bộ nút trên thanh Transport
    private void BtnTimelineSplit_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedOverlay != null)
            SplitSelectedOverlayAtTime(TimelineCtrl.CurrentTime);
        else if (ListSegments.SelectedItem is SegmentItem)
            BtnSplitSegment_Click(sender, e);
        else
            SplitSelectedVideoClipAtPlayhead();
    }

    private void BtnTimelineTrimLeft_Click(object sender, RoutedEventArgs e) => TrimSelectedVideoClipLeft();
    private void BtnTimelineTrimRight_Click(object sender, RoutedEventArgs e) => TrimSelectedVideoClipRight();

    private void BtnTimelineCrop_Click(object sender, RoutedEventArgs e) => OpenCropDialog();

    private void BtnTimelineDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedOverlay != null)
            DuplicateSelectedOverlay();
        else
            DuplicateSelectedVideoClip();
    }

    private void BtnTimelineFlipH_Click(object sender, RoutedEventArgs e) => ToggleFlipSelectedVideoClip();

    private void BtnTimelineDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedOverlay != null)
            DeleteSelectedOverlay();
        else if (ListSegments.SelectedItem is SegmentItem)
            BtnDeleteSegment_Click(sender, e);
        else
            DeleteSelectedVideoClip();
    }

    private void BtnTimelineMerge_Click(object sender, RoutedEventArgs e) => MergeSelectedVideoClipWithNext();

    private void BtnTimelineSplitAll_Click(object sender, RoutedEventArgs e)
    {
        SplitSelectedVideoClipAtPlayhead();
        BtnSplitSegment_Click(sender, e);
    }

    private void BtnToggleSyncSub_Click(object sender, RoutedEventArgs e)
    {
        _syncSubWithVideo = BtnToggleSyncSub.IsChecked == true;
        TxtMiniStatus.Text = _syncSubWithVideo
            ? "•  Đã bật đồng bộ phụ đề khi cắt/xóa đoạn video"
            : "•  Đã tắt đồng bộ phụ đề theo video";
    }

    private void BtnToggleRipple_Click(object sender, RoutedEventArgs e)
    {
        _autoRippleEdit = BtnToggleRipple.IsChecked == true;
        TxtMiniStatus.Text = _autoRippleEdit
            ? "•  Đã bật Ripple: tự động dồn sát các đoạn sau khi cắt/xóa"
            : "•  Đã tắt Ripple: giữ nguyên vị trí các đoạn sau";
    }

    private void BtnToggleSnap_Click(object sender, RoutedEventArgs e)
    {
        TimelineCtrl.IsSnapEnabled = BtnToggleSnap.IsChecked == true;
        TxtMiniStatus.Text = TimelineCtrl.IsSnapEnabled
            ? "•  Đã bật Hít nam châm (Snap)"
            : "•  Đã tắt Hít nam châm (Snap)";
    }
    // =========================================================================
    // THANH PHÍM TẮT DƯỚI TIMELINE, UNDO/REDO & KÉO ĐỔI VỊ TRÍ CLIP
    // =========================================================================
    private sealed class TimelineSnapshot
    {
        public List<VideoClipItem> VideoClips { get; set; } = new();
        public System.Collections.ObjectModel.ObservableCollection<SegmentItem> Segments { get; set; } = new();
        public VideoCropConfig Crop { get; set; } = new();
        public VideoCanvasConfig Canvas { get; set; } = new();
        public VideoColorConfig ColorGrade { get; set; } = new();
        public List<VideoOverlayItem> Overlays { get; set; } = new();
        public List<SoundEffectCueItem> SfxCues { get; set; } = new();
        public bool OverlaysTrackVisible { get; set; } = true;
    }

    private TimelineSnapshot CaptureCurrentTimelineSnapshot() => new()
    {
        VideoClips = _currentProject?.VideoClips ?? new(),
        Segments = _currentProject?.Segments ?? new(),
        Crop = _currentProject?.Crop ?? new VideoCropConfig(),
        Canvas = _currentProject?.Canvas ?? new VideoCanvasConfig(),
        ColorGrade = _currentProject?.ColorGrade ?? new VideoColorConfig(),
        Overlays = _currentProject?.Overlays ?? new(),
        SfxCues = _currentProject?.SfxCues?.Select(c => new SoundEffectCueItem
        {
            Id = c.Id,
            SfxKey = c.SfxKey,
            Label = c.Label,
            TimelineStart = c.TimelineStart,
            Volume = c.Volume,
            FilePath = c.FilePath
        }).ToList() ?? new(),
        OverlaysTrackVisible = _currentProject?.OverlaysTrackVisible ?? true
    };

    private void PushUndoSnapshot()
    {
        if (_currentProject == null) return;
        _undoStack.Push(JsonSerializer.Serialize(CaptureCurrentTimelineSnapshot()));
        _redoStack.Clear();
    }

    private void ApplyTimelineSnapshot(string json)
    {
        if (_currentProject == null) return;
        var snap = JsonSerializer.Deserialize<TimelineSnapshot>(json);
        if (snap == null) return;

        int? prevOverlayId = _selectedOverlay?.Id;
        _currentProject.VideoClips = snap.VideoClips;
        _currentProject.Segments = snap.Segments;
        _currentProject.Crop = snap.Crop ?? new VideoCropConfig();
        _currentProject.Canvas = snap.Canvas ?? new VideoCanvasConfig();
        _currentProject.ColorGrade = snap.ColorGrade ?? new VideoColorConfig();
        _currentProject.Overlays = snap.Overlays ?? new();
        _currentProject.SfxCues = snap.SfxCues ?? new();
        _currentProject.OverlaysTrackVisible = snap.OverlaysTrackVisible;
        SyncLegacyBlurFieldsFromOverlays();
        SyncSfxUiFromProject();

        _selectedOverlay = prevOverlayId.HasValue
            ? _currentProject.Overlays.FirstOrDefault(o => o.Id == prevOverlayId.Value)
            : null;
        _selectedVideoClip = _selectedOverlay == null ? _currentProject.VideoClips.FirstOrDefault() : null;

        _workspaceService.SaveProject(_currentProject);
        BindSegmentsToUi();
        if (_selectedOverlay != null)
            TimelineCtrl.SelectOverlay(_selectedOverlay.Id);
        SyncCropVisualFromProject();
        RefreshVideoSpecsHeader();
        SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, FindClipAtTimeline(TimelineCtrl.CurrentTime));
        UpdateTimecodeDisplay(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
    }

    private void UndoTimelineEdit()
    {
        if (_currentProject == null || _undoStack.Count == 0)
        {
            TxtMiniStatus.Text = "•  Không có thao tác nào để hoàn tác.";
            return;
        }
        _redoStack.Push(JsonSerializer.Serialize(CaptureCurrentTimelineSnapshot()));
        ApplyTimelineSnapshot(_undoStack.Pop());
        TxtMiniStatus.Text = "•  Đã hoàn tác thao tác Timeline (Ctrl+Z)";
    }

    private void RedoTimelineEdit()
    {
        if (_currentProject == null || _redoStack.Count == 0) return;
        _undoStack.Push(JsonSerializer.Serialize(CaptureCurrentTimelineSnapshot()));
        ApplyTimelineSnapshot(_redoStack.Pop());
        TxtMiniStatus.Text = "•  Đã làm lại thao tác Timeline (Ctrl+Y)";
    }

    private void SetTimelineRazorMode(bool razorOn)
    {
        TimelineCtrl.IsRazorMode = razorOn;
        BtnModeRazor.IsChecked = razorOn;
        BtnModeSelect.IsChecked = !razorOn;
        TxtMiniStatus.Text = razorOn
            ? "•  Chế độ Dao cắt (B): click trực tiếp lên đoạn video để cắt đôi · bấm A hoặc Esc để thoát"
            : "•  Chế độ Con trỏ chọn (A)";
    }

    private void UpdateSelectedElementBar()
    {
        if (TxtSelectedElementInfo == null || PanelQuickClipActions == null) return;

        if (TabBtnStyle?.IsChecked == true)
        {
            if (SubTabBtnClipProps?.IsChecked == true)
                SyncClipInspectorFromSelection();
            else if (SubTabBtnOverlayProps?.IsChecked == true)
                SyncOverlayInspectorFromSelection();
        }

        if (_selectedOverlay != null)
        {
            string kindLabel = _selectedOverlay.Type switch
            {
                "Text" => $"Tiêu đề #{_selectedOverlay.Id}",
                "Image" => "Ảnh/Logo",
                "SolidBox" => $"Khối che #{_selectedOverlay.Id}",
                _ => $"Làm mờ #{_selectedOverlay.Id}"
            };
            TxtSelectedElementInfo.Text = $"{kindLabel} · {_selectedOverlay.Duration:0.0}s";
            TxtSelectedElementInfo.Visibility = Visibility.Visible;
            PanelQuickClipActions.Visibility = Visibility.Collapsed;

            if (PanelQuickOverlayActions != null)
            {
                PanelQuickOverlayActions.Visibility = Visibility.Visible;
                PanelQuickBoxColors.Visibility = _selectedOverlay.Type is "SolidBox" or "Text" ? Visibility.Visible : Visibility.Collapsed;
                PanelQuickImageTools.Visibility = _selectedOverlay.Type == "Image" ? Visibility.Visible : Visibility.Collapsed;
                BtnQuickLockImageAspect.IsChecked = _selectedOverlay.LockAspect;
                string extraBlur = _selectedOverlay.Type == "Blur" ? $" · Mờ {_selectedOverlay.BlurStrength}" : "";
                TxtQuickOverlayStyle.Text = $"{_selectedOverlay.Opacity * 100:0}%{extraBlur}";
            }
            return;
        }

        if (PanelQuickOverlayActions != null)
            PanelQuickOverlayActions.Visibility = Visibility.Collapsed;

        if (ListSegments.SelectedItem is SegmentItem seg)
        {
            TxtSelectedElementInfo.Text = $"Câu #{seg.Id} · {seg.SlotDuration:0.0}s";
            TxtSelectedElementInfo.Visibility = Visibility.Visible;
            PanelQuickClipActions.Visibility = Visibility.Collapsed;
            return;
        }

        var clip = GetActiveVideoClip();
        if (clip != null)
        {
            TxtSelectedElementInfo.Text = $"Clip #{clip.Id} · {clip.Duration:0.0}s";
            TxtSelectedElementInfo.Visibility = Visibility.Visible;
            TxtQuickClipSpeed.Text = $"{clip.Speed:0.00}x";
            string fadeShort = (clip.FadeInSec > 0.02 || clip.FadeOutSec > 0.02)
                ? $" · {Math.Max(clip.FadeInSec, clip.FadeOutSec):0.0}s"
                : "";
            TxtQuickClipVolFade.Text = $"{clip.Volume * 100:0}%{fadeShort}";
            TxtQuickClipMute.Text = clip.IsMuted ? "Đã tắt" : "Tiếng";
            PanelQuickClipActions.Visibility = Visibility.Visible;
            return;
        }

        TxtSelectedElementInfo.Text = "";
        TxtSelectedElementInfo.Visibility = Visibility.Collapsed;
        PanelQuickClipActions.Visibility = Visibility.Collapsed;
    }

    private void TimelineCtrl_VideoClipReordered(object? sender, (VideoClipItem Clip, int NewIndex) e)
    {
        if (_currentProject == null) return;
        PushUndoSnapshot();

        var ordered = _currentProject.VideoClips.OrderBy(c => c.TimelineStart).ToList();
        ordered.Remove(e.Clip);
        int idx = Math.Clamp(e.NewIndex, 0, ordered.Count);
        ordered.Insert(idx, e.Clip);

        _currentProject.VideoClips = ordered;
        _selectedVideoClip = e.Clip;
        RepackVideoClips(forceRipple: true);
        UpdateSelectedElementBar();
        TxtMiniStatus.Text = $"•  Đã chuyển đoạn video #{e.Clip.Id} sang vị trí #{idx + 1}";
    }

    private void BtnModeSelect_Click(object sender, RoutedEventArgs e) => SetTimelineRazorMode(false);
    private void BtnModeRazor_Click(object sender, RoutedEventArgs e) => SetTimelineRazorMode(true);
    private void BtnUndoTimeline_Click(object sender, RoutedEventArgs e) => UndoTimelineEdit();
    private void BtnRedoTimeline_Click(object sender, RoutedEventArgs e) => RedoTimelineEdit();

    private void BtnQuickClipSpeed_Click(object sender, RoutedEventArgs e)
    {
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        PushUndoSnapshot();
        double[] presets = { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };
        int curIdx = Array.FindIndex(presets, p => Math.Abs(p - clip.Speed) < 0.05);
        clip.Speed = presets[(curIdx + 1) % presets.Length];

        RepackVideoClips(forceRipple: true);
        UpdateSelectedElementBar();
        TxtMiniStatus.Text = $"•  Tốc độ đoạn video #{clip.Id}: {clip.Speed:0.00}x";
    }

    private void BtnQuickClipMute_Click(object sender, RoutedEventArgs e)
    {
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        PushUndoSnapshot();
        clip.IsMuted = !clip.IsMuted;
        RepackVideoClips(forceRipple: false);
        ApplyOriginalAudioVolume(FindClipAtTimeline(TimelineCtrl.CurrentTime), _activeLiveDubSegmentId != -1);
        UpdateSelectedElementBar();
        TxtMiniStatus.Text = clip.IsMuted
            ? $"•  Đã tắt tiếng đoạn video #{clip.Id}"
            : $"•  Đã bật lại tiếng đoạn video #{clip.Id}";
    }

    private void BtnQuickClipVolFade_Click(object sender, RoutedEventArgs e)
    {
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        _syncingClipAudioPopup = true;
        _clipAudioPopupPushedUndo = false;
        double maxHalfDur = Math.Max(0.2, Math.Min(5.0, Math.Round(clip.Duration * 0.5, 1)));
        TxtPopupClipTitle.Text = $"ÂM LƯỢNG & FADE CLIP #{clip.Id}";
        SliderClipVolume.Value = Math.Clamp(clip.Volume, 0, 2.0);
        SliderClipFadeIn.Maximum = maxHalfDur;
        SliderClipFadeOut.Maximum = maxHalfDur;
        SliderClipFadeIn.Value = Math.Clamp(clip.FadeInSec, 0, maxHalfDur);
        SliderClipFadeOut.Value = Math.Clamp(clip.FadeOutSec, 0, maxHalfDur);
        TxtClipVolPopupVal.Text = $"{SliderClipVolume.Value * 100:0}%";
        TxtClipFadeInVal.Text = $"{SliderClipFadeIn.Value:0.1}s";
        TxtClipFadeOutVal.Text = $"{SliderClipFadeOut.Value:0.1}s";
        _syncingClipAudioPopup = false;

        PopupClipAudioFade.IsOpen = !PopupClipAudioFade.IsOpen;
    }

    private void SliderClipVolFade_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingClipAudioPopup || !IsLoaded || _currentProject == null) return;
        var clip = GetActiveVideoClip();
        if (clip == null) return;

        if (!_clipAudioPopupPushedUndo)
        {
            PushUndoSnapshot();
            _clipAudioPopupPushedUndo = true;
        }

        clip.Volume = Math.Round(SliderClipVolume.Value, 2);
        if (clip.Volume > 0.02 && clip.IsMuted)
            clip.IsMuted = false;

        clip.FadeInSec = Math.Round(SliderClipFadeIn.Value, 2);
        clip.FadeOutSec = Math.Round(SliderClipFadeOut.Value, 2);

        TxtClipVolPopupVal.Text = $"{clip.Volume * 100:0}%";
        TxtClipFadeInVal.Text = $"{clip.FadeInSec:0.1}s";
        TxtClipFadeOutVal.Text = $"{clip.FadeOutSec:0.1}s";

        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedClipId: clip.Id);
        UpdateSelectedElementBar();

        var curClip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
        SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, curClip);
        ApplyOriginalAudioVolume(curClip, _activeLiveDubSegmentId != -1);
    }

    private void BtnResetClipVolFade_Click(object sender, RoutedEventArgs e)
    {
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        PushUndoSnapshot();
        _syncingClipAudioPopup = true;
        clip.Volume = 1.0;
        clip.FadeInSec = 0.0;
        clip.FadeOutSec = 0.0;
        clip.IsMuted = false;
        SliderClipVolume.Value = 1.0;
        SliderClipFadeIn.Value = 0.0;
        SliderClipFadeOut.Value = 0.0;
        TxtClipVolPopupVal.Text = "100%";
        TxtClipFadeInVal.Text = "0.0s";
        TxtClipFadeOutVal.Text = "0.0s";
        _syncingClipAudioPopup = false;

        RepackVideoClips(forceRipple: false);
        var curClip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
        SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, curClip);
        ApplyOriginalAudioVolume(curClip, _activeLiveDubSegmentId != -1);
        TxtMiniStatus.Text = $"•  Đã đặt lại âm lượng 100% & tắt Fade cho đoạn #{clip.Id}";
    }

    private void ListSegments_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || _currentProject == null) return;
        if (ListSegments.SelectedItem is SegmentItem seg)
        {
            _selectedOverlay = null;
            _selectedVideoClip = null;
            TimelineCtrl.HighlightSegment(seg.Id);
            SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
            UpdateSelectedElementBar();
            SeekVideoTo(seg.Start);
        }
    }

    private void CardTranslatedText_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        RefreshAllCounters();
    }

    private void TxtSearchSub_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearchSub.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilterToList();
    }

    private void BtnToggleReplaceBar_Click(object sender, RoutedEventArgs e)
    {
        if (PanelFindReplaceBar == null) return;
        bool show = PanelFindReplaceBar.Visibility != Visibility.Visible;
        PanelFindReplaceBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (BtnToggleReplaceBar != null) BtnToggleReplaceBar.IsChecked = show;
        if (show)
        {
            if (string.IsNullOrWhiteSpace(TxtSearchSub.Text))
                TxtSearchSub.Focus();
            else
                TxtReplaceWith.Focus();
        }
    }

    private void TxtReplaceWith_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TxtReplacePlaceholder != null)
            TxtReplacePlaceholder.Visibility = string.IsNullOrEmpty(TxtReplaceWith.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnReplaceSelected_Click(object sender, RoutedEventArgs e) =>
        ExecuteSubtitleFindReplace(replaceAll: false);

    private void BtnReplaceAll_Click(object sender, RoutedEventArgs e) =>
        ExecuteSubtitleFindReplace(replaceAll: true);

    private void ExecuteSubtitleFindReplace(bool replaceAll)
    {
        if (_currentProject == null || _currentProject.Segments.Count == 0) return;
        string findText = TxtSearchSub.Text;
        if (string.IsNullOrEmpty(findText))
        {
            MessageBox.Show("Hãy nhập từ hoặc cụm từ cần tìm vào ô Tìm kiếm phía trên trước.", "Thiếu từ cần tìm", MessageBoxButton.OK, MessageBoxImage.Information);
            TxtSearchSub.Focus();
            return;
        }

        string replaceText = TxtReplaceWith.Text ?? string.Empty;
        var comparison = ChkReplaceMatchCase?.IsChecked == true
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        IEnumerable<SegmentItem> candidates = replaceAll
            ? _currentProject.Segments
            : (ListSegments.SelectedItem is SegmentItem sel ? new[] { sel } : Array.Empty<SegmentItem>());

        var toModify = candidates
            .Where(s =>
                (!string.IsNullOrEmpty(s.TranslatedText) && s.TranslatedText.Contains(findText, comparison)) ||
                (string.IsNullOrEmpty(s.TranslatedText) && !string.IsNullOrEmpty(s.OriginalText) && s.OriginalText.Contains(findText, comparison)))
            .ToList();

        if (toModify.Count == 0)
        {
            TxtMiniStatus.Text = replaceAll
                ? $"•  Không tìm thấy câu nào chứa '{findText}'."
                : $"•  Câu đang chọn không chứa '{findText}'.";
            return;
        }

        PushUndoSnapshot();
        foreach (var seg in toModify)
        {
            if (!string.IsNullOrEmpty(seg.TranslatedText))
            {
                seg.TranslatedText = seg.TranslatedText.Replace(findText, replaceText, comparison);
                seg.TtsCacheHash = string.Empty;
                seg.Status = "translated";
            }
            else if (!string.IsNullOrEmpty(seg.OriginalText))
            {
                seg.OriginalText = seg.OriginalText.Replace(findText, replaceText, comparison);
            }
        }

        _workspaceService.SaveProject(_currentProject);
        ListSegments.Items.Refresh();
        ApplyFilterToList();
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        RefreshAllCounters();
        TxtMiniStatus.Text = $"•  Đã thay thế '{findText}' → '{replaceText}' trên {toModify.Count} câu (Ctrl+Z để hoàn tác · bấm 'Tạo giọng thiếu' để đọc lại câu vừa sửa)";
    }

    // =========================================================================
    // NHẠC NỀN THÊM BÊN NGOÀI (CUSTOM BGM + AUTO-DUCKING)
    // =========================================================================
    private void SyncCustomBgmUiFromProject()
    {
        if (TxtCustomBgmName == null || PanelCustomBgmControls == null) return;
        string? relOrFull = _currentProject?.CustomBgmPath;
        string? fullPath = null;
        if (_currentProject != null && !string.IsNullOrWhiteSpace(relOrFull))
        {
            fullPath = Path.IsPathRooted(relOrFull)
                ? relOrFull
                : Path.Combine(_currentProject.WorkspaceDir, relOrFull);
        }

        bool hasBgm = !string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath);
        if (!hasBgm || _currentProject == null)
        {
            TxtCustomBgmName.Text = "Chưa chọn tệp (.mp3 / .wav)";
            TxtCustomBgmName.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7A7A88"));
            PanelCustomBgmControls.Visibility = Visibility.Collapsed;
            if (BtnPreviewCustomBgm != null) BtnPreviewCustomBgm.Visibility = Visibility.Collapsed;
            if (BtnClearCustomBgm != null) BtnClearCustomBgm.Visibility = Visibility.Collapsed;
            return;
        }

        TxtCustomBgmName.Text = Path.GetFileName(fullPath);
        TxtCustomBgmName.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6EE7B7"));
        PanelCustomBgmControls.Visibility = Visibility.Visible;
        if (BtnPreviewCustomBgm != null) BtnPreviewCustomBgm.Visibility = Visibility.Visible;
        if (BtnClearCustomBgm != null) BtnClearCustomBgm.Visibility = Visibility.Visible;

        _syncingStyleControls = true;
        SliderCustomBgmVol.Value = Math.Clamp(_currentProject.CustomBgmVolume, 0.0, 0.80);
        TxtCustomBgmVol.Text = $"{_currentProject.CustomBgmVolume * 100:0}%";
        ChkCustomBgmDuck.IsChecked = _currentProject.CustomBgmAutoDuck;
        _syncingStyleControls = false;
    }

    private void BtnSelectCustomBgm_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null)
        {
            MessageBox.Show("Hãy nhập video vào dự án trước khi chọn nhạc nền.", "Chưa có video", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Chọn tệp Nhạc nền (.mp3, .wav, .m4a, .flac, .ogg)",
            Filter = "Tệp âm thanh (*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg)|*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg|Tất cả tệp (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) != true)
            return;

        AttachCustomBgmFromPath(dlg.FileName);
    }

    private void AttachCustomBgmFromPath(string audioFilePath)
    {
        if (_currentProject == null) return;

        try
        {
            var audioDir = Path.Combine(_currentProject.WorkspaceDir, "audio");
            Directory.CreateDirectory(audioDir);

            string ext = Path.GetExtension(audioFilePath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".mp3";
            string safeBase = Path.GetFileNameWithoutExtension(audioFilePath);
            foreach (var c in Path.GetInvalidFileNameChars())
                safeBase = safeBase.Replace(c, '_');

            string destName = $"custom_bgm_{safeBase}{ext}";
            string destFull = Path.Combine(audioDir, destName);
            File.Copy(audioFilePath, destFull, overwrite: true);

            _currentProject.CustomBgmPath = Path.Combine("audio", destName);
            if (_currentProject.CustomBgmVolume <= 0.005)
                _currentProject.CustomBgmVolume = 0.18;
            _workspaceService.SaveProject(_currentProject);
            SyncCustomBgmUiFromProject();
            TxtMiniStatus.Text = $"•  Đã gắn nhạc nền '{Path.GetFileName(audioFilePath)}' ({_currentProject.CustomBgmVolume * 100:0}% · Auto-Ducking bật)";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể nạp tệp nhạc nền:\n{ex.Message}", "Lỗi nhạc nền", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnPreviewCustomBgm_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || string.IsNullOrWhiteSpace(_currentProject.CustomBgmPath)) return;
        if (_audioPreviewPlayer.IsPlaying)
        {
            _audioPreviewPlayer.Stop();
            return;
        }

        string full = Path.IsPathRooted(_currentProject.CustomBgmPath)
            ? _currentProject.CustomBgmPath
            : Path.Combine(_currentProject.WorkspaceDir, _currentProject.CustomBgmPath);
        if (!File.Exists(full)) return;

        PauseVideo();
        StopAudioPreview();
        _audioPreviewPlayer.PlayFile(full, volume: Math.Clamp(_currentProject.CustomBgmVolume * 1.5, 0.15, 1.2));
        TxtMiniStatus.Text = $"•  Đang nghe thử nhạc nền: {Path.GetFileName(full)} (bấm ▶ lần nữa để dừng)";
    }

    private void BtnClearCustomBgm_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        _audioPreviewPlayer.Stop();
        _currentProject.CustomBgmPath = string.Empty;
        _workspaceService.SaveProject(_currentProject);
        SyncCustomBgmUiFromProject();
        TxtMiniStatus.Text = "•  Đã gỡ nhạc nền ngoài khỏi dự án";
    }

    private void CustomBgmParam_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingStyleControls || !IsLoaded || _currentProject == null) return;
        _currentProject.CustomBgmVolume = Math.Round(SliderCustomBgmVol.Value, 2);
        _currentProject.CustomBgmAutoDuck = ChkCustomBgmDuck.IsChecked == true;
        if (TxtCustomBgmVol != null)
            TxtCustomBgmVol.Text = $"{_currentProject.CustomBgmVolume * 100:0}%";
        _workspaceService.SaveProject(_currentProject);
    }

    // =========================================================================
    // KHO HIỆU ỨNG ÂM THANH SFX REVIEW (CHÈN TẠI PLAYHEAD + PHÁT LIVE + XUẤT)
    // =========================================================================
    private void SyncSfxUiFromProject()
    {
        if (TxtSfxCueSummary == null || BtnClearSfxCues == null) return;
        int count = _currentProject?.SfxCues?.Count ?? 0;
        if (count == 0 || _currentProject == null)
        {
            TxtSfxCueSummary.Text = "";
            TxtSfxCueSummary.Visibility = Visibility.Collapsed;
            BtnClearSfxCues.Visibility = Visibility.Collapsed;
            return;
        }

        var latest = _currentProject.SfxCues!
            .OrderByDescending(c => c.Id)
            .First();
        TxtSfxCueSummary.Text = $"Đã chèn {count} hiệu ứng ({latest.Label} @ {latest.TimelineStart:0.1}s)";
        TxtSfxCueSummary.Visibility = Visibility.Visible;
        BtnClearSfxCues.Visibility = Visibility.Visible;
    }

    private void BtnInsertReviewSfx_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string sfxKey) return;

        string wavPath;
        try
        {
            wavPath = ReviewSfxGenerator.EnsureSfxWavGenerated(_workspaceService.AppDataRoot, sfxKey);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể khởi tạo hiệu ứng âm thanh:\n{ex.Message}", "Lỗi SFX", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Luôn phát nghe thử tức thì ngay khi bấm
        _audioPreviewPlayer.Stop();
        _audioPreviewPlayer.PlayFile(wavPath, volume: 0.80);

        if (_currentProject == null)
        {
            TxtMiniStatus.Text = $"•  Đang nghe thử hiệu ứng SFX '{sfxKey}' (nhập video để chèn vào mốc Playhead)";
            return;
        }

        var preset = ReviewSfxGenerator.Catalog.FirstOrDefault(p => string.Equals(p.Key, sfxKey, StringComparison.OrdinalIgnoreCase));
        string label = preset != null ? $"{preset.Emoji} {preset.DisplayName}" : sfxKey;
        double atSec = Math.Round(Math.Max(0.0, TimelineCtrl.CurrentTime), 3);

        PushUndoSnapshot();
        _currentProject.SfxCues ??= new List<SoundEffectCueItem>();
        int nextId = _currentProject.SfxCues.Count == 0 ? 1 : _currentProject.SfxCues.Max(x => x.Id) + 1;
        _currentProject.SfxCues.Add(new SoundEffectCueItem
        {
            Id = nextId,
            SfxKey = sfxKey,
            Label = label,
            TimelineStart = atSec,
            Volume = 0.72,
            FilePath = wavPath
        });

        _workspaceService.SaveProject(_currentProject);
        SyncSfxUiFromProject();
        TxtMiniStatus.Text = $"•  Đã chèn hiệu ứng {label} tại {atSec:0.2}s (hỗ trợ phát trực tiếp, xuất Video, xuất Nháp CapCut & Ctrl+Z)";
    }

    private void BtnClearSfxCues_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject?.SfxCues == null || _currentProject.SfxCues.Count == 0) return;
        PushUndoSnapshot();
        _currentProject.SfxCues.Clear();
        _workspaceService.SaveProject(_currentProject);
        SyncSfxUiFromProject();
        TxtMiniStatus.Text = "•  Đã xóa toàn bộ hiệu ứng SFX khỏi dự án (bấm Ctrl+Z để hoàn tác)";
    }

    private void PreMarkPastLiveSfxCues(double startTimelineSec)
    {
        _playedLiveSfxIds.Clear();
        if (_currentProject?.SfxCues == null) return;
        foreach (var c in _currentProject.SfxCues)
        {
            if (c.TimelineStart < startTimelineSec - 0.08)
                _playedLiveSfxIds.Add(c.Id);
        }
    }

    private void SyncLiveSfxCues(double timelineSec)
    {
        if (!_isPlaying || _compareOriginal || _dubTrackMuted || _currentProject?.SfxCues is not { Count: > 0 })
            return;

        foreach (var cue in _currentProject.SfxCues)
        {
            if (_playedLiveSfxIds.Contains(cue.Id)) continue;
            if (timelineSec >= cue.TimelineStart - 0.03 && timelineSec <= cue.TimelineStart + 0.22)
            {
                _playedLiveSfxIds.Add(cue.Id);
                string path = !string.IsNullOrWhiteSpace(cue.FilePath) && File.Exists(cue.FilePath)
                    ? cue.FilePath
                    : ReviewSfxGenerator.EnsureSfxWavGenerated(_workspaceService.AppDataRoot, cue.SfxKey);
                if (File.Exists(path))
                    _liveSfxPlayer.PlayFile(path, volume: Math.Clamp(cue.Volume, 0.1, 1.5));
                break;
            }
        }
    }

    private void FilterChip_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilterToList();
    }

        private void BtnToggleShowOriginal_Click(object sender, RoutedEventArgs e)
    {
        if (ListSegments == null) return;
        bool showOrig = BtnToggleShowOriginal?.IsChecked == true;
        ListSegments.Tag = showOrig ? "ShowOrig" : "HideOrig";
        TxtMiniStatus.Text = showOrig
            ? "•  Đang hiện dòng ngoại ngữ gốc trong danh sách phụ đề"
            : "•  Đã ẩn dòng ngoại ngữ gốc cho gọn kịch bản";
    }

    private void RightTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingRightTab) return;

        bool showSubList = TabBtnSubtitles?.IsChecked == true;
        bool showCaptionStyle = TabBtnCaptionStyle?.IsChecked == true;
        bool showInspector = TabBtnStyle?.IsChecked == true;

        PanelRightSubtitles.Visibility = showSubList ? Visibility.Visible : Visibility.Collapsed;
        PanelRightStyle.Visibility = showSubList ? Visibility.Collapsed : Visibility.Visible;

        if (PanelInspectorContextBar != null)
            PanelInspectorContextBar.Visibility = showInspector ? Visibility.Visible : Visibility.Collapsed;

        if (showSubList) return;

        _syncingRightTab = true;
        try
        {
            if (showCaptionStyle)
            {
                if (SubTabBtnSubtitleStyle != null)
                    SubTabBtnSubtitleStyle.IsChecked = true;
            }
            else if (showInspector)
            {
                // Tự động hiển thị đúng Inspector theo đối tượng đang chọn trên Timeline/Video
                if (_selectedOverlay != null)
                {
                    SubTabBtnOverlayProps.IsChecked = true;
                }
                else if (_selectedVideoClip != null)
                {
                    SubTabBtnClipProps.IsChecked = true;
                }
                else if (SubTabBtnClipProps.IsChecked != true &&
                         SubTabBtnOverlayProps.IsChecked != true &&
                         SubTabBtnColorGrade.IsChecked != true)
                {
                    SubTabBtnClipProps.IsChecked = true;
                }
            }
        }
        finally
        {
            _syncingRightTab = false;
        }

        RefreshActivePropertySubTab();
    }

    private void RightPropertySubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingRightTab) return;
        RefreshActivePropertySubTab();
    }

    private void OpenOrSyncPropertySubTab(string subTab, bool forceOpenStyleTab = false)
    {
        if (!IsLoaded) return;

        // Nhánh Kiểu chữ phụ đề nay thuộc Tab 2 (TabBtnCaptionStyle)
        if (string.Equals(subTab, "Subtitle", StringComparison.OrdinalIgnoreCase))
        {
            if (forceOpenStyleTab && TabBtnCaptionStyle != null)
            {
                _syncingRightTab = true;
                TabBtnCaptionStyle.IsChecked = true;
                PanelRightSubtitles.Visibility = Visibility.Collapsed;
                PanelRightStyle.Visibility = Visibility.Visible;
                if (PanelInspectorContextBar != null)
                    PanelInspectorContextBar.Visibility = Visibility.Collapsed;
                if (SubTabBtnSubtitleStyle != null)
                    SubTabBtnSubtitleStyle.IsChecked = true;
                _syncingRightTab = false;
                RefreshActivePropertySubTab();
            }
            else if (TabBtnCaptionStyle?.IsChecked == true)
            {
                SyncStyleSlidersFromModel();
            }
            return;
        }

        // Các nhánh Clip / Overlay / Color thuộc Tab 3 (TabBtnStyle)
        _syncingRightTab = true;
        try
        {
            if (forceOpenStyleTab)
            {
                TabBtnStyle.IsChecked = true;
                PanelRightSubtitles.Visibility = Visibility.Collapsed;
                PanelRightStyle.Visibility = Visibility.Visible;
                if (PanelInspectorContextBar != null)
                    PanelInspectorContextBar.Visibility = Visibility.Visible;
            }

            if (TabBtnStyle.IsChecked != true)
                return;

            switch (subTab)
            {
                case "Clip":
                    SubTabBtnClipProps.IsChecked = true;
                    break;
                case "Overlay":
                    SubTabBtnOverlayProps.IsChecked = true;
                    break;
                case "Color":
                    SubTabBtnColorGrade.IsChecked = true;
                    break;
            }
        }
        finally
        {
            _syncingRightTab = false;
        }

        RefreshActivePropertySubTab();
    }

    private void RefreshActivePropertySubTab()
    {
        if (PanelSubtitleStyleSection == null ||
            PanelClipPropsSection == null ||
            PanelOverlayPropsSection == null ||
            PanelColorGradeSection == null)
        {
            return;
        }

        bool isCaptionTab = TabBtnCaptionStyle?.IsChecked == true;
        bool showSubStyle = isCaptionTab;
        bool showClip = !isCaptionTab && SubTabBtnClipProps.IsChecked == true;
        bool showOverlay = !isCaptionTab && SubTabBtnOverlayProps.IsChecked == true;
        bool showColor = !isCaptionTab && SubTabBtnColorGrade.IsChecked == true;

        // Dự phòng: nếu ở Tab Thuộc tính mà chưa chọn nhánh con nào thì mặc định hiện Đoạn Clip
        if (!isCaptionTab && !showClip && !showOverlay && !showColor)
        {
            showClip = true;
            _syncingRightTab = true;
            SubTabBtnClipProps.IsChecked = true;
            _syncingRightTab = false;
        }

        PanelSubtitleStyleSection.Visibility = showSubStyle ? Visibility.Visible : Visibility.Collapsed;
        PanelClipPropsSection.Visibility = showClip ? Visibility.Visible : Visibility.Collapsed;
        PanelOverlayPropsSection.Visibility = showOverlay ? Visibility.Visible : Visibility.Collapsed;
        PanelColorGradeSection.Visibility = showColor ? Visibility.Visible : Visibility.Collapsed;

        if (showSubStyle) SyncStyleSlidersFromModel();
        else if (showClip) SyncClipInspectorFromSelection();
        else if (showOverlay) SyncOverlayInspectorFromSelection();
        else if (showColor) SyncColorGradeSlidersFromProject();
    }

    private void BtnOpenClipInspector_Click(object sender, RoutedEventArgs e) =>
        OpenOrSyncPropertySubTab("Clip", forceOpenStyleTab: true);

    private void BtnOpenOverlayInspector_Click(object sender, RoutedEventArgs e) =>
        OpenOrSyncPropertySubTab("Overlay", forceOpenStyleTab: true);

    // =========================================================================
    // GIAI ĐOẠN 4: INSPECTOR ĐA NGỮ CẢNH (ĐOẠN CLIP & LỚP PHỦ TIMELINE)
    // =========================================================================
    private void SyncClipInspectorFromSelection()
    {
        if (PanelInspectorClipEmpty == null || PanelInspectorClipActive == null) return;
        var clip = _hasVideoLoaded ? GetActiveVideoClip() : null;
        if (clip == null || _currentProject == null)
        {
            PanelInspectorClipEmpty.Visibility = Visibility.Visible;
            PanelInspectorClipActive.Visibility = Visibility.Collapsed;
            return;
        }

        PanelInspectorClipEmpty.Visibility = Visibility.Collapsed;
        PanelInspectorClipActive.Visibility = Visibility.Visible;

        _syncingInspectorClip = true;
        _inspectorClipPushedUndo = false;

        TxtInspectorClipTitle.Text = $"🎬 ĐOẠN VIDEO #{clip.Id}";
        string tStart = TimeSpan.FromSeconds(Math.Max(0, clip.TimelineStart)).ToString(@"mm\:ss\.ff");
        string tEnd = TimeSpan.FromSeconds(Math.Max(0, clip.TimelineEnd)).ToString(@"mm\:ss\.ff");
        TxtInspectorClipSpan.Text = $"Timeline: {tStart} → {tEnd} ({clip.Duration:0.00}s)";
        TxtInspectorClipSourceSpan.Text = $"Nguồn gốc: {clip.SourceStart:0.00}s → {clip.SourceEnd:0.00}s";

        SliderInspectorClipSpeed.Value = Math.Clamp(clip.Speed, 0.25, 3.0);
        TxtInspectorClipSpeedVal.Text = $"{clip.Speed:0.00}x";

        SliderInspectorClipVol.Value = Math.Clamp(clip.Volume, 0.0, 2.0);
        TxtInspectorClipVolVal.Text = $"{clip.Volume * 100:0}%";
        ChkInspectorClipMute.IsChecked = clip.IsMuted;

        double maxHalfDur = Math.Max(0.2, Math.Min(5.0, Math.Round(clip.Duration * 0.5, 1)));
        SliderInspectorClipFadeIn.Maximum = maxHalfDur;
        SliderInspectorClipFadeOut.Maximum = maxHalfDur;
        SliderInspectorClipFadeIn.Value = Math.Clamp(clip.FadeInSec, 0.0, maxHalfDur);
        SliderInspectorClipFadeOut.Value = Math.Clamp(clip.FadeOutSec, 0.0, maxHalfDur);
        TxtInspectorClipFadeInVal.Text = $"{clip.FadeInSec:0.1}s";
        TxtInspectorClipFadeOutVal.Text = $"{clip.FadeOutSec:0.1}s";

        ChkInspectorClipFlipH.IsChecked = clip.IsFlippedH;
        _syncingInspectorClip = false;
    }

    private void SliderInspectorClipSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingInspectorClip || !IsLoaded || _currentProject == null) return;
        var clip = GetActiveVideoClip();
        if (clip == null) return;

        if (!_inspectorClipPushedUndo)
        {
            PushUndoSnapshot();
            _inspectorClipPushedUndo = true;
        }

        clip.Speed = Math.Round(SliderInspectorClipSpeed.Value, 2);
        TxtInspectorClipSpeedVal.Text = $"{clip.Speed:0.00}x";
        RepackVideoClips(forceRipple: true);
    }

    private void BtnInspectorClipSpeedPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || (sender as FrameworkElement)?.Tag is not string raw) return;
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double spd))
            return;

        var clip = GetActiveVideoClip();
        if (clip == null) return;

        PushUndoSnapshot();
        clip.Speed = Math.Clamp(spd, 0.25, 4.0);
        _inspectorClipPushedUndo = false;
        RepackVideoClips(forceRipple: true);
        SyncClipInspectorFromSelection();
        TxtMiniStatus.Text = $"•  Tốc độ đoạn video #{clip.Id}: {clip.Speed:0.00}x";
    }

    private void SliderInspectorClipAudio_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingInspectorClip || !IsLoaded || _currentProject == null) return;
        var clip = GetActiveVideoClip();
        if (clip == null) return;

        if (!_inspectorClipPushedUndo)
        {
            PushUndoSnapshot();
            _inspectorClipPushedUndo = true;
        }

        clip.Volume = Math.Round(SliderInspectorClipVol.Value, 2);
        if (clip.Volume > 0.02 && clip.IsMuted)
        {
            clip.IsMuted = false;
            _syncingInspectorClip = true;
            ChkInspectorClipMute.IsChecked = false;
            _syncingInspectorClip = false;
        }
        clip.FadeInSec = Math.Round(SliderInspectorClipFadeIn.Value, 2);
        clip.FadeOutSec = Math.Round(SliderInspectorClipFadeOut.Value, 2);

        TxtInspectorClipVolVal.Text = $"{clip.Volume * 100:0}%";
        TxtInspectorClipFadeInVal.Text = $"{clip.FadeInSec:0.1}s";
        TxtInspectorClipFadeOutVal.Text = $"{clip.FadeOutSec:0.1}s";

        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedClipId: clip.Id);
        var curClip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
        SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, curClip);
        ApplyOriginalAudioVolume(curClip, _activeLiveDubSegmentId != -1);
    }

    private void ChkInspectorClipToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingInspectorClip || !IsLoaded || _currentProject == null) return;
        var clip = GetActiveVideoClip();
        if (clip == null) return;

        PushUndoSnapshot();
        clip.IsMuted = ChkInspectorClipMute.IsChecked == true;
        clip.IsFlippedH = ChkInspectorClipFlipH.IsChecked == true;

        RepackVideoClips(forceRipple: false);
        var curClip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
        SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, curClip);
        ApplyOriginalAudioVolume(curClip, _activeLiveDubSegmentId != -1);
    }

    private void BtnInspectorResetClip_Click(object sender, RoutedEventArgs e)
    {
        var clip = GetActiveVideoClip();
        if (_currentProject == null || clip == null) return;

        PushUndoSnapshot();
        clip.Speed = 1.0;
        clip.Volume = 1.0;
        clip.IsMuted = false;
        clip.FadeInSec = 0.0;
        clip.FadeOutSec = 0.0;
        clip.IsFlippedH = false;

        RepackVideoClips(forceRipple: true);
        var curClip = FindClipAtTimeline(TimelineCtrl.CurrentTime);
        SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, curClip);
        ApplyOriginalAudioVolume(curClip, _activeLiveDubSegmentId != -1);
        SyncClipInspectorFromSelection();
        TxtMiniStatus.Text = $"•  Đã khôi phục toàn bộ tốc độ, âm thanh & hướng hình gốc cho đoạn #{clip.Id}";
    }

    private void SyncOverlayInspectorFromSelection()
    {
        if (PanelInspectorOvEmpty == null || PanelInspectorOvActive == null) return;
        var ov = _selectedOverlay;
        if (ov == null || _currentProject == null)
        {
            PanelInspectorOvEmpty.Visibility = Visibility.Visible;
            PanelInspectorOvActive.Visibility = Visibility.Collapsed;
            return;
        }

        PanelInspectorOvEmpty.Visibility = Visibility.Collapsed;
        PanelInspectorOvActive.Visibility = Visibility.Visible;

        _syncingInspectorOverlay = true;
        _inspectorOverlayPushedUndo = false;

        string typePrefix = ov.Type switch
        {
            "Text" => "𝐓 CHỮ TIÊU ĐỀ",
            "Image" => "🖼 ẢNH / LOGO",
            "SolidBox" => "■ KHỐI MÀU CHE",
            _ => "▓ KHUNG LÀM MỜ"
        };
        TxtInspectorOvTitle.Text = $"{typePrefix} #{ov.Id}";
        ChkInspectorOvEnabled.IsChecked = ov.IsEnabled;

        double totalDur = Math.Max(1.0, GetEditedTotalDuration());
        SliderInspectorOvStart.Maximum = Math.Max(0.5, totalDur - 0.2);
        SliderInspectorOvEnd.Maximum = Math.Max(0.5, totalDur);
        SliderInspectorOvStart.Value = Math.Clamp(ov.Start, 0, SliderInspectorOvStart.Maximum);
        SliderInspectorOvEnd.Value = Math.Clamp(ov.End, 0.2, SliderInspectorOvEnd.Maximum);
        TxtInspectorOvStartVal.Text = $"{ov.Start:0.00}s";
        TxtInspectorOvEndVal.Text = $"{ov.End:0.00}s";
        TxtInspectorOvTimingVal.Text = $"{ov.Start:0.00}s → {ov.End:0.00}s ({ov.Duration:0.00}s)";

        SliderInspectorOvOpacity.Value = Math.Clamp(ov.Opacity, 0.10, 1.0);
        TxtInspectorOvOpacityVal.Text = $"{ov.Opacity * 100:0}%";

        PanelInspectorOvBlur.Visibility = ov.Type == "Blur" ? Visibility.Visible : Visibility.Collapsed;
        if (PanelInspectorOvSubSync != null)
            PanelInspectorOvSubSync.Visibility = ov.Type is "Blur" or "SolidBox" ? Visibility.Visible : Visibility.Collapsed;
        PanelInspectorOvBoxColor.Visibility = ov.Type is "SolidBox" or "Text" ? Visibility.Visible : Visibility.Collapsed;
        PanelInspectorOvImage.Visibility = ov.Type == "Image" ? Visibility.Visible : Visibility.Collapsed;
        if (PanelInspectorOvText != null)
            PanelInspectorOvText.Visibility = ov.Type == "Text" ? Visibility.Visible : Visibility.Collapsed;

        SliderInspectorOvBlur.Value = Math.Clamp(ov.BlurStrength, 4, 36);
        TxtInspectorOvBlurVal.Text = $"{ov.BlurStrength}";
        if (ChkInspectorOvFeather != null)
            ChkInspectorOvFeather.IsChecked = ov.FeatherEdges;
        if (ChkInspectorOvSyncSubs != null)
            ChkInspectorOvSyncSubs.IsChecked = ov.SyncWithSubtitlesOnly;
        ChkInspectorOvLockAspect.IsChecked = ov.LockAspect;

        if (ov.Type == "Text" && PanelInspectorOvText != null)
        {
            TxtInspectorOvTextContent.Text = ov.TextContent ?? string.Empty;
            SliderInspectorOvTextSize.Value = Math.Clamp(ov.TextFontSize, 14, 64);
            TxtInspectorOvTextSizeVal.Text = $"{ov.TextFontSize:0} px";
            ChkInspectorOvTextBold.IsChecked = ov.TextBold;
            SliderInspectorOvTextBgOpacity.Value = Math.Clamp(ov.BackgroundOpacity, 0.0, 1.0);
            TxtInspectorOvTextBgVal.Text = $"{ov.BackgroundOpacity * 100:0}%";

            string targetFont = string.IsNullOrWhiteSpace(ov.TextFontFamily) ? "Segoe UI" : ov.TextFontFamily;
            foreach (ComboBoxItem fItem in CmbInspectorOvTextFont.Items)
            {
                if (string.Equals(fItem.Tag?.ToString(), targetFont, StringComparison.OrdinalIgnoreCase))
                {
                    CmbInspectorOvTextFont.SelectedItem = fItem;
                    break;
                }
            }
        }

        _syncingInspectorOverlay = false;
    }

    private void ChkInspectorOvToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingInspectorOverlay || !IsLoaded || _currentProject == null || _selectedOverlay == null) return;
        PushUndoSnapshot();
        _selectedOverlay.IsEnabled = ChkInspectorOvEnabled.IsChecked == true;
        _selectedOverlay.LockAspect = ChkInspectorOvLockAspect.IsChecked == true;
        if (ChkInspectorOvFeather != null && _selectedOverlay.Type == "Blur")
            _selectedOverlay.FeatherEdges = ChkInspectorOvFeather.IsChecked == true;
        if (ChkInspectorOvSyncSubs != null && _selectedOverlay.Type is "Blur" or "SolidBox")
            _selectedOverlay.SyncWithSubtitlesOnly = ChkInspectorOvSyncSubs.IsChecked == true;
        if (ChkInspectorOvTextBold != null && _selectedOverlay.Type == "Text")
            _selectedOverlay.TextBold = ChkInspectorOvTextBold.IsChecked == true;
        if (BtnQuickLockImageAspect != null)
            BtnQuickLockImageAspect.IsChecked = _selectedOverlay.LockAspect;

        SyncLegacyBlurFieldsFromOverlays();
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: _selectedOverlay.Id);
        SyncOverlayToolbarStates();
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
    }

    private void TxtInspectorOvTextContent_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingInspectorOverlay || !IsLoaded || _currentProject == null || _selectedOverlay?.Type != "Text") return;
        if (!_inspectorOverlayPushedUndo)
        {
            PushUndoSnapshot();
            _inspectorOverlayPushedUndo = true;
        }
        _selectedOverlay.TextContent = TxtInspectorOvTextContent.Text;
        string cleanLine = (_selectedOverlay.TextContent ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        _selectedOverlay.Label = string.IsNullOrWhiteSpace(cleanLine) ? $"Tiêu đề #{_selectedOverlay.Id}" : cleanLine;
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: _selectedOverlay.Id);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
    }

    private void CmbInspectorOvTextFont_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingInspectorOverlay || !IsLoaded || _currentProject == null || _selectedOverlay?.Type != "Text") return;
        if (CmbInspectorOvTextFont.SelectedItem is ComboBoxItem item && item.Tag is string fontTag)
        {
            PushUndoSnapshot();
            _selectedOverlay.TextFontFamily = fontTag;
            _workspaceService.SaveProject(_currentProject);
            SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        }
    }

    private void SliderInspectorOvText_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingInspectorOverlay || !IsLoaded || _currentProject == null || _selectedOverlay?.Type != "Text") return;
        if (!_inspectorOverlayPushedUndo)
        {
            PushUndoSnapshot();
            _inspectorOverlayPushedUndo = true;
        }

        _selectedOverlay.TextFontSize = Math.Round(SliderInspectorOvTextSize.Value);
        _selectedOverlay.BackgroundOpacity = Math.Round(SliderInspectorOvTextBgOpacity.Value, 2);
        TxtInspectorOvTextSizeVal.Text = $"{_selectedOverlay.TextFontSize:0} px";
        TxtInspectorOvTextBgVal.Text = $"{_selectedOverlay.BackgroundOpacity * 100:0}%";

        _workspaceService.SaveProject(_currentProject);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
    }

    private void BtnInspectorOvTextColor_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || _selectedOverlay?.Type != "Text") return;
        if ((sender as FrameworkElement)?.Tag is not string hex) return;
        PushUndoSnapshot();
        _selectedOverlay.TextColorHex = hex;
        _workspaceService.SaveProject(_currentProject);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
    }

    private void SliderInspectorOvTiming_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingInspectorOverlay || !IsLoaded || _currentProject == null || _selectedOverlay == null) return;
        if (!_inspectorOverlayPushedUndo)
        {
            PushUndoSnapshot();
            _inspectorOverlayPushedUndo = true;
        }

        double totalDur = Math.Max(0.5, GetEditedTotalDuration());
        double newStart = Math.Round(SliderInspectorOvStart.Value, 2);
        double newEnd = Math.Round(SliderInspectorOvEnd.Value, 2);

        if (ReferenceEquals(sender, SliderInspectorOvStart) && newStart >= newEnd - 0.25)
            newEnd = Math.Min(totalDur, newStart + 0.25);
        else if (ReferenceEquals(sender, SliderInspectorOvEnd) && newEnd <= newStart + 0.25)
            newStart = Math.Max(0.0, newEnd - 0.25);

        _selectedOverlay.Start = Math.Clamp(newStart, 0.0, Math.Max(0.0, totalDur - 0.25));
        _selectedOverlay.End = Math.Clamp(newEnd, _selectedOverlay.Start + 0.25, totalDur);

        _syncingInspectorOverlay = true;
        SliderInspectorOvStart.Value = _selectedOverlay.Start;
        SliderInspectorOvEnd.Value = _selectedOverlay.End;
        TxtInspectorOvStartVal.Text = $"{_selectedOverlay.Start:0.00}s";
        TxtInspectorOvEndVal.Text = $"{_selectedOverlay.End:0.00}s";
        TxtInspectorOvTimingVal.Text = $"{_selectedOverlay.Start:0.00}s → {_selectedOverlay.End:0.00}s ({_selectedOverlay.Duration:0.00}s)";
        _syncingInspectorOverlay = false;

        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: _selectedOverlay.Id);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
    }

    private void BtnInspectorOvSetIn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        double t = Math.Round(TimelineCtrl.CurrentTime, 2);
        if (t >= _selectedOverlay.End - 0.2)
        {
            TxtMiniStatus.Text = "•  Kim Playhead đang nằm sau điểm kết thúc của lớp phủ.";
            return;
        }
        PushUndoSnapshot();
        _selectedOverlay.Start = Math.Max(0, t);
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: _selectedOverlay.Id);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
    }

    private void BtnInspectorOvSetOut_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        double t = Math.Round(TimelineCtrl.CurrentTime, 2);
        if (t <= _selectedOverlay.Start + 0.2)
        {
            TxtMiniStatus.Text = "•  Kim Playhead đang nằm trước điểm bắt đầu của lớp phủ.";
            return;
        }
        PushUndoSnapshot();
        _selectedOverlay.End = Math.Min(Math.Max(0.5, GetEditedTotalDuration()), t);
        _workspaceService.SaveProject(_currentProject);
        TimelineCtrl.LoadProject(_currentProject, selectedOverlayId: _selectedOverlay.Id);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        UpdateSelectedElementBar();
    }

    private void SliderInspectorOvStyle_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingInspectorOverlay || !IsLoaded || _currentProject == null || _selectedOverlay == null) return;
        if (!_inspectorOverlayPushedUndo)
        {
            PushUndoSnapshot();
            _inspectorOverlayPushedUndo = true;
        }

        _selectedOverlay.Opacity = Math.Round(SliderInspectorOvOpacity.Value, 2);
        if (_selectedOverlay.Type == "Blur")
            _selectedOverlay.BlurStrength = (int)Math.Round(SliderInspectorOvBlur.Value);

        TxtInspectorOvOpacityVal.Text = $"{_selectedOverlay.Opacity * 100:0}%";
        TxtInspectorOvBlurVal.Text = $"{_selectedOverlay.BlurStrength}";

        _workspaceService.SaveProject(_currentProject);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        if (TxtQuickOverlayStyle != null)
        {
            string extraBlur = _selectedOverlay.Type == "Blur" ? $" · Blur {_selectedOverlay.BlurStrength}" : "";
            TxtQuickOverlayStyle.Text = $"◐ {_selectedOverlay.Opacity * 100:0}%{extraBlur}";
        }
    }

    private void BtnInspectorOvPosPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || _selectedOverlay == null) return;
        if ((sender as FrameworkElement)?.Tag is not string pos) return;

        PushUndoSnapshot();
        var ov = _selectedOverlay;
        switch (pos)
        {
            case "TopBanner":
                ov.W = 0.80;
                if (ov.Type == "Text") ov.H = 0.09;
                ov.X = 0.10;
                ov.Y = 0.06;
                break;
            case "BottomSub":
                if (ov.Type != "Image")
                {
                    ov.W = 0.76;
                    ov.H = 0.13;
                }
                ov.X = Math.Clamp((1.0 - ov.W) * 0.5, 0.0, 1.0 - ov.W);
                ov.Y = Math.Clamp(0.80, 0.0, 1.0 - ov.H);
                break;
            case "TopRight":
                ov.X = Math.Clamp(0.96 - ov.W, 0.02, 1.0 - ov.W);
                ov.Y = 0.04;
                break;
            case "TopLeft":
                ov.X = 0.04;
                ov.Y = 0.04;
                break;
            case "CenterX":
                ov.X = Math.Round(Math.Clamp((1.0 - ov.W) * 0.5, 0.0, 1.0 - ov.W), 4);
                break;
        }

        SyncLegacyBlurFieldsFromOverlays();
        _workspaceService.SaveProject(_currentProject);
        SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
        TxtMiniStatus.Text = $"•  Đã căn chỉnh nhanh vị trí lớp phủ #{ov.Id}";
    }

    private void BtnInspectorOvSplit_Click(object sender, RoutedEventArgs e) =>
        SplitSelectedOverlayAtTime(TimelineCtrl.CurrentTime);

    private void BtnInspectorDeleteOv_Click(object sender, RoutedEventArgs e) =>
        DeleteSelectedOverlay();

    // =========================================================================
    // GIAI ĐOẠN 3: CHỈNH MÀU & ÁNH SÁNG VIDEO (D3D11 GPU LIVE + FFMPEG EQ)
    // =========================================================================
    private void SetFlyleafVideoFilter(VideoFilters filter, int value)
    {
        if (_flyleafConfig == null) return;
        try
        {
            if (_flyleafConfig.Video.Filters.TryGetValue(filter, out var flFilter))
            {
                int clamped = Math.Clamp(value, flFilter.Minimum, flFilter.Maximum);
                if (flFilter.Value != clamped)
                    flFilter.Value = clamped;
            }
        }
        catch { }
    }

    private void ResetFlyleafColorFilters()
    {
        SetFlyleafVideoFilter(VideoFilters.Brightness, 0);
        SetFlyleafVideoFilter(VideoFilters.Contrast, 0);
        SetFlyleafVideoFilter(VideoFilters.Saturation, 0);
        SetFlyleafVideoFilter(VideoFilters.Hue, 0);
        if (ColorTemperatureVeil != null)
            ColorTemperatureVeil.Visibility = Visibility.Collapsed;
    }

    private void ApplyLiveColorGradeToFlyleaf()
    {
        if (_flyleafConfig == null) return;

        if (_compareOriginal ||
            !_hasVideoLoaded ||
            _currentProject?.ColorGrade == null ||
            !_currentProject.ColorGrade.HasEffectiveColorGrade)
        {
            ResetFlyleafColorFilters();
            return;
        }

        var cg = _currentProject.ColorGrade;
        // Quy đổi sang miền [-100 .. +100] của Flyleaf D3D11 Pixel Shader
        double gammaMidOffset = (cg.Gamma - 1.0) * 0.16;
        int flBright = Math.Clamp((int)Math.Round((cg.Brightness + gammaMidOffset) * 100.0), -100, 100);
        int flContrast = Math.Clamp((int)Math.Round((cg.Contrast - 1.0) * 100.0), -100, 100);
        int flSat = Math.Clamp((int)Math.Round((cg.Saturation - 1.0) * 100.0), -100, 100);

        SetFlyleafVideoFilter(VideoFilters.Brightness, flBright);
        SetFlyleafVideoFilter(VideoFilters.Contrast, flContrast);
        SetFlyleafVideoFilter(VideoFilters.Saturation, flSat);

        if (ColorTemperatureVeil != null)
        {
            if (Math.Abs(cg.Warmth) > 0.008)
            {
                var vp = GetRenderedVideoViewport();
                ColorTemperatureVeil.Margin = new Thickness(vp.X, vp.Y, 0, 0);
                ColorTemperatureVeil.Width = Math.Max(0, vp.Width);
                ColorTemperatureVeil.Height = Math.Max(0, vp.Height);

                byte alpha = (byte)Math.Clamp(Math.Round(Math.Abs(cg.Warmth) * 0.25 * 255.0), 3, 60);
                Color tint = cg.Warmth > 0
                    ? Color.FromArgb(alpha, 255, 152, 48)   // Ấm vàng cam điện ảnh
                    : Color.FromArgb(alpha, 56, 189, 248);  // Lạnh xanh trong trẻo
                ColorTemperatureVeil.Background = new SolidColorBrush(tint);
                ColorTemperatureVeil.Visibility = Visibility.Visible;
            }
            else
            {
                ColorTemperatureVeil.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void SyncColorGradeSlidersFromProject()
    {
        if (SliderColorBrightness == null) return;
        var cg = _currentProject?.ColorGrade ?? new VideoColorConfig();

        _syncingColorSliders = true;
        SliderColorBrightness.Value = Math.Clamp(cg.Brightness, -0.30, 0.30);
        SliderColorContrast.Value = Math.Clamp(cg.Contrast, 0.50, 1.80);
        SliderColorSaturation.Value = Math.Clamp(cg.Saturation, 0.0, 2.0);
        SliderColorGamma.Value = Math.Clamp(cg.Gamma, 0.60, 1.60);
        SliderColorWarmth.Value = Math.Clamp(cg.Warmth, -0.35, 0.35);
        UpdateColorGradeValueLabels(cg);
        UpdateColorPresetCardBorders(cg.PresetId);
        _syncingColorSliders = false;
    }

    private void UpdateColorGradeValueLabels(VideoColorConfig cg)
    {
        if (TxtColorBrightnessVal == null) return;
        int bPct = (int)Math.Round(cg.Brightness * 100);
        TxtColorBrightnessVal.Text = bPct > 0 ? $"+{bPct}%" : $"{bPct}%";
        TxtColorContrastVal.Text = $"{cg.Contrast * 100:0}%";
        TxtColorSaturationVal.Text = $"{cg.Saturation * 100:0}%";
        TxtColorGammaVal.Text = $"{cg.Gamma:0.00}";
        int wVal = (int)Math.Round(cg.Warmth * 100);
        TxtColorWarmthVal.Text = wVal > 0 ? $"☀ +{wVal}" : (wVal < 0 ? $"❄ {wVal}" : "0");
    }

    private void UpdateColorPresetCardBorders(string? activePreset)
    {
        string target = string.IsNullOrWhiteSpace(activePreset) ? "Original" : activePreset;
        var cards = new[]
        {
            BtnColorPresetOrig, BtnColorPresetVivid, BtnColorPresetWarm,
            BtnColorPresetCool, BtnColorPresetFresh, BtnColorPresetBw
        };
        foreach (var btn in cards)
        {
            if (btn == null) continue;
            bool sel = string.Equals(btn.Tag?.ToString(), target, StringComparison.OrdinalIgnoreCase);
            btn.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#261D2B" : "#1B1B20"));
            btn.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#E879F9" : "#2E2E37"));
        }
    }

    private void ApplyColorGradeChangeToProject(string statusMsg)
    {
        if (_currentProject == null) return;
        if (_compareOriginal)
        {
            _compareOriginal = false;
            BtnCompareOrig.IsChecked = false;
        }

        _workspaceService.SaveProject(_currentProject);
        ApplyLiveColorGradeToFlyleaf();
        UpdateCanvasBlurFillFrame(forceRefresh: true);
        RefreshVideoSpecsHeader();
        if (!string.IsNullOrWhiteSpace(statusMsg))
            TxtMiniStatus.Text = statusMsg;
    }

    private void BtnColorGradePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            MessageBox.Show("Hãy nhập video trước khi áp dụng bộ lọc màu.");
            return;
        }
        if ((sender as FrameworkElement)?.Tag is not string presetId) return;

        PushUndoSnapshot();
        _currentProject.ColorGrade ??= new VideoColorConfig();
        _currentProject.ColorGrade.ApplyPreset(presetId);
        _colorSliderPushedUndo = false;

        SyncColorGradeSlidersFromProject();
        ApplyColorGradeChangeToProject(
            presetId == "Original"
                ? "•  Đã khôi phục màu sắc & ánh sáng gốc của video"
                : $"•  Đã áp dụng bộ lọc màu '{_currentProject.ColorGrade.GetDisplayLabel()}'");
    }

    private void ColorGradeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingColorSliders || !IsLoaded || _currentProject == null || !_hasVideoLoaded) return;

        if (!_colorSliderPushedUndo)
        {
            PushUndoSnapshot();
            _colorSliderPushedUndo = true;
        }

        var cg = _currentProject.ColorGrade ??= new VideoColorConfig();
        cg.Brightness = Math.Round(SliderColorBrightness.Value, 2);
        cg.Contrast = Math.Round(SliderColorContrast.Value, 2);
        cg.Saturation = Math.Round(SliderColorSaturation.Value, 2);
        cg.Gamma = Math.Round(SliderColorGamma.Value, 2);
        cg.Warmth = Math.Round(SliderColorWarmth.Value, 2);
        cg.PresetId = cg.HasEffectiveColorGrade ? "Custom" : "Original";

        UpdateColorGradeValueLabels(cg);
        UpdateColorPresetCardBorders(cg.PresetId);
        ApplyColorGradeChangeToProject(string.Empty);
    }

    private void BtnResetColorGrade_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        PushUndoSnapshot();
        _currentProject.ColorGrade = new VideoColorConfig();
        _colorSliderPushedUndo = false;
        SyncColorGradeSlidersFromProject();
        ApplyColorGradeChangeToProject("•  Đã đặt lại toàn bộ thông số màu sắc & ánh sáng về gốc");
    }

    // =========================================================================
    // TAB THUỘC TÍNH KIỂU CHỮ & SLIDERS
    // =========================================================================
    private void ApplySubtitleStyleToOverlay()
    {
        if (!IsLoaded) return;

        string fontName = string.IsNullOrWhiteSpace(_activeStyle.FontFamilyName) ? "Segoe UI" : _activeStyle.FontFamilyName.Trim();
        try { LiveSubText.FontFamily = new FontFamily(fontName); }
        catch { LiveSubText.FontFamily = new FontFamily("Segoe UI"); }

        LiveSubText.FontSize = _activeStyle.FontSize;
        LiveSubText.FontWeight = _activeStyle.IsBold ? FontWeights.Bold : FontWeights.Normal;
        LiveSubContainer.Margin = new Thickness(24, 0, 24, _activeStyle.BottomMargin);

        try { LiveSubText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_activeStyle.TextColorHex)); }
        catch { LiveSubText.Foreground = Brushes.White; }

        try
        {
            var bgBase = (Color)ColorConverter.ConvertFromString(_activeStyle.BackgroundColorHex);
            byte alpha = (byte)Math.Clamp(_activeStyle.BackgroundOpacity * 255, 0, 255);
            LiveSubContainer.Background = new SolidColorBrush(Color.FromArgb(alpha, bgBase.R, bgBase.G, bgBase.B));
        }
        catch { LiveSubContainer.Background = new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)); }

        if (_activeStyle.OutlineWidth <= 0.05)
        {
            LiveSubText.Effect = null;
        }
        else
        {
            Color outlineCol;
            try { outlineCol = (Color)ColorConverter.ConvertFromString(_activeStyle.OutlineColorHex); }
            catch { outlineCol = Colors.Black; }

            LiveSubText.Effect = new DropShadowEffect
            {
                Color = outlineCol,
                BlurRadius = Math.Clamp(_activeStyle.OutlineWidth * 2.2, 1.5, 13.0),
                ShadowDepth = Math.Clamp(_activeStyle.OutlineWidth * 0.45, 0.5, 2.5),
                Opacity = 0.95
            };
        }

        if (!_syncingStyleControls && _currentProject != null)
        {
            _currentProject.SubtitleStyle = _activeStyle;
            _workspaceService.SaveProject(_currentProject);
        }

        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
    }

    private void SyncStyleSlidersFromModel()
    {
        if (ChkShowLiveSub == null) return;
        _syncingStyleControls = true;
        ChkShowLiveSub.IsChecked = _activeStyle.IsVisible;
        if (ChkBilingualSub != null) ChkBilingualSub.IsChecked = _activeStyle.IsBilingual;
        if (PanelBilingualConfig != null)
            PanelBilingualConfig.Visibility = _activeStyle.IsBilingual ? Visibility.Visible : Visibility.Collapsed;
        if (CmbBilingualOrder != null)
            CmbBilingualOrder.SelectedIndex = _activeStyle.BilingualOriginalOnTop ? 1 : 0;
        ChkBoldSub.IsChecked = _activeStyle.IsBold;
        SliderFontSize.Value = _activeStyle.FontSize;
        SliderBgOpacity.Value = _activeStyle.BackgroundOpacity;
        SliderOutlineWidth.Value = Math.Clamp(_activeStyle.OutlineWidth, 0.0, 6.0);
        SliderBottomMargin.Value = _activeStyle.BottomMargin;

        TxtFontSizeVal.Text = $"{_activeStyle.FontSize:0} px";
        TxtBgOpacityVal.Text = $"{_activeStyle.BackgroundOpacity * 100:0}%";
        TxtOutlineWidthVal.Text = $"{_activeStyle.OutlineWidth:0.0} px";
        TxtBottomMarginVal.Text = $"{_activeStyle.BottomMargin:0} px";

        if (CmbSubtitleFont != null)
        {
            string targetFont = string.IsNullOrWhiteSpace(_activeStyle.FontFamilyName) ? "Segoe UI" : _activeStyle.FontFamilyName;
            bool matched = false;
            foreach (ComboBoxItem item in CmbSubtitleFont.Items)
            {
                if (string.Equals(item.Tag?.ToString(), targetFont, StringComparison.OrdinalIgnoreCase))
                {
                    CmbSubtitleFont.SelectedItem = item;
                    matched = true;
                    break;
                }
            }
            if (!matched && CmbSubtitleFont.Items.Count > 0)
                CmbSubtitleFont.SelectedIndex = 0;
        }

        if (CmbSubAnimation != null)
        {
            string targetAnim = string.IsNullOrWhiteSpace(_activeStyle.AnimationMode) ? "None" : _activeStyle.AnimationMode;
            bool animMatched = false;
            foreach (ComboBoxItem aItem in CmbSubAnimation.Items)
            {
                if (string.Equals(aItem.Tag?.ToString(), targetAnim, StringComparison.OrdinalIgnoreCase))
                {
                    CmbSubAnimation.SelectedItem = aItem;
                    animMatched = true;
                    break;
                }
            }
            if (!animMatched && CmbSubAnimation.Items.Count > 0)
                CmbSubAnimation.SelectedIndex = 0;

            bool showKaraokeColors = string.Equals(targetAnim, "Karaoke", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(targetAnim, "KaraokePop", StringComparison.OrdinalIgnoreCase);
            if (PanelKaraokeHighlightColor != null)
                PanelKaraokeHighlightColor.Visibility = showKaraokeColors ? Visibility.Visible : Visibility.Collapsed;
        }
        _syncingStyleControls = false;
        ApplySubtitleStyleToOverlay();
    }

    private void CmbSubAnimation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingStyleControls || !IsLoaded || CmbSubAnimation == null) return;
        string animTag = (CmbSubAnimation.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "None";
        _activeStyle.AnimationMode = animTag;

        bool isKaraoke = string.Equals(animTag, "Karaoke", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(animTag, "KaraokePop", StringComparison.OrdinalIgnoreCase);
        if (PanelKaraokeHighlightColor != null)
            PanelKaraokeHighlightColor.Visibility = isKaraoke ? Visibility.Visible : Visibility.Collapsed;

        ApplySubtitleStyleToOverlay();
        TxtMiniStatus.Text = animTag switch
        {
            "PopIn" => "•  Đã bật hiệu ứng phụ đề Pop-in nảy chữ mượt kiểu CapCut",
            "Karaoke" => "•  Đã bật phụ đề Karaoke đổi màu từng chữ theo nhịp đọc",
            "KaraokePop" => "•  Đã bật phụ đề Karaoke + Pop-in nảy chữ chuẩn TikTok/Shorts",
            _ => "•  Đã chuyển phụ đề về chế độ tĩnh truyền thống"
        };
    }

    private void BtnKaraokeHighlightColor_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string hex) return;
        _activeStyle.HighlightColorHex = hex;
        ApplySubtitleStyleToOverlay();
        TxtMiniStatus.Text = $"•  Đã đổi màu chữ nhấn Karaoke → {hex}";
    }

    private void BtnSplitShortTiktokSubs_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || _currentProject.Segments.Count == 0)
        {
            MessageBox.Show("Chưa có danh sách phụ đề để tách nhịp.", "Chưa có phụ đề", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        bool anyHasAudio = _currentProject.Segments.Any(s => !string.IsNullOrWhiteSpace(s.AudioFile));
        if (anyHasAudio && !_currentProject.IsAiSubtitlesOnly)
        {
            var confirm = MessageBox.Show(
                "Một số câu dài khi tách nhỏ thành nhịp ngắn 5–6 chữ sẽ cần bấm 'Tạo giọng thiếu' để đọc lại theo nhịp mới (các câu ngắn giữ nguyên vẫn giữ audio cũ).\n\nBạn có muốn tách ngay không? (Có thể bấm Ctrl+Z để hoàn tác)",
                "Tách nhịp phụ đề ngắn TikTok",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        var (splitList, splitSegs, addedChunks) = ShortCaptionSplitter.SplitLongSegments(_currentProject.Segments, maxWordsPerChunk: 6);
        if (splitSegs == 0)
        {
            TxtMiniStatus.Text = "•  Tất cả câu phụ đề hiện tại đã gọn đẹp (≤ 7 chữ/câu), không cần tách thêm!";
            return;
        }

        PushUndoSnapshot();
        _currentProject.Segments = new System.Collections.ObjectModel.ObservableCollection<SegmentItem>(splitList);
        _workspaceService.SaveProject(_currentProject);
        BindSegmentsToUi();
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        TxtMiniStatus.Text = $"•  Đã tách {splitSegs} câu dài thành +{addedChunks} nhịp phụ đề ngắn chuẩn TikTok (Ctrl+Z để hoàn tác)";
    }

    private async Task QuickExportCapCutDraftAsync()
    {
        if (_currentProject == null || _isBusy) return;

        PauseVideo();
        StopAudioPreview();

        var detected = CapCutDraftExporter.DetectCapCutDraftsDirectory();
        string baseName = Path.GetFileNameWithoutExtension(_currentProject.SourceVideo);
        string draftName = $"{baseName}_DubStudio_{DateTime.Now:MMdd_HHmm}";

        var opts = new ExportOptions
        {
            ExportTargetMode = "CapCutDraft",
            OutputDirectory = detected.DraftsDirectory,
            OutputFileName = draftName,
            OrigVolume = SliderOrigVol.Value,
            DubVolume = SliderDubVol.Value,
            OpenFolderAfterExport = false
        };

        var ct = BeginBusyTask("Đang xuất 1 chạm sang Dự án Nháp CapCut PC...");
        try
        {
            var (draftFolder, _) = await _pipeline.ExportVideoAsync(
                _currentProject,
                opts.OrigVolume,
                opts.DubVolume,
                CreateProgress(),
                ct: ct,
                subtitleStyle: _activeStyle,
                burnSubtitles: false,
                exportOptions: opts);

            TxtMiniStatus.Text = $"•  Đã xuất Dự án Nháp CapCut PC: {draftFolder}";
            var openAsk = MessageBox.Show(
                $"Đã xuất thành công Dự án Nháp vào CapCut PC!\n\n" +
                $"• Tên dự án: {Path.GetFileName(draftFolder)}\n" +
                $"• Đường dẫn: {draftFolder}\n\n" +
                "Mở CapCut PC lên là bạn sẽ thấy dự án mới sẵn sàng chỉnh sửa.\nBạn có muốn mở thư mục chứa dự án nháp ngay không?",
                "Xuất Nháp CapCut PC Thành Công",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (openAsk == MessageBoxResult.Yes && Directory.Exists(draftFolder))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{draftFolder}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch (OperationCanceledException)
        {
            HandleUserCancellation("xuất Nháp CapCut PC");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi xuất Nháp CapCut PC", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void CmbSubtitleFont_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingStyleControls || !IsLoaded) return;
        if (CmbSubtitleFont.SelectedItem is ComboBoxItem item && item.Tag is string fontTag)
        {
            _activeStyle.FontFamilyName = fontTag;
            ApplySubtitleStyleToOverlay();
        }
    }

    private void StyleControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingStyleControls || !IsLoaded) return;
        _activeStyle.IsVisible = ChkShowLiveSub.IsChecked == true;
        if (ChkBilingualSub != null)
        {
            _activeStyle.IsBilingual = ChkBilingualSub.IsChecked == true;
            if (PanelBilingualConfig != null)
                PanelBilingualConfig.Visibility = _activeStyle.IsBilingual ? Visibility.Visible : Visibility.Collapsed;
        }
        _activeStyle.IsBold = ChkBoldSub.IsChecked == true;
        ToolText.IsChecked = _activeStyle.IsVisible;
        ApplySubtitleStyleToOverlay();
    }

    private void BilingualOrder_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingStyleControls || !IsLoaded || CmbBilingualOrder == null) return;
        var tag = (CmbBilingualOrder.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        _activeStyle.BilingualOriginalOnTop = string.Equals(tag, "OrigTop", StringComparison.OrdinalIgnoreCase);
        ApplySubtitleStyleToOverlay();
    }

    private void BtnSecondarySubColor_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string hex) return;
        _activeStyle.SecondaryTextColorHex = hex;
        ApplySubtitleStyleToOverlay();
    }

    private void StyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingStyleControls || !IsLoaded) return;
        _activeStyle.FontSize = Math.Round(SliderFontSize.Value);
        _activeStyle.BackgroundOpacity = Math.Round(SliderBgOpacity.Value, 2);
        _activeStyle.OutlineWidth = Math.Round(SliderOutlineWidth.Value, 1);
        _activeStyle.BottomMargin = Math.Round(SliderBottomMargin.Value);

        TxtFontSizeVal.Text = $"{_activeStyle.FontSize:0} px";
        TxtBgOpacityVal.Text = $"{_activeStyle.BackgroundOpacity * 100:0}%";
        TxtOutlineWidthVal.Text = $"{_activeStyle.OutlineWidth:0.0} px";
        TxtBottomMarginVal.Text = $"{_activeStyle.BottomMargin:0} px";
        ApplySubtitleStyleToOverlay();
    }

    private void BtnPresetCinema_Click(object sender, RoutedEventArgs e)
    {
        _activeStyle.TextColorHex = "#E5B84B";
        _activeStyle.BackgroundOpacity = 0.55;
        _activeStyle.OutlineWidth = 2.0;
        _activeStyle.OutlineColorHex = "#000000";
        _activeStyle.FontSize = 21;
        _activeStyle.IsBold = true;
        SyncStyleSlidersFromModel();
    }

    private void BtnPresetTiktok_Click(object sender, RoutedEventArgs e)
    {
        _activeStyle.TextColorHex = "#FFFFFF";
        _activeStyle.BackgroundOpacity = 0.85;
        _activeStyle.OutlineWidth = 3.0;
        _activeStyle.OutlineColorHex = "#000000";
        _activeStyle.FontSize = 26;
        _activeStyle.IsBold = true;
        SyncStyleSlidersFromModel();
    }

    private void BtnPresetClean_Click(object sender, RoutedEventArgs e)
    {
        _activeStyle.TextColorHex = "#FFFFFF";
        _activeStyle.BackgroundOpacity = 0.0;
        _activeStyle.OutlineWidth = 2.5;
        _activeStyle.OutlineColorHex = "#000000";
        _activeStyle.FontSize = 21;
        _activeStyle.IsBold = true;
        SyncStyleSlidersFromModel();
    }

    private void BtnPresetBoxed_Click(object sender, RoutedEventArgs e)
    {
        _activeStyle.TextColorHex = "#22D3EE";
        _activeStyle.BackgroundOpacity = 0.82;
        _activeStyle.OutlineWidth = 2.0;
        _activeStyle.OutlineColorHex = "#0F172A";
        _activeStyle.FontSize = 22;
        _activeStyle.IsBold = true;
        SyncStyleSlidersFromModel();
    }

    private void BtnColorWhite_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#FFFFFF"; ApplySubtitleStyleToOverlay(); }
    private void BtnColorYellow_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#E5B84B"; ApplySubtitleStyleToOverlay(); }
    private void BtnColorCyan_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#22D3EE"; ApplySubtitleStyleToOverlay(); }
    private void BtnColorGreen_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#4ADE80"; ApplySubtitleStyleToOverlay(); }

    private void BtnSubOutlineColor_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string hex) return;
        _activeStyle.OutlineColorHex = hex;
        if (_activeStyle.OutlineWidth < 0.5)
        {
            _activeStyle.OutlineWidth = 2.5;
            SyncStyleSlidersFromModel();
            SyncCustomBgmUiFromProject();
            return;
        }
        ApplySubtitleStyleToOverlay();
    }

    private void SliderVol_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        TxtOrigVol.Text = $"{SliderOrigVol.Value * 100:0}%";
        TxtDubVol.Text = $"{SliderDubVol.Value * 100:0}%";
        ApplyOriginalAudioVolume(FindClipAtTimeline(TimelineCtrl.CurrentTime), _activeLiveDubSegmentId != -1);
        _liveDubPlayer.Volume = Math.Clamp(SliderDubVol.Value, 0.0, 1.5);
    }

    private void SliderPlaySpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        var speed = Math.Round(SliderPlaySpeed.Value, 1);
        TxtPlaySpeedVal.Text = $"{speed:0.0}x";
        if (_flyleafPlayer != null)
        {
            try { _flyleafPlayer.Speed = speed;
                  _liveDubPlayer.SpeedRatio = speed;
                } catch { }
        }
    }

    private void SliderMaxDubSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        _maxDubSpeed = Math.Round(SliderMaxDubSpeed.Value, 1);
        TxtMaxDubSpeedVal.Text = $"{_maxDubSpeed:0.0}x";
    }

    private void SliderZoom_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        TimelineCtrl.PixelsPerSecond = SliderZoom.Value;
    }

    private void BtnTimelineZoomOut_Click(object sender, RoutedEventArgs e)
    {
        SliderZoom.Value = Math.Clamp(SliderZoom.Value - 14, SliderZoom.Minimum, SliderZoom.Maximum);
    }

    private void BtnTimelineZoomIn_Click(object sender, RoutedEventArgs e)
    {
        SliderZoom.Value = Math.Clamp(SliderZoom.Value + 14, SliderZoom.Minimum, SliderZoom.Maximum);
    }

    private void BtnOpenCanvasToolsPopup_Click(object sender, RoutedEventArgs e)
    {
        if (PopupCanvasTools != null)
            PopupCanvasTools.IsOpen = !PopupCanvasTools.IsOpen;
    }

    private void BtnOpenPlaySpeedPopup_Click(object sender, RoutedEventArgs e)
    {
        if (PopupPlaySpeed != null)
            PopupPlaySpeed.IsOpen = !PopupPlaySpeed.IsOpen;
    }

    private void BtnPlaySpeedPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s &&
            double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
        {
            SliderPlaySpeed.Value = v;
            if (PopupPlaySpeed != null)
                PopupPlaySpeed.IsOpen = false;
        }
    }

    private void BtnMainAppMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#18181F")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2E2E3B")),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F4F4F5")),
            Padding = new Thickness(4)
        };

        void AddAction(string header, RoutedEventHandler handler, string? hexColor = null)
        {
            var mi = new MenuItem
            {
                Header = header,
                Foreground = hexColor != null
                    ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(hexColor))
                    : Brushes.White
            };
            mi.Click += (s, args) => handler(s, args);
            menu.Items.Add(mi);
        }

        AddAction("+  Nhập Video từ máy...", BtnOpenVideo_Click, "#F5D06B");
        AddAction("🔗  Tải Video từ Link...", BtnImportUrl_Click);
        AddAction("📂  Mở thư mục Dự án", BtnOpenFolder_Click);
        menu.Items.Add(new Separator());
        AddAction("📦  Xử lý Hàng loạt (Batch)...", BtnBatchQueue_Click);
        AddAction("🔄  Làm mới Timeline", BtnHeaderReload_Click);
        menu.Items.Add(new Separator());
        AddAction("⚙  Cài đặt AI & Hệ thống...", BtnSettings_Click);
        AddAction("❓  Trợ lý khởi đầu 30 giây...", BtnOpenWelcomeWizard_Click);

        menu.PlacementTarget = BtnMainAppMenu;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void BtnHeaderReload_Click(object sender, RoutedEventArgs e) =>
        TimelineCtrl.LoadProject(_currentProject, reloadMediaCache: true);

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _currentProject?.WorkspaceDir ?? _workspaceService.WorkspacesDir;
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }
    private void BtnProjectsMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1B1B22")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#343440")),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F4F4F5")),
            Padding = new Thickness(4)
        };

        var openFolderItem = new MenuItem
        {
            Header = "📂  Mở thư mục dự án hiện tại",
            Foreground = Brushes.White
        };
        openFolderItem.Click += (_, _) => BtnOpenFolder_Click(this, new RoutedEventArgs());
        menu.Items.Add(openFolderItem);
        menu.Items.Add(new Separator());

        var headerItem = new MenuItem
        {
            Header = "DỰ ÁN GẦN ĐÂY (MỞ LẠI KHÔNG CẦN CHẠY LẠI WHISPER)",
            IsEnabled = false,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E5B84B"))
        };
        menu.Items.Add(headerItem);

        var recents = WorkspaceStorageService.GetRecentProjects(_workspaceService.WorkspacesDir, 10);
        if (recents.Count == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = "Chưa có dự án nào được lưu",
                IsEnabled = false,
                Foreground = Brushes.Gray
            });
        }
        else
        {
            foreach (var proj in recents)
            {
                bool isCurrent = _currentProject != null &&
                                 string.Equals(_currentProject.WorkspaceDir, proj.WorkspaceDir, StringComparison.OrdinalIgnoreCase);

                var prefix = isCurrent ? "● " : "🎬 ";
                var item = new MenuItem
                {
                    Header = $"{prefix}{proj.VideoFileName}   ({proj.SegmentCount} câu · {proj.SizeDisplay} · {proj.LastModifiedDisplay})",
                    Foreground = isCurrent
                        ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"))
                        : Brushes.White,
                    ToolTip = proj.SourceVideoPath
                };

                var targetDir = proj.WorkspaceDir;
                item.Click += async (_, _) => await LoadExistingProjectAsync(targetDir);
                menu.Items.Add(item);
            }
        }

        menu.PlacementTarget = BtnProjectsMenu;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async Task LoadExistingProjectAsync(string workspaceDir)
    {
        if (_isBusy) return;

        PauseVideo();
        StopAudioPreview();
        SetBusy(true, "Đang khôi phục dự án đã lưu...");

        try
        {
            var loaded = await Task.Run(() => _workspaceService.LoadProject(workspaceDir));
            if (string.IsNullOrWhiteSpace(loaded.SourceVideo) || !File.Exists(loaded.SourceVideo))
            {
                MessageBox.Show(
                    $"Không tìm thấy file video gốc của dự án:\n{loaded.SourceVideo}\n\nHãy kiểm tra xem file có bị di chuyển hay đổi tên không.",
                    "Thiếu file video gốc",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            _currentProject = loaded;
            _activeStyle = _currentProject.SubtitleStyle ?? new SubtitleStyle();
            _currentProject.SubtitleStyle = _activeStyle;

            // Khôi phục thông số nhập liệu & ngôn ngữ
            TxtContextNote.Text = _currentProject.ContextNote ?? string.Empty;
            TxtMovieProfile.Text = _currentProject.FilmProfile ?? string.Empty;
            TxtPronunciationDict.Text = _currentProject.PronunciationDictionary ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(_currentProject.SourceLang))
            {
                foreach (ComboBoxItem item in CmbSourceLang.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), _currentProject.SourceLang, StringComparison.OrdinalIgnoreCase))
                    {
                        CmbSourceLang.SelectedItem = item;
                        break;
                    }
                }
            }
            else
            {
                CmbSourceLang.SelectedIndex = 0;
            }

            if (!string.IsNullOrWhiteSpace(_currentProject.TargetLang))
            {
                foreach (ComboBoxItem item in CmbTargetLang.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), _currentProject.TargetLang, StringComparison.OrdinalIgnoreCase))
                    {
                        CmbTargetLang.SelectedItem = item;
                        break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(_currentProject.DefaultVoice))
                CmbVoice.SelectedValue = _currentProject.DefaultVoice;

            _syncingWorkMode = true;
            bool loadedSubOnly = _currentProject.IsAiSubtitlesOnly;
            if (RadModeAiSubtitles != null) RadModeAiSubtitles.IsChecked = loadedSubOnly;
            if (RadModeDubbing != null) RadModeDubbing.IsChecked = !loadedSubOnly;
            _syncingWorkMode = false;
            ApplyWorkModeUi(loadedSubOnly, adjustVolumes: loadedSubOnly);

            SyncStyleSlidersFromModel();
            SyncCustomBgmUiFromProject();

            // Hiển thị sân khấu video & Timeline
            EmptyVideoState.Visibility = Visibility.Collapsed;
            BtnHeaderImportEmpty.Visibility = Visibility.Collapsed;
            PanelVideoLoadedHeader.Visibility = Visibility.Visible;
            OpenVideoSource(_currentProject.SourceVideo);
            VideoOverlayCanvas.Visibility = Visibility.Visible;
            VideoInteractionLayer.Visibility = Visibility.Visible;

            TxtVideoFileName.Text = Path.GetFileName(_currentProject.SourceVideo);
            TxtVideoDurHeader.Text = TimeSpan.FromSeconds(_currentProject.VideoDuration).ToString(@"mm\:ss");
            RefreshVideoSpecsHeader();

            _selectedOverlay = null;
            _fallbackStageThumb = null;
            _lastBlurFillThumbIndex = -2;
            ClearStageOverlayVisuals();
            SyncCustomBgmUiFromProject();
            _currentProject.EnsureOverlaysInitialized(GetEditedTotalDuration());

            BindSegmentsToUi(reloadTimelineCache: true);
            UpdateTimecodeDisplay(0);
            SyncCropVisualFromProject();
            SyncActiveClipVisualEffects(0, FindClipAtTimeline(0));
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                SyncCropVisualFromProject();
            });
            UpdateLiveSubtitle(0);

            TxtMiniStatus.Text = $"•  Đã mở lại dự án: {Path.GetFileName(_currentProject.SourceVideo)} ({_currentProject.Segments.Count} câu)";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi mở dự án cũ", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshAllCounters();
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(_config, _workspaceService, _currentProject?.WorkspaceDir) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _workspaceService.SaveConfig(_config);
            _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
            ReloadVoices();
            TxtMiniStatus.Text = "•  Đã lưu cài đặt AI mới";
        }
        SyncRecModelComboFromConfig();
        SyncStep2QuickApiUi();
        RefreshStep1ModelStates();
    }
    private void BtnBatchQueue_Click(object sender, RoutedEventArgs e) =>
        OpenBatchQueueWithInitialItems();

    private void OpenBatchQueueWithInitialItems(
        IEnumerable<string>? initialPaths = null,
        IEnumerable<ExtractedUrlEntry>? initialUrls = null)
    {
        if (_isBusy) return;

        PauseVideo();
        StopAudioPreview();

        var resolvedTemplateOverlays = new List<VideoOverlayItem>();
        string? resolvedTemplateBgm = null;
        if (_currentProject != null)
        {
            _currentProject.EnsureOverlaysInitialized(GetEditedTotalDuration());
            if (_currentProject.OverlaysTrackVisible)
            {
                foreach (var ov in _currentProject.Overlays.Where(o => o.IsEnabled))
                {
                    var clone = ov.Clone();
                    if (string.Equals(clone.Type, "Image", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(clone.ImagePath) &&
                        !Path.IsPathRooted(clone.ImagePath))
                    {
                        clone.ImagePath = Path.Combine(_currentProject.WorkspaceDir, clone.ImagePath);
                    }
                    resolvedTemplateOverlays.Add(clone);
                }
            }

            if (!string.IsNullOrWhiteSpace(_currentProject.CustomBgmPath))
            {
                var bgmFull = Path.IsPathRooted(_currentProject.CustomBgmPath)
                    ? _currentProject.CustomBgmPath
                    : Path.Combine(_currentProject.WorkspaceDir, _currentProject.CustomBgmPath);
                if (File.Exists(bgmFull))
                    resolvedTemplateBgm = bgmFull;
            }
        }

        var batchOptions = new BatchRunOptions
        {
            SourceLang = GetSelectedSourceLang(),
            TargetLang = GetSelectedTargetLang(),
            WorkMode = RadModeAiSubtitles?.IsChecked == true ? "AiSubtitles" : "Dubbing",
            DefaultVoice = CmbVoice.SelectedValue?.ToString() ?? "vi-VN-NamMinhNeural",
            ContextNote = TxtContextNote.Text,
            InitialFilmProfile = TxtMovieProfile.Text.Trim(),
            ShareFilmProfileAcrossBatch = true,
            PronunciationDictionary = TxtPronunciationDict.Text,
            OrigVolume = SliderOrigVol.Value,
            DubVolume = SliderDubVol.Value,
            MaxSafeSpeed = _maxDubSpeed,
            AutoShortenOverflow = _config.AutoShortenOverflowAfterTts,
            BurnSubtitles = _activeStyle.IsVisible,
            SubtitleStyle = _activeStyle,
            ExportDirectory = _config.CustomExportDirectory,
            ContinueOnError = true,
            EnableSpeakerDiarization = ChkDiarization.IsEnabled && ChkDiarization.IsChecked == true,
            MergeShortSentences = !ChkMergeSentences.IsEnabled || ChkMergeSentences.IsChecked == true,
            MultiVoiceMode = RadMultiVoice.IsChecked == true,
            FfmpegPath = FfmpegService.ResolveExecutablePath(_config.FfmpegPath, "ffmpeg"),
            UrlMaxQualityTag = _config.UrlMaxQualityTag,
            UrlCookieBrowser = _config.UrlCookieBrowser,
            ApplyVisualTemplate = _currentProject != null,
            TemplateCrop = _currentProject?.Crop?.Clone(),
            TemplateCanvas = _currentProject?.Canvas?.Clone(),
            TemplateColorGrade = _currentProject?.ColorGrade?.Clone(),
            TemplateOverlays = resolvedTemplateOverlays,
            TemplateReferenceDuration = _currentProject != null ? GetEditedTotalDuration() : 0,
            TemplateCustomBgmFullPath = resolvedTemplateBgm,
            TemplateCustomBgmVolume = _currentProject?.CustomBgmVolume ?? 0.18,
            TemplateCustomBgmAutoDuck = _currentProject?.CustomBgmAutoDuck ?? true
        };

        var dlg = new BatchQueueWindow(_config, _pipeline, _workspaceService, batchOptions)
        {
            Owner = this
        };
        if (initialPaths != null)
            dlg.EnqueuePaths(initialPaths);
        if (initialUrls != null)
            dlg.EnqueueUrls(initialUrls);

        dlg.ShowDialog();
        TxtMiniStatus.Text = "•  Đã đóng cửa sổ Batch Mode";
    }

    private static readonly HashSet<string> DropVideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v" };
    private static readonly HashSet<string> DropSubExts = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".ass", ".ssa", ".vtt" };
    private static readonly HashSet<string> DropAudioExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg" };
    private static readonly HashSet<string> DropImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".bmp" };

    private bool TryHandleSmartCtrlVPaste()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
                if (files.Length > 0)
                {
                    _ = HandleSmartDroppedPathsAsync(files);
                    return true;
                }
            }

            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (YtDlpVideoDownloader.ExtractUrlsFromText(text).Count > 0)
                {
                    _ = HandlePastedOrDroppedUrlTextAsync(text);
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private async Task HandlePastedOrDroppedUrlTextAsync(string rawText)
    {
        if (_isBusy) return;
        var urls = YtDlpVideoDownloader.ExtractUrlsFromText(rawText);
        if (urls.Count == 0) return;

        if (urls.Count >= 2 || YtDlpVideoDownloader.LooksLikePlaylistUrl(urls[0]))
        {
            string desc = urls.Count >= 2
                ? $"{urls.Count} đường dẫn video"
                : "1 đường dẫn Playlist / Danh sách phát";

            var ask = MessageBox.Show(
                $"Phát hiện {desc} vừa dán vào DubStudio.\n\n" +
                "• Bấm [Yes] để mở Hàng đợi Batch Mode xử lý tự động hàng loạt.\n" +
                "• Bấm [No] để chỉ tải 1 video đầu tiên vào màn hình chính.\n" +
                "• Bấm [Cancel] để hủy.",
                "Dán nhanh Link Video",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (ask == MessageBoxResult.Cancel) return;
            if (ask == MessageBoxResult.Yes)
            {
                OpenBatchQueueWithInitialItems(initialUrls: urls.Select(u => new ExtractedUrlEntry(u)));
                return;
            }
        }

        await ImportUrlInteractiveAsync(rawText);
    }

    private async Task HandleSmartDroppedPathsAsync(string[] rawPaths)
    {
        if (_isBusy || rawPaths.Length == 0) return;

        var dirs = rawPaths.Where(Directory.Exists).ToList();
        var files = rawPaths.Where(File.Exists).ToList();

        var videos = files.Where(f => DropVideoExts.Contains(Path.GetExtension(f))).ToList();
        var subs = files.Where(f => DropSubExts.Contains(Path.GetExtension(f))).ToList();
        var audios = files.Where(f => DropAudioExts.Contains(Path.GetExtension(f))).ToList();
        var images = files.Where(f => DropImageExts.Contains(Path.GetExtension(f))).ToList();

        // 1. Nếu thả Thư mục hoặc từ 2 Video trở lên -> Gợi ý mở thẳng trong Batch Mode!
        if (dirs.Count > 0 || videos.Count >= 2)
        {
            string label = dirs.Count > 0
                ? $"{dirs.Count} thư mục{(videos.Count > 0 ? $" & {videos.Count} video" : "")}"
                : $"{videos.Count} tệp video";

            var ask = MessageBox.Show(
                $"Bạn vừa kéo thả {label} vào DubStudio.\n\n" +
                "• Bấm [Yes] để đưa toàn bộ vào Hàng đợi Batch Mode xử lý hàng loạt.\n" +
                "• Bấm [No] để chỉ mở 1 video đầu tiên trên màn hình chính.\n" +
                "• Bấm [Cancel] để hủy.",
                "Kéo thả nhiều Video / Thư mục",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (ask == MessageBoxResult.Cancel) return;
            if (ask == MessageBoxResult.Yes)
            {
                OpenBatchQueueWithInitialItems(initialPaths: rawPaths);
                return;
            }

            if (videos.Count == 0 && dirs.Count > 0)
            {
                var firstInDir = Directory.EnumerateFiles(dirs[0], "*.*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => DropVideoExts.Contains(Path.GetExtension(f)));
                if (!string.IsNullOrWhiteSpace(firstInDir))
                    videos.Add(firstInDir);
            }
        }

        // 2. Nếu có 1 Video -> Nạp dự án Video trước
        if (videos.Count > 0)
            await LoadVideoFileAsync(videos[0]);

        // Nếu vẫn chưa có dự án Video mở mà chỉ thả lẻ .srt / .mp3 / .png -> Hướng dẫn thân thiện
        if (_currentProject == null)
        {
            if (subs.Count > 0 || audios.Count > 0 || images.Count > 0)
            {
                MessageBox.Show(
                    "Hãy mở hoặc kéo thả tệp Video vào trước — hoặc kéo chọn cả tệp Video kèm tệp Phụ đề (.SRT) / Nhạc nền (.MP3) / Logo (.PNG) thả vào cùng lúc!",
                    "Chưa nạp Video dự án",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            return;
        }

        // 3. Nếu có kèm tệp Phụ đề (.srt / .ass / .ssa / .vtt) -> Hỏi nạp làm Phụ đề gốc hay Bản dịch
        if (subs.Count > 0)
        {
            var subPath = subs[0];
            var subChoice = MessageBox.Show(
                $"Bạn muốn nạp tệp phụ đề '{Path.GetFileName(subPath)}' theo chế độ nào?\n\n" +
                "• Bấm [Yes]: Nạp làm PHỤ ĐỀ GỐC (để chạy AI Dịch sang ngôn ngữ đích).\n" +
                "• Bấm [No]: Nạp làm BẢN DỊCH / THUYẾT MINH (để đọc giọng TTS hoặc đóng Sub ngay).\n" +
                "• Bấm [Cancel]: Bỏ qua tệp phụ đề này.",
                "Nhập nhanh Phụ đề kéo thả",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (subChoice == MessageBoxResult.Yes)
                ImportExternalSubtitleFromPath(subPath, SubtitleImportMode.AsOriginal);
            else if (subChoice == MessageBoxResult.No)
                ImportExternalSubtitleFromPath(subPath, SubtitleImportMode.AsTranslated);
        }

        // 4. Nếu có kèm tệp Âm thanh (.mp3 / .wav / .m4a...) -> Tự gắn làm Nhạc nền BGM (Auto-Ducking)
        if (audios.Count > 0)
            AttachCustomBgmFromPath(audios[0]);

        // 5. Nếu có kèm tệp Hình ảnh (.png / .jpg / .webp) -> Tự chèn làm Logo / Lớp phủ ảnh trên Track 2
        if (images.Count > 0 && _hasVideoLoaded)
            InsertImageOverlayFromPath(images[0], TimelineCtrl.CurrentTime);
    }
    private void ChkBatchMode_Click(object sender, RoutedEventArgs e)
    {
        ChkBatchMode.IsChecked = false;
        BtnBatchQueue_Click(sender, e);
    }

    // =========================================================================
    // TRỢ LÝ KHỞI ĐẦU 30 GIÂY, DỰ PHÒNG API KEY, MẪU DỰNG 1 CHẠM & NGHE MẪU GIỌNG
    // =========================================================================
    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_config.PreferredQuickTemplateId))
            ApplyQuickCreatorTemplate(_config.PreferredQuickTemplateId, saveAsPreferred: false, silentToast: true);
        else
            UpdateQuickTemplateCardsVisual();

        if (!_config.HasCompletedWelcomeSetup && IsVisible)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (IsVisible && !_isBusy)
                    OpenWelcomeSetupWizard(isAutoFirstRun: true);
            });
        }
    }

    private void BtnOpenWelcomeWizard_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        OpenWelcomeSetupWizard(isAutoFirstRun: false);
    }

    private void OpenWelcomeSetupWizard(bool isAutoFirstRun)
    {
        var wiz = new WelcomeSetupWindow(_config, _workspaceService) { Owner = this };
        bool? ok = wiz.ShowDialog();
        if (ok == true)
        {
            _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
            ReloadVoices();
            SyncRecModelComboFromConfig();
            SyncStep2QuickApiUi();
            RefreshStep1ModelStates();

            if (!string.IsNullOrWhiteSpace(wiz.SelectedStarterTemplateId))
                ApplyQuickCreatorTemplate(wiz.SelectedStarterTemplateId, saveAsPreferred: true, silentToast: false);
            else if (string.IsNullOrWhiteSpace(_config.PreferredQuickTemplateId) && !string.IsNullOrWhiteSpace(_activeQuickTemplateId))
                ApplyQuickCreatorTemplate(null, saveAsPreferred: true, silentToast: true);

            if (wiz.RequestOpenFullSettings)
            {
                BtnSettings_Click(this, new RoutedEventArgs());
                return;
            }

            var active = _config.GetActiveTranslatorProfile();
            TxtMiniStatus.Text = $"•  Sẵn sàng làm việc — Nguồn dịch: {active.DisplayName} · Whisper {_config.WhisperModel}";
        }
        else if (isAutoFirstRun)
        {
            // Nếu người dùng bấm đóng dấu X ở lần đầu, vẫn không ép hiện lại gây phiền nếu họ không muốn
            _config.HasCompletedWelcomeSetup = true;
            _workspaceService.SaveConfig(_config);
        }
    }

    /// <summary>
    /// Bảo vệ người dùng mới: nếu đang chọn hãng AI cần API Key nhưng chưa dán Key,
    /// cho phép dán nhanh ngay lập tức hoặc chuyển 1 chạm sang Dịch Miễn Phí (Edge + Google Web) và chạy tiếp luôn.
    /// </summary>
    private bool EnsureTranslatorReadyOrFallback()
    {
        _config.EnsureProviderProfilesInitialized();
        var active = _config.GetActiveTranslatorProfile();
        if (active.IsConfigured)
            return true;

        var choice = MessageBox.Show(
            $"Nguồn dịch đang chọn là '{active.DisplayName}' nhưng bạn chưa dán API Key.\n\n" +
            $"• Bấm [Yes] để mở bảng dán nhanh API Key cho {active.DisplayName} rồi dịch tiếp ngay.\n" +
            "• Bấm [No] để chuyển sang 'Dịch miễn phí (Edge + Google Web — Không cần Key)' và chạy luôn.\n" +
            "• Bấm [Cancel] để hủy thao tác.",
            "Chưa nhập API Key dịch thuật",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (choice == MessageBoxResult.Cancel)
            return false;

        if (choice == MessageBoxResult.Yes)
        {
            var dlg = new SettingsWindow(_config, _workspaceService, _currentProject?.WorkspaceDir) { Owner = this };
            dlg.SelectInitialTab("ApiKeys", active.Id);
            if (dlg.ShowDialog() == true)
            {
                _workspaceService.SaveConfig(_config);
                _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
                ReloadVoices();
                SyncRecModelComboFromConfig();
                SyncStep2QuickApiUi();
                RefreshStep1ModelStates();
            }

            if (_config.GetActiveTranslatorProfile().IsConfigured)
                return true;

            TxtMiniStatus.Text = "•  Chưa lưu API Key — đã tạm dừng bước dịch";
            return false;
        }

        // Người dùng chọn [No] -> Tự chuyển sang Dịch miễn phí Không cần Key và chạy tiếp luôn!
        _config.ActiveTranslatorProfileId = "freeweb";
        _config.SyncActiveProfileToLegacyFields();
        _workspaceService.SaveConfig(_config);
        _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
        SyncStep2QuickApiUi();
        TxtMiniStatus.Text = "•  Đã tự chuyển sang Dịch miễn phí (Edge + Google Web · Không cần API Key)";
        return true;
    }

    private void BtnQuickTemplateCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isBusy) return;
        if ((sender as FrameworkElement)?.Tag is not string id) return;

        // Bấm lại vào đúng thẻ đang chọn trên màn hình rỗng -> bỏ chọn
        if (_currentProject == null && string.Equals(_activeQuickTemplateId, id, StringComparison.OrdinalIgnoreCase))
        {
            ApplyQuickCreatorTemplate(null, saveAsPreferred: false, silentToast: false);
            return;
        }

        ApplyQuickCreatorTemplate(id, saveAsPreferred: false, silentToast: false);
    }

    private void BtnClearQuickTemplate_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isBusy) return;
        ApplyQuickCreatorTemplate(null, saveAsPreferred: true, silentToast: false);
    }

    private void BtnQuickTemplatesMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        var menu = new ContextMenu
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#18181F")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#383846")),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F4F4F5")),
            Padding = new Thickness(5)
        };

        menu.Items.Add(new MenuItem
        {
            Header = _currentProject != null
                ? "⚡ ÁP DỤNG MẪU DỰNG 1 CHẠM CHO VIDEO ĐANG MỞ (CÓ HỖ TRỢ CTRL+Z)"
                : "⚡ CHỌN SẴN MẪU DỰNG 1 CHẠM TRƯỚC KHI NHẬP VIDEO",
            IsEnabled = false,
            FontSize = 10.2,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"))
        });

        foreach (var tmpl in QuickCreatorTemplateCatalog.All)
        {
            bool isActive = string.Equals(_activeQuickTemplateId, tmpl.Id, StringComparison.OrdinalIgnoreCase);
            var headerPanel = new StackPanel { Margin = new Thickness(0, 2, 0, 2), MaxWidth = 420 };
            headerPanel.Children.Add(new TextBlock
            {
                Text = $"{(isActive ? "✓  " : "")}{tmpl.Title}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isActive ? "#F5D06B" : "#F4F4F5"))
            });
            headerPanel.Children.Add(new TextBlock
            {
                Text = tmpl.Subtitle,
                FontSize = 10.5,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9A9AA8")),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 0, 0)
            });

            var item = new MenuItem
            {
                Header = headerPanel,
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isActive ? "#241F13" : "#18181F"))
            };
            string targetId = tmpl.Id;
            item.Click += (_, _) => ApplyQuickCreatorTemplate(targetId, saveAsPreferred: false, silentToast: false);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var resetItem = new MenuItem
        {
            Header = _currentProject != null
                ? "↺  Bỏ chọn mẫu & Khôi phục Khung hình / Màu / Lật gương về gốc"
                : "✕  Bỏ chọn mẫu dựng sẵn (giữ mặc định gốc)",
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FCA5A5"))
        };
        resetItem.Click += (_, _) => ResetQuickTemplateAndProjectVisuals();
        menu.Items.Add(resetItem);

        menu.PlacementTarget = BtnQuickTemplatesMenu;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ResetQuickTemplateAndProjectVisuals()
    {
        ApplyQuickCreatorTemplate(null, saveAsPreferred: true, silentToast: true);

        if (_currentProject != null && _hasVideoLoaded)
        {
            PushUndoSnapshot();
            _currentProject.Canvas = new VideoCanvasConfig();
            _currentProject.ColorGrade = new VideoColorConfig();
            double cursor = 0.0;
            foreach (var c in _currentProject.VideoClips.OrderBy(x => x.TimelineStart).ThenBy(x => x.Id))
            {
                c.IsFlippedH = false;
                if (Math.Abs(c.Speed - 1.04) < 0.01) c.Speed = 1.0;
                c.TimelineStart = Math.Round(cursor, 3);
                cursor += c.Duration;
            }
            _workspaceService.SaveProject(_currentProject);
            SyncColorGradeSlidersFromProject();
            ApplyLiveColorGradeToFlyleaf();
            SyncCropVisualFromProject();
            SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, FindClipAtTimeline(TimelineCtrl.CurrentTime));
            TimelineCtrl.LoadProject(_currentProject);
            RefreshVideoSpecsHeader();
            TxtMiniStatus.Text = "•  Đã bỏ mẫu 1 chạm và đặt lại Khung hình / Màu sắc / Lật gương về gốc";
        }
        else
        {
            TxtMiniStatus.Text = "•  Đã bỏ chọn mẫu dựng sẵn — giữ thông số mặc định gốc";
        }
    }

    private void ApplyQuickCreatorTemplate(string? templateId, bool saveAsPreferred, bool silentToast)
    {
        var tmpl = QuickCreatorTemplateCatalog.GetById(templateId);
        if (tmpl == null)
        {
            _activeQuickTemplateId = string.Empty;
            if (saveAsPreferred)
            {
                _config.PreferredQuickTemplateId = string.Empty;
                _workspaceService.SaveConfig(_config);
            }
            UpdateQuickTemplateCardsVisual();
            if (!silentToast)
                TxtMiniStatus.Text = "•  Đã bỏ chọn mẫu dựng nhanh 1 chạm";
            return;
        }

        _activeQuickTemplateId = tmpl.Id;
        if (saveAsPreferred)
        {
            _config.PreferredQuickTemplateId = tmpl.Id;
            _workspaceService.SaveConfig(_config);
        }

        // 1. Đồng bộ Chế độ làm việc (Thuyết minh vs Phụ đề AI)
        bool isSubOnly = string.Equals(tmpl.WorkMode, "AiSubtitles", StringComparison.OrdinalIgnoreCase);
        _syncingWorkMode = true;
        if (RadModeAiSubtitles != null) RadModeAiSubtitles.IsChecked = isSubOnly;
        if (RadModeDubbing != null) RadModeDubbing.IsChecked = !isSubOnly;
        _syncingWorkMode = false;
        ApplyWorkModeUi(isSubOnly, adjustVolumes: false);

        // 2. Đồng bộ Ngôn ngữ nguồn & Mô hình Nhận dạng Bước 1 (Whisper vs PaddleOCR v5)
        if (!string.IsNullOrWhiteSpace(tmpl.PreferredSourceLang))
        {
            foreach (ComboBoxItem item in CmbSourceLang.Items)
            {
                if (string.Equals(item.Tag?.ToString(), tmpl.PreferredSourceLang, StringComparison.OrdinalIgnoreCase))
                {
                    CmbSourceLang.SelectedItem = item;
                    break;
                }
            }
        }

        if (tmpl.UseOcrRecognition)
        {
            foreach (ComboBoxItem item in CmbRecModel.Items)
            {
                if (string.Equals(item.Tag?.ToString(), "OcrLite", StringComparison.OrdinalIgnoreCase))
                {
                    CmbRecModel.SelectedItem = item;
                    break;
                }
            }
            if (ChkOcrManualRegion != null)
                ChkOcrManualRegion.IsChecked = true;
        }
        else if ((CmbRecModel.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "OcrLite")
        {
            SyncRecModelComboFromConfig();
        }

        // 3. Đồng bộ Phong cách dịch Bước 2
        foreach (ComboBoxItem item in CmbTranslateStyle.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tmpl.TranslateStyleTag, StringComparison.OrdinalIgnoreCase))
            {
                CmbTranslateStyle.SelectedItem = item;
                break;
            }
        }
        TxtContextNote.Text = tmpl.ContextNote;

        // 4. Đồng bộ Giọng đọc & Phân vai Bước 3
        if (tmpl.MultiVoiceMode)
        {
            RadMultiVoice.IsChecked = true;
            if (ChkDiarization.IsEnabled)
                ChkDiarization.IsChecked = true;
        }
        else
        {
            RadSingleVoice.IsChecked = true;
        }

        if (!string.IsNullOrWhiteSpace(tmpl.PreferredVoiceId))
        {
            foreach (var v in CmbVoice.Items)
            {
                var idProp = v?.GetType().GetProperty("Id")?.GetValue(v)?.ToString();
                if (string.Equals(idProp, tmpl.PreferredVoiceId, StringComparison.OrdinalIgnoreCase))
                {
                    CmbVoice.SelectedItem = v;
                    break;
                }
            }
        }

        SliderOrigVol.Value = tmpl.OrigVolume;
        SliderDubVol.Value = tmpl.DubVolume;

        // 5. Đồng bộ Kiểu dáng Phụ đề
        QuickCreatorTemplateCatalog.ApplySubtitleStylePreset(tmpl.Id, _activeStyle);
        SyncStyleSlidersFromModel();

        // 6. Nếu đang có dự án video mở sẵn -> Áp dụng ngay hiệu ứng Khung hình 9:16 / Che sub / Lật gương Reup / Màu sắc!
        if (_currentProject != null && _hasVideoLoaded)
        {
            PushUndoSnapshot();
            if (_compareOriginal)
            {
                _compareOriginal = false;
                BtnCompareOrig.IsChecked = false;
            }

            QuickCreatorTemplateCatalog.ApplyVisualEffectsToProject(tmpl.Id, _currentProject, _activeStyle);
            _workspaceService.SaveProject(_currentProject);

            SyncColorGradeSlidersFromProject();
            ApplyLiveColorGradeToFlyleaf();
            SyncCropVisualFromProject();
            SyncActiveClipVisualEffects(TimelineCtrl.CurrentTime, FindClipAtTimeline(TimelineCtrl.CurrentTime));
            SyncOverlayToolbarStates();
            TimelineCtrl.LoadProject(_currentProject);
            SyncOverlaysOnStage(TimelineCtrl.CurrentTime);
            RefreshVideoSpecsHeader();
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        }

        UpdateQuickTemplateCardsVisual();
        if (!silentToast)
        {
            TxtMiniStatus.Text = _currentProject != null
                ? $"•  Đã áp dụng mẫu '{tmpl.ShortChipLabel}' cho video hiện tại (bấm Ctrl+Z nếu muốn hoàn tác)"
                : $"•  Đã chọn sẵn mẫu '{tmpl.ShortChipLabel}' — nhập video vào sẽ tự động dựng khung & cấu hình!";
        }
    }

    private void UpdateQuickTemplateCardsVisual()
    {
        var tmpl = QuickCreatorTemplateCatalog.GetById(_activeQuickTemplateId);

        if (TxtQuickTemplatesMenuLabel != null)
            TxtQuickTemplatesMenuLabel.Text = tmpl != null ? $"{tmpl.ShortChipLabel.Replace(tmpl.BadgeIcon, "").Trim()} ▾" : "Mẫu ▾";

        if (BtnClearQuickTemplate != null)
            BtnClearQuickTemplate.Visibility = tmpl != null ? Visibility.Visible : Visibility.Collapsed;

        if (TxtEmptyActiveTemplateHint != null)
        {
            if (tmpl != null)
            {
                TxtEmptyActiveTemplateHint.Text = $"✓ Đã chọn mẫu: {tmpl.Title}";
                TxtEmptyActiveTemplateHint.Visibility = Visibility.Visible;
            }
            else
            {
                TxtEmptyActiveTemplateHint.Text = "";
                TxtEmptyActiveTemplateHint.Visibility = Visibility.Collapsed;
            }
        }

        var cards = new[]
        {
            BtnPresetCardTiktok, BtnPresetCardDouyin, BtnPresetCardReup,
            BtnPresetCardYoutube, BtnPresetCardOcr, BtnPresetCardBilingual
        };

        foreach (var btn in cards)
        {
            if (btn == null) continue;
            bool sel = tmpl != null && string.Equals(btn.Tag?.ToString(), tmpl.Id, StringComparison.OrdinalIgnoreCase);
            btn.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#2A2212" : "#1B1B22"));
            btn.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#E5B84B" : "#2D2D39"));
            btn.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#F5D06B" : "#E4E4EC"));
        }
    }

    private void ResetVoiceSampleButtonUi()
    {
        _isPlayingVoiceSample = false;
        _playingVoiceSampleKey = string.Empty;
        if (TxtPreviewVoiceSample != null)
            TxtPreviewVoiceSample.Text = "▶ Mẫu";
        if (BtnPreviewVoiceSample != null)
            BtnPreviewVoiceSample.IsEnabled = true;
    }

    private static string GetVoiceSampleSentence(string voiceId)
    {
        string lower = (voiceId ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.StartsWith("zh-"))
            return "大家好，欢迎来到我们的影视解说频道。";
        if (lower.StartsWith("en-"))
            return "Hello everyone, welcome back to our movie recap channel.";
        if (lower.StartsWith("ja-"))
            return "皆さんこんにちは、映画レビューチャンネルへようこそ。";
        if (lower.StartsWith("ko-"))
            return "안녕하세요 여러분, 영화 리뷰 채널에 오신 것을 환영합니다.";
        return "Xin chào các bạn, đây là giọng thuyết minh mẫu trên DubStudio.";
    }

    private async void BtnPreviewVoiceSample_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        string voiceId = CmbVoice.SelectedValue?.ToString() ?? "vi-VN-NamMinhNeural";
        string providerKey = (_config.TtsProviderType ?? "EdgeCli").Trim().ToLowerInvariant();
        string cacheIdentity = $"{providerKey}_{voiceId}";

        // Nếu đang phát đúng mẫu giọng này -> bấm lần nữa là Dừng ngay
        if (_isPlayingVoiceSample && string.Equals(_playingVoiceSampleKey, cacheIdentity, StringComparison.OrdinalIgnoreCase))
        {
            StopAudioPreview();
            return;
        }

        PauseVideo();
        StopAudioPreview();

        var cacheDir = Path.Combine(_workspaceService.AppDataRoot, "cache", "voice_previews");
        Directory.CreateDirectory(cacheDir);

        string safeName = cacheIdentity;
        foreach (var ch in Path.GetInvalidFileNameChars().Concat(new[] { '#', ':', '/', '\\', ' ' }))
            safeName = safeName.Replace(ch, '_');

        string ext = string.Equals(_config.TtsProviderType, "EdgeCli", StringComparison.OrdinalIgnoreCase) ? ".mp3" : ".wav";
        string sampleFile = Path.Combine(cacheDir, $"{safeName}_v1{ext}");

        var cts = new CancellationTokenSource();
        _voiceSampleCts = cts;

        try
        {
            if (!File.Exists(sampleFile) || new FileInfo(sampleFile).Length < 512)
            {
                TxtPreviewVoiceSample.Text = "⏳...";
                BtnPreviewVoiceSample.IsEnabled = false;

                var tts = AiProviderFactory.CreateTtsProvider(_config);
                string sampleText = GetVoiceSampleSentence(voiceId);
                await tts.SynthesizeToFileAsync(sampleText, voiceId, sampleFile, cts.Token);
            }

            if (cts.IsCancellationRequested)
                return;

            BtnPreviewVoiceSample.IsEnabled = true;
            _isPlayingVoiceSample = true;
            _playingVoiceSampleKey = cacheIdentity;
            TxtPreviewVoiceSample.Text = "⏹ Dừng";

            double vol = Math.Clamp(SliderDubVol?.Value ?? 1.0, 0.4, 1.5);
            _audioPreviewPlayer.PlayFile(sampleFile, volume: vol);
            TxtMiniStatus.Text = $"•  Đang nghe mẫu giọng: {TxtSelectedVoiceName.Text}";
        }
        catch (OperationCanceledException)
        {
            ResetVoiceSampleButtonUi();
        }
        catch (Exception ex)
        {
            ResetVoiceSampleButtonUi();
            MessageBox.Show($"Không thể tạo mẫu nghe thử cho giọng '{voiceId}':\n{ex.Message}", "Lỗi nghe thử giọng", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (_voiceSampleCts == cts)
                _voiceSampleCts = null;
        }
    }
}
