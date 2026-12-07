using System.Text.RegularExpressions;

namespace DubStudio.Core.Services;

public static class PronunciationProcessor
{
    public static string Apply(string text, string? dictionaryRaw)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(dictionaryRaw))
            return text;

        var rules = ParseRules(dictionaryRaw);
        if (rules.Count == 0)
            return text;

        string result = text;
        foreach (var (source, replacement) in rules)
        {
            var pattern = $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(source)}(?![\p{{L}}\p{{N}}_])";
            result = Regex.Replace(
                result,
                pattern,
                _ => replacement,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return result;
    }

    public static List<(string Source, string Replacement)> ParseRules(string? dictionaryRaw)
    {
        var list = new List<(string Source, string Replacement)>();
        if (string.IsNullOrWhiteSpace(dictionaryRaw))
            return list;

        var lines = dictionaryRaw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') || line.StartsWith("//"))
                continue;

            string[] parts;
            if (line.Contains("=>"))
                parts = line.Split("=>", 2, StringSplitOptions.None);
            else if (line.Contains('='))
                parts = line.Split('=', 2, StringSplitOptions.None);
            else
                continue;

            var src = parts[0].Trim();
            var dst = parts[1].Trim();
            if (!string.IsNullOrWhiteSpace(src) && !string.IsNullOrWhiteSpace(dst))
                list.Add((src, dst));
        }

        // Ưu tiên thay cụm dài trước (vd: "GPT-4o" thay trước "GPT")
        return list
            .OrderByDescending(x => x.Source.Length)
            .ToList();
    }
}