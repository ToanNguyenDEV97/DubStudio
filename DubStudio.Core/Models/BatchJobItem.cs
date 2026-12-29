using CommunityToolkit.Mvvm.ComponentModel;

namespace DubStudio.Core.Models;

public enum BatchJobStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Canceled
}

public class BatchJobItem : ObservableObject
{
    private string _sourceVideoPath = string.Empty;
    private string? _sourceUrl;
    private string? _displayTitle;
    private string? _downloadedSubtitlePath;
    private BatchJobStatus _status = BatchJobStatus.Pending;
    private string _progressText = "Đang chờ trong hàng đợi";
    private double _progressPercent;
    private string? _outputVideoPath;
    private string? _outputSrtPath;
    private string? _workspaceDir;
    private string? _errorMessage;
    private string _elapsedDisplay = "—";

    public string SourceVideoPath
    {
        get => _sourceVideoPath;
        set
        {
            if (SetProperty(ref _sourceVideoPath, value))
            {
                OnPropertyChanged(nameof(FileName));
                OnPropertyChanged(nameof(FolderPath));
                OnPropertyChanged(nameof(IsUrlPendingDownload));
            }
        }
    }

    public string? SourceUrl
    {
        get => _sourceUrl;
        set
        {
            if (SetProperty(ref _sourceUrl, value))
            {
                OnPropertyChanged(nameof(FileName));
                OnPropertyChanged(nameof(FolderPath));
                OnPropertyChanged(nameof(IsUrlPendingDownload));
            }
        }
    }

    public string? DisplayTitle
    {
        get => _displayTitle;
        set
        {
            if (SetProperty(ref _displayTitle, value))
                OnPropertyChanged(nameof(FileName));
        }
    }

    public string? DownloadedSubtitlePath
    {
        get => _downloadedSubtitlePath;
        set => SetProperty(ref _downloadedSubtitlePath, value);
    }

    public bool IsUrlPendingDownload =>
        !string.IsNullOrWhiteSpace(SourceUrl) &&
        (string.IsNullOrWhiteSpace(SourceVideoPath) || !File.Exists(SourceVideoPath));

    public string FileName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SourceVideoPath))
                return Path.GetFileName(SourceVideoPath);
            if (!string.IsNullOrWhiteSpace(DisplayTitle))
                return $"🔗 {DisplayTitle}";
            if (!string.IsNullOrWhiteSpace(SourceUrl))
                return $"🔗 {SourceUrl}";
            return "Video hàng đợi";
        }
    }

    public string FolderPath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SourceVideoPath))
                return Path.GetDirectoryName(SourceVideoPath) ?? SourceUrl ?? string.Empty;
            return SourceUrl ?? string.Empty;
        }
    }

    public BatchJobStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusCode));
                OnPropertyChanged(nameof(StatusDisplay));
                OnPropertyChanged(nameof(CanOpenOutput));
            }
        }
    }

    public string StatusCode => Status.ToString();

    public string StatusDisplay => Status switch
    {
        BatchJobStatus.Pending => "Chờ xử lý",
        BatchJobStatus.Running => "Đang chạy...",
        BatchJobStatus.Completed => "Hoàn tất",
        BatchJobStatus.Failed => "Lỗi",
        BatchJobStatus.Canceled => "Đã hủy",
        _ => "Chờ xử lý"
    };

    public string ProgressText
    {
        get => _progressText;
        set => SetProperty(ref _progressText, value);
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        set => SetProperty(ref _progressPercent, Math.Clamp(value, 0, 100));
    }

    public string? OutputVideoPath
    {
        get => _outputVideoPath;
        set
        {
            if (SetProperty(ref _outputVideoPath, value))
                OnPropertyChanged(nameof(CanOpenOutput));
        }
    }

    public string? OutputSrtPath
    {
        get => _outputSrtPath;
        set => SetProperty(ref _outputSrtPath, value);
    }

    public string? WorkspaceDir
    {
        get => _workspaceDir;
        set => SetProperty(ref _workspaceDir, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    public string ElapsedDisplay
    {
        get => _elapsedDisplay;
        set => SetProperty(ref _elapsedDisplay, value);
    }

    public bool CanOpenOutput =>
        Status == BatchJobStatus.Completed &&
        !string.IsNullOrWhiteSpace(OutputVideoPath) &&
        File.Exists(OutputVideoPath);
}

public class BatchRunOptions
{
    public string? SourceLang { get; set; }
    public string TargetLang { get; set; } = "vi";
    /// <summary>"Dubbing" | "AiSubtitles"</summary>
    public string WorkMode { get; set; } = "Dubbing";
    public string DefaultVoice { get; set; } = "vi-VN-NamMinhNeural";
    public string ContextNote { get; set; } = string.Empty;
    public string InitialFilmProfile { get; set; } = string.Empty;

    /// <summary>Nếu bật, Hồ sơ phim tạo từ tập 1 sẽ tự động dùng chung cho các video kế tiếp trong lô.</summary>
    public bool ShareFilmProfileAcrossBatch { get; set; } = true;

    public string PronunciationDictionary { get; set; } = string.Empty;
    public double OrigVolume { get; set; } = 0.25;
    public double DubVolume { get; set; } = 1.0;
    public double MaxSafeSpeed { get; set; } = 1.5;
    public bool AutoShortenOverflow { get; set; } = true;
    public bool BurnSubtitles { get; set; } = true;
    public SubtitleStyle? SubtitleStyle { get; set; }
    public string ExportDirectory { get; set; } = string.Empty;
    public bool ContinueOnError { get; set; } = true;
    public bool EnableSpeakerDiarization { get; set; }
    public bool MergeShortSentences { get; set; } = true;
    public bool MultiVoiceMode { get; set; }

    // Tùy chọn tải Link URL tự động trong Batch Mode
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string UrlMaxQualityTag { get; set; } = "1080";
    public string UrlCookieBrowser { get; set; } = "none";
    public bool UrlFetchSourceSubtitle { get; set; } = true;

    // Template dựng hình NLE đồng bộ từ dự án hiện tại sang toàn bộ các tập trong Batch Mode
    public bool ApplyVisualTemplate { get; set; }
    public VideoCropConfig? TemplateCrop { get; set; }
    public VideoCanvasConfig? TemplateCanvas { get; set; }
    public VideoColorConfig? TemplateColorGrade { get; set; }
    public List<VideoOverlayItem> TemplateOverlays { get; set; } = new();
    public double TemplateReferenceDuration { get; set; }
    public string? TemplateCustomBgmFullPath { get; set; }
    public double TemplateCustomBgmVolume { get; set; } = 0.18;
    public bool TemplateCustomBgmAutoDuck { get; set; } = true;

    public bool HasAnyVisualTemplate =>
        (TemplateCrop?.HasEffectiveCrop == true) ||
        (TemplateCanvas?.HasEffectiveCanvas == true) ||
        (TemplateColorGrade?.HasEffectiveColorGrade == true) ||
        (TemplateOverlays is { Count: > 0 }) ||
        (!string.IsNullOrWhiteSpace(TemplateCustomBgmFullPath) && File.Exists(TemplateCustomBgmFullPath));
}

public record BatchRunSummary(
    int TotalQueued,
    int CompletedCount,
    int FailedCount,
    int CanceledCount,
    string LogFilePath);
