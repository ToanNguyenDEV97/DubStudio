using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Pipelines;
using Microsoft.Win32;

namespace DubStudio.App.Views;

public partial class BatchQueueWindow : Window
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v"
    };

    private readonly AppConfig _config;
    private readonly DubbingPipeline _pipeline;
    private readonly WorkspaceService _workspaceService;
    private readonly BatchRunOptions _baseOptions;
    private readonly ObservableCollection<BatchJobItem> _jobs = new();

    private CancellationTokenSource? _runCts;
    private bool _isRunning;
    private string? _lastLogFilePath;

    public BatchQueueWindow(
        AppConfig config,
        DubbingPipeline pipeline,
        WorkspaceService workspaceService,
        BatchRunOptions baseOptions)
    {
        InitializeComponent();
        _config = config;
        _pipeline = pipeline;
        _workspaceService = workspaceService;
        _baseOptions = baseOptions;

        ListBatchJobs.ItemsSource = _jobs;
        _jobs.CollectionChanged += (_, _) => UpdateQueueSummary();

        var defaultExportDir = !string.IsNullOrWhiteSpace(_baseOptions.ExportDirectory)
            ? _baseOptions.ExportDirectory
            : (!string.IsNullOrWhiteSpace(_config.CustomExportDirectory)
                ? _config.CustomExportDirectory
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                    "DubStudio_Batch"));

        TxtExportDir.Text = defaultExportDir;
        ChkShareFilmProfile.IsChecked = _baseOptions.ShareFilmProfileAcrossBatch;
        ChkBurnSubtitles.IsChecked = _baseOptions.BurnSubtitles;
        ChkAutoShorten.IsChecked = _baseOptions.AutoShortenOverflow;
        ChkContinueOnError.IsChecked = _baseOptions.ContinueOnError;

        Closing += BatchQueueWindow_Closing;
        UpdateQueueSummary();
    }

    private void BatchQueueWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isRunning) return;

        var res = MessageBox.Show(
            "Hàng đợi đang chạy. Bạn có muốn dừng tiến trình và đóng cửa sổ không?",
            "Đang xử lý hàng loạt",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (res != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        _runCts?.Cancel();
    }

    private void UpdateQueueSummary()
    {
        PanelEmptyDropHint.Visibility = _jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int done = _jobs.Count(j => j.Status == BatchJobStatus.Completed);
        int fail = _jobs.Count(j => j.Status == BatchJobStatus.Failed);
        TxtQueueSummary.Text = $"{_jobs.Count} video · Xong {done} · Lỗi {fail}";
    }

    private void SetRunningUi(bool running)
    {
        _isRunning = running;
        BtnStartBatch.IsEnabled = !running;
        BtnStopBatch.IsEnabled = running;
        BtnAddVideos.IsEnabled = !running;
        BtnAddFolder.IsEnabled = !running;
        BtnRemoveSelected.IsEnabled = !running;
        BtnClearAll.IsEnabled = !running;
        BtnRetryFailed.IsEnabled = !running;
        BtnBrowseExport.IsEnabled = !running;
        ChkShareFilmProfile.IsEnabled = !running;
        ChkBurnSubtitles.IsEnabled = !running;
        ChkAutoShorten.IsEnabled = !running;
        ChkContinueOnError.IsEnabled = !running;
    }

    private void AddPathsToQueue(IEnumerable<string> paths)
    {
        int added = 0;
        var existing = new HashSet<string>(_jobs.Select(j => j.SourceVideoPath), StringComparer.OrdinalIgnoreCase);

        foreach (var rawPath in paths)
        {
            if (Directory.Exists(rawPath))
            {
                var filesInDir = Directory.EnumerateFiles(rawPath, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

                foreach (var f in filesInDir)
                {
                    if (existing.Add(f))
                    {
                        _jobs.Add(new BatchJobItem { SourceVideoPath = f });
                        added++;
                    }
                }
            }
            else if (File.Exists(rawPath) && VideoExtensions.Contains(Path.GetExtension(rawPath)))
            {
                if (existing.Add(rawPath))
                {
                    _jobs.Add(new BatchJobItem { SourceVideoPath = rawPath });
                    added++;
                }
            }
        }

        if (added > 0)
            TxtOverallStatus.Text = $"Đã thêm {added} video vào hàng đợi.";
        UpdateQueueSummary();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_isRunning && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isRunning || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped)
            AddPathsToQueue(dropped);
    }

    private void BtnAddVideos_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn nhiều video cần lồng tiếng hàng loạt",
            Multiselect = true,
            Filter = "Video Files|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.m4v|All Files|*.*"
        };

        if (dlg.ShowDialog(this) == true)
            AddPathsToQueue(dlg.FileNames);
    }

    private void BtnAddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Chọn thư mục chứa các video cần xử lý"
        };

        if (dlg.ShowDialog(this) == true)
            AddPathsToQueue(new[] { dlg.FolderName });
    }

    private void BtnRemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = ListBatchJobs.SelectedItems.Cast<BatchJobItem>().ToList();
        foreach (var item in selected)
            _jobs.Remove(item);
        UpdateQueueSummary();
    }

    private void BtnClearAll_Click(object sender, RoutedEventArgs e)
    {
        _jobs.Clear();
        UpdateQueueSummary();
    }

    private void BtnRetryFailed_Click(object sender, RoutedEventArgs e)
    {
        int reset = 0;
        foreach (var job in _jobs.Where(j => j.Status is BatchJobStatus.Failed or BatchJobStatus.Canceled))
        {
            job.Status = BatchJobStatus.Pending;
            job.ProgressPercent = 0;
            job.ErrorMessage = null;
            job.ProgressText = "Sẵn sàng chạy lại";
            job.ElapsedDisplay = "—";
            reset++;
        }

        TxtOverallStatus.Text = reset > 0
            ? $"Đã đặt lại {reset} video để chạy lại."
            : "Không có video lỗi hoặc bị hủy nào cần đặt lại.";
        UpdateQueueSummary();
    }

    private void BtnBrowseExport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Chọn thư mục lưu kết quả Batch" };
        if (Directory.Exists(TxtExportDir.Text))
            dlg.InitialDirectory = TxtExportDir.Text;

        if (dlg.ShowDialog(this) == true)
            TxtExportDir.Text = dlg.FolderName;
    }

    private void BtnOpenExport_Click(object sender, RoutedEventArgs e)
    {
        var dir = TxtExportDir.Text.Trim();
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
    }

    private void BtnOpenJobOutput_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BatchJobItem job) return;
        if (string.IsNullOrWhiteSpace(job.OutputVideoPath) || !File.Exists(job.OutputVideoPath)) return;

        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{job.OutputVideoPath}\"")
        {
            UseShellExecute = true
        });
    }

    private void BtnOpenLastLog_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastLogFilePath) && File.Exists(_lastLogFilePath))
            Process.Start(new ProcessStartInfo(_lastLogFilePath) { UseShellExecute = true });
    }

    private async void BtnStartBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_jobs.Count == 0)
        {
            MessageBox.Show("Hãy thêm ít nhất 1 video vào hàng đợi trước.", "Danh sách trống", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_jobs.All(j => j.Status == BatchJobStatus.Completed))
        {
            MessageBox.Show("Tất cả video trong danh sách đã hoàn tất.", "Hoàn tất", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var runOptions = new BatchRunOptions
        {
            SourceLang = _baseOptions.SourceLang,
            DefaultVoice = _baseOptions.DefaultVoice,
            ContextNote = _baseOptions.ContextNote,
            InitialFilmProfile = _baseOptions.InitialFilmProfile,
            ShareFilmProfileAcrossBatch = ChkShareFilmProfile.IsChecked == true,
            PronunciationDictionary = _baseOptions.PronunciationDictionary,
            OrigVolume = _baseOptions.OrigVolume,
            DubVolume = _baseOptions.DubVolume,
            MaxSafeSpeed = _baseOptions.MaxSafeSpeed,
            AutoShortenOverflow = ChkAutoShorten.IsChecked == true,
            BurnSubtitles = ChkBurnSubtitles.IsChecked == true,
            SubtitleStyle = _baseOptions.SubtitleStyle,
            ExportDirectory = TxtExportDir.Text.Trim(),
            ContinueOnError = ChkContinueOnError.IsChecked == true,
            EnableSpeakerDiarization = _baseOptions.EnableSpeakerDiarization,
            MergeShortSentences = _baseOptions.MergeShortSentences,
            MultiVoiceMode = _baseOptions.MultiVoiceMode
        };

        SetRunningUi(true);
        _runCts = new CancellationTokenSource();

        try
        {
            var runner = new BatchQueueRunner(_pipeline, _workspaceService);
            var progress = new Progress<string>(msg =>
            {
                TxtOverallStatus.Text = msg;
                UpdateQueueSummary();
            });

            var snapshot = _jobs.ToList();
            var summary = await Task.Run(
                () => runner.RunQueueAsync(
                    snapshot,
                    runOptions,
                    action => Dispatcher.Invoke(action),
                    progress,
                    _runCts.Token),
                CancellationToken.None);

            _lastLogFilePath = summary.LogFilePath;
            BtnOpenLastLog.IsEnabled = File.Exists(_lastLogFilePath);
            UpdateQueueSummary();

            MessageBox.Show(
                $"Hoàn tất phiên chạy hàng loạt!\n\n" +
                $"• Thành công: {summary.CompletedCount}/{summary.TotalQueued}\n" +
                $"• Lỗi: {summary.FailedCount}\n" +
                $"• Đã hủy: {summary.CanceledCount}\n\n" +
                $"Log chi tiết: {summary.LogFilePath}",
                "Batch Mode — Kết thúc",
                MessageBoxButton.OK,
                summary.FailedCount > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi Batch Mode", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _runCts?.Dispose();
            _runCts = null;
            SetRunningUi(false);
            UpdateQueueSummary();
        }
    }

    private void BtnStopBatch_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRunning) return;
        BtnStopBatch.IsEnabled = false;
        TxtOverallStatus.Text = "Đang gửi lệnh dừng tiến trình hiện tại...";
        _runCts?.Cancel();
    }
}