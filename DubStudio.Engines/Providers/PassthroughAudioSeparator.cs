using DubStudio.Core.Interfaces;

namespace DubStudio.Engines.Providers;

/// <summary>
/// Giai đoạn 1 giữ nguyên âm thanh gốc và dùng Audio Ducking khi trộn (chạy tức thì trên CPU).
/// Về sau chỉ cần viết thêm DemucsAudioSeparator để thay thế tại đây.
/// </summary>
public class PassthroughAudioSeparator : IAudioSeparator
{
    public string ProviderName => "Nhanh (Audio Ducking)";

    public Task<SeparatedAudioResult> SeparateAsync(
        string inputAudioPath, string outputDir, IProgress<string>? progress = null, CancellationToken ct = default)
        => Task.FromResult(new SeparatedAudioResult(null, null));
}
