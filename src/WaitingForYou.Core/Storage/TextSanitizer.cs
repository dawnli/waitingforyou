using System.Text.Json;
using System.Text.RegularExpressions;

namespace WaitingForYou.Core.Storage;

public static partial class TextSanitizer
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"^#+\s*Files\s+(pasted|mentioned)\s+by\s+the\s+user:?\s*", RegexOptions.IgnoreCase)]
    private static partial Regex CodexFilesHeaderRegex();

    [GeneratedRegex(@"^##\s*""?([^""\r\n]+)""?", RegexOptions.Multiline)]
    private static partial Regex MarkdownSubheadingRegex();

    public static string NormalizeWorkspacePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var value = rawPath.Trim();

        // Handle JSON array of URIs from Antigravity conversation_summaries.db
        if (value.StartsWith('['))
        {
            try
            {
                var uris = JsonSerializer.Deserialize<string[]>(value);
                value = uris?.FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)) ?? string.Empty;
            }
            catch
            {
                // fall through
            }
        }

        if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                value = Uri.UnescapeDataString(uri.LocalPath);
            }
            else
            {
                value = Uri.UnescapeDataString(value["file://".Length..]);
            }
        }

        if (value.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            value = value[4..];
        }

        value = value.Trim().TrimEnd('/', '\\');

        if (value.Length >= 3 && value[0] == '/' && char.IsLetter(value[1]) && value[2] == ':')
        {
            value = value[1..];
        }

        return value.Replace('/', '\\');
    }

    public static string ExtractWorkspaceName(string? normalizedPath)
    {
        var path = NormalizeWorkspacePath(normalizedPath);
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var name = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    public static string CleanTitle(string? primary, string? fallback = null, string? taskId = null, int maxLength = 88)
    {
        var candidate = PickMeaningfulLine(primary);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = PickMeaningfulLine(fallback);
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            var shortId = string.IsNullOrWhiteSpace(taskId)
                ? "task"
                : taskId[..Math.Min(8, taskId.Length)];
            return $"会话 {shortId}";
        }

        return Truncate(candidate, maxLength);
    }

    public static string Truncate(string? value, int maxLength = 120)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = MultiWhitespaceRegex().Replace(value.Trim(), " ");
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        return normalized[..Math.Max(1, maxLength - 1)].TrimEnd() + "…";
    }

    private static string PickMeaningfulLine(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = raw.Trim();

        if (CodexFilesHeaderRegex().IsMatch(text))
        {
            var match = MarkdownSubheadingRegex().Match(text);
            if (match.Success)
            {
                var heading = match.Groups[1].Value.Trim().TrimStart('#', ' ');
                if (!string.IsNullOrWhiteSpace(heading))
                {
                    return heading;
                }
            }

            text = CodexFilesHeaderRegex().Replace(text, string.Empty).Trim();
        }

        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim().TrimStart('#', '-', '*', '>').Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            return MultiWhitespaceRegex().Replace(line, " ");
        }

        return string.Empty;
    }
}
