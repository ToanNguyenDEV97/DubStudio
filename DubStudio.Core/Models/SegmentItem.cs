using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DubStudio.Core.Models;

public class SegmentItem : ObservableObject
{
    private int _id;
    private double _start;
    private double _end;
    private string _speaker = "SPEAKER_01";
    private string _voiceId = "vi-VN-NamMinhNeural";
    private string _originalText = string.Empty;
    private string _translatedText = string.Empty;
    private string? _audioFile;
    private double _ttsDuration;
    private double _speedRatio = 1.0;
    private string _status = "pending";

    public int Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    public double Start
    {
        get => _start;
        set
        {
            if (SetProperty(ref _start, value))
            {
                OnPropertyChanged(nameof(SlotDuration));
                OnPropertyChanged(nameof(TimeRangeDisplay));
                OnPropertyChanged(nameof(DurationDisplay));
            }
        }
    }

    public double End
    {
        get => _end;
        set
        {
            if (SetProperty(ref _end, value))
            {
                OnPropertyChanged(nameof(SlotDuration));
                OnPropertyChanged(nameof(TimeRangeDisplay));
                OnPropertyChanged(nameof(DurationDisplay));
            }
        }
    }

    public string Speaker
    {
        get => _speaker;
        set => SetProperty(ref _speaker, value);
    }

    public string VoiceId
    {
        get => _voiceId;
        set => SetProperty(ref _voiceId, value);
    }

    public string OriginalText
    {
        get => _originalText;
        set => SetProperty(ref _originalText, value);
    }

    public string TranslatedText
    {
        get => _translatedText;
        set => SetProperty(ref _translatedText, value);
    }

    public string? AudioFile
    {
        get => _audioFile;
        set => SetProperty(ref _audioFile, value);
    }

    public double TtsDuration
    {
        get => _ttsDuration;
        set
        {
            if (SetProperty(ref _ttsDuration, value))
                OnPropertyChanged(nameof(DurationDisplay));
        }
    }

    public double SpeedRatio
    {
        get => _speedRatio;
        set
        {
            if (SetProperty(ref _speedRatio, value))
                OnPropertyChanged(nameof(DurationDisplay));
        }
    }

    /// <summary>
    /// pending | translated | ready | overflow
    /// </summary>
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    [JsonIgnore]
    public double SlotDuration => Math.Max(0.2, Math.Round(End - Start, 3));

    [JsonIgnore]
    public string TimeRangeDisplay =>
        $"{TimeSpan.FromSeconds(Start):mm\\:ss\\.f} - {TimeSpan.FromSeconds(End):mm\\:ss\\.f}";

    [JsonIgnore]
    public string DurationDisplay => TtsDuration > 0
        ? $"{TtsDuration:0.0}s / {SlotDuration:0.0}s ({SpeedRatio:0.00}x)"
        : $"-- / {SlotDuration:0.0}s";
}
