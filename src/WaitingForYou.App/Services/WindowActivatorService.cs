using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Services;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.App.Services;

public sealed record TaskNavigationResult(bool Succeeded, string? FeedbackMessage = null);

public sealed class WindowActivatorService
{
    private const int SwShowMaximized = 3;
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const int WpfRestoreToMaximized = 0x0002;

    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFUnicode = 0x0004;
    private const ushort VkLButton = 0x01;
    private const ushort VkBack = 0x08;
    private const ushort VkReturn = 0x0D;
    private const ushort VkShift = 0x10;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12; // Alt
    private const ushort VkLControl = 0xA2;
    private const ushort VkLWin = 0x5B;
    private const ushort VkRWin = 0x5C;
    private const ushort VkKeyA = 0x41;
    private const ushort VkKeyK = 0x4B;

    private const uint MapVkToVsc = 0;

    private readonly SemaphoreSlim _navGate = new(1, 1);
    private readonly string _navLogPath;

    public WindowActivatorService(AppPaths? paths = null)
    {
        var resolved = paths ?? AppPaths.Default;
        _navLogPath = Path.Combine(resolved.AppDataDir, "navigation.log");
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public PointStruct PtMinPosition;
        public PointStruct PtMaxPosition;
        public RectStruct RcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mi;
        [FieldOffset(0)] public KeyboardInput Ki;
        [FieldOffset(0)] public HardwareInput Hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint UMsg;
        public ushort WParamL;
        public ushort WParamH;
    }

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
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WindowPlacement lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    public async Task<TaskNavigationResult> NavigateToTaskAsync(AgentTaskItem task, bool autoLocateAntigravity)
    {
        if (!await _navGate.WaitAsync(0))
        {
            return new TaskNavigationResult(true);
        }

        try
        {
            return task.Agent switch
            {
                AgentKind.Codex => await NavigateToCodexTaskAsync(task),
                AgentKind.Antigravity => await NavigateToAntigravityTaskAsync(task, autoLocateAntigravity),
                _ => new TaskNavigationResult(TryActivateAgentWindow(task))
            };
        }
        finally
        {
            _navGate.Release();
        }
    }

    private async Task<TaskNavigationResult> NavigateToCodexTaskAsync(AgentTaskItem task)
    {
        var deepLinkOpened = false;
        if (!string.IsNullOrWhiteSpace(task.TaskId))
        {
            deepLinkOpened = TryLaunchUri($"codex://threads/{Uri.EscapeDataString(task.TaskId)}");
        }

        if (deepLinkOpened)
        {
            await Task.Delay(180);
            TryActivateAgentWindow(task);
            AppendNavLog($"codex id={task.TaskId} title=\"{task.Title}\" via=deep-link");
            return new TaskNavigationResult(true);
        }

        var focused = TryActivateAgentWindow(task);
        AppendNavLog($"codex id={task.TaskId} title=\"{task.Title}\" via=window-fallback focused={focused}");
        return new TaskNavigationResult(
            focused,
            focused ? null : "未找到正在运行的 Codex 窗口或 codex:// 协议");
    }

    private async Task<TaskNavigationResult> NavigateToAntigravityTaskAsync(AgentTaskItem task, bool autoLocateAntigravity)
    {
        var candidates = EnumerateVisibleWindows();
        var agyWindows = candidates
            .Where(w => w.ProcessName.Contains("antigravity", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (agyWindows.Count == 0)
        {
            var launched = TryLaunchUri("antigravity://");
            AppendNavLog($"agy id={task.TaskId} no-window launched={launched}");
            return new TaskNavigationResult(
                launched,
                launched ? "已启动 Antigravity 窗口" : "未找到正在运行的 Antigravity 窗口");
        }

        await WaitForInputIdleAsync(timeoutMs: 250);

        var query = TaskWindowTitleMatcher.BuildSearchQuery(task.WindowMatchHint, task.Title);

        // Tier 1: Only skip Ctrl+K when an Antigravity window ALREADY shows the EXACT untruncated title.
        var exactMatch = agyWindows.FirstOrDefault(w => TaskWindowTitleMatcher.IsExactWindowMatch(w.Title, query));
        if (exactMatch is not null)
        {
            BringToForegroundPreservingBounds(exactMatch.Handle);
            AppendNavLog($"agy id={task.TaskId} query=\"{query}\" exact-window-hit win=\"{exactMatch.Title}\"");
            return new TaskNavigationResult(true);
        }

        var target = agyWindows
            .OrderByDescending(w => ScoreCandidate(w, task))
            .First();

        var titleBefore = target.Title;
        BringToForegroundPreservingBounds(target.Handle);

        if (!autoLocateAntigravity || !HasUsableSearchQuery(query))
        {
            AppendNavLog($"agy id={task.TaskId} focus-only autoLocate={autoLocateAntigravity} query=\"{query}\"");
            return new TaskNavigationResult(true);
        }

        var becameForeground = await WaitForForegroundAsync(target.Handle, timeoutMs: 450);
        if (!becameForeground)
        {
            AppendNavLog($"agy id={task.TaskId} foreground-timeout");
            return new TaskNavigationResult(true, "已唤起 Antigravity 窗口");
        }

        await WaitForInputIdleAsync(timeoutMs: 300);

        // Attempt 1: Open Ctrl+K, wipe any stale cached query (Ctrl+A + Backspace), type paced Unicode, wait for FTS5, Enter.
        var confirmed = await RunCtrlKSearchAttemptAsync(
            target.Handle,
            query,
            modalOpenDelayMs: 320,
            ftsSettleDelayMs: 550);

        var retried = false;
        if (!confirmed && GetForegroundWindow() == target.Handle)
        {
            // Attempt 2: Handles the case where Ctrl+K was already open (so Attempt 1 toggled it closed) or FTS needed extra time.
            retried = true;
            await Task.Delay(150);
            confirmed = await RunCtrlKSearchAttemptAsync(
                target.Handle,
                query,
                modalOpenDelayMs: 380,
                ftsSettleDelayMs: 680);
        }

        var titleAfter = ReadWindowTitle(target.Handle);
        AppendNavLog($"agy id={task.TaskId} query=\"{query}\" before=\"{titleBefore}\" after=\"{titleAfter}\" retried={retried} confirmed={confirmed}");

        return confirmed
            ? new TaskNavigationResult(true)
            : new TaskNavigationResult(true, $"已切至 Antigravity，若未自动切入请核对：{TextSanitizer.Truncate(query, 24)}");
    }

    private static async Task<bool> RunCtrlKSearchAttemptAsync(
        IntPtr targetHwnd,
        string query,
        int modalOpenDelayMs,
        int ftsSettleDelayMs)
    {
        return await Task.Run(async () =>
        {
            if (GetForegroundWindow() != targetHwnd)
            {
                return false;
            }

            await SendCtrlKeySpacedAsync(VkKeyK);
            await Task.Delay(modalOpenDelayMs);

            if (GetForegroundWindow() != targetHwnd)
            {
                return false;
            }

            // Clear any previously cached search query inside Antigravity's Ctrl+K input.
            await SendCtrlKeySpacedAsync(VkKeyA);
            await Task.Delay(40);
            await SendVirtualKeySpacedAsync(VkBack);
            await Task.Delay(60);

            if (GetForegroundWindow() != targetHwnd)
            {
                return false;
            }

            // Send paced Unicode chars so Chromium + CJK IME never drop characters.
            await SendUnicodeTextPacedAsync(query, targetHwnd);
            await Task.Delay(ftsSettleDelayMs);

            if (GetForegroundWindow() != targetHwnd)
            {
                return false;
            }

            await SendVirtualKeySpacedAsync(VkReturn);

            // Poll briefly for Antigravity's window title to reflect the switched conversation.
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 420)
            {
                await Task.Delay(60);
                var currentTitle = ReadWindowTitle(targetHwnd);
                if (TaskWindowTitleMatcher.ConfirmsTargetWindow(currentTitle, query))
                {
                    return true;
                }
            }

            return TaskWindowTitleMatcher.ConfirmsTargetWindow(ReadWindowTitle(targetHwnd), query);
        });
    }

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

        return BringToForegroundPreservingBounds(scored.Window.Handle);
    }

    private static bool HasUsableSearchQuery(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var trimmed = title.Trim();
        return trimmed.Length >= 2 && !trimmed.StartsWith("会话 ", StringComparison.Ordinal);
    }

    private static async Task<bool> WaitForForegroundAsync(IntPtr targetHwnd, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (GetForegroundWindow() == targetHwnd)
            {
                return true;
            }

            await Task.Delay(25);
        }

        return GetForegroundWindow() == targetHwnd;
    }

    private static async Task WaitForInputIdleAsync(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!IsAnyBlockingKeyDown())
            {
                return;
            }

            await Task.Delay(20);
        }
    }

    private static bool IsAnyBlockingKeyDown() =>
        IsKeyDown(VkLButton) ||
        IsKeyDown(VkControl) ||
        IsKeyDown(VkShift) ||
        IsKeyDown(VkMenu) ||
        IsKeyDown(VkLWin) ||
        IsKeyDown(VkRWin);

    private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool TryLaunchUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task SendCtrlKeySpacedAsync(ushort virtualKey)
    {
        SendSingleKey(VkLControl, keyUp: false);
        await Task.Delay(20);
        SendSingleKey(virtualKey, keyUp: false);
        await Task.Delay(20);
        SendSingleKey(virtualKey, keyUp: true);
        await Task.Delay(20);
        SendSingleKey(VkLControl, keyUp: true);
    }

    private static async Task SendVirtualKeySpacedAsync(ushort virtualKey)
    {
        SendSingleKey(virtualKey, keyUp: false);
        await Task.Delay(20);
        SendSingleKey(virtualKey, keyUp: true);
    }

    private static void SendSingleKey(ushort vk, bool keyUp)
    {
        var scan = (ushort)MapVirtualKey(vk, MapVkToVsc);
        var input = new Input[]
        {
            new()
            {
                Type = InputKeyboard,
                U = new InputUnion
                {
                    Ki = new KeyboardInput
                    {
                        WVk = vk,
                        WScan = scan,
                        DwFlags = keyUp ? KeyEventFKeyUp : 0
                    }
                }
            }
        };
        _ = SendInput(1, input, Marshal.SizeOf<Input>());
    }

    private static async Task SendUnicodeTextPacedAsync(string text, IntPtr targetHwnd)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var size = Marshal.SizeOf<Input>();
        foreach (var ch in text)
        {
            if (GetForegroundWindow() != targetHwnd)
            {
                return;
            }

            var pair = new Input[]
            {
                new()
                {
                    Type = InputKeyboard,
                    U = new InputUnion
                    {
                        Ki = new KeyboardInput
                        {
                            WVk = 0,
                            WScan = ch,
                            DwFlags = KeyEventFUnicode
                        }
                    }
                },
                new()
                {
                    Type = InputKeyboard,
                    U = new InputUnion
                    {
                        Ki = new KeyboardInput
                        {
                            WVk = 0,
                            WScan = ch,
                            DwFlags = KeyEventFUnicode | KeyEventFKeyUp
                        }
                    }
                }
            };

            _ = SendInput(2, pair, size);
            await Task.Delay(5);
        }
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
                               proc.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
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

        if (TaskWindowTitleMatcher.IsExactWindowMatch(title, task.WindowMatchHint ?? task.Title))
        {
            score += 120;
        }
        else if (!string.IsNullOrWhiteSpace(task.WorkspaceName) &&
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

    private static bool BringToForegroundPreservingBounds(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
        {
            return false;
        }

        if (IsIconic(hWnd))
        {
            var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
            var shouldMaximize = GetWindowPlacement(hWnd, ref placement) &&
                                 (placement.Flags & WpfRestoreToMaximized) != 0;
            ShowWindow(hWnd, shouldMaximize ? SwShowMaximized : SwRestore);
        }
        else if (!IsWindowVisible(hWnd))
        {
            ShowWindow(hWnd, SwShow);
        }

        return SetForegroundWindow(hWnd);
    }

    private static string ReadWindowTitle(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
        {
            return string.Empty;
        }

        var length = GetWindowTextLength(hWnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(length + 1);
        _ = GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString().Trim();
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

            var title = ReadWindowTitle(hWnd);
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

    private void AppendNavLog(string entry)
    {
        try
        {
            var dir = Path.GetDirectoryName(_navLogPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {entry}";
            var lines = File.Exists(_navLogPath)
                ? File.ReadAllLines(_navLogPath).TakeLast(99).ToList()
                : [];
            lines.Add(line);
            File.WriteAllLines(_navLogPath, lines);
        }
        catch
        {
            // Logging must never interfere with navigation.
        }
    }

    private sealed record WindowCandidate(IntPtr Handle, uint Pid, string ProcessName, string Title);
}
