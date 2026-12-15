using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DubStudio.App.Audio;
using DubStudio.App.Views;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Pipelines;
using DubStudio.Engines.Providers;
using Microsoft.Win32;
using DubStudio.Engines.Media;
using FlyleafLib;
using FlyleafLib.MediaPlayer;
using System.Text.Json;

namespace DubStudio.App;

public partial class MainWindow : Window
{
    private readonly WorkspaceService _workspaceService = new();
    private readonly FlyleafAudioPlayer _audioPreviewPlayer = new();
    private readonly FlyleafAudioPlayer _liveDubPlayer = new();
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
    private bool _syncSubWithVideo = true;
    private bool _autoRippleEdit = true;
    private bool _origTrackMuted;
    private double _lastPlaybackTimelineSec;
    private readonly Stack<string> _undoStack = new();
    private readonly Stack<string> _redoStack = new();
    private bool _syncingQuickAi;
    private bool _isEditingCrop;
    private bool _syncingClipAudioPopup;
    private bool _clipAudioPopupPushedUndo;
    

    public MainWindow()
    {
        InitializeComponent();
        InitializeFlyleaf();

        _config = _workspaceService.LoadConfig();
        _config.EnsureProviderProfilesInitialized();
        _config.SyncActiveProfileToLegacyFields();
        _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
        ReloadVoices();

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _playbackTimer.Tick += PlaybackTimer_Tick;

        _liveDubPlayer.PlaybackEnded += (_, _) => _liveDubEnded = true;
        _audioPreviewPlayer.Volume = 1.0;
        _audioPreviewPlayer.MediaFailed += (_, err) =>
            Dispatcher.BeginInvoke(() => MessageBox.Show($"Lỗi phát audio: {err}"));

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
                _syncingSelection = true;
                ListSegments.SelectedItem = null;
                _syncingSelection = false;
            }
            UpdateSelectedElementBar();
        };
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
        TimelineCtrl.BlurTrackToggled += (s, on) => ToggleBlurOverlay(on);
        TimelineCtrl.OriginalAudioToggled += (s, on) =>
        {
            _origTrackMuted = !on;
            if (_flyleafPlayer != null) _flyleafPlayer.Audio.Mute = _origTrackMuted;
        };

        ApplySubtitleStyleToOverlay();
        PreviewKeyDown += MainWindow_PreviewKeyDown;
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

        // Esc: rời khỏi ô gõ chữ hoặc thoát chế độ Dao cắt về Con trỏ
        if (e.Key == Key.Escape)
        {
            if (isTyping)
            {
                Keyboard.ClearFocus();
                FocusManager.SetFocusedElement(this, this);
            }
            else if (_isEditingCrop)
            {
                SetCropEditMode(false);
            }
            else if (TimelineCtrl.IsRazorMode)
            {
                SetTimelineRazorMode(false);
            }
            e.Handled = true;
            return;
        }

        if (isTyping) return;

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
    

    private void SetBusy(bool busy, string? message = null)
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
        BtnShortenOverflows.IsEnabled = !busy && _currentProject != null &&
            _currentProject.Segments.Any(s => s.Status == "overflow");
        BtnBatchQueue.IsEnabled = !busy;
        ChkBatchMode.IsEnabled = !busy;
        TopProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        TopProgressBar.IsIndeterminate = busy;

        if (!string.IsNullOrWhiteSpace(message))
            TxtMiniStatus.Text = $"•  {message}";
    }

    private IProgress<string> CreateProgress() =>
        new Progress<string>(msg => TxtMiniStatus.Text = $"•  {msg}");

    private void RefreshAllCounters()
    {
        if (!IsLoaded) return;

        bool hasVideo = _currentProject != null;
        BtnRunAuto.IsEnabled = !_isBusy && hasVideo;
        BtnStep1Run.IsEnabled = !_isBusy && hasVideo;
        BtnStep2Run.IsEnabled = !_isBusy && hasVideo;
        BtnStep3Run.IsEnabled = !_isBusy && hasVideo;
        BtnTranslateMissing.IsEnabled = !_isBusy && hasVideo;
        BtnAudioMissing.IsEnabled = !_isBusy && hasVideo;

        int total = _currentProject?.Segments.Count ?? 0;
        int untranslated = _currentProject?.Segments.Count(s => string.IsNullOrWhiteSpace(s.TranslatedText)) ?? 0;
        int attention = _currentProject?.Segments.Count(s => s.Status == "overflow") ?? 0;
        int missingAudio = _currentProject?.Segments.Count(s =>
            string.IsNullOrWhiteSpace(s.AudioFile) ||
            (_currentProject != null && !File.Exists(Path.Combine(_currentProject.WorkspaceDir, s.AudioFile)))) ?? 0;

        TxtSearchPlaceholder.Text = $"Tìm trong {total} câu...";
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearchSub.Text) ? Visibility.Visible : Visibility.Collapsed;

        ChipUntranslated.Content = $"Chưa dịch {untranslated}";
        ChipAttention.Content = $"Cần chú ý {attention}";
        ChipMissingAudio.Content = $"Thiếu audio {missingAudio}";
        TxtMissingTransCount.Text = untranslated.ToString();
        TxtMissingAudioCount.Text = missingAudio.ToString();
        TxtOverflowCount.Text = attention.ToString();
        BtnShortenOverflows.IsEnabled = !_isBusy && hasVideo && attention > 0;
        BtnShortenOverflows.Opacity = attention > 0 ? 1.0 : 0.62;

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
    private void SyncInputsToProject()
    {
        if (_currentProject == null) return;
        _currentProject.ContextNote = TxtContextNote.Text;
        _currentProject.FilmProfile = TxtMovieProfile.Text.Trim();
        _currentProject.PronunciationDictionary = TxtPronunciationDict.Text;
    }

    private void SyncFilmProfileFromProject()
    {
        if (_currentProject == null) return;
        if (!string.IsNullOrWhiteSpace(_currentProject.FilmProfile) &&
            TxtMovieProfile.Text != _currentProject.FilmProfile)
        {
            TxtMovieProfile.Text = _currentProject.FilmProfile;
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
            _currentProject.SubtitleStyle = _activeStyle;

            EmptyVideoState.Visibility = Visibility.Collapsed;
            BtnHeaderImportEmpty.Visibility = Visibility.Collapsed;
            PanelVideoLoadedHeader.Visibility = Visibility.Visible;
            OpenVideoSource(_currentProject.SourceVideo);
            VideoOverlayCanvas.Visibility = Visibility.Visible;
            VideoInteractionLayer.Visibility = Visibility.Visible;

            TxtVideoFileName.Text = Path.GetFileName(_currentProject.SourceVideo);
            TxtVideoDurHeader.Text = TimeSpan.FromSeconds(_currentProject.VideoDuration).ToString(@"mm\:ss");
            RefreshVideoSpecsHeader();

            BindSegmentsToUi(reloadTimelineCache: true);
            UpdateTimecodeDisplay(0);
            SetCropEditMode(false);
            SyncBlurBoxVisualFromProject();
            SyncCropVisualFromProject();
            SyncActiveClipVisualEffects(0, FindClipAtTimeline(0));
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                SyncBlurBoxVisualFromProject();
                SyncCropVisualFromProject();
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
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void VideoArea_Drop(object sender, DragEventArgs e)
    {
        if (_isBusy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            await LoadVideoFileAsync(files[0]);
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
        BlurBoxVisual.Visibility = Visibility.Collapsed;
        CropBoxVisual.Visibility = Visibility.Collapsed;
        PanelCropPresetBar.Visibility = Visibility.Collapsed;
        ClipFadeVeil.Visibility = Visibility.Collapsed;
        HideCropMasks();
        _isEditingCrop = false;
        ToolCrop.IsChecked = false;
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
    private async Task RunStep1RecognitionAsync(IProgress<string> progress)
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

            OcrRegionConfig region = ChkOcrManualRegion.IsChecked == true
                ? new OcrRegionConfig(
                    TopRatio: _currentProject.BlurY,
                    HeightRatio: _currentProject.BlurH,
                    LeftRatio: _currentProject.BlurX,
                    WidthRatio: _currentProject.BlurW,
                    Fps: fps,
                    ModelLang: ocrModelLang)
                : new OcrRegionConfig(Fps: fps, ModelLang: ocrModelLang);

            await _pipeline.ExtractSubtitlesByOcrAsync(
                _currentProject,
                _config.FfmpegPath,
                region,
                progress,
                enableDiarization: useDiarization);
        }
        else
        {
            await _pipeline.TranscribeAsync(
                _currentProject,
                progress,
                mergeShortSentences: mergeShort,
                enableDiarization: useDiarization);
        }
    }

    private async void BtnTranscribe_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        bool isOcr = (CmbRecModel.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "OcrLite";
        SetBusy(true, isOcr ? "Đang quét OCR phụ đề cứng trên video..." : "Đang chạy Whisper nhận dạng giọng nói...");
        try
        {
            _currentProject.SourceLang = GetSelectedSourceLang();
            _currentProject.DefaultVoice = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;

            await RunStep1RecognitionAsync(CreateProgress());

            BindSegmentsToUi();
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
            RefreshStep1ModelStates();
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
        SetBusy(true, "Đang dịch toàn bộ theo ngữ cảnh...");
        try
        {
            SyncInputsToProject();
            if (string.Equals(_config.GetActiveTranslatorProfile().Id, "ollama", StringComparison.OrdinalIgnoreCase))
                await OllamaLocalManager.EnsureServerRunningAsync(CreateProgress());
            await _pipeline.TranslateAsync(_currentProject, onlyMissing: false, CreateProgress());
            SyncFilmProfileFromProject();
            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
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
        SetBusy(true, "Đang dịch các câu còn thiếu...");
        try
        {
            SyncInputsToProject();
            if (string.Equals(_config.GetActiveTranslatorProfile().Id, "ollama", StringComparison.OrdinalIgnoreCase))
                await OllamaLocalManager.EnsureServerRunningAsync(CreateProgress());
            await _pipeline.TranslateAsync(_currentProject, onlyMissing: true, CreateProgress());
            SyncFilmProfileFromProject();
            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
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
    private void AssignVoicesForProject(string defaultVoiceId, bool onlyEmptyVoice = false)
    {
        if (_currentProject == null || _currentProject.Segments.Count == 0)
            return;

        bool isMultiVoice = RadMultiVoice.IsChecked == true;
        var availableVoices = AiProviderFactory.CreateTtsProvider(_config).GetAvailableVoices();

        if (!isMultiVoice)
        {
            foreach (var seg in _currentProject.Segments)
            {
                if (!onlyEmptyVoice || string.IsNullOrWhiteSpace(seg.VoiceId))
                    seg.VoiceId = defaultVoiceId;
            }
            return;
        }

        if (onlyEmptyVoice)
        {
            var targets = _currentProject.Segments
                .Where(s => string.IsNullOrWhiteSpace(s.VoiceId))
                .ToList();

            if (targets.Count > 0)
                SpeakerVoiceAssigner.AssignVoices(targets, availableVoices, defaultVoiceId, multiVoiceMode: true);
        }
        else
        {
            var voiceMap = SpeakerVoiceAssigner.AssignVoices(
                _currentProject.Segments,
                availableVoices,
                defaultVoiceId,
                multiVoiceMode: true);

            if (voiceMap.Count > 1)
                TxtMiniStatus.Text = $"•  Đa giọng đọc: đã phân {voiceMap.Count} nhân vật theo {availableVoices.Count} giọng sẵn có";
        }

        _workspaceService.SaveProject(_currentProject);
    }

    private async void BtnTtsAll_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        StopAudioPreview();
        SetBusy(true, "Đang tạo giọng đọc thuyết minh...");
        try
        {
            var voiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            AssignVoicesForProject(voiceId, onlyEmptyVoice: false);

            SyncInputsToProject();
            await _pipeline.SynthesizeAllAsync(_currentProject, onlyMissing: false, _maxDubSpeed, CreateProgress());
            if (_config.AutoShortenOverflowAfterTts && _currentProject.Segments.Any(s => s.Status == "overflow"))
                await _pipeline.AutoShortenOverflowsAsync(_currentProject, _maxDubSpeed, CreateProgress());
            TimelineCtrl.LoadProject(_currentProject);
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
        SetBusy(true, "Đang tạo giọng cho các câu còn thiếu...");
        try
        {
            var voiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            AssignVoicesForProject(voiceId, onlyEmptyVoice: true);

            SyncInputsToProject();
            await _pipeline.SynthesizeAllAsync(_currentProject, onlyMissing: true, _maxDubSpeed, CreateProgress());
            TimelineCtrl.LoadProject(_currentProject);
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
        SetBusy(true, "Đang rà soát và rút gọn các câu tràn khung...");
        try
        {
            SyncInputsToProject();
            int remaining = await _pipeline.AutoShortenOverflowsAsync(
                _currentProject,
                _maxDubSpeed,
                CreateProgress());

            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
            TxtMiniStatus.Text = remaining == 0
                ? "•  Đã rút gọn sạch các câu tràn khung!"
                : $"•  Đã rút gọn xong (còn {remaining} câu vẫn vượt tốc độ tối đa).";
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

        StopAudioPreview();
        SetBusy(true, "Đang xử lý video trọn gói...");
        try
        {
            _currentProject.SourceLang = GetSelectedSourceLang();
            SyncInputsToProject();
            var voiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            _currentProject.DefaultVoice = voiceId;

            var progress = CreateProgress();
            await RunStep1RecognitionAsync(progress);
            BindSegmentsToUi();

            if (string.Equals(_config.GetActiveTranslatorProfile().Id, "ollama", StringComparison.OrdinalIgnoreCase))
                await OllamaLocalManager.EnsureServerRunningAsync(progress);

            await _pipeline.TranslateAsync(_currentProject, onlyMissing: false, progress);
            SyncFilmProfileFromProject();
            RefreshAllCounters();

            // Phân giọng (1 giọng hoặc Đa giọng) trước khi chạy TTS
            AssignVoicesForProject(voiceId, onlyEmptyVoice: false);

            await _pipeline.SynthesizeAllAsync(_currentProject, onlyMissing: false, _maxDubSpeed, progress);
            if (_config.AutoShortenOverflowAfterTts && _currentProject.Segments.Any(s => s.Status == "overflow"))
                await _pipeline.AutoShortenOverflowsAsync(_currentProject, _maxDubSpeed, progress);

            TimelineCtrl.LoadProject(_currentProject);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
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

        // Đồng bộ lại 2 thanh âm lượng nếu người dùng chỉnh ngay trong hộp thoại xuất
        SliderOrigVol.Value = opts.OrigVolume;
        SliderDubVol.Value = opts.DubVolume;

        SetBusy(true, $"Đang xuất video ({opts.ContainerFormat.ToUpperInvariant()} · {opts.VideoCodec})...");
        try
        {
            var (outVideo, outSrt) = await _pipeline.ExportVideoAsync(
                _currentProject,
                opts.OrigVolume,
                opts.DubVolume,
                CreateProgress(),
                subtitleStyle: _activeStyle,
                burnSubtitles: opts.BurnSubtitles,
                exportOptions: opts);

            if (opts.OpenFolderAfterExport && File.Exists(outVideo))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{outVideo}\"")
                {
                    UseShellExecute = true
                });
            }

            var srtLine = !string.IsNullOrWhiteSpace(outSrt) && File.Exists(outSrt)
                ? $"\nPhụ đề: {outSrt}"
                : string.Empty;

            MessageBox.Show(
                $"Xuất thành công!\n\nVideo: {outVideo}{srtLine}",
                "DubStudio — Hoàn tất",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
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
            ChkDiarization.IsChecked = _config.EnableSpeakerDiarization;

        // Cập nhật hộp cảnh báo viền cam theo đúng mô hình còn thiếu (đủ hết thì ẩn luôn)
        var missingNotes = new List<string>();
        if (isOcr && !hasOcr)
            missingNotes.Add("PaddleOCR v4 (~18 MB)");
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
                $"Chưa tải: {string.Join(" & ", missingNotes)}. Mở Cài đặt AI → tab Mô hình AI để tải về máy.";
        }
    }

    private void ChkDiarization_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _config == null) return;
        _config.EnableSpeakerDiarization = ChkDiarization.IsChecked == true;
        _workspaceService.SaveConfig(_config);
    }

    private void ChkOcrManualRegion_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _currentProject == null) return;
        if (ChkOcrManualRegion.IsChecked == true)
        {
            // Tận dụng khung kéo thả sẵn có trên sân khấu video để người dùng khoanh vùng phụ đề gốc
            ToggleBlurOverlay(true);
            TxtMiniStatus.Text = "•  Kéo chỉnh khung cam trên video để chọn đúng vùng quét OCR phụ đề gốc";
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
            TxtRecModelDesc.Text = "Quét phụ đề cứng in trên video bằng PaddleOCR v4 · chạy trên máy";
            RowMergeSentences.Opacity = 0.45;
            ChkMergeSentences.IsEnabled = false;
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

    private void CmbTranslateStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || TxtContextNote == null) return;
        var tag = (CmbTranslateStyle.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "default";

        TxtContextNote.Text = tag switch
        {
            "review" => "Video review, chia sẻ kiến thức: tông thân thiện, tự nhiên, xưng mình - các bạn.",
            "historical" => "Phim cổ trang / tiên hiệp: văn phong Hán Việt vừa phải, xưng hô ta - ngươi, huynh - muội chuẩn bối cảnh.",
            "movie" => "Phim hiện đại: thoại ngắn gọn, tự nhiên đúng khẩu ngữ đời thường, bám sát cảm xúc nhân vật.",
            "custom" => TxtContextNote.Text,
            _ => "Dịch tự nhiên, mạch lạc như người thuyết minh thực tế, giữ nhất quán đại từ xưng hô."
        };

        if (tag == "custom")
            TxtContextNote.Visibility = Visibility.Visible;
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
        bool willShow = CmbVoice.Visibility != Visibility.Visible;
        CmbVoice.Visibility = willShow ? Visibility.Visible : Visibility.Collapsed;
        if (willShow)
            CmbVoice.IsDropDownOpen = true;
    }

    private void ReloadVoices()
    {
        var tts = AiProviderFactory.CreateTtsProvider(_config);
        var voices = tts.GetAvailableVoices();
        CmbVoice.ItemsSource = voices;
        if (voices.Count > 0)
        {
            CmbVoice.SelectedIndex = 0;
            if (TxtSelectedVoiceName != null)
                TxtSelectedVoiceName.Text = ExtractVoiceDisplayName(voices[0]);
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
        CmbVoice.Visibility = Visibility.Collapsed;
    }

    private void BtnTogglePronunciationDict_Click(object sender, RoutedEventArgs e)
    {
        TxtPronunciationDict.Visibility = TxtPronunciationDict.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (TxtPronunciationDict.Visibility == Visibility.Visible)
            TxtPronunciationDict.Focus();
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

        // Chế độ con trỏ thường: click vào video để Phát / Tạm dừng nhanh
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

    private void ToolMosaic_Click(object sender, RoutedEventArgs e) =>
        ToggleBlurOverlay(ToolMosaic.IsChecked == true);

    private void ToggleBlurOverlay(bool enabled)
    {
        if (enabled)
        {
            if (_isEditingCrop) SetCropEditMode(false);
            ResetVideoViewport();
        }
        ToolMosaic.IsChecked = enabled;
        if (_currentProject != null)
        {
            _currentProject.BlurEnabled = enabled;
            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject);
        }
        SyncBlurBoxVisualFromProject();
    }

    private void RefreshVideoSpecsHeader()
    {
        if (_currentProject == null || TxtVideoSpecsHeader == null) return;
        if (_currentProject.Crop?.HasEffectiveCrop == true)
        {
            var (cw, ch) = _currentProject.GetEffectiveVideoDimensions();
            TxtVideoSpecsHeader.Text =
                $"{_currentProject.VideoWidth}×{_currentProject.VideoHeight} → Crop {cw}×{ch} · {_currentProject.VideoFps:0.##} fps";
        }
        else
        {
            TxtVideoSpecsHeader.Text =
                $"{_currentProject.VideoWidth}×{_currentProject.VideoHeight} · {_currentProject.VideoFps:0.##} fps";
        }
    }

    private void ToolCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            ToolCrop.IsChecked = false;
            MessageBox.Show("Hãy nhập video trước khi cắt khung hình (Crop).");
            return;
        }
        SetCropEditMode(ToolCrop.IsChecked == true);
    }

    private void SetCropEditMode(bool editing)
    {
        if (_currentProject == null || !_hasVideoLoaded)
            editing = false;

        _isEditingCrop = editing;
        ToolCrop.IsChecked = editing;
        PanelCropPresetBar.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;

        if (editing && _currentProject != null)
        {
            ResetVideoViewport();
            _currentProject.Crop ??= new VideoCropConfig();
            if (!_currentProject.Crop.IsEnabled)
            {
                PushUndoSnapshot();
                _currentProject.Crop.IsEnabled = true;
                if (_currentProject.Crop.Width >= 0.995 && _currentProject.Crop.Height >= 0.995)
                {
                    _currentProject.Crop.X = 0.08;
                    _currentProject.Crop.Y = 0.08;
                    _currentProject.Crop.Width = 0.84;
                    _currentProject.Crop.Height = 0.84;
                    _currentProject.Crop.AspectPreset = "Free";
                }
                _workspaceService.SaveProject(_currentProject);
            }
            TxtMiniStatus.Text = "•  Chế độ Crop: kéo khung vàng hoặc chọn tỉ lệ 9:16 / 16:9 / 1:1 · bấm Esc hoặc '✓ Xong' để hoàn tất";
        }

        UpdateCropPresetButtonStyles();
        SyncCropVisualFromProject();
        RefreshVideoSpecsHeader();
    }

    private void HideCropMasks()
    {
        CropMaskTop.Visibility = Visibility.Collapsed;
        CropMaskBottom.Visibility = Visibility.Collapsed;
        CropMaskLeft.Visibility = Visibility.Collapsed;
        CropMaskRight.Visibility = Visibility.Collapsed;
    }

    private static double? TryGetCropPresetRatio(string? preset) => preset switch
    {
        "9:16" => 9.0 / 16.0,
        "16:9" => 16.0 / 9.0,
        "1:1" => 1.0,
        "4:3" => 4.0 / 3.0,
        _ => null
    };

    private void UpdateCropPresetButtonStyles()
    {
        string active = _currentProject?.Crop?.AspectPreset ?? "Free";
        foreach (var btn in new[] { BtnCropFree, BtnCrop9x16, BtnCrop16x9, BtnCrop1x1, BtnCrop4x3 })
        {
            if (btn == null) continue;
            bool selected = string.Equals(btn.Tag?.ToString(), active, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(selected ? "#E5B84B" : "#2E2E37"));
            btn.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(selected ? "#F5D06B" : "#E4E4E7"));
            btn.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(selected ? "#2D2514" : "#202026"));
        }
    }

    private void SyncCropVisualFromProject()
    {
        if (_currentProject == null || _currentProject.Crop == null || _compareOriginal)
        {
            CropBoxVisual.Visibility = Visibility.Collapsed;
            HideCropMasks();
            return;
        }

        var crop = _currentProject.Crop;
        bool showMasks = crop.IsEnabled && (_isEditingCrop || crop.HasEffectiveCrop);
        if (!showMasks)
        {
            CropBoxVisual.Visibility = Visibility.Collapsed;
            HideCropMasks();
            return;
        }

        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 40) return;

        double minSide = Math.Min(44, Math.Min(vp.Width, vp.Height) * 0.5);
        double w = Math.Clamp(crop.Width * vp.Width, minSide, vp.Width);
        double h = Math.Clamp(crop.Height * vp.Height, minSide, vp.Height);
        double left = Math.Clamp(vp.X + crop.X * vp.Width, vp.X, vp.Right - w);
        double top = Math.Clamp(vp.Y + crop.Y * vp.Height, vp.Y, vp.Bottom - h);

        CropBoxVisual.Width = w;
        CropBoxVisual.Height = h;
        Canvas.SetLeft(CropBoxVisual, left);
        Canvas.SetTop(CropBoxVisual, top);
        CropBoxVisual.Visibility = _isEditingCrop ? Visibility.Visible : Visibility.Collapsed;

        var (effW, effH) = _currentProject.GetEffectiveVideoDimensions();
        string ratioTag = string.Equals(crop.AspectPreset, "Free", StringComparison.OrdinalIgnoreCase)
            ? "Tự do"
            : crop.AspectPreset;
        CropDragThumb.Tag = $"Crop {effW}×{effH} ({ratioTag})";

        UpdateCropMasksGeometry(vp, left, top, w, h);
    }

    private void UpdateCropMasksGeometry(Rect vp, double cropLeft, double cropTop, double cropW, double cropH)
    {
        double cropRight = cropLeft + cropW;
        double cropBottom = cropTop + cropH;

        // Top mask
        CropMaskTop.Width = Math.Max(0, vp.Width);
        CropMaskTop.Height = Math.Max(0, cropTop - vp.Y);
        Canvas.SetLeft(CropMaskTop, vp.X);
        Canvas.SetTop(CropMaskTop, vp.Y);
        CropMaskTop.Visibility = CropMaskTop.Height > 0.5 ? Visibility.Visible : Visibility.Collapsed;

        // Bottom mask
        CropMaskBottom.Width = Math.Max(0, vp.Width);
        CropMaskBottom.Height = Math.Max(0, vp.Bottom - cropBottom);
        Canvas.SetLeft(CropMaskBottom, vp.X);
        Canvas.SetTop(CropMaskBottom, cropBottom);
        CropMaskBottom.Visibility = CropMaskBottom.Height > 0.5 ? Visibility.Visible : Visibility.Collapsed;

        // Left mask (between top & bottom)
        CropMaskLeft.Width = Math.Max(0, cropLeft - vp.X);
        CropMaskLeft.Height = Math.Max(0, cropH);
        Canvas.SetLeft(CropMaskLeft, vp.X);
        Canvas.SetTop(CropMaskLeft, cropTop);
        CropMaskLeft.Visibility = CropMaskLeft.Width > 0.5 ? Visibility.Visible : Visibility.Collapsed;

        // Right mask (between top & bottom)
        CropMaskRight.Width = Math.Max(0, vp.Right - cropRight);
        CropMaskRight.Height = Math.Max(0, cropH);
        Canvas.SetLeft(CropMaskRight, cropRight);
        Canvas.SetTop(CropMaskRight, cropTop);
        CropMaskRight.Visibility = CropMaskRight.Width > 0.5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveCropVisualToProject()
    {
        if (_currentProject == null) return;
        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 40) return;

        _currentProject.Crop ??= new VideoCropConfig();
        double left = Canvas.GetLeft(CropBoxVisual);
        double top = Canvas.GetTop(CropBoxVisual);
        double w = CropBoxVisual.Width;
        double h = CropBoxVisual.Height;

        double normX = Math.Clamp((left - vp.X) / vp.Width, 0, 0.96);
        double normY = Math.Clamp((top - vp.Y) / vp.Height, 0, 0.96);
        double normW = Math.Clamp(w / vp.Width, 0.04, 1.0 - normX);
        double normH = Math.Clamp(h / vp.Height, 0.04, 1.0 - normY);

        _currentProject.Crop.IsEnabled = true;
        _currentProject.Crop.X = Math.Round(normX, 4);
        _currentProject.Crop.Y = Math.Round(normY, 4);
        _currentProject.Crop.Width = Math.Round(normW, 4);
        _currentProject.Crop.Height = Math.Round(normH, 4);
        _workspaceService.SaveProject(_currentProject);

        var (effW, effH) = _currentProject.GetEffectiveVideoDimensions();
        string ratioTag = string.Equals(_currentProject.Crop.AspectPreset, "Free", StringComparison.OrdinalIgnoreCase)
            ? "Tự do"
            : _currentProject.Crop.AspectPreset;
        CropDragThumb.Tag = $"Crop {effW}×{effH} ({ratioTag})";

        UpdateCropMasksGeometry(vp, left, top, w, h);
        RefreshVideoSpecsHeader();
    }

    private void CropThumb_DragStarted(object sender, DragStartedEventArgs e) => PushUndoSnapshot();

    private void CropDragThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 40) return;

        double maxLeft = Math.Max(vp.X, vp.Right - CropBoxVisual.Width);
        double maxTop = Math.Max(vp.Y, vp.Bottom - CropBoxVisual.Height);
        double left = Math.Clamp(Canvas.GetLeft(CropBoxVisual) + e.HorizontalChange, vp.X, maxLeft);
        double top = Math.Clamp(Canvas.GetTop(CropBoxVisual) + e.VerticalChange, vp.Y, maxTop);
        Canvas.SetLeft(CropBoxVisual, left);
        Canvas.SetTop(CropBoxVisual, top);
        SaveCropVisualToProject();
    }

    private void ResizeCropCorner(double dx, double dy, bool anchorRight, bool anchorBottom)
    {
        if (_currentProject == null) return;
        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 40) return;

        double left = Canvas.GetLeft(CropBoxVisual);
        double top = Canvas.GetTop(CropBoxVisual);
        double w = CropBoxVisual.Width;
        double h = CropBoxVisual.Height;

        double anchorX = anchorRight ? left + w : left;
        double anchorY = anchorBottom ? top + h : top;
        double maxW = Math.Max(36, anchorRight ? anchorX - vp.X : vp.Right - anchorX);
        double maxH = Math.Max(36, anchorBottom ? anchorY - vp.Y : vp.Bottom - anchorY);
        double minSide = Math.Min(44, Math.Min(vp.Width, vp.Height) * 0.45);

        double newW = anchorRight ? w - dx : w + dx;
        double newH = anchorBottom ? h - dy : h + dy;

        var lockedRatio = TryGetCropPresetRatio(_currentProject.Crop?.AspectPreset);
        if (lockedRatio.HasValue)
        {
            double r = lockedRatio.Value;
            newW = Math.Clamp(newW, minSide, maxW);
            newH = newW / r;
            if (newH > maxH)
            {
                newH = maxH;
                newW = newH * r;
            }
            if (newH < minSide)
            {
                newH = minSide;
                newW = newH * r;
            }
            if (newW > maxW + 0.5 || newH > maxH + 0.5)
                return;
        }
        else
        {
            newW = Math.Clamp(newW, minSide, maxW);
            newH = Math.Clamp(newH, minSide, maxH);
        }

        double newLeft = anchorRight ? anchorX - newW : anchorX;
        double newTop = anchorBottom ? anchorY - newH : anchorY;

        CropBoxVisual.Width = newW;
        CropBoxVisual.Height = newH;
        Canvas.SetLeft(CropBoxVisual, Math.Clamp(newLeft, vp.X, vp.Right - newW));
        Canvas.SetTop(CropBoxVisual, Math.Clamp(newTop, vp.Y, vp.Bottom - newH));
        SaveCropVisualToProject();
    }

    private void CropResizeNW_DragDelta(object sender, DragDeltaEventArgs e) =>
        ResizeCropCorner(e.HorizontalChange, e.VerticalChange, anchorRight: true, anchorBottom: true);

    private void CropResizeNE_DragDelta(object sender, DragDeltaEventArgs e) =>
        ResizeCropCorner(e.HorizontalChange, e.VerticalChange, anchorRight: false, anchorBottom: true);

    private void CropResizeSW_DragDelta(object sender, DragDeltaEventArgs e) =>
        ResizeCropCorner(e.HorizontalChange, e.VerticalChange, anchorRight: true, anchorBottom: false);

    private void CropResizeSE_DragDelta(object sender, DragDeltaEventArgs e) =>
        ResizeCropCorner(e.HorizontalChange, e.VerticalChange, anchorRight: false, anchorBottom: false);

    private void BtnCropPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || (sender as FrameworkElement)?.Tag is not string preset)
            return;

        PushUndoSnapshot();
        _currentProject.Crop ??= new VideoCropConfig();
        _currentProject.Crop.IsEnabled = true;
        _currentProject.Crop.AspectPreset = preset;

        var lockedRatio = TryGetCropPresetRatio(preset);
        if (lockedRatio.HasValue)
        {
            double srcAspect = (double)Math.Max(2, _currentProject.VideoWidth) / Math.Max(2, _currentProject.VideoHeight);
            double rel = lockedRatio.Value / srcAspect;
            double normW, normH;
            if (rel <= 1.0)
            {
                normH = 1.0;
                normW = Math.Clamp(rel, 0.08, 1.0);
            }
            else
            {
                normW = 1.0;
                normH = Math.Clamp(1.0 / rel, 0.08, 1.0);
            }

            _currentProject.Crop.Width = Math.Round(normW, 4);
            _currentProject.Crop.Height = Math.Round(normH, 4);
            _currentProject.Crop.X = Math.Round((1.0 - normW) / 2.0, 4);
            _currentProject.Crop.Y = Math.Round((1.0 - normH) / 2.0, 4);
        }

        _workspaceService.SaveProject(_currentProject);
        UpdateCropPresetButtonStyles();
        SyncCropVisualFromProject();
        RefreshVideoSpecsHeader();

        var (effW, effH) = _currentProject.GetEffectiveVideoDimensions();
        TxtMiniStatus.Text = $"•  Đã đặt tỉ lệ Crop {preset} ({effW}×{effH})";
    }

    private void BtnCropReset_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        PushUndoSnapshot();
        _currentProject.Crop = new VideoCropConfig { IsEnabled = false };
        _workspaceService.SaveProject(_currentProject);
        SetCropEditMode(false);
        TxtMiniStatus.Text = "•  Đã khôi phục khung hình video gốc (bỏ Crop)";
    }

    private void BtnCropDone_Click(object sender, RoutedEventArgs e)
    {
        SetCropEditMode(false);
        if (_currentProject?.Crop?.HasEffectiveCrop == true)
        {
            var (cw, ch) = _currentProject.GetEffectiveVideoDimensions();
            TxtMiniStatus.Text = $"•  Đang áp dụng khung Crop {cw}×{ch} (bấm lại biểu tượng Crop nếu muốn chỉnh tiếp)";
        }
    }

    /// <summary>
    /// Tính vùng hình chữ nhật thực tế của khung hình video bên trong sân khấu (trừ viền đen letterbox / pillarbox).
    /// Giúp tọa độ Mosaic Blur và vùng quét OCR thủ công khớp 1:1 với pixel video gốc trên cả 16:9 lẫn 9:16.
    /// </summary>
    private Rect GetRenderedVideoViewport()
    {
        double stageW = VideoOverlayCanvas.ActualWidth > 10
            ? VideoOverlayCanvas.ActualWidth
            : Math.Max(0, VideoStageBorder.ActualWidth - 2);
        double stageH = VideoOverlayCanvas.ActualHeight > 10
            ? VideoOverlayCanvas.ActualHeight
            : Math.Max(0, VideoStageBorder.ActualHeight - 2);

        if (_currentProject == null ||
            _currentProject.VideoWidth <= 0 ||
            _currentProject.VideoHeight <= 0 ||
            stageW < 40 ||
            stageH < 40)
        {
            return new Rect(0, 0, stageW, stageH);
        }

        double scale = Math.Min(stageW / _currentProject.VideoWidth, stageH / _currentProject.VideoHeight);
        double renderW = Math.Max(40, _currentProject.VideoWidth * scale);
        double renderH = Math.Max(24, _currentProject.VideoHeight * scale);
        double offsetX = Math.Max(0, (stageW - renderW) / 2.0);
        double offsetY = Math.Max(0, (stageH - renderH) / 2.0);
        return new Rect(offsetX, offsetY, renderW, renderH);
    }

    private void SyncBlurBoxVisualFromProject()
    {
        if (_currentProject == null || !_currentProject.BlurEnabled || _compareOriginal)
        {
            BlurBoxVisual.Visibility = Visibility.Collapsed;
            return;
        }

        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 24) return;

        double minW = Math.Min(36, vp.Width * 0.5);
        double minH = Math.Min(20, vp.Height * 0.5);

        double w = Math.Clamp(_currentProject.BlurW * vp.Width, minW, vp.Width);
        double h = Math.Clamp(_currentProject.BlurH * vp.Height, minH, vp.Height);
        double left = Math.Clamp(vp.X + _currentProject.BlurX * vp.Width, vp.X, vp.Right - w);
        double top = Math.Clamp(vp.Y + _currentProject.BlurY * vp.Height, vp.Y, vp.Bottom - h);

        BlurBoxVisual.Width = w;
        BlurBoxVisual.Height = h;
        Canvas.SetLeft(BlurBoxVisual, left);
        Canvas.SetTop(BlurBoxVisual, top);
        BlurBoxVisual.Visibility = Visibility.Visible;
    }

    private void SaveBlurVisualToProject()
    {
        if (_currentProject == null) return;
        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 24) return;

        double normX = Math.Clamp((Canvas.GetLeft(BlurBoxVisual) - vp.X) / vp.Width, 0, 0.95);
        double normY = Math.Clamp((Canvas.GetTop(BlurBoxVisual) - vp.Y) / vp.Height, 0, 0.95);
        double normW = Math.Clamp(BlurBoxVisual.Width / vp.Width, 0.04, 1.0 - normX);
        double normH = Math.Clamp(BlurBoxVisual.Height / vp.Height, 0.04, 1.0 - normY);

        _currentProject.BlurX = Math.Round(normX, 4);
        _currentProject.BlurY = Math.Round(normY, 4);
        _currentProject.BlurW = Math.Round(normW, 4);
        _currentProject.BlurH = Math.Round(normH, 4);
        _workspaceService.SaveProject(_currentProject);
    }

    private void BlurDragThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 24) return;

        double maxLeft = Math.Max(vp.X, vp.Right - BlurBoxVisual.Width);
        double maxTop = Math.Max(vp.Y, vp.Bottom - BlurBoxVisual.Height);
        double left = Math.Clamp(Canvas.GetLeft(BlurBoxVisual) + e.HorizontalChange, vp.X, maxLeft);
        double top = Math.Clamp(Canvas.GetTop(BlurBoxVisual) + e.VerticalChange, vp.Y, maxTop);
        Canvas.SetLeft(BlurBoxVisual, left);
        Canvas.SetTop(BlurBoxVisual, top);
        SaveBlurVisualToProject();
    }

    private void BlurResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var vp = GetRenderedVideoViewport();
        if (vp.Width < 40 || vp.Height < 24) return;

        double minW = Math.Min(36, vp.Width * 0.5);
        double minH = Math.Min(20, vp.Height * 0.5);
        double maxW = Math.Max(minW, vp.Right - Canvas.GetLeft(BlurBoxVisual));
        double maxH = Math.Max(minH, vp.Bottom - Canvas.GetTop(BlurBoxVisual));
        BlurBoxVisual.Width = Math.Clamp(BlurBoxVisual.Width + e.HorizontalChange, minW, maxW);
        BlurBoxVisual.Height = Math.Clamp(BlurBoxVisual.Height + e.VerticalChange, minH, maxH);
        SaveBlurVisualToProject();
    }

    private void VideoStageBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SyncBlurBoxVisualFromProject();
        SyncCropVisualFromProject();
    }

    private void BtnCompareOrig_Click(object sender, RoutedEventArgs e)
    {
        _compareOriginal = BtnCompareOrig.IsChecked == true;
        if (_compareOriginal && _isEditingCrop)
            SetCropEditMode(false);

        SyncBlurBoxVisualFromProject();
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
            VoiceId = seg.VoiceId,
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
    }

    // =========================================================================
    // VIDEO PLAYBACK, TIMELINE & LIVE SUBTITLE
    // =========================================================================
    private void StopAudioPreview()
    {
        _audioPreviewPlayer.Stop();
        StopLiveDubAudio();
    }
    private void StopLiveDubAudio()
    {
        _activeLiveDubSegmentId = -1;
        _liveDubEnded = false;
        _liveDubPlayer.Stop();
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
        if (!_isPlaying || _currentProject == null || _compareOriginal || _dubTrackMuted)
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

        if (activeSeg == null)
        {
            if (_activeLiveDubSegmentId != -1)
                StopLiveDubAudio();
            ApplyOriginalAudioVolume(activeClip, isDubSpeaking: false, timelineSec);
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

        SyncLiveDubAudio(timelinePos, activeClip);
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

        var display = string.IsNullOrWhiteSpace(activeSeg.TranslatedText)
            ? activeSeg.OriginalText
            : activeSeg.TranslatedText;

        if (string.IsNullOrWhiteSpace(display))
        {
            LiveSubContainer.Visibility = Visibility.Collapsed;
            return;
        }

        LiveSubText.Text = display;
        LiveSubContainer.Visibility = Visibility.Visible;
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

    private void ApplyVideoZoom(int targetPercent)
    {
        if (_flyleafPlayer == null) return;
        _videoZoomPercent = Math.Clamp(targetPercent, 50, 300);
        _flyleafPlayer.Zoom = _flyleafBaseZoom >= 100
            ? _videoZoomPercent
            : (_videoZoomPercent - 100) * 4;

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
        _flyleafPlayer.Zoom = _flyleafBaseZoom;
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

        _flyleafPlayer.Speed = Math.Round(SliderPlaySpeed.Value, 1);
        _flyleafPlayer.OpenAsync(fullPath);

        TxtMiniStatus.Text = $"•  Đã nạp video (Flyleaf D3D11): {Path.GetFileName(fullPath)}";
    }

    private void DisposeFlyleaf()
    {
        _playbackTimer.Stop();
        StopLiveDubAudio();
        _liveDubPlayer.Dispose();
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
        ApplyOriginalAudioVolume(clip, isDubSpeaking: false, clamped);
        if (clip != null)
        {
            double sourceSec = clip.SourceStart + Math.Max(0, clamped - clip.TimelineStart) * Math.Max(0.25, clip.Speed);
            sourceSec = Math.Clamp(sourceSec, clip.SourceStart, clip.SourceEnd);
            _flyleafPlayer.Audio.Mute = _origTrackMuted || clip.IsMuted;
            _flyleafPlayer.Seek((int)Math.Round(sourceSec * 1000.0));
        }
        else
        {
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
        _selectedVideoClip = null; UpdateSelectedElementBar();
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
            _currentProject.BlurX = 0.15;
            _currentProject.BlurY = 0.80;
            _currentProject.BlurW = 0.70;
            _currentProject.BlurH = 0.14;
            _workspaceService.SaveProject(_currentProject);
            SyncBlurBoxVisualFromProject();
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
        if (ListSegments.SelectedItem is SegmentItem)
            BtnSplitSegment_Click(sender, e);
        else
            SplitSelectedVideoClipAtPlayhead();
    }

    private void BtnTimelineTrimLeft_Click(object sender, RoutedEventArgs e) => TrimSelectedVideoClipLeft();
    private void BtnTimelineTrimRight_Click(object sender, RoutedEventArgs e) => TrimSelectedVideoClipRight();

    private void BtnTimelineCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null || !_hasVideoLoaded)
        {
            MessageBox.Show("Hãy nhập video trước khi cắt khung hình (Crop).");
            return;
        }
        SetCropEditMode(!_isEditingCrop);
    }

    private void BtnTimelineDuplicate_Click(object sender, RoutedEventArgs e) => DuplicateSelectedVideoClip();
    private void BtnTimelineFlipH_Click(object sender, RoutedEventArgs e) => ToggleFlipSelectedVideoClip();

    private void BtnTimelineDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ListSegments.SelectedItem is SegmentItem)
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
    }

    private void PushUndoSnapshot()
    {
        if (_currentProject == null) return;
        var snap = new TimelineSnapshot
        {
            VideoClips = _currentProject.VideoClips,
            Segments = _currentProject.Segments,
            Crop = _currentProject.Crop ?? new VideoCropConfig()
        };
        _undoStack.Push(JsonSerializer.Serialize(snap));
        _redoStack.Clear();
    }

    private void ApplyTimelineSnapshot(string json)
    {
        if (_currentProject == null) return;
        var snap = JsonSerializer.Deserialize<TimelineSnapshot>(json);
        if (snap == null) return;

        _currentProject.VideoClips = snap.VideoClips;
        _currentProject.Segments = snap.Segments;
        _currentProject.Crop = snap.Crop ?? new VideoCropConfig();
        _selectedVideoClip = _currentProject.VideoClips.FirstOrDefault();
        _workspaceService.SaveProject(_currentProject);
        BindSegmentsToUi();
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
        var current = JsonSerializer.Serialize(new TimelineSnapshot
        {
            VideoClips = _currentProject.VideoClips,
            Segments = _currentProject.Segments,
            Crop = _currentProject.Crop ?? new VideoCropConfig()
        });
        _redoStack.Push(current);
        ApplyTimelineSnapshot(_undoStack.Pop());
        TxtMiniStatus.Text = "•  Đã hoàn tác thao tác Timeline (Ctrl+Z)";
    }

    private void RedoTimelineEdit()
    {
        if (_currentProject == null || _redoStack.Count == 0) return;
        var current = JsonSerializer.Serialize(new TimelineSnapshot
        {
            VideoClips = _currentProject.VideoClips,
            Segments = _currentProject.Segments,
            Crop = _currentProject.Crop ?? new VideoCropConfig()
        });
        _undoStack.Push(current);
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

        if (ListSegments.SelectedItem is SegmentItem seg)
        {
            TxtSelectedElementInfo.Text = $"Phụ đề #{seg.Id} · {seg.Start:0.00}s → {seg.End:0.00}s ({seg.SlotDuration:0.00}s)";
            PanelQuickClipActions.Visibility = Visibility.Collapsed;
            return;
        }

        var clip = GetActiveVideoClip();
        if (clip != null)
        {
            TxtSelectedElementInfo.Text = $"Đoạn video #{clip.Id} · {clip.Duration:0.00}s";
            TxtQuickClipSpeed.Text = $"⚡ {clip.Speed:0.00}x";
            string fadeShort = (clip.FadeInSec > 0.02 || clip.FadeOutSec > 0.02)
                ? $" · ◐ {Math.Max(clip.FadeInSec, clip.FadeOutSec):0.0}s"
                : "";
            TxtQuickClipVolFade.Text = $"🎚 {clip.Volume * 100:0}%{fadeShort}";
            TxtQuickClipMute.Text = clip.IsMuted ? "🔇 Đã tắt" : "🔊 Tiếng";
            PanelQuickClipActions.Visibility = Visibility.Visible;
            return;
        }

        TxtSelectedElementInfo.Text = "Click chọn đoạn video hoặc phụ đề trên Timeline để chỉnh sửa";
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
            TimelineCtrl.HighlightSegment(seg.Id);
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

    private void FilterChip_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilterToList();
    }

    private void RightTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool showSub = TabBtnSubtitles.IsChecked == true;
        PanelRightSubtitles.Visibility = showSub ? Visibility.Visible : Visibility.Collapsed;
        PanelRightStyle.Visibility = showSub ? Visibility.Collapsed : Visibility.Visible;
    }

    // =========================================================================
    // TAB THUỘC TÍNH KIỂU CHỮ & SLIDERS
    // =========================================================================
    private void ApplySubtitleStyleToOverlay()
    {
        if (!IsLoaded) return;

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

        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
    }

    private void SyncStyleSlidersFromModel()
    {
        ChkShowLiveSub.IsChecked = _activeStyle.IsVisible;
        ChkBoldSub.IsChecked = _activeStyle.IsBold;
        SliderFontSize.Value = _activeStyle.FontSize;
        SliderBgOpacity.Value = _activeStyle.BackgroundOpacity;
        SliderBottomMargin.Value = _activeStyle.BottomMargin;
        ApplySubtitleStyleToOverlay();
    }

    private void StyleControl_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _activeStyle.IsVisible = ChkShowLiveSub.IsChecked == true;
        _activeStyle.IsBold = ChkBoldSub.IsChecked == true;
        ToolText.IsChecked = _activeStyle.IsVisible;
        ApplySubtitleStyleToOverlay();
    }

    private void StyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        _activeStyle.FontSize = Math.Round(SliderFontSize.Value);
        _activeStyle.BackgroundOpacity = Math.Round(SliderBgOpacity.Value, 2);
        _activeStyle.BottomMargin = Math.Round(SliderBottomMargin.Value);

        TxtFontSizeVal.Text = $"{_activeStyle.FontSize:0} px";
        TxtBgOpacityVal.Text = $"{_activeStyle.BackgroundOpacity * 100:0}%";
        TxtBottomMarginVal.Text = $"{_activeStyle.BottomMargin:0} px";
        ApplySubtitleStyleToOverlay();
    }

    private void BtnPresetCinema_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#E5B84B"; _activeStyle.BackgroundOpacity = 0.55; _activeStyle.FontSize = 21; _activeStyle.IsBold = true; SyncStyleSlidersFromModel(); }
    private void BtnPresetTiktok_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#FFFFFF"; _activeStyle.BackgroundOpacity = 0.85; _activeStyle.FontSize = 26; _activeStyle.IsBold = true; SyncStyleSlidersFromModel(); }
    private void BtnPresetClean_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#FFFFFF"; _activeStyle.BackgroundOpacity = 0.0; _activeStyle.FontSize = 19; _activeStyle.IsBold = false; SyncStyleSlidersFromModel(); }
    private void BtnPresetBoxed_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#22D3EE"; _activeStyle.BackgroundOpacity = 0.82; _activeStyle.FontSize = 22; _activeStyle.IsBold = true; SyncStyleSlidersFromModel(); }
    private void BtnColorWhite_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#FFFFFF"; ApplySubtitleStyleToOverlay(); }
    private void BtnColorYellow_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#E5B84B"; ApplySubtitleStyleToOverlay(); }
    private void BtnColorCyan_Click(object sender, RoutedEventArgs e) { _activeStyle.TextColorHex = "#22D3EE"; ApplySubtitleStyleToOverlay(); }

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

            if (!string.IsNullOrWhiteSpace(_currentProject.DefaultVoice))
                CmbVoice.SelectedValue = _currentProject.DefaultVoice;

            SyncStyleSlidersFromModel();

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

            BindSegmentsToUi(reloadTimelineCache: true);
            UpdateTimecodeDisplay(0);
            SetCropEditMode(false);
            ToolMosaic.IsChecked = _currentProject.BlurEnabled;
            SyncBlurBoxVisualFromProject();
            SyncCropVisualFromProject();
            SyncActiveClipVisualEffects(0, FindClipAtTimeline(0));
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                SyncBlurBoxVisualFromProject();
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
    private void BtnBatchQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        PauseVideo();
        StopAudioPreview();

        var batchOptions = new BatchRunOptions
        {
            SourceLang = GetSelectedSourceLang(),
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
            MultiVoiceMode = RadMultiVoice.IsChecked == true
        };

        var dlg = new BatchQueueWindow(_config, _pipeline, _workspaceService, batchOptions)
        {
            Owner = this
        };
        dlg.ShowDialog();
        TxtMiniStatus.Text = "•  Đã đóng cửa sổ Batch Mode";
    }
    private void ChkBatchMode_Click(object sender, RoutedEventArgs e)
    {
        ChkBatchMode.IsChecked = false;
        BtnBatchQueue_Click(sender, e);
    }
}
