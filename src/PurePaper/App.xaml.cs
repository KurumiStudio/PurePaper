using System.IO.Pipes;
using System.Windows;
using System.Windows.Forms;
using PurePaper.Assets;
using PurePaper.Services;
using PurePaper.Windows;

namespace PurePaper;

/// <summary>
/// 净壁 PurePaper 应用入口：负责单实例守护、托盘图标菜单与窗口生命周期。
/// </summary>
public partial class App : System.Windows.Application
{
    private const string MutexName = "Local\\PurePaper_SingleInstance_Mutex";
    private const string PipeName = "PurePaper_Activate_Pipe";

    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _pipeCts;
    private WallpaperController? _controller;
    private NotifyIcon? _trayIcon;
    private System.Drawing.Icon? _trayDrawingIcon;
    private MainWindow? _mainWindow;
    private bool _isShuttingDown;

    private ToolStripMenuItem? _menuPauseItem;
    private ToolStripMenuItem? _menuMuteItem;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            Shutdown();
            return;
        }

        _controller = new WallpaperController();
        _controller.StateChanged += UpdateTrayLabels;

        SetupTrayIcon();
        StartActivationPipeListener();

        bool minimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!minimized)
        {
            ShowMainWindow();
        }

        await _controller.RestoreLastWallpaperIfConfiguredAsync();
    }

    private void SetupTrayIcon()
    {
        _trayDrawingIcon = IconGenerator.CreateTrayIcon(32);

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开哈基米壁纸控制台", null, (_, _) => ShowMainWindow());
        menu.Items.Add(new ToolStripSeparator());

        _menuPauseItem = new ToolStripMenuItem("暂停桌面壁纸", null, async (_, _) =>
        {
            if (_controller != null) await _controller.ToggleManualPauseAsync();
        });
        menu.Items.Add(_menuPauseItem);

        _menuMuteItem = new ToolStripMenuItem("取消静音", null, async (_, _) =>
        {
            if (_controller != null)
            {
                await _controller.UpdatePlaybackAsync(!_controller.Library.Settings.Muted, null, null, null);
            }
        });
        menu.Items.Add(_menuMuteItem);

        menu.Items.Add("切换下一张壁纸", null, async (_, _) =>
        {
            if (_controller != null) await _controller.NextWallpaperAsync();
        });

        menu.Items.Add("停止并恢复系统壁纸", null, async (_, _) =>
        {
            if (_controller != null) await _controller.StopWallpaperAsync();
        });

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("完全退出哈基米壁纸", null, (_, _) => ExitApplication());

        menu.Opening += (_, _) => UpdateTrayLabels();

        _trayIcon = new NotifyIcon
        {
            Icon = _trayDrawingIcon,
            Text = "哈基米壁纸 ✦ 彩虹星猫纯媒体动态壁纸",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private void UpdateTrayLabels()
    {
        if (_controller == null) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_menuPauseItem != null)
            {
                _menuPauseItem.Text = _controller.IsManualPaused ? "继续播放壁纸" : "暂停桌面壁纸";
            }
            if (_menuMuteItem != null)
            {
                _menuMuteItem.Text = _controller.Library.Settings.Muted ? "取消壁纸静音" : "壁纸静音";
            }
        });
    }

    private void ShowMainWindow()
    {
        if (_controller == null) return;

        if (_mainWindow != null)
        {
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }
            _mainWindow.Activate();
            return;
        }

        _mainWindow = new MainWindow(_controller, () => _isShuttingDown);
        _mainWindow.Closed += (_, _) => _mainWindow = null;
        _mainWindow.Show();
        _mainWindow.Activate();
    }

    private void StartActivationPipeListener()
    {
        _pipeCts = new CancellationTokenSource();
        var token = _pipeCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    Dispatcher.Invoke(ShowMainWindow);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(300, token);
                }
            }
        }, token);
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(800);
        }
        catch
        {
            // 已存在实例繁忙时安全忽略
        }
    }

    private void ExitApplication()
    {
        _isShuttingDown = true;
        _pipeCts?.Cancel();

        try { _mainWindow?.Close(); } catch { }
        _mainWindow = null;

        if (_controller != null)
        {
            _controller.StateChanged -= UpdateTrayLabels;
            _controller.Dispose();
            _controller = null;
        }

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _trayDrawingIcon?.Dispose();
        _trayDrawingIcon = null;

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_isShuttingDown)
        {
            _pipeCts?.Cancel();
            _controller?.Dispose();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            _trayDrawingIcon?.Dispose();
        }

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
