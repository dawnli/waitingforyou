using System.Drawing;
using System.Windows.Forms;
using WaitingForYou.App.Assets;
using WaitingForYou.Core.Models;

namespace WaitingForYou.App.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _toggleCollapseItem;
    private readonly ToolStripMenuItem _alwaysOnTopItem;
    private Icon? _currentIcon;
    private TrayBadgeState _currentState = (TrayBadgeState)(-1);
    private bool _disposed;

    public event Action? ShowRequested;
    public event Action? ToggleCollapseRequested;
    public event Action? ToggleAlwaysOnTopRequested;
    public event Action? RefreshRequested;
    public event Action? MarkAllViewedRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        var menu = new ContextMenuStrip();

        var showItem = new ToolStripMenuItem("显示浮窗");
        showItem.Click += (_, _) => ShowRequested?.Invoke();

        _toggleCollapseItem = new ToolStripMenuItem("折叠为状态胶囊");
        _toggleCollapseItem.Click += (_, _) => ToggleCollapseRequested?.Invoke();

        _alwaysOnTopItem = new ToolStripMenuItem("置顶显示") { Checked = true };
        _alwaysOnTopItem.Click += (_, _) => ToggleAlwaysOnTopRequested?.Invoke();

        var refreshItem = new ToolStripMenuItem("立即刷新");
        refreshItem.Click += (_, _) => RefreshRequested?.Invoke();

        var clearItem = new ToolStripMenuItem("全部标为已查看");
        clearItem.Click += (_, _) => MarkAllViewedRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("退出 WaitingForYou");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(showItem);
        menu.Items.Add(_toggleCollapseItem);
        menu.Items.Add(_alwaysOnTopItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(refreshItem);
        menu.Items.Add(clearItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Text = "WaitingForYou — AI Agent 任务状态看板",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowRequested?.Invoke();
            }
        };

        UpdateIcon(TrayBadgeState.Idle);
    }

    public void UpdateSnapshot(DashboardSnapshot snapshot, bool isCollapsed, bool alwaysOnTop)
    {
        if (_disposed)
        {
            return;
        }

        _toggleCollapseItem.Text = isCollapsed ? "展开任务看板" : "折叠为状态胶囊";
        _alwaysOnTopItem.Checked = alwaysOnTop;

        var state = snapshot.WaitingForReplyCount > 0
            ? TrayBadgeState.WaitingForReply
            : snapshot.FailedCount > 0
                ? TrayBadgeState.Failed
                : snapshot.CompletedUnviewedCount > 0
                    ? TrayBadgeState.CompletedUnviewed
                    : snapshot.WorkingCount > 0
                        ? TrayBadgeState.Working
                        : TrayBadgeState.Idle;

        UpdateIcon(state);

        // NotifyIcon.Text limit is 63 chars on Windows.
        var tooltip = $"WaitingForYou\n待回:{snapshot.WaitingForReplyCount} 失败:{snapshot.FailedCount} 待看:{snapshot.CompletedUnviewedCount} 工作:{snapshot.WorkingCount}";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    private void UpdateIcon(TrayBadgeState state)
    {
        if (state == _currentState)
        {
            return;
        }

        _currentState = state;
        var next = IconGenerator.CreateTrayIcon(state);
        var prev = _currentIcon;
        _currentIcon = next;
        _notifyIcon.Icon = next;
        prev?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
    }
}
