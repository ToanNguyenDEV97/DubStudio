using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DubStudio.App.Views;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Pipelines;
using DubStudio.Engines.Providers;
using Microsoft.Win32;
using DubStudio.Engines.Media;
using FlyleafLib;
using FlyleafLib.MediaPlayer;

namespace DubStudio.App;

public partial class MainWindow : Window
{
    private readonly WorkspaceService _workspaceService = new();
    private readonly System.Windows.Media.MediaPlayer _audioPreviewPlayer = new();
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
    

    public MainWindow()
    {
        InitializeComponent();
        InitializeFlyleaf();

        _config = _workspaceService.LoadConfig();
        _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
        ReloadVoices();

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _playbackTimer.Tick += PlaybackTimer_Tick;

        TimelineCtrl.SeekRequested += TimelineCtrl_SeekRequested;
        TimelineCtrl.SegmentSelected += TimelineCtrl_SegmentSelected;
        TimelineCtrl.SegmentTimingChanged += TimelineCtrl_SegmentTimingChanged;
        TimelineCtrl.SegmentActionRequested += TimelineCtrl_SegmentActionRequested;
        TimelineCtrl.VideoTrimChanged += TimelineCtrl_VideoTrimChanged;
        TimelineCtrl.SubtitleTrackToggled += (s, on) => { _activeStyle.IsVisible = on; ChkShowLiveSub.IsChecked = on; ToolText.IsChecked = on; UpdateLiveSubtitle(TimelineCtrl.CurrentTime); };
        TimelineCtrl.BlurTrackToggled += (s, on) => ToggleBlurOverlay(on);
        TimelineCtrl.OriginalAudioToggled += (s, on) =>
        {
            if (_flyleafPlayer != null) _flyleafPlayer.Audio.Mute = !on;
        };

        ApplySubtitleStyleToOverlay();
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        Closed += (_, _) => DisposeFlyleaf();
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

        // Ctrl+S: lưu nhanh dự án ngay cả khi đang gõ trong ô phụ đề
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

        // Ctrl+F: chuyển sang tab Phụ đề và focus ô tìm kiếm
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

        // Esc: rời khỏi ô nhập liệu để dùng phím tắt phát video
        if (e.Key == Key.Escape && isTyping)
        {
            Keyboard.ClearFocus();
            FocusManager.SetFocusedElement(this, this);
            e.Handled = true;
            return;
        }

        if (isTyping)
            return;

        // Space: phát / tạm dừng video
        if (e.Key == Key.Space && _hasVideoLoaded && _flyleafPlayer != null)
        {
            if (_isPlaying) PauseVideo();
            else PlayVideo();
            e.Handled = true;
            return;
        }

        // Left / Right: tua ±1s (giữ Shift ±5s, giữ Ctrl nhích từng frame)
        if ((e.Key == Key.Left || e.Key == Key.Right) && _currentProject != null && _hasVideoLoaded)
        {
            double step = isCtrl
                ? 1.0 / Math.Max(1.0, _currentProject.VideoFps)
                : (isShift ? 5.0 : 1.0);
            double delta = (e.Key == Key.Right ? 1 : -1) * step;
            SeekRelativeSeconds(delta);
            e.Handled = true;
            return;
        }

        // Home / End: về đầu hoặc cuối Timeline
        if (e.Key == Key.Home && _currentProject != null && _hasVideoLoaded)
        {
            SeekVideoTo(0);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.End && _currentProject != null && _hasVideoLoaded)
        {
            SeekVideoTo(Math.Max(0, _currentProject.VideoDuration - 0.1));
            e.Handled = true;
            return;
        }

        // [ và ]: gán nhanh Start / End của câu đang chọn theo vị trí kim Playhead
        if ((e.Key == Key.OemOpenBrackets || e.Key == Key.OemCloseBrackets)
            && _currentProject != null && !_isBusy
            && ListSegments.SelectedItem is SegmentItem activeSeg)
        {
            double t = Math.Round(TimelineCtrl.CurrentTime, 3);
            if (e.Key == Key.OemOpenBrackets && t < activeSeg.End - 0.2)
            {
                activeSeg.Start = t;
                TxtMiniStatus.Text = $"•  Đã đặt điểm đầu câu #{activeSeg.Id} tại {t:0.00}s";
            }
            else if (e.Key == Key.OemCloseBrackets && t > activeSeg.Start + 0.2)
            {
                activeSeg.End = t;
                TxtMiniStatus.Text = $"•  Đã đặt điểm cuối câu #{activeSeg.Id} tại {t:0.00}s";
            }

            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject, activeSeg.Id);
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
            e.Handled = true;
            return;
        }

        // Delete: xóa câu đang chọn trên Timeline
        if (e.Key == Key.Delete && !_isBusy && ListSegments.SelectedItem is SegmentItem)
        {
            BtnDeleteSegment_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        // Ctrl+K: tách câu tại vị trí kim Playhead
        if (isCtrl && e.Key == Key.K && !_isBusy)
        {
            BtnSplitSegment_Click(this, new RoutedEventArgs());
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
            TxtVideoSpecsHeader.Text = $"{_currentProject.VideoWidth}×{_currentProject.VideoHeight} · {_currentProject.VideoFps:0.##} fps";

            BindSegmentsToUi(reloadTimelineCache: true);
            UpdateTimecodeDisplay(0);
            SyncBlurBoxVisualFromProject();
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
    private async void BtnTranscribe_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        SetBusy(true, "Đang chạy Whisper nhận dạng giọng nói...");
        try
        {
            _currentProject.SourceLang = GetSelectedSourceLang();
            _currentProject.DefaultVoice = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            await _pipeline.TranscribeAsync(_currentProject, CreateProgress());
            BindSegmentsToUi();
            UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi nhận dạng giọng nói", MessageBoxButton.OK, MessageBoxImage.Error);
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

    private async void BtnTtsAll_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null) return;
        StopAudioPreview();
        SetBusy(true, "Đang tạo giọng đọc thuyết minh...");
        try
        {
            var voiceId = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;
            foreach (var seg in _currentProject.Segments) seg.VoiceId = voiceId;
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
            foreach (var seg in _currentProject.Segments)
                if (string.IsNullOrWhiteSpace(seg.VoiceId)) seg.VoiceId = voiceId;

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
            _currentProject.DefaultVoice = CmbVoice.SelectedValue?.ToString() ?? _currentProject.DefaultVoice;

            var progress = CreateProgress();
            await _pipeline.TranscribeAsync(_currentProject, progress);
            BindSegmentsToUi();

            await _pipeline.TranslateAsync(_currentProject, onlyMissing: false, progress);
            SyncFilmProfileFromProject();
            RefreshAllCounters();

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
        SetBusy(true, "Đang xuất video hoàn chỉnh...");
        try
        {
            var (outMp4, outSrt) = await _pipeline.ExportVideoAsync(
                _currentProject,
                SliderOrigVol.Value,
                SliderDubVol.Value,
                CreateProgress(),
                subtitleStyle: _activeStyle,
                burnSubtitles: _activeStyle.IsVisible);

            string finalVideoDisplay = outMp4;
            string finalSrtDisplay = outSrt;
            if (!string.IsNullOrWhiteSpace(_config.CustomExportDirectory))
            {
                Directory.CreateDirectory(_config.CustomExportDirectory);
                var baseName = Path.GetFileNameWithoutExtension(_currentProject.SourceVideo);
                var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var targetMp4 = Path.Combine(_config.CustomExportDirectory, $"{baseName}_dub_{stamp}.mp4");
                var targetSrt = Path.Combine(_config.CustomExportDirectory, $"{baseName}_dub_{stamp}.srt");
                File.Copy(outMp4, targetMp4, overwrite: true);
                if (File.Exists(outSrt)) File.Copy(outSrt, targetSrt, overwrite: true);
                finalVideoDisplay = targetMp4;
                finalSrtDisplay = targetSrt;
            }

            MessageBox.Show(
                $"Xuất thành công!\n\nVideo: {finalVideoDisplay}\nPhụ đề: {finalSrtDisplay}",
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
            TxtRecModelDesc.Text = "Đọc phụ đề có sẵn trên video · chạy trên máy";
            TxtStep1Warning.Text = "OCR Lite và Phân biệt người nói: máy này chưa cài đủ mô hình cần thiết.";
            RowMergeSentences.Opacity = 0.45;
            ChkMergeSentences.IsEnabled = false;
        }
        else
        {
            TxtRecModelDesc.Text = "Nhận dạng lời thoại từ âm thanh · chạy trên máy";
            TxtStep1Warning.Text = "Phân biệt người nói: máy này chưa cài mô hình tách đa nhân vật.";
            RowMergeSentences.Opacity = 1.0;
            ChkMergeSentences.IsEnabled = true;

            // Đồng bộ nhanh lựa chọn Whisper vào cấu hình đang chạy
            var selectedWhisper = tag switch
            {
                "WhisperBase" => "Base",
                "WhisperMedium" => "Medium",
                _ => "Small"
            };
            if (_config != null && _config.WhisperModel != selectedWhisper)
            {
                _config.WhisperModel = selectedWhisper;
                _workspaceService.SaveConfig(_config);
                _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
            }
        }
    }
    private void BtnToggleStep2Config_Click(object sender, RoutedEventArgs e)
    {
        bool willOpen = PanelStep2Config.Visibility != Visibility.Visible;
        PanelStep2Config.Visibility = willOpen ? Visibility.Visible : Visibility.Collapsed;
        Step2ChevronRotate.Angle = willOpen ? 90 : 0;
    }

    private void CmbQuickAiProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _config == null) return;
        var tag = (CmbQuickAiProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Gemini";
        if (_config.TranslatorProviderType != tag)
        {
            _config.TranslatorProviderType = tag;
            _workspaceService.SaveConfig(_config);
            _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
        }
    }

    private void CmbQuickModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _config == null) return;
        var model = (CmbQuickModel.SelectedItem as ComboBoxItem)?.Content?.ToString();
        if (string.IsNullOrWhiteSpace(model)) return;

        if (_config.TranslatorProviderType == "OpenAiCompatible")
            _config.OpenAiModel = model;
        else
            _config.GeminiModel = model;

        _workspaceService.SaveConfig(_config);
        _pipeline = AiProviderFactory.CreatePipeline(_config, _workspaceService);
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
        if (enabled) ResetVideoViewport();
        ToolMosaic.IsChecked = enabled;
        if (_currentProject != null)
        {
            _currentProject.BlurEnabled = enabled;
            _workspaceService.SaveProject(_currentProject);
            TimelineCtrl.LoadProject(_currentProject);
        }
        SyncBlurBoxVisualFromProject();
    }

    private void SyncBlurBoxVisualFromProject()
    {
        if (_currentProject == null || !_currentProject.BlurEnabled || _compareOriginal)
        {
            BlurBoxVisual.Visibility = Visibility.Collapsed;
            return;
        }

        double cw = VideoStageBorder.ActualWidth;
        double ch = VideoStageBorder.ActualHeight;
        if (cw < 40 || ch < 40) return;

        BlurBoxVisual.Width = Math.Max(40, _currentProject.BlurW * cw);
        BlurBoxVisual.Height = Math.Max(24, _currentProject.BlurH * ch);
        Canvas.SetLeft(BlurBoxVisual, _currentProject.BlurX * cw);
        Canvas.SetTop(BlurBoxVisual, _currentProject.BlurY * ch);
        BlurBoxVisual.Visibility = Visibility.Visible;
    }

    private void SaveBlurVisualToProject()
    {
        if (_currentProject == null) return;
        double cw = VideoStageBorder.ActualWidth;
        double ch = VideoStageBorder.ActualHeight;
        if (cw < 40 || ch < 40) return;

        _currentProject.BlurX = Math.Clamp(Canvas.GetLeft(BlurBoxVisual) / cw, 0, 0.95);
        _currentProject.BlurY = Math.Clamp(Canvas.GetTop(BlurBoxVisual) / ch, 0, 0.95);
        _currentProject.BlurW = Math.Clamp(BlurBoxVisual.Width / cw, 0.05, 1.0 - _currentProject.BlurX);
        _currentProject.BlurH = Math.Clamp(BlurBoxVisual.Height / ch, 0.05, 1.0 - _currentProject.BlurY);
        _workspaceService.SaveProject(_currentProject);
    }

    private void BlurDragThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double left = Math.Clamp(Canvas.GetLeft(BlurBoxVisual) + e.HorizontalChange, 0, Math.Max(0, VideoStageBorder.ActualWidth - BlurBoxVisual.Width));
        double top = Math.Clamp(Canvas.GetTop(BlurBoxVisual) + e.VerticalChange, 0, Math.Max(0, VideoStageBorder.ActualHeight - BlurBoxVisual.Height));
        Canvas.SetLeft(BlurBoxVisual, left);
        Canvas.SetTop(BlurBoxVisual, top);
        SaveBlurVisualToProject();
    }

    private void BlurResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double maxW = Math.Max(40, VideoStageBorder.ActualWidth - Canvas.GetLeft(BlurBoxVisual));
        double maxH = Math.Max(24, VideoStageBorder.ActualHeight - Canvas.GetTop(BlurBoxVisual));
        BlurBoxVisual.Width = Math.Clamp(BlurBoxVisual.Width + e.HorizontalChange, 40, maxW);
        BlurBoxVisual.Height = Math.Clamp(BlurBoxVisual.Height + e.VerticalChange, 24, maxH);
        SaveBlurVisualToProject();
    }

    private void VideoStageBorder_SizeChanged(object sender, SizeChangedEventArgs e) => SyncBlurBoxVisualFromProject();

    private void BtnCompareOrig_Click(object sender, RoutedEventArgs e)
    {
        _compareOriginal = BtnCompareOrig.IsChecked == true;
        SyncBlurBoxVisualFromProject();
        UpdateLiveSubtitle(TimelineCtrl.CurrentTime);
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
        _audioPreviewPlayer.Open(new Uri(fullPath));
        _audioPreviewPlayer.Play();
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
        _audioPreviewPlayer.Close();
    }

    private void PauseVideo()
    {
        _isPlaying = false;
        _playbackTimer.Stop();
        try { _flyleafPlayer?.Pause(); } catch { }
        IconPlayPause.Data = (Geometry)FindResource("IconPlay");
    }

    private void PlayVideo()
    {
        if (_flyleafPlayer == null || _currentProject == null || !_hasVideoLoaded) return;

        StopAudioPreview();
        if (_flyleafPlayer.Status == Status.Ended)
            _flyleafPlayer.Seek(0);

        double trimEnd = _currentProject.TrimEnd > _currentProject.TrimStart
            ? _currentProject.TrimEnd
            : _currentProject.VideoDuration;

        if (TimelineCtrl.CurrentTime < _currentProject.TrimStart || TimelineCtrl.CurrentTime >= trimEnd - 0.05)
            SeekVideoTo(_currentProject.TrimStart);

        _flyleafPlayer.Speed = Math.Round(SliderPlaySpeed.Value, 1);
        _flyleafPlayer.Play();
        _isPlaying = true;
        _playbackTimer.Start();
        IconPlayPause.Data = (Geometry)FindResource("IconPause");
    }

    private void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        if (_currentProject == null || _flyleafPlayer == null || !_isPlaying) return;

        if (_flyleafPlayer.Status == Status.Ended)
        {
            PauseVideo();
            return;
        }

        var pos = Math.Max(0, TimeSpan.FromTicks(_flyleafPlayer.CurTime).TotalSeconds);

        double trimEnd = _currentProject.TrimEnd > _currentProject.TrimStart
            ? _currentProject.TrimEnd
            : _currentProject.VideoDuration;

        if (pos >= trimEnd)
        {
            PauseVideo();
            TimelineCtrl.CurrentTime = trimEnd;
            UpdateTimecodeDisplay(trimEnd);
            return;
        }

        TimelineCtrl.CurrentTime = pos;
        UpdateTimecodeDisplay(pos);
        UpdateLiveSubtitle(pos);
    }

    private void UpdateTimecodeDisplay(double currentSec)
    {
        var totalSec = _currentProject?.VideoDuration ?? 0;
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
        double clamped = Math.Clamp(seconds, 0, Math.Max(0, _currentProject.VideoDuration));

        TimelineCtrl.CurrentTime = clamped;
        UpdateTimecodeDisplay(clamped);
        UpdateLiveSubtitle(clamped);

        _flyleafPlayer.Seek((int)Math.Round(clamped * 1000.0));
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
                        _audioPreviewPlayer.Open(new Uri(fullPath));
                        _audioPreviewPlayer.Play();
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
    private void TimelineCtrl_VideoTrimChanged(object? sender, (double TrimStart, double TrimEnd) e)
    {
        if (_currentProject == null) return;
        _workspaceService.SaveProject(_currentProject);
        TxtMiniStatus.Text = $"•  Đã cắt video: {e.TrimStart:0.00}s → {e.TrimEnd:0.00}s (còn {e.TrimEnd - e.TrimStart:0.00}s)";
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
    }

    private void SliderPlaySpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        var speed = Math.Round(SliderPlaySpeed.Value, 1);
        TxtPlaySpeedVal.Text = $"{speed:0.0}x";
        if (_flyleafPlayer != null)
        {
            try { _flyleafPlayer.Speed = speed; } catch { }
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
            TxtVideoSpecsHeader.Text = $"{_currentProject.VideoWidth}×{_currentProject.VideoHeight} · {_currentProject.VideoFps:0.##} fps";

            BindSegmentsToUi(reloadTimelineCache: true);
            UpdateTimecodeDisplay(0);
            ToolMosaic.IsChecked = _currentProject.BlurEnabled;
            SyncBlurBoxVisualFromProject();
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
            ContinueOnError = true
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
