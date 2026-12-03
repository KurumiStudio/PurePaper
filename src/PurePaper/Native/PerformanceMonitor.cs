using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using PurePaper.Core.Models;

namespace PurePaper.Native;

/// <summary>
/// 性能守护服务：检测全屏游戏/应用、最大化窗口与系统锁屏状态，自动暂停或恢复桌面渲染。
/// </summary>
public sealed class PerformanceMonitor : IDisposable
{
    private static readonly HashSet<string> IgnoredShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland"
    };

    private readonly System.Threading.Timer _timer;
    private readonly int _currentProcessId = Environment.ProcessId;
    private PauseRule _rule = PauseRule.FullscreenOnly;
    private string _targetMonitorDeviceName = string.Empty;
    private bool _isSessionLocked;
    private bool _lastPaused;
    private string _lastReason = string.Empty;
    private bool _disposed;

    public event Action<bool, string>? AutoPauseStateChanged;
    public event Action? SessionUnlocked;

    public PerformanceMonitor()
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
        _timer = new System.Threading.Timer(_ => Evaluate(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public void UpdateConfig(PauseRule rule, string targetMonitorDeviceName)
    {
        _rule = rule;
        _targetMonitorDeviceName = targetMonitorDeviceName ?? string.Empty;
        Evaluate();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _isSessionLocked = true;
            NotifyIfChanged(true, "系统已锁屏，自动暂停壁纸渲染");
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _isSessionLocked = false;
            SessionUnlocked?.Invoke();
            Evaluate();
        }
    }

    private void Evaluate()
    {
        if (_disposed) return;

        if (_isSessionLocked)
        {
            NotifyIfChanged(true, "系统已锁屏，自动暂停壁纸渲染");
            return;
        }

        if (_rule == PauseRule.Never)
        {
            NotifyIfChanged(false, string.Empty);
            return;
        }

        // 1. 系统层全屏/D3D 独占游戏探测
        if (NativeMethods.SHQueryUserNotificationState(out var state) == 0)
        {
            if (state is NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
                or NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY
                or NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
            {
                NotifyIfChanged(true, "检测到全屏游戏或演示模式，已自动暂停释放显卡资源");
                return;
            }
        }

        // 2. 前台窗口覆盖探测
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || !NativeMethods.IsWindowVisible(fg) || NativeMethods.IsIconic(fg))
        {
            NotifyIfChanged(false, string.Empty);
            return;
        }

        NativeMethods.GetWindowThreadProcessId(fg, out uint fgPid);
        if (fgPid == _currentProcessId)
        {
            // 用户正在操作净壁控制台本身时保持背景播放，方便预览调整效果
            NotifyIfChanged(false, string.Empty);
            return;
        }

        string cls = NativeMethods.GetWindowClassName(fg);
        if (IgnoredShellClasses.Contains(cls))
        {
            NotifyIfChanged(false, string.Empty);
            return;
        }

        Screen targetScreen = ResolveTargetScreen();
        IntPtr fgMon = NativeMethods.MonitorFromWindow(fg, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var monInfo = new NativeMethods.MONITORINFOEX { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
        if (NativeMethods.GetMonitorInfo(fgMon, ref monInfo))
        {
            if (!string.Equals(monInfo.szDevice, targetScreen.DeviceName, StringComparison.OrdinalIgnoreCase))
            {
                NotifyIfChanged(false, string.Empty);
                return;
            }
        }

        if (NativeMethods.GetWindowRect(fg, out var winRect))
        {
            var sb = targetScreen.Bounds;
            bool coversFullScreen = winRect.Left <= sb.Left + 2
                && winRect.Top <= sb.Top + 2
                && winRect.Right >= sb.Right - 2
                && winRect.Bottom >= sb.Bottom - 2;

            if (coversFullScreen)
            {
                NotifyIfChanged(true, "检测到全屏窗口运行，已自动暂停");
                return;
            }
        }

        if (_rule == PauseRule.MaximizedOrFullscreen)
        {
            var placement = new NativeMethods.WINDOWPLACEMENT { length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
            if (NativeMethods.GetWindowPlacement(fg, ref placement)
                && placement.showCmd == NativeMethods.SW_SHOWMAXIMIZED)
            {
                NotifyIfChanged(true, "检测到最大化窗口遮挡桌面，已自动暂停");
                return;
            }
        }

        NotifyIfChanged(false, string.Empty);
    }

    private Screen ResolveTargetScreen()
    {
        if (!string.IsNullOrWhiteSpace(_targetMonitorDeviceName))
        {
            var match = Screen.AllScreens.FirstOrDefault(s =>
                string.Equals(s.DeviceName, _targetMonitorDeviceName, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    private void NotifyIfChanged(bool shouldPause, string reason)
    {
        if (_lastPaused == shouldPause && string.Equals(_lastReason, reason, StringComparison.Ordinal))
        {
            return;
        }

        _lastPaused = shouldPause;
        _lastReason = reason;
        AutoPauseStateChanged?.Invoke(shouldPause, reason);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _timer.Dispose();
    }
}
