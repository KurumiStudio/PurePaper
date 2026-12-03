using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace PurePaper.Native;

/// <summary>
/// Windows 桌面底层挂载引擎。
/// 完整兼容 Windows 10 / Windows 11 经典 WorkerW 与 Windows 11 24H2/25H2 Raised Desktop 架构。
/// </summary>
public sealed class DesktopEmbedder
{
    public IntPtr ProgmanHandle { get; private set; }
    public IntPtr WorkerWHandle { get; private set; }
    public IntPtr ShellDefViewHandle { get; private set; }
    public bool IsRaisedDesktop { get; private set; }

    /// <summary>
    /// 初始化桌面句柄与 Z-Order 架构判定。
    /// </summary>
    public bool InitializeDesktopHandles()
    {
        ProgmanHandle = NativeMethods.FindWindow("Progman", null);
        if (ProgmanHandle == IntPtr.Zero)
        {
            return false;
        }

        long exStyle = NativeMethods.GetWindowLongPtr(ProgmanHandle, NativeMethods.GWL_EXSTYLE).ToInt64();
        IsRaisedDesktop = (exStyle & NativeMethods.WS_EX_NOREDIRECTIONBITMAP) != 0;

        // 发送 0x052C 通知资源管理器分离出后台 WorkerW 壁纸画布
        NativeMethods.SendMessageTimeout(
            ProgmanHandle,
            0x052C,
            new IntPtr(0xD),
            new IntPtr(0x1),
            NativeMethods.SMTO_NORMAL,
            1000,
            out _);

        IntPtr foundWorkerW = IntPtr.Zero;
        IntPtr foundShellDefView = IntPtr.Zero;

        NativeMethods.EnumWindows((topHandle, _) =>
        {
            IntPtr defView = NativeMethods.FindWindowEx(topHandle, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                foundShellDefView = defView;
                foundWorkerW = NativeMethods.FindWindowEx(IntPtr.Zero, topHandle, "WorkerW", null);
                return false;
            }
            return true;
        }, IntPtr.Zero);

        // Win11 24H2/25H2 Raised Desktop 下，WorkerW 和 SHELLDLL_DefView 都在 Progman 内部作为子窗口
        if (foundWorkerW == IntPtr.Zero)
        {
            foundWorkerW = NativeMethods.FindWindowEx(ProgmanHandle, IntPtr.Zero, "WorkerW", null);
        }
        if (foundShellDefView == IntPtr.Zero)
        {
            foundShellDefView = NativeMethods.FindWindowEx(ProgmanHandle, IntPtr.Zero, "SHELLDLL_DefView", null);
        }

        ShellDefViewHandle = foundShellDefView;
        WorkerWHandle = foundWorkerW;

        return IsRaisedDesktop
            ? ShellDefViewHandle != IntPtr.Zero
            : WorkerWHandle != IntPtr.Zero;
    }

    /// <summary>
    /// 将无边框播放窗体精确嵌入桌面图标层之下、系统壁纸层之上。
    /// </summary>
    public bool AttachToDesktop(IntPtr hwnd, System.Drawing.Rectangle screenBounds)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!InitializeDesktopHandles()) return false;

        // 先定位到目标显示器物理坐标，方便准确换算父窗口内局部坐标
        NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            screenBounds.X,
            screenBounds.Y,
            screenBounds.Width,
            screenBounds.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER);

        IntPtr targetParent = IsRaisedDesktop ? ProgmanHandle : WorkerWHandle;
        if (targetParent == IntPtr.Zero) return false;

        var rect = new NativeMethods.RECT();
        NativeMethods.MapWindowPoints(hwnd, targetParent, ref rect, 2);

        long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
        style &= ~(long)(NativeMethods.WS_POPUP | NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME | NativeMethods.WS_SYSMENU);
        style |= NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE | NativeMethods.WS_CLIPSIBLINGS | NativeMethods.WS_CLIPCHILDREN;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));

        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;

        if (IsRaisedDesktop)
        {
            // Win11 24H2/25H2 必须在 SetParent 前配置 WS_EX_LAYERED 与 Alpha=255
            exStyle |= NativeMethods.WS_EX_LAYERED;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
            NativeMethods.SetLayeredWindowAttributes(hwnd, 0, 255, NativeMethods.LWA_ALPHA);

            if (NativeMethods.SetParent(hwnd, ProgmanHandle) == IntPtr.Zero)
            {
                return false;
            }

            // Z-Order 插入到 SHELLDLL_DefView 正下方
            NativeMethods.SetWindowPos(
                hwnd,
                ShellDefViewHandle,
                rect.Left,
                rect.Top,
                screenBounds.Width,
                screenBounds.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW);

            EnsureWorkerWBottom();
        }
        else
        {
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

            if (NativeMethods.SetParent(hwnd, WorkerWHandle) == IntPtr.Zero)
            {
                return false;
            }

            NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                rect.Left,
                rect.Top,
                screenBounds.Width,
                screenBounds.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW);
        }

        return true;
    }

    public string GetDiagnosticSummary(System.Drawing.Rectangle screenBounds)
        => $"RaisedDesktop={IsRaisedDesktop}, Progman=0x{ProgmanHandle.ToInt64():X}, ShellDefView=0x{ShellDefViewHandle.ToInt64():X}, WorkerW=0x{WorkerWHandle.ToInt64():X}, ScreenBounds={screenBounds}";

    /// <summary>
    /// 检查并维持本窗体父窗口及 Z-Order 秩序（紧贴 SHELLDLL_DefView 之下，且所有 WorkerW 全部置底）。
    /// </summary>
    public void EnsureAttachedAndOrdered(IntPtr hwnd, System.Drawing.Rectangle screenBounds)
    {
        if (hwnd == IntPtr.Zero) return;

        IntPtr currentProgman = NativeMethods.FindWindow("Progman", null);
        IntPtr currentParent = NativeMethods.GetParent(hwnd);
        IntPtr expectedParent = IsRaisedDesktop ? currentProgman : WorkerWHandle;

        if (currentProgman == IntPtr.Zero || expectedParent == IntPtr.Zero || currentParent != expectedParent)
        {
            AttachToDesktop(hwnd, screenBounds);
            return;
        }

        if (IsRaisedDesktop)
        {
            ProgmanHandle = currentProgman;
            IntPtr defView = NativeMethods.FindWindowEx(ProgmanHandle, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero) ShellDefViewHandle = defView;

            if (ShellDefViewHandle != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    hwnd,
                    ShellDefViewHandle,
                    0,
                    0,
                    screenBounds.Width,
                    screenBounds.Height,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }

            EnsureWorkerWBottom();
        }
    }

    public string DumpProgmanChildren(IntPtr ourHwnd)
    {
        if (ProgmanHandle == IntPtr.Zero) return "Progman=0";
        var parts = new List<string>();
        IntPtr child = NativeMethods.GetWindow(ProgmanHandle, NativeMethods.GW_CHILD);
        int idx = 0;
        while (child != IntPtr.Zero && idx < 24)
        {
            string cls = NativeMethods.GetWindowClassName(child);
            string tag = child == ourHwnd ? "[OURS]" : "";
            parts.Add($"{idx}:{cls}(0x{child.ToInt64():X}){tag}");
            child = NativeMethods.GetWindow(child, NativeMethods.GW_HWNDNEXT);
            idx++;
        }
        return string.Join(" -> ", parts);
    }

    /// <summary>
    /// 确保 Raised Desktop 模式下所有原生 WorkerW 子窗口保持在最底层，避免遮挡动态壁纸。
    /// </summary>
    public void EnsureWorkerWBottom()
    {
        if (!IsRaisedDesktop || ProgmanHandle == IntPtr.Zero)
        {
            return;
        }

        var workers = new List<IntPtr>();
        IntPtr child = NativeMethods.GetWindow(ProgmanHandle, NativeMethods.GW_CHILD);
        while (child != IntPtr.Zero)
        {
            if (string.Equals(NativeMethods.GetWindowClassName(child), "WorkerW", StringComparison.OrdinalIgnoreCase))
            {
                workers.Add(child);
            }
            child = NativeMethods.GetWindow(child, NativeMethods.GW_HWNDNEXT);
        }

        foreach (IntPtr w in workers)
        {
            NativeMethods.SetWindowPos(
                w,
                NativeMethods.HWND_BOTTOM,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// 退出或停止播放时通知 Windows 恢复用户原本的静态桌面壁纸（不篡改注册表）。
    /// </summary>
    public static void RestoreSystemWallpaper()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            string? currentWallpaper = key?.GetValue("WallPaper") as string;
            if (!string.IsNullOrWhiteSpace(currentWallpaper) && File.Exists(currentWallpaper))
            {
                NativeMethods.SystemParametersInfo(
                    NativeMethods.SPI_SETDESKWALLPAPER,
                    0,
                    currentWallpaper,
                    NativeMethods.SPIF_SENDCHANGE);
            }
            else
            {
                NativeMethods.SystemParametersInfo(
                    NativeMethods.SPI_SETDESKWALLPAPER,
                    0,
                    null,
                    NativeMethods.SPIF_SENDCHANGE);
            }
        }
        catch
        {
            // 忽略异常退出时的系统调用失败
        }
    }

    /// <summary>
    /// 只读检查小红车主进程是否正在运行，避免桌面层冲突（绝不强杀用户进程）。
    /// </summary>
    public static bool IsWallpaperEngineRunning()
    {
        try
        {
            return Process.GetProcessesByName("wallpaper64").Length > 0
                || Process.GetProcessesByName("wallpaper32").Length > 0;
        }
        catch
        {
            return false;
        }
    }
}
