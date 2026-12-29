using System.IO;
using System.Windows;
using System.Windows.Media;
using DubStudio.App.Audio;
using DubStudio.Core.Models;

namespace DubStudio.App.Views;

public partial class MicRecordWindow : Window
{
    private readonly WaveInAudioRecorder _recorder = new();
    private readonly FlyleafAudioPlayer _previewPlayer = new();
    private readonly string _targetWavPath;
    private readonly double _previewVolume;
    private readonly bool _isCloneSampleMode;

    public string SavedWavPath { get; private set; } = string.Empty;
    public double RecordedDurationSec { get; private set; }
    public string RecordedScriptText => TxtPromptScript.Text.Trim();

    /// <summary>
    /// Chế độ 1: Thu âm giọng thật trực tiếp cho một câu phụ đề (SegmentItem).
    /// </summary>
    public MicRecordWindow(SegmentItem segment, string outputWavPath, double previewVolume = 1.0)
    {
        InitializeComponent();
        _targetWavPath = outputWavPath;
        _previewVolume = Math.Clamp(previewVolume, 0.3, 1.5);
        _isCloneSampleMode = false;

        TxtHeaderTitle.Text = $"🎙 Thu Âm Giọng Thật — Câu #{segment.Id}";
        TxtSlotTargetBadge.Text = $"Khung câu: {segment.SlotDuration:0.0}s ({segment.TimeRangeDisplay})";
        TxtPromptScript.Text = !string.IsNullOrWhiteSpace(segment.TranslatedText)
            ? segment.TranslatedText
            : segment.OriginalText;

        WireEvents();
    }

    /// <summary>
    /// Chế độ 2: Thu mẫu giọng 8 giây để tạo Hồ sơ Giọng Clone của kênh.
    /// </summary>
    public MicRecordWindow(string sampleOutputWavPath)
    {
        InitializeComponent();
        _targetWavPath = sampleOutputWavPath;
        _previewVolume = 1.0;
        _isCloneSampleMode = true;

        TxtHeaderTitle.Text = "🧬 Thu Mẫu Giọng 8 Giây Tạo Giọng Clone Của Kênh";
        TxtHeaderSubtitle.Text = "Đọc tự nhiên, rõ chữ trong khoảng 6–10 giây ở nơi yên tĩnh để AI học âm sắc chuẩn nhất.";
        TxtSlotTargetBadge.Text = "Khuyên dùng: 6s – 10s";
        TxtPromptScript.Text =
            "Xin chào các bạn đã quay trở lại với kênh review phim hôm nay, đừng quên nhấn theo dõi để không bỏ lỡ những tập phim kịch tính tiếp theo nhé.";

        WireEvents();
    }

    private void WireEvents()
    {
        _recorder.LevelAndDurationUpdated += (peak, sec) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                PbMicLevel.Value = Math.Clamp(peak * 100.0, 0.0, 100.0);
                TxtElapsedTime.Text = TimeSpan.FromSeconds(sec).ToString(@"mm\:ss\.f");
            });
        };

        _previewPlayer.PlaybackEnded += (_, _) =>
        {
            Dispatcher.BeginInvoke(() => BtnPreviewAudio.Content = "▶ Nghe thử");
        };

        Closed += (_, _) =>
        {
            try { _previewPlayer.Stop(); _previewPlayer.Dispose(); } catch { }
            try { _recorder.Dispose(); } catch { }
        };
    }

    private void BtnToggleRecord_Click(object sender, RoutedEventArgs e)
    {
        _previewPlayer.Stop();
        BtnPreviewAudio.Content = "▶ Nghe thử";

        if (!_recorder.IsRecording)
        {
            try
            {
                RecordedDurationSec = 0;
                PbMicLevel.Value = 0;
                TxtElapsedTime.Text = "00:00.0";
                _recorder.StartRecording();

                BtnToggleRecord.Content = "⏹ Dừng thu âm";
                BtnToggleRecord.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7F1D1D"));
                BtnToggleRecord.Foreground = Brushes.White;
                BtnPreviewAudio.IsEnabled = false;
                BtnSaveConfirm.IsEnabled = false;
                TxtRecStateLabel.Text = "🔴 ĐANG THU ÂM... (hãy đọc lời thoại phía trên)";
                TxtRecStateLabel.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171"));
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Không mở được Microphone", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else
        {
            StopRecordingInternal();
        }
    }

    private void StopRecordingInternal()
    {
        double dur = _recorder.StopAndSaveWav(_targetWavPath, autoNormalizeGain: true);
        PbMicLevel.Value = 0;
        BtnToggleRecord.Content = "⏺ Thu lại";
        BtnToggleRecord.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3B1619"));
        BtnToggleRecord.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FCA5A5"));

        if (dur >= 0.25 && File.Exists(_targetWavPath))
        {
            RecordedDurationSec = dur;
            SavedWavPath = _targetWavPath;
            BtnPreviewAudio.IsEnabled = true;
            BtnSaveConfirm.IsEnabled = true;
            TxtElapsedTime.Text = TimeSpan.FromSeconds(dur).ToString(@"mm\:ss\.f");

            if (_isCloneSampleMode && dur < 3.0)
            {
                TxtRecStateLabel.Text = $"⚠ Đã thu {dur:0.1}s (hơi ngắn — nên thu 6–10 giây để Clone giống hơn)";
                TxtRecStateLabel.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FBBF24"));
            }
            else
            {
                TxtRecStateLabel.Text = $"✓ Đã thu xong ({dur:0.1}s · Đã chuẩn hóa âm lượng rõ nét)";
                TxtRecStateLabel.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#34D399"));
            }
        }
        else
        {
            TxtRecStateLabel.Text = "⚠ Bản thu quá ngắn (< 0.3s). Hãy bấm Thu lại.";
            TxtRecStateLabel.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FBBF24"));
        }
    }

    private void BtnPreviewAudio_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SavedWavPath) || !File.Exists(SavedWavPath)) return;

        if (_previewPlayer.IsPlaying)
        {
            _previewPlayer.Stop();
            BtnPreviewAudio.Content = "▶ Nghe thử";
            return;
        }

        _previewPlayer.PlayFile(SavedWavPath, volume: _previewVolume);
        BtnPreviewAudio.Content = "⏹ Dừng nghe";
    }

    private void BtnSaveConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder.IsRecording)
            StopRecordingInternal();

        if (string.IsNullOrWhiteSpace(SavedWavPath) || !File.Exists(SavedWavPath) || RecordedDurationSec < 0.2)
        {
            MessageBox.Show("Chưa có bản thu âm hợp lệ để lưu.", "Chưa thu âm", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _previewPlayer.Stop();
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder.IsRecording)
        {
            try { _recorder.Dispose(); } catch { }
        }
        _previewPlayer.Stop();
        DialogResult = false;
        Close();
    }
}
