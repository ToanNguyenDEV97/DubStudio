using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DubStudio.Core.Models;

public class SegmentItem : ObservableObject
{
    private int _id;
    private double _start;
    private double _end;
    private string _speaker = string.Empty;
    private string _speakerGender = string.Empty;
    private string _voiceId = "vi-VN-NamMinhNeural";
    private string _originalText = string.Empty;
    private string _translatedText = string.Empty;
    private string? _audioFile;
    private string _ttsCacheHash = string.Empty;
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
        set
        {
            if (SetProperty(ref _speaker, value))
                OnPropertyChanged(nameof(SpeakerAndVoiceBadge));
        }
    }

    /// <summary>Giới tính nhân vật do AI suy luận từ ngữ cảnh / khung hình ("Male" | "Female" | "").</summary>
    public string SpeakerGender
    {
        get => _speakerGender;
        set
        {
            if (SetProperty(ref _speakerGender, value))
                OnPropertyChanged(nameof(SpeakerAndVoiceBadge));
        }
    }

    public string VoiceId
    {
        get => _voiceId;
        set
        {
            if (SetProperty(ref _voiceId, value))
                OnPropertyChanged(nameof(SpeakerAndVoiceBadge));
        }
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

    /// <summary>Mã băm nội dung TTS (lời đọc + giọng + tốc độ tối đa + slot) để bỏ qua tạo lại các câu chưa thay đổi.</summary>
    public string TtsCacheHash
    {
        get => _ttsCacheHash;
        set => SetProperty(ref _ttsCacheHash, value);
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
            {
                OnPropertyChanged(nameof(DurationDisplay));
                OnPropertyChanged(nameof(StatusTooltip));
            }
        }
    }

    /// <summary>
    /// pending | translated | ready | overflow
    /// </summary>
    public string Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusDotHex));
                OnPropertyChanged(nameof(StatusTooltip));
            }
        }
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

    [JsonIgnore]
    public string SpeakerAndVoiceBadge
    {
        get
        {
            bool isRealMic = string.Equals(_voiceId?.Trim(), "mic_recorded", StringComparison.OrdinalIgnoreCase);
            string voiceShort = FormatShortVoiceName(_voiceId);
            if (isRealMic)
                return $"🎙 {voiceShort}";

            if (string.IsNullOrWhiteSpace(_speaker))
                return $"🔊 {voiceShort}";

            string spkLabel = FormatFriendlySpeakerName(_speaker);
            string genderSym = _speakerGender switch
            {
                "Male" => " ♂",
                "Female" => " ♀",
                _ => string.Empty
            };
            return $"👤 {spkLabel}{genderSym} · {voiceShort}";
        }
    }
    [JsonIgnore]
    public string StatusDotHex => (Status ?? string.Empty).ToLowerInvariant() switch
    {
        "ready" => "#22C55E",      // Xanh lá: đủ dịch + giọng
        "translated" => "#38BDF8", // Xanh dương: đã dịch, chưa tạo giọng
        "overflow" => "#EF4444",   // Đỏ: tràn khung thời lượng
        _ => "#71717A"             // Xám: chưa dịch
    };

    [JsonIgnore]
    public string StatusTooltip => (Status ?? string.Empty).ToLowerInvariant() switch
    {
        "ready" => "Sẵn sàng (đã có giọng đọc)",
        "translated" => "Đã dịch · chưa tạo giọng",
        "overflow" => $"Tràn khung thời lượng ({SpeedRatio:0.00}x)",
        _ => "Chưa dịch"
    };


    public static string FormatFriendlySpeakerName(string? rawSpeaker)
    {
        if (string.IsNullOrWhiteSpace(rawSpeaker))
            return "Vai 1";

        string s = rawSpeaker.Trim();
        if (s.StartsWith("SPEAKER_", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(s["SPEAKER_".Length..], out int idx))
        {
            return $"Vai {idx + 1}";
        }
        return s;
    }

    public static string FormatShortVoiceName(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
            return "Mặc định";

        string v = voiceId.Trim();
        if (string.Equals(v, "mic_recorded", StringComparison.OrdinalIgnoreCase))
            return "Thu Mic thật";
        if (v.StartsWith("clone:", StringComparison.OrdinalIgnoreCase))
            return "Giọng Clone";

        string suffixBadge = string.Empty;
        int hashIdx = v.IndexOf('#');
        if (hashIdx > 0)
        {
            string tag = v[(hashIdx + 1)..].ToLowerInvariant();
            suffixBadge = tag switch
            {
                "review" => " (Review)",
                "deep" => " (Trầm)",
                "warm" => " (Dịu)",
                "young" => " (Trẻ)",
                "bright" => " (Sáng)",
                "drama" => " (Cổ trang)",
                "story" => " (Truyện)",
                _ => string.Empty
            };
            v = v[..hashIdx];
        }

        string actor = v switch
        {
            "vi-VN-NamMinhNeural" => "Nam Minh",
            "vi-VN-HoaiMyNeural" => "Hoài My",
            _ => CleanNeuralActorName(v)
        };

        string full = $"{actor}{suffixBadge}";
        return full.Length > 22 ? full[..22] : full;
    }

    private static string CleanNeuralActorName(string rawId)
    {
        string s = rawId;
        if (s.EndsWith("MultilingualNeural", StringComparison.OrdinalIgnoreCase))
            s = s[..^"MultilingualNeural".Length];
        else if (s.EndsWith("Neural", StringComparison.OrdinalIgnoreCase))
            s = s[..^"Neural".Length];

        int lastDash = s.LastIndexOf('-');
        if (lastDash >= 2 && lastDash + 1 < s.Length)
        {
            string langPrefix = s[..Math.Min(2, s.Length)].ToUpperInvariant();
            string name = s[(lastDash + 1)..];
            return langPrefix == "VI" ? name : $"{name} ({langPrefix})";
        }
        return s;
    }
}