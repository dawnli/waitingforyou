using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WaitingForYou.Core.Models;

namespace WaitingForYou.App.Services;

public sealed class WindowActivatorService
{
    private const int SwRestore = 9;
    private const int SwShow = 5;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    public bool TryActivateAgentWindow(AgentTaskItem task)
    {
        var candidates = EnumerateVisibleWindows();
        if (candidates.Count == 0)
        {
            return false;
        }

        var scored = candidates
            .Select(w => (Window: w, Score: ScoreCandidate(w, task)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();

        if (scored.Window is null)
        {
            return false;
        }

        return BringToForeground(scored.Window.Handle);
    }

    private static int ScoreCandidate(WindowCandidate window, AgentTaskItem task)
    {
        var proc = window.ProcessName;
        var title = window.Title;

        if (string.Equals(proc, "WaitingForYou.App", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var isAgentProcess = task.Agent switch
        {
            AgentKind.Antigravity => proc.Contains("antigravity", StringComparison.OrdinalIgnoreCase),
            AgentKind.Codex => proc.Contains("codex", StringComparison.OrdinalIgnoreCase) ||
                               title.Contains("Codex", StringComparison.OrdinalIgnoreCase),
            _ => false
        };

        var isTerminalHost = task.Agent == AgentKind.Codex &&
                             (proc.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase) ||
                              proc.Equals("Code", StringComparison.OrdinalIgnoreCase));

        if (!isAgentProcess && !isTerminalHost)
        {
            return 0;
        }

        var score = isAgentProcess ? 100 : 25;

        if (!string.IsNullOrWhiteSpace(task.WindowMatchHint) &&
            task.WindowMatchHint.Length >= 4 &&
            title.Contains(task.WindowMatchHint[..Math.Min(18, task.WindowMatchHint.Length)], StringComparison.OrdinalIgnoreCase))
        {
            score += 80;
        }

        if (!string.IsNullOrWhiteSpace(task.WorkspaceName) &&
            task.WorkspaceName.Length >= 2 &&
            title.Contains(task.WorkspaceName, StringComparison.OrdinalIgnoreCase))
        {
            score += 40;
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            score += 5;
        }

        return score;
    }

    private static bool BringToForeground(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
        {
            return false;
        }

        if (IsIconic(hWnd))
        {
            ShowWindow(hWnd, SwRestore);
        }
        else
        {
            ShowWindow(hWnd, SwShow);
        }

        BringWindowToTop(hWnd);
        return SetForegroundWindow(hWnd);
    }

    private static List<WindowCandidate> EnumerateVisibleWindows()
    {
        var results = new List<WindowCandidate>();
        var processNames = new Dictionary<uint, string>();

        EnumWindows((hWnd, lParam) =>
        {
            if (!IsWindowVisible(hWnd))
            {
                return true;
            }

            var length = GetWindowTextLength(hWnd);
            if (length <= 0)
            {
                return true;
            }

            var sb = new StringBuilder(length + 1);
            _ = GetWindowText(hWnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            _ = GetWindowThreadProcessId(hWnd, out var pid);
            if (!processNames.TryGetValue(pid, out var procName))
            {
                procName = ResolveProcessName(pid);
                processNames[pid] = procName;
            }

            results.Add(new WindowCandidate(hWnd, pid, procName, title));
            return true;
        }, IntPtr.Zero);

        return results;
    }

    private static string ResolveProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    private sealed record WindowCandidate(IntPtr Handle, uint Pid, string ProcessName, string Title);
}
