namespace WaitingForYou.Core.Services;

public static class TaskWindowTitleMatcher
{
    /// <summary>
    /// Strict match used BEFORE navigating to decide whether the target window is ALREADY showing
    /// this exact conversation (never skips navigation on an ambiguous truncated prefix).
    /// </summary>
    public static bool IsExactWindowMatch(string? windowTitle, string? taskTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle) || string.IsNullOrWhiteSpace(taskTitle))
        {
            return false;
        }

        var win = windowTitle.Trim();
        var task = taskTitle.Trim();

        if (string.Equals(win, task, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Antigravity window titles often use "<ConversationTitle> - <ProjectName>..."
        var dashIdx = win.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            var beforeDash = win[..dashIdx].Trim();
            if (!EndsWithEllipsis(beforeDash) &&
                string.Equals(beforeDash, task, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Confirmation check used AFTER navigating (allowing Antigravity's "..." window-title truncation
    /// when verifying whether the window title actually switched to the requested conversation).
    /// </summary>
    public static bool ConfirmsTargetWindow(string? windowTitle, string? taskTitle)
    {
        if (IsExactWindowMatch(windowTitle, taskTitle))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(windowTitle) || string.IsNullOrWhiteSpace(taskTitle))
        {
            return false;
        }

        var win = windowTitle.Trim();
        var task = taskTitle.Trim();

        var dashIdx = win.IndexOf(" - ", StringComparison.Ordinal);
        var candidate = dashIdx > 0 ? win[..dashIdx].Trim() : win;

        if (!EndsWithEllipsis(candidate))
        {
            return false;
        }

        var stem = candidate.TrimEnd('.', '…').Trim();
        return stem.Length >= 8 &&
               task.StartsWith(stem, StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildSearchQuery(string? rawHint, string? fallbackTitle)
    {
        var source = !string.IsNullOrWhiteSpace(rawHint) ? rawHint : fallbackTitle;
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        var trimmed = source.Trim().TrimEnd('…').Trim();
        return trimmed.Length <= 80 ? trimmed : trimmed[..80].Trim();
    }

    private static bool EndsWithEllipsis(string value) =>
        value.EndsWith("...", StringComparison.Ordinal) ||
        value.EndsWith('…');
}
