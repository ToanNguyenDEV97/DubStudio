using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using DubStudio.Core.Interfaces;

namespace DubStudio.Engines.Providers;

/// <summary>
/// Dùng edge-tts CLI để miễn phí và luôn được cộng đồng cập nhật khi Microsoft đổi protocol.
/// </summary>
public class EdgeCliTtsProvider : ITtsProvider
{
    public string ProviderName => "Edge-TTS CLI (Miễn phí)";

    public IReadOnlyList<VoiceOption> GetAvailableVoices() => new List<VoiceOption>
    {
        new("vi-VN-NamMinhNeural", "Nam Minh (Nam - Miền Bắc)", "Male"),
        new("vi-VN-HoaiMyNeural", "Hoài My (Nữ - Miền Bắc)", "Female")
    };

    public async Task SynthesizeToFileAsync(
        string text, string voiceId, string outputAudioPath, CancellationToken ct = default)
    {
        var tempTxt = Path.Combine(Path.GetTempPath(), $"dub_tts_{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tempTxt, text, new UTF8Encoding(false), ct);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "edge-tts",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONUTF8"] = "1";
            psi.ArgumentList.Add("--voice");
            psi.ArgumentList.Add(voiceId);
            psi.ArgumentList.Add("--file");
            psi.ArgumentList.Add(tempTxt);
            psi.ArgumentList.Add("--write-media");
            psi.ArgumentList.Add(outputAudioPath);

            using var proc = new Process { StartInfo = psi };
            try
            {
                proc.Start();
            }
            catch (Win32Exception)
            {
                throw new InvalidOperationException(
                    "Không tìm thấy lệnh 'edge-tts'. Hãy cài bằng lệnh: pip install edge-tts (hoặc đổi sang Local HTTP TTS trong Cài đặt).");
            }

            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var err = await errTask;

            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Edge-TTS lỗi:\n{err}");
        }
        finally
        {
            if (File.Exists(tempTxt))
                File.Delete(tempTxt);
        }
    }
}
