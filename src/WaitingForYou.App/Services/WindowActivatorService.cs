using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WaitingForYou.Core.Models;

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
    private const ushort VkReturn = 0x0D;
    private const ushort VkShift = 0x10;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12; // Alt
    private const ushort VkLControl = 0xA2;
    private const ushort VkLWin = 0x5B;
    private const ushort VkRWin = 0x5C;
    private const ushort VkKeyK = 0x4B;

    private const uint MapVkToVsc = 0;

    private readonly SemaphoreSlim _navGate = new(1, 1);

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
        // Guard against overlapping rapid clicks / double-clicks causing concurrent SendInput or focus races.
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
            // Give Codex Desktop (OpenAI.Codex / ChatGPT.exe) a brief moment to accept the route, then foreground it.
            await Task.Delay(180);
            TryActivateAgentWindow(task);
            return new TaskNavigationResult(true);
        }

        var focused = TryActivateAgentWindow(task);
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
            return new TaskNavigationResult(
                launched,
                launched ? "已启动 Antigravity 窗口" : "未找到正在运行的 Antigravity 窗口");
        }

        // Wait briefly for the physical mouse button release so focus handoff never clicks through to titlebars.
        await WaitForInputIdleAsync(timeoutMs: 250);

        // Tier 1: If an Antigravity window ALREADY displays this exact conversation in its title, just focus it.
        var exactMatch = agyWindows.FirstOrDefault(w => WindowTitleMatchesTask(w.Title, task));
        if (exactMatch is not null)
        {
            BringToForegroundPreservingBounds(exactMatch.Handle);
            return new TaskNavigationResult(true);
        }

        var target = agyWindows
            .OrderByDescending(w => ScoreCandidate(w, task))
            .First();

        BringToForegroundPreservingBounds(target.Handle);

        if (!autoLocateAntigravity || !HasUsableSearchQuery(task.Title))
        {
            return new TaskNavigationResult(true);
        }

        var becameForeground = await WaitForForegroundAsync(target.Handle, timeoutMs: 450);
        if (!becameForeground)
        {
            return new TaskNavigationResult(true, "已唤起 Antigravity 窗口");
        }

        // Wait until no user modifier/mouse keys are held before sending Ctrl+K.
        await WaitForInputIdleAsync(timeoutMs: 300);

        // Tier 2: Use Antigravity's official Ctrl+K conversation search + Unicode SendInput (does not touch clipboard).
        await Task.Run(async () =>
        {
            if (GetForegroundWindow() != target.Handle)
            {
                return;
            }

            await SendCtrlKeySpacedAsync(VkKeyK);
            await Task.Delay(220);

            if (GetForegroundWindow() != target.Handle)
            {
                return;
            }

            var query = BuildSearchQuery(task.Title);
            SendUnicodeText(query);
            await Task.Delay(280);

            if (GetForegroundWindow() != target.Handle)
            {
                return;
            }

            await SendVirtualKeySpacedAsync(VkReturn);
        });

        return new TaskNavigationResult(true);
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

    private static bool WindowTitleMatchesTask(string windowTitle, AgentTaskItem task)
    {
        if (string.IsNullOrWhiteSpace(windowTitle) || string.IsNullOrWhiteSpace(task.Title))
        {
            return false;
        }

        var cleanWinTitle = windowTitle.Trim().TrimEnd('.', '…').Trim();
        if (cleanWinTitle.Length < 6)
        {
            return false;
        }

        var probeLen = Math.Min(18, Math.Min(cleanWinTitle.Length, task.Title.Length));
        var probe = task.Title[..probeLen].Trim();
        return probe.Length >= 4 &&
               (cleanWinTitle.Contains(probe, StringComparison.OrdinalIgnoreCase) ||
                task.Title.StartsWith(cleanWinTitle, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasUsableSearchQuery(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var trimmed = title.Trim();
        return trimmed.Length >= 3 && !trimmed.StartsWith("会话 ", StringComparison.Ordinal);
    }

    private static string BuildSearchQuery(string title)
    {
        var trimmed = title.Trim().TrimEnd('…').Trim();
        return trimmed.Length <= 48 ? trimmed : trimmed[..48].Trim();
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

    private static void SendUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var inputs = new List<Input>(text.Length * 2);
        foreach (var ch in text)
        {
            inputs.Add(new Input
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
            });
            inputs.Add(new Input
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
            });
        }

        _ = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());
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
            // Note: OpenAI.Codex Windows Desktop App runs as ChatGPT.exe / codex.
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

    /// <summary>
    /// Brings a window to foreground WITHOUT disturbing its maximized/normal bounds.
    /// Avoids calling ShowWindow on already-visible non-minimized windows (which can unmaximize
    /// frameless Electron apps) and honors WPF_RESTORETOMAXIMIZED when un-minimizing.
    /// </summary>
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
