using System.Globalization;
using System.Text;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Media;

public static class VideoClipFilterBuilder
{
    /// <summary>
    /// Biên dịch danh sách VideoClips thành chuỗi filter_complex tạo ra 2 nhãn đầu ra:
    /// [edited_v] (hình ảnh đã cắt ghép/lật/tốc độ) và [edited_a] (âm thanh gốc đã cắt ghép/ducking).
    /// </summary>
    public static string BuildBaseStreamsFilter(
        ProjectData project,
        double origVolume,
        bool sourceHasAudio = true)
    {
        project.EnsureVideoClipsInitialized();
        var clips = project.VideoClips
            .OrderBy(c => c.TimelineStart)
            .ThenBy(c => c.Id)
            .ToList();

        if (clips.Count == 0)
        {
            clips.Add(new VideoClipItem
            {
                Id = 1,
                SourceStart = 0,
                SourceEnd = Math.Max(0.1, project.VideoDuration),
                TimelineStart = 0
            });
        }

        var sb = new StringBuilder();
        var concatInputs = new StringBuilder();

        for (int i = 0; i < clips.Count; i++)
        {
            var clip = clips[i];
            double srcStart = Math.Max(0, clip.SourceStart);
            double srcEnd = Math.Max(srcStart + 0.05, clip.SourceEnd);
            double speed = Math.Clamp(clip.Speed, 0.25, 4.0);

            string sStart = srcStart.ToString("0.000", CultureInfo.InvariantCulture);
            string sEnd = srcEnd.ToString("0.000", CultureInfo.InvariantCulture);

            // 1. Luồng Video cho đoạn clip i
            sb.Append($"[0:v]trim=start={sStart}:end={sEnd},setpts=PTS-STARTPTS");
            if (Math.Abs(speed - 1.0) > 0.001)
            {
                string invSpeed = (1.0 / speed).ToString("0.#####", CultureInfo.InvariantCulture);
                sb.Append($",setpts={invSpeed}*PTS");
            }
            if (clip.IsFlippedH)
            {
                sb.Append(",hflip");
            }
            sb.Append($",setsar=1[v_clip_{i}];");

            // 2. Luồng Audio gốc cho đoạn clip i
            if (sourceHasAudio)
            {
                sb.Append($"[0:a]atrim=start={sStart}:end={sEnd},asetpts=PTS-STARTPTS");
                if (Math.Abs(speed - 1.0) > 0.001)
                {
                    AppendAtempoChain(sb, speed);
                }

                double effectiveVol = clip.IsMuted ? 0.0 : Math.Clamp(origVolume, 0.0, 2.0);
                if (effectiveVol <= 0.001)
                {
                    sb.Append(",volume=0");
                }
                else if (Math.Abs(effectiveVol - 1.0) > 0.001)
                {
                    string sVol = effectiveVol.ToString("0.###", CultureInfo.InvariantCulture);
                    sb.Append($",volume={sVol}");
                }

                sb.Append($",aformat=sample_rates=44100:channel_layouts=stereo[a_clip_{i}];");
            }
            else
            {
                string sDur = clip.Duration.ToString("0.000", CultureInfo.InvariantCulture);
                sb.Append($"anullsrc=r=44100:cl=stereo:d={sDur}[a_clip_{i}];");
            }

            concatInputs.Append($"[v_clip_{i}][a_clip_{i}]");
        }

        sb.Append($"{concatInputs}concat=n={clips.Count}:v=1:a=1[edited_v][edited_a]");
        return sb.ToString();
    }

    private static void AppendAtempoChain(StringBuilder sb, double speed)
    {
        double remaining = speed;
        while (remaining > 2.0)
        {
            sb.Append(",atempo=2.0");
            remaining /= 2.0;
        }
        while (remaining < 0.5)
        {
            sb.Append(",atempo=0.5");
            remaining /= 0.5;
        }
        if (Math.Abs(remaining - 1.0) > 0.001)
        {
            string sTempo = remaining.ToString("0.####", CultureInfo.InvariantCulture);
            sb.Append($",atempo={sTempo}");
        }
    }
}