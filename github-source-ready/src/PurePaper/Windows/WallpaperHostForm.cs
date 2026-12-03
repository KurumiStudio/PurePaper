using System.Drawing;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using PurePaper.Core.Models;
using PurePaper.Core.Services;
using PurePaper.Native;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;

namespace PurePaper.Windows;

/// <summary>
/// 基于原生 WinForms + WebView2 的桌面底层纯媒体渲染宿主。
/// 结合本地环回 HTTP/1.1 完整 Range 流服务与禁用 DComp 视频叠加层，彻底解决分层子窗口视频黑屏与尾置 moov 解复用失败。
/// </summary>
public sealed class WallpaperHostForm : Form
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly DesktopEmbedder _embedder = new();
    private readonly WebView2Control _webView;
    private readonly string _logPath;
    private readonly object _logLock = new();

    private LocalMediaHttpServer? _httpServer;
    private bool _webViewReady;
    private bool _isAttached;
    private bool _isClosingOrDisposed;
    private uint _taskbarCreatedMsg;
    private WallpaperItem? _pendingItem;
    private AppSettings? _pendingSettings;
    private bool _pendingPaused;
    private string _targetMonitorDeviceName = string.Empty;
    private string? _currentMediaId;
    private string? _currentMediaPath;
    private int _httpLogCount;

    public event Action<string>? PlaybackError;

    public WallpaperHostForm()
    {
        _logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PurePaper",
            "player.log");
        ResetLog();

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        AutoScaleMode = AutoScaleMode.None;
        ControlBox = false;
        Text = "PurePaper Desktop Host";

        var screen = ResolveTargetScreen();
        Bounds = screen.Bounds;

        _webView = new WebView2Control
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Black
        };
        Controls.Add(_webView);

        Shown += WallpaperHostForm_Shown;
        FormClosing += WallpaperHostForm_FormClosing;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= unchecked((int)(NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE));
            return cp;
        }
    }

    private async void WallpaperHostForm_Shown(object? sender, EventArgs e)
    {
        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        WriteLog($"[Shown] Form Handle=0x{Handle.ToInt64():X}, Bounds={Bounds}");

        try
        {
            _httpServer = new LocalMediaHttpServer(
                getPlayerHtmlPath: () => Path.Combine(AppContext.BaseDirectory, "wwwroot", "player.html"),
                resolveMediaFileById: id => string.Equals(id, _currentMediaId, StringComparison.OrdinalIgnoreCase)
                    ? _currentMediaPath
                    : null,
                corsAllowedOrigin: null,
                onRequestLog: msg =>
                {
                    if (Interlocked.Increment(ref _httpLogCount) <= 12)
                    {
                        WriteLog(msg);
                    }
                });
            WriteLog($"[HttpServer] Started at 127.0.0.1:{_httpServer.Port}");

            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PurePaper",
                "WebView2_Player");
            Directory.CreateDirectory(userDataDir);

            // 保留主 DirectComposition（确保分层子窗口渲染可见），仅禁用 MPO 硬件视频叠加层黑洞与高开销 SkiaGraphite
            string browserArgs =
                "--autoplay-policy=no-user-gesture-required " +
                "--disable-backgrounding-occluded-windows " +
                "--disable-renderer-backgrounding " +
                "--disable-background-timer-throttling " +
                "--disable-features=CalculateNativeWinOcclusion,HardwareMediaKeyHandling,SkiaGraphite " +
                "--enable-features=PlatformHEVCDecoderSupport " +
                "--disable-direct-composition-video-overlays " +
                "--proxy-bypass-list=127.0.0.1;localhost;<-loopback>";

            var options = new CoreWebView2EnvironmentOptions(browserArgs);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, options);
            if (_isClosingOrDisposed || IsDisposed) return;

            await _webView.EnsureCoreWebView2Async(env);
            if (_isClosingOrDisposed || IsDisposed || _webView.CoreWebView2 == null) return;

            var core = _webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;

            string allowedPlayerUrl = _httpServer.PlayerUrl;
            core.NavigationStarting += (_, args) =>
            {
                if (!args.Uri.StartsWith(allowedPlayerUrl, StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                }
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.WebMessageReceived += Core_WebMessageReceived;

            core.NavigationCompleted += async (_, args) =>
            {
                if (_isClosingOrDisposed || IsDisposed) return;
                _webViewReady = true;
                WriteLog($"[NavigationCompleted] IsSuccess={args.IsSuccess}, Status={args.WebErrorStatus}");
                AttachNow();
                if (_pendingItem != null && _pendingSettings != null)
                {
                    await PlayMediaAsync(_pendingItem, _pendingSettings, _pendingPaused);
                }
            };

            core.Navigate(allowedPlayerUrl);
        }
        catch (Exception ex)
        {
            WriteLog($"[InitError] {ex}");
            PlaybackError?.Invoke($"桌面播放内核初始化失败：{ex.Message}");
        }
    }

    private void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string evt = root.TryGetProperty("event", out var evEl) ? (evEl.GetString() ?? string.Empty) : string.Empty;
            string dataRaw = root.TryGetProperty("data", out var dEl) ? dEl.GetRawText() : "{}";
            WriteLog($"[PlayerEvent:{evt}] {dataRaw}");

            if (evt == "error")
            {
                string msg = root.GetProperty("data").TryGetProperty("errorMessage", out var mEl)
                    ? (mEl.GetString() ?? "视频或图片解码失败")
                    : "视频或图片解码失败";
                PlaybackError?.Invoke($"桌面壁纸解码异常：{msg}");
            }
            else if (evt == "playRejected")
            {
                string msg = root.GetProperty("data").TryGetProperty("message", out var mEl)
                    ? (mEl.GetString() ?? "自动播放被浏览器策略拦截")
                    : "自动播放被策略拦截";
                PlaybackError?.Invoke($"播放请求被拒绝：{msg}");
            }
        }
        catch (Exception ex)
        {
            WriteLog($"[WebMessageParseError] {ex.Message}");
        }
    }

    public void UpdateTargetMonitor(string deviceName)
    {
        _targetMonitorDeviceName = deviceName ?? string.Empty;
        if (!IsDisposed && IsHandleCreated)
        {
            AttachNow();
        }
    }

    public void AttachNow()
    {
        if (_isClosingOrDisposed || IsDisposed || !IsHandleCreated) return;

        var screen = ResolveTargetScreen();
        _isAttached = _embedder.AttachToDesktop(Handle, screen.Bounds);
        _webView.Bounds = new Rectangle(0, 0, screen.Bounds.Width, screen.Bounds.Height);
        PerformLayout();
        _webView.Update();
        WriteLog($"[AttachNow] Attached={_isAttached}, {_embedder.GetDiagnosticSummary(screen.Bounds)}, WebViewBounds={_webView.Bounds}");
    }

    public async Task<bool> PlayMediaAsync(WallpaperItem item, AppSettings settings, bool paused)
    {
        var check = MediaSecurityValidator.ValidateMediaFile(item.FilePath);
        if (!check.IsValid)
        {
            WriteLog($"[PlayBlocked] File={item.FilePath}, Reason={check.Reason}");
            return false;
        }

        _pendingItem = item;
        _pendingSettings = settings;
        _pendingPaused = paused;
        _targetMonitorDeviceName = settings.TargetMonitorDeviceName;

        if (!_webViewReady || _webView.CoreWebView2 == null || _httpServer == null)
        {
            WriteLog($"[PlayDeferred] Queued item={item.Title} ({item.FilePath}) waiting for WebView2 ready.");
            return true;
        }

        if (!_isAttached)
        {
            AttachNow();
        }
        else
        {
            _embedder.EnsureAttachedAndOrdered(Handle, ResolveTargetScreen().Bounds);
        }
        WriteLog($"[ProgmanChildren] {_embedder.DumpProgmanChildren(Handle)}");

        if (!File.Exists(item.FilePath))
        {
            WriteLog($"[PlayFailed] File missing: {item.FilePath}");
            return false;
        }

        _currentMediaId = item.Id;
        _currentMediaPath = item.FilePath;
        Interlocked.Exchange(ref _httpLogCount, 0);

        var core = _webView.CoreWebView2;
        core.IsMuted = settings.Muted;

        string ext = string.IsNullOrWhiteSpace(item.Extension) ? Path.GetExtension(item.FilePath) : item.Extension;
        string url = _httpServer.BuildMediaUrl(item.Id, ext);

        var payload = JsonSerializer.Serialize(new
        {
            url,
            kind = item.MediaKind == MediaKind.Video ? "video" : "image",
            muted = settings.Muted,
            volume = settings.Volume,
            playbackRate = settings.PlaybackRate,
            scaleMode = settings.ScaleMode.ToString().ToLowerInvariant(),
            paused
        });

        WriteLog($"[PlayMedia] Title={item.Title}, Url={url}, Kind={item.MediaKind}, Paused={paused}");
        await core.ExecuteScriptAsync($"window.purePaperPlayer?.loadMedia({payload});");
        return true;
    }

    public async Task SetPausedAsync(bool paused)
    {
        _pendingPaused = paused;
        if (!_webViewReady || _webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"window.purePaperPlayer?.setPaused({(paused ? "true" : "false")});");
    }

    public async Task UpdateAudioAsync(bool muted, double volume)
    {
        if (!_webViewReady || _webView.CoreWebView2 == null) return;
        _webView.CoreWebView2.IsMuted = muted;
        await _webView.CoreWebView2.ExecuteScriptAsync(
            $"window.purePaperPlayer?.setAudio({(muted ? "true" : "false")}, {volume.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
    }

    public async Task UpdatePlaybackRateAsync(double rate)
    {
        if (!_webViewReady || _webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync(
            $"window.purePaperPlayer?.setPlaybackRate({rate.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
    }

    public async Task UpdateScaleModeAsync(ScaleMode scaleMode)
    {
        if (!_webViewReady || _webView.CoreWebView2 == null) return;
        string mode = scaleMode.ToString().ToLowerInvariant();
        await _webView.CoreWebView2.ExecuteScriptAsync($"window.purePaperPlayer?.setScaleMode('{mode}');");
    }

    public async Task ClearAsync()
    {
        _pendingItem = null;
        _currentMediaId = null;
        _currentMediaPath = null;
        if (!_webViewReady || _webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("window.purePaperPlayer?.clear();");
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (_taskbarCreatedMsg != 0 && m.Msg == _taskbarCreatedMsg)
        {
            BeginInvoke(async () =>
            {
                await Task.Delay(600);
                AttachNow();
            });
        }
        else if (m.Msg == NativeMethods.WM_SETTINGCHANGE && _isAttached)
        {
            BeginInvoke(async () =>
            {
                await Task.Delay(300);
                if (!_isClosingOrDisposed && !IsDisposed && IsHandleCreated)
                {
                    _embedder.EnsureAttachedAndOrdered(Handle, ResolveTargetScreen().Bounds);
                }
            });
        }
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

    private void WallpaperHostForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        _isClosingOrDisposed = true;
        try { _httpServer?.Dispose(); } catch { }
        _httpServer = null;
        try { _webView.Dispose(); } catch { }
    }

    private void ResetLog()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_logPath, $"=== PurePaper Player Log {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}", Utf8NoBom);
        }
        catch
        {
            // 日志写入失败不影响主流程
        }
    }

    private void WriteLog(string line)
    {
        try
        {
            lock (_logLock)
            {
                File.AppendAllText(_logPath, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}", Utf8NoBom);
            }
        }
        catch
        {
            // 日志写入失败不影响主流程
        }
    }
}
