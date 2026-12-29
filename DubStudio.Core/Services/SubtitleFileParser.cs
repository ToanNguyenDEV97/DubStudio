using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public enum SubtitleImportMode
{
    /// <summary>Nhập vào OriginalText để chuẩn bị chạy AI Dịch thuật.</summary>
    AsOriginal,
    /// <summary>Nhập thẳng vào TranslatedText để đọc Thuyết minh TTS hoặc đóng Hardsub ngay.</summary>
    AsTranslated,
    /// <summary>Tách phụ đề 2 dòng: dòng 1 là Bản dịch, dòng 2 là Chữ gốc (hoặc ngược lại).</summary>
    BilingualTwoLine
}

public static class SubtitleFileParser
{
    private static readonly Regex SrtArrowRegex = new(
        @"^\s*(?<s1>\d{1,2}:)?(?<s2>\d{1,2}):(?<s3>\d{1,2})[,\.](?<s4>\d{1,3})\s*-->\s*(?<e1>\d{1,2}:)?(?<e2>\d{1,2}):(?<e3>\d{1,2})[,\.](?<e4>\d{1,3})",
        RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex AssOverrideTagRegex = new(@"\{[^}]*\}", RegexOptions.Compiled);

    public static List<SegmentItem> ParseFile(
        string filePath,
        SubtitleImportMode mode = SubtitleImportMode.AsOriginal,
        string defaultVoiceId = "vi-VN-NamMinhNeural",
        bool bilingualOriginalOnTop = false)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Không tìm thấy tệp phụ đề.", filePath);

        string content;
        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            content = sr.ReadToEnd();
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        var rawCues = ext is ".ass" or ".ssa"
            ? ParseAssContent(content)
            : ParseSrtOrVttContent(content);

        var results = new List<SegmentItem>(rawCues.Count);
        int nextId = 1;

        foreach (var cue in rawCues.OrderBy(c => c.Start).ThenBy(c => c.End))
        {
            if (cue.End <= cue.Start + 0.04)
                continue;

            var lines = cue.Text
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(CleanSubtitleLine)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToList();

            if (lines.Count == 0)
                continue;

            string origText;
            string transText;
            string status;

            switch (mode)
            {
                case SubtitleImportMode.AsTranslated:
                    transText = string.Join(" ", lines);
                    origText = transText;
                    status = "translated";
                    break;

                case SubtitleImportMode.BilingualTwoLine:
                    if (lines.Count >= 2)
                    {
                        if (bilingualOriginalOnTop)
                        {
                            origText = lines[0];
                            transText = string.Join(" ", lines.Skip(1));
                        }
                        else
                        {
                            transText = lines[0];
                            origText = string.Join(" ", lines.Skip(1));
                        }
                        status = "translated";
                    }
                    else
                    {
                        transText = lines[0];
                        origText = lines[0];
                        status = "translated";
                    }
                    break;

                default:
                    origText = string.Join(" ", lines);
                    transText = string.Empty;
                    status = "pending";
                    break;
            }

            results.Add(new SegmentItem
            {
                Id = nextId++,
                Start = Math.Round(Math.Max(0, cue.Start), 3),
                End = Math.Round(cue.End, 3),
                Speaker = cue.Speaker ?? string.Empty,
                VoiceId = defaultVoiceId,
                OriginalText = origText,
                TranslatedText = transText,
                Status = status
            });
        }

        if (mode == SubtitleImportMode.AsOriginal)
            return SubtitleSourceCleaner.CleanAndDeduplicateSegments(results).Cleaned;

        return results;
    }

    private readonly record struct RawParsedCue(double Start, double End, string Text, string? Speaker);

    private static List<RawParsedCue> ParseSrtOrVttContent(string content)
    {
        var cues = new List<RawParsedCue>();
        var normalized = content.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF');
        var allLines = normalized.Split('\n');

        int i = 0;
        while (i < allLines.Length)
        {
            var line = allLines[i].Trim();
            if (string.IsNullOrEmpty(line) ||
                line.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            var match = SrtArrowRegex.Match(line);
            if (!match.Success && i + 1 < allLines.Length)
            {
                var nextMatch = SrtArrowRegex.Match(allLines[i + 1].Trim());
                if (nextMatch.Success)
                {
                    i++;
                    match = nextMatch;
                }
            }

            if (!match.Success)
            {
                i++;
                continue;
            }

            double start = ParseSrtMatchTime(match, "s");
            double end = ParseSrtMatchTime(match, "e");
            i++;

            var textLines = new List<string>();
            while (i < allLines.Length && !string.IsNullOrWhiteSpace(allLines[i]))
            {
                if (SrtArrowRegex.IsMatch(allLines[i]))
                    break;
                textLines.Add(allLines[i].Trim());
                i++;
            }

            if (textLines.Count > 0)
                cues.Add(new RawParsedCue(start, end, string.Join("\n", textLines), null));
        }

        return cues;
    }

    private static double ParseSrtMatchTime(Match m, string prefix)
    {
        int hours = 0;
        var hRaw = m.Groups[$"{prefix}1"].Value.TrimEnd(':');
        if (!string.IsNullOrEmpty(hRaw))
            int.TryParse(hRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out hours);

        int.TryParse(m.Groups[$"{prefix}2"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mins);
        int.TryParse(m.Groups[$"{prefix}3"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs);

        string msRaw = m.Groups[$"{prefix}4"].Value.PadRight(3, '0');
        if (msRaw.Length > 3) msRaw = msRaw[..3];
        int.TryParse(msRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms);

        return hours * 3600.0 + mins * 60.0 + secs + ms / 1000.0;
    }

    private static List<RawParsedCue> ParseAssContent(string content)
    {
        var cues = new List<RawParsedCue>();
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF').Split('\n');

        bool inEvents = false;
        int startIdx = 1;
        int endIdx = 2;
        int speakerIdx = 4;
        int textIdx = 9;
        int totalFormatCols = 10;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(';'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inEvents = string.Equals(line, "[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents) continue;

            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var cols = line["Format:".Length..]
                    .Split(',')
                    .Select(c => c.Trim())
                    .ToArray();
                if (cols.Length >= 4)
                {
                    totalFormatCols = cols.Length;
                    for (int c = 0; c < cols.Length; c++)
                    {
                        if (cols[c].Equals("Start", StringComparison.OrdinalIgnoreCase)) startIdx = c;
                        else if (cols[c].Equals("End", StringComparison.OrdinalIgnoreCase)) endIdx = c;
                        else if (cols[c].Equals("Name", StringComparison.OrdinalIgnoreCase) ||
                                 cols[c].Equals("Actor", StringComparison.OrdinalIgnoreCase)) speakerIdx = c;
                        else if (cols[c].Equals("Text", StringComparison.OrdinalIgnoreCase)) textIdx = c;
                    }
                }
                continue;
            }

            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                continue;

            var body = line["Dialogue:".Length..].TrimStart();
            var parts = body.Split(',', totalFormatCols);
            if (parts.Length <= Math.Max(startIdx, Math.Max(endIdx, textIdx)))
                continue;

            double start = ParseAssTime(parts[startIdx]);
            double end = ParseAssTime(parts[endIdx]);
            string? spk = (speakerIdx >= 0 && speakerIdx < parts.Length && !string.IsNullOrWhiteSpace(parts[speakerIdx]))
                ? parts[speakerIdx].Trim()
                : null;

            string rawText = parts[textIdx]
                .Replace("\\N", "\n")
                .Replace("\\n", "\n")
                .Replace("\\h", " ");

            cues.Add(new RawParsedCue(start, end, rawText, spk));
        }

        return cues;
    }

    private static double ParseAssTime(string raw)
    {
        var parts = raw.Trim().Split(':');
        if (parts.Length != 3) return 0.0;
        int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h);
        int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m);
        double.TryParse(parts[2].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double s);
        return h * 3600.0 + m * 60.0 + s;
    }

    private static string CleanSubtitleLine(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var noAss = AssOverrideTagRegex.Replace(raw, string.Empty);
        var noHtml = HtmlTagRegex.Replace(noAss, string.Empty);
        return System.Net.WebUtility.HtmlDecode(noHtml).Trim();
    }
}
