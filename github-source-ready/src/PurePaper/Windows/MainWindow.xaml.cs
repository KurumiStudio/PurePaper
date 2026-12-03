using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using PurePaper.Assets;
using PurePaper.Core.Models;
using PurePaper.Core.Services;
using PurePaper.Native;
using PurePaper.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace PurePaper.Windows;

/// <summary>
/// 净壁控制台主窗体。关闭时可完全释放前端 WebView2 内存，仅保留托盘后台运行。
/// </summary>
public partial class MainWindow : Window
{
    private readonly WallpaperController _controller;
    private readonly Func<bool> _isShuttingDown;
    private LocalMediaHttpServer? _previewHttpServer;
    private string? _workshopPath;
    private bool _webViewReady;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public MainWindow(WallpaperController controller, Func<bool> isShuttingDown)
    {
        _controller = controller;
        _isShuttingDown = isShuttingDown;
        _workshopPath = SteamWorkshopScanner.DetectWallpaperEngineWorkshopPath();

        InitializeComponent();
        Icon = IconGenerator.CreateWindowIconSource(64);

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        _controller.StateChanged += Controller_StateChanged;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        // 启用 Win11 沉浸式深色标题栏并同步当前主题皮肤色板
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        ApplyTitleBarTheme(_controller.Library.Settings.Theme);
    }

    private void ApplyTitleBarTheme(string? theme)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        bool isClassic = string.Equals(theme, "emeraldObsidian", StringComparison.OrdinalIgnoreCase);
        int captionColor = isClassic ? 0x00120C09 : 0x00220F0B; // Win32 COLORREF 为 0x00BBGGRR
        int borderColor = isClassic ? 0x0081B910 : 0x00FFA07A;

        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PurePaper",
                "WebView2_UI");
            Directory.CreateDirectory(userDataDir);

            _previewHttpServer = new LocalMediaHttpServer(
                getPlayerHtmlPath: () => null,
                resolveMediaFileById: id =>
                {
                    var item = _controller.Library.GetById(id);
                    return item != null && File.Exists(item.FilePath) ? item.FilePath : null;
                },
                corsAllowedOrigin: "https://app.purepaper.local",
                injectSilentAudioForVideoOnlyMp4: false);

            var envOptions = new CoreWebView2EnvironmentOptions(
                "--enable-features=PlatformHEVCDecoderSupport --proxy-bypass-list=127.0.0.1;localhost;<-loopback>");

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, envOptions);
            await UiWebView.EnsureCoreWebView2Async(env);

            var core = UiWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            core.NavigationStarting += (_, args) =>
            {
                if (!args.Uri.StartsWith("https://app.purepaper.local/", StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                }
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;

            string wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            core.SetVirtualHostNameToFolderMapping(
                "app.purepaper.local",
                wwwroot,
                CoreWebView2HostResourceAccessKind.Allow);

            core.SetVirtualHostNameToFolderMapping(
                "thumbs.purepaper.local",
                _controller.Library.ThumbnailsDir,
                CoreWebView2HostResourceAccessKind.Allow);

            if (!string.IsNullOrWhiteSpace(_workshopPath) && Directory.Exists(_workshopPath))
            {
                core.SetVirtualHostNameToFolderMapping(
                    "workshop-preview.purepaper.local",
                    _workshopPath,
                    CoreWebView2HostResourceAccessKind.Allow);
            }

            core.WebMessageReceived += Core_WebMessageReceived;
            core.NavigationCompleted += (_, _) => _webViewReady = true;
            core.Navigate("https://app.purepaper.local/index.html");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"控制台界面初始化失败（请确认已安装 WebView2 运行时）：\n{ex.Message}",
                "哈基米壁纸",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void Controller_StateChanged()
    {
        if (!_webViewReady) return;
        Dispatcher.BeginInvoke(() =>
        {
            PushEvent("stateChanged", _controller.BuildSnapshotDto(_workshopPath));
        });
    }

    private async void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string reqId = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            reqId = root.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? string.Empty) : string.Empty;
            string type = root.GetProperty("type").GetString() ?? string.Empty;
            JsonElement payload = root.TryGetProperty("payload", out var pEl) ? pEl : default;

            object? result = type switch
            {
                "init" => _controller.BuildSnapshotDto(_workshopPath),
                "applyWallpaper" => await HandleApplyWallpaperAsync(payload),
                "stopWallpaper" => await HandleStopWallpaperAsync(),
                "togglePause" => await HandleTogglePauseAsync(),
                "nextWallpaper" => await HandleNextWallpaperAsync(),
                "prevWallpaper" => await HandlePrevWallpaperAsync(),
                "updatePlayback" => await HandleUpdatePlaybackAsync(payload),
                "updateSettings" => HandleUpdateSettings(payload),
                "pickFiles" => await HandlePickFilesAsync(),
                "dropFiles" => await HandleDropFilesAsync(e.AdditionalObjects),
                "deleteWallpaper" => await HandleDeleteWallpaperAsync(payload),
                "toggleFavorite" => HandleToggleFavorite(payload),
                "openFolder" => HandleOpenFolder(payload),
                "requestThumbnailSource" => HandleRequestThumbnailSource(payload),
                "saveThumbnail" => HandleSaveThumbnail(payload),
                "pickWorkshopFolder" => HandlePickWorkshopFolder(),
                "scanWorkshop" => await HandleScanWorkshopAsync(payload),
                "migrateWorkshop" => await HandleMigrateWorkshopAsync(payload),
                "pickLibraryFolder" => HandlePickLibraryFolder(),
                "runSecuritySelfTest" => HandleSecuritySelfTest(payload),
                _ => throw new InvalidOperationException($"未知操作类型：{type}")
            };

            SendReply(reqId, result, null);
        }
        catch (Exception ex)
        {
            SendReply(reqId, null, ex.Message);
        }
    }

    private async Task<object> HandleApplyWallpaperAsync(JsonElement payload)
    {
        string id = payload.GetProperty("wallpaperId").GetString() ?? string.Empty;
        var (ok, message) = await _controller.ApplyWallpaperAsync(id);
        if (!ok) throw new InvalidOperationException(message);
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private async Task<object> HandleStopWallpaperAsync()
    {
        await _controller.StopWallpaperAsync();
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private async Task<object> HandleTogglePauseAsync()
    {
        await _controller.ToggleManualPauseAsync();
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private async Task<object> HandleNextWallpaperAsync()
    {
        await _controller.NextWallpaperAsync();
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private async Task<object> HandlePrevWallpaperAsync()
    {
        await _controller.PrevWallpaperAsync();
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private async Task<object> HandleUpdatePlaybackAsync(JsonElement payload)
    {
        bool? muted = payload.TryGetProperty("muted", out var mEl) ? mEl.GetBoolean() : null;
        double? volume = payload.TryGetProperty("volume", out var vEl) ? vEl.GetDouble() : null;
        double? rate = payload.TryGetProperty("playbackRate", out var rEl) ? rEl.GetDouble() : null;
        ScaleMode? scale = null;
        if (payload.TryGetProperty("scaleMode", out var sEl) && Enum.TryParse<ScaleMode>(sEl.GetString(), true, out var parsedScale))
        {
            scale = parsedScale;
        }

        await _controller.UpdatePlaybackAsync(muted, volume, rate, scale);
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private object HandleUpdateSettings(JsonElement payload)
    {
        PauseRule? pauseRule = null;
        if (payload.TryGetProperty("pauseRule", out var prEl) && Enum.TryParse<PauseRule>(prEl.GetString(), true, out var parsedRule))
        {
            pauseRule = parsedRule;
        }

        bool? autoStart = payload.TryGetProperty("autoStart", out var asEl) ? asEl.GetBoolean() : null;
        bool? minimize = payload.TryGetProperty("minimizeToTrayOnClose", out var minEl) ? minEl.GetBoolean() : null;
        string? monitor = payload.TryGetProperty("targetMonitorDeviceName", out var monEl) ? (monEl.GetString() ?? string.Empty) : null;
        string? theme = payload.TryGetProperty("theme", out var thEl) ? thEl.GetString() : null;

        _controller.UpdateSettings(pauseRule, autoStart, minimize, monitor, theme);
        if (!string.IsNullOrWhiteSpace(theme))
        {
            ApplyTitleBarTheme(_controller.Library.Settings.Theme);
        }
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private async Task<object> HandlePickFilesAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要导入的纯媒体壁纸文件（选 EXE 可实测防毒拦截）",
            Multiselect = true,
            Filter = "纯媒体壁纸 (*.mp4;*.webm;*.mkv;*.mov;*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp)|*.mp4;*.webm;*.mkv;*.mov;*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|所有文件 (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return MergeSnapshot(new { importedCount = 0, duplicateCount = 0, blockedMessages = Array.Empty<string>() });
        }

        return await ImportPathsBatchAsync(dialog.FileNames);
    }

    private async Task<object> HandleDropFilesAsync(IReadOnlyList<object>? additionalObjects)
    {
        var paths = new List<string>();
        if (additionalObjects != null)
        {
            foreach (object obj in additionalObjects)
            {
                if (obj is CoreWebView2File file && !string.IsNullOrWhiteSpace(file.Path))
                {
                    paths.Add(file.Path);
                }
            }
        }
        return await ImportPathsBatchAsync(paths);
    }

    private async Task<object> ImportPathsBatchAsync(IEnumerable<string> paths)
    {
        var fileList = paths.ToList();
        int imported = 0;
        int duplicates = 0;
        var blocked = new List<string>();

        await Task.Run(() =>
        {
            foreach (string p in fileList)
            {
                var res = _controller.Library.ImportFile(p, StorageMode.Copied);
                if (res.Success)
                {
                    if (res.IsDuplicate) duplicates++;
                    else imported++;
                }
                else
                {
                    blocked.Add($"{Path.GetFileName(p)}：{res.Message}");
                }
            }
        });

        _controller.NotifyStateChanged();
        return MergeSnapshot(new
        {
            importedCount = imported,
            duplicateCount = duplicates,
            blockedMessages = blocked.ToArray()
        });
    }

    private async Task<object> HandleDeleteWallpaperAsync(JsonElement payload)
    {
        string id = payload.GetProperty("wallpaperId").GetString() ?? string.Empty;
        await _controller.DeleteWallpaperAsync(id);
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private object HandleToggleFavorite(JsonElement payload)
    {
        string id = payload.GetProperty("wallpaperId").GetString() ?? string.Empty;
        _controller.Library.ToggleFavorite(id);
        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private object HandleOpenFolder(JsonElement payload)
    {
        string id = payload.GetProperty("wallpaperId").GetString() ?? string.Empty;
        var item = _controller.Library.GetById(id);
        if (item != null && File.Exists(item.FilePath))
        {
            Process.Start("explorer.exe", $"/select,\"{item.FilePath}\"");
        }
        return new { ok = true };
    }

    private object HandleRequestThumbnailSource(JsonElement payload)
    {
        string id = payload.GetProperty("wallpaperId").GetString() ?? string.Empty;
        var item = _controller.Library.GetById(id);
        if (item == null || _previewHttpServer == null || !File.Exists(item.FilePath))
        {
            return new { url = (string?)null };
        }

        string ext = string.IsNullOrWhiteSpace(item.Extension) ? Path.GetExtension(item.FilePath) : item.Extension;
        return new { url = _previewHttpServer.BuildMediaUrl(item.Id, ext) };
    }

    private object HandleSaveThumbnail(JsonElement payload)
    {
        string id = payload.GetProperty("wallpaperId").GetString() ?? string.Empty;
        string dataUrl = payload.GetProperty("dataUrl").GetString() ?? string.Empty;
        string? savedPath = _controller.Library.SaveThumbnailBase64(id, dataUrl);
        return new
        {
            thumbnailFileName = string.IsNullOrWhiteSpace(savedPath) ? null : Path.GetFileName(savedPath)
        };
    }

    private object HandlePickWorkshopFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "请选择小红车创意工坊目录（通常位于 Steam\\steamapps\\workshop\\content\\431960）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };

        if (!string.IsNullOrWhiteSpace(_workshopPath) && Directory.Exists(_workshopPath))
        {
            dlg.InitialDirectory = _workshopPath;
        }

        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath) && Directory.Exists(dlg.SelectedPath))
        {
            _workshopPath = dlg.SelectedPath;
            UiWebView.CoreWebView2?.SetVirtualHostNameToFolderMapping(
                "workshop-preview.purepaper.local",
                _workshopPath,
                CoreWebView2HostResourceAccessKind.Allow);
        }

        return new { workshopPath = _workshopPath };
    }

    private async Task<object> HandleScanWorkshopAsync(JsonElement payload)
    {
        string? reqPath = payload.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
        string targetPath = !string.IsNullOrWhiteSpace(reqPath) ? reqPath : (_workshopPath ?? string.Empty);

        if (string.IsNullOrWhiteSpace(targetPath) || !Directory.Exists(targetPath))
        {
            throw new InvalidOperationException("请先指定有效的小红车 431960 创意工坊目录");
        }

        _workshopPath = targetPath;
        UiWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "workshop-preview.purepaper.local",
            _workshopPath,
            CoreWebView2HostResourceAccessKind.Allow);

        var importedIds = _controller.Library.GetImportedWorkshopIds();
        var scan = await Task.Run(() => SteamWorkshopScanner.ScanDirectory(targetPath, importedIds));

        return new
        {
            workshopPath = scan.WorkshopPath,
            totalFolders = scan.TotalFolders,
            safeItems = scan.SafeItems.Select(x => new
            {
                workshopId = x.WorkshopId,
                title = x.Title,
                mainMediaPath = x.MainMediaPath,
                previewImagePath = x.PreviewImagePath,
                previewRelativeUrl = ToWorkshopRelativeUrl(scan.WorkshopPath, x.PreviewImagePath),
                mediaKind = x.MediaKind == MediaKind.Video ? "video" : "image",
                fileSizeBytes = x.FileSizeBytes,
                extension = x.Extension,
                alreadyImported = x.AlreadyImported,
                reason = x.Reason
            }).ToArray(),
            threatItems = scan.ThreatItems.Select(t => new
            {
                workshopId = t.WorkshopId,
                title = t.Title,
                filePath = t.FilePath,
                threatReason = t.ThreatReason
            }).ToArray(),
            skippedItems = scan.SkippedItems.Select(s => new
            {
                workshopId = s.WorkshopId,
                title = s.Title,
                declaredType = s.DeclaredType,
                reason = s.Reason
            }).ToArray()
        };
    }

    private async Task<object> HandleMigrateWorkshopAsync(JsonElement payload)
    {
        string modeStr = payload.TryGetProperty("storageMode", out var mEl) ? (mEl.GetString() ?? "copied") : "copied";
        StorageMode mode = modeStr.Equals("referenced", StringComparison.OrdinalIgnoreCase)
            ? StorageMode.Referenced
            : StorageMode.Copied;

        var candidates = new List<(string WorkshopId, string Title, string MainPath, string? PreviewPath)>();
        foreach (var el in payload.GetProperty("items").EnumerateArray())
        {
            candidates.Add((
                el.GetProperty("workshopId").GetString() ?? string.Empty,
                el.GetProperty("title").GetString() ?? string.Empty,
                el.GetProperty("mainMediaPath").GetString() ?? string.Empty,
                el.TryGetProperty("previewImagePath", out var prevEl) ? prevEl.GetString() : null
            ));
        }

        int imported = 0;
        int duplicates = 0;
        var blocked = new List<string>();
        int total = candidates.Count;

        await Task.Run(() =>
        {
            for (int i = 0; i < total; i++)
            {
                var c = candidates[i];
                var res = _controller.Library.ImportFile(
                    c.MainPath,
                    mode,
                    customTitle: c.Title,
                    sourceWorkshopId: c.WorkshopId,
                    previewImagePath: c.PreviewPath);

                if (res.Success)
                {
                    if (res.IsDuplicate) duplicates++;
                    else imported++;
                }
                else
                {
                    blocked.Add($"{c.Title}：{res.Message}");
                }

                int current = i + 1;
                Dispatcher.BeginInvoke(() =>
                {
                    PushEvent("migrateProgress", new
                    {
                        current,
                        total,
                        title = c.Title,
                        ok = res.Success,
                        message = res.Message
                    });
                });
            }
        });

        _controller.NotifyStateChanged();
        return MergeSnapshot(new
        {
            importedCount = imported,
            duplicateCount = duplicates,
            blockedMessages = blocked.ToArray()
        });
    }

    private object HandlePickLibraryFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择哈基米壁纸脱管壁纸本地存储目录",
            UseDescriptionForTitle = true,
            InitialDirectory = _controller.Library.Settings.LibraryPath
        };

        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _controller.Library.UpdateLibraryPath(dlg.SelectedPath);
            _controller.NotifyStateChanged();
        }

        return _controller.BuildSnapshotDto(_workshopPath);
    }

    private object HandleSecuritySelfTest(JsonElement payload)
    {
        string mode = payload.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "simulatedMz") : "simulatedMz";

        if (mode == "pickFile")
        {
            var dlg = new OpenFileDialog
            {
                Title = "挑选任意 .exe / .bat 或改名文件进行三层防毒拦截实测",
                Multiselect = false,
                Filter = "所有文件 (*.*)|*.*"
            };

            if (dlg.ShowDialog(this) != true)
            {
                return new { cancelled = true };
            }

            var check = MediaSecurityValidator.ValidateMediaFile(dlg.FileName);
            if (!check.IsValid)
            {
                _controller.Library.Settings.BlockedThreatCount++;
                _controller.Library.SaveSettings();
                _controller.NotifyStateChanged();
            }

            var dto = _controller.BuildSnapshotDto(_workshopPath);
            return MergeWith(dto, new { cancelled = false, isValid = check.IsValid, reason = check.Reason });
        }

        // 在临时目录生成零害 MZ 可执行文件头假冒的 .mp4 演示样本并即测即删
        string tempSample = Path.Combine(Path.GetTempPath(), $"4K60FPS_模拟病毒样本_{Guid.NewGuid():N}.mp4");
        try
        {
            byte[] fakeMz = new byte[128];
            fakeMz[0] = 0x4D; // 'M'
            fakeMz[1] = 0x5A; // 'Z'
            File.WriteAllBytes(tempSample, fakeMz);

            var res = _controller.Library.ImportFile(tempSample, StorageMode.Copied);
            var dto = _controller.BuildSnapshotDto(_workshopPath);
            return MergeWith(dto, new
            {
                cancelled = false,
                isValid = res.Success,
                reason = $"测试文件「4K60FPS_模拟病毒样本.mp4」-> {res.Message}"
            });
        }
        finally
        {
            try { if (File.Exists(tempSample)) File.Delete(tempSample); } catch { }
        }
    }

    private object MergeSnapshot(object extra) => MergeWith(_controller.BuildSnapshotDto(_workshopPath), extra);

    private static Dictionary<string, object?> MergeWith(object snapshot, object extra)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var prop in snapshot.GetType().GetProperties())
        {
            dict[prop.Name] = prop.GetValue(snapshot);
        }
        foreach (var prop in extra.GetType().GetProperties())
        {
            dict[prop.Name] = prop.GetValue(extra);
        }
        return dict;
    }

    private static string? ToWorkshopRelativeUrl(string workshopRoot, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            string rel = Path.GetRelativePath(workshopRoot, filePath).Replace('\\', '/');
            var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return string.Join('/', parts.Select(Uri.EscapeDataString));
        }
        catch
        {
            return null;
        }
    }

    private void SendReply(string replyTo, object? data, string? error)
    {
        if (!_webViewReady && UiWebView.CoreWebView2 == null) return;
        string json = JsonSerializer.Serialize(new { replyTo, data, error }, JsonOptions);
        UiWebView.CoreWebView2?.PostWebMessageAsJson(json);
    }

    private void PushEvent(string eventName, object data)
    {
        if (!_webViewReady || UiWebView.CoreWebView2 == null) return;
        string json = JsonSerializer.Serialize(new { @event = eventName, data }, JsonOptions);
        UiWebView.CoreWebView2.PostWebMessageAsJson(json);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _controller.StateChanged -= Controller_StateChanged;

        try { _previewHttpServer?.Dispose(); } catch { }
        _previewHttpServer = null;

        try
        {
            UiWebView.Dispose();
        }
        catch
        {
            // 忽略窗口关闭释放异常
        }

        if (!_isShuttingDown() && !_controller.Library.Settings.MinimizeToTrayOnClose)
        {
            System.Windows.Application.Current.Shutdown();
        }
    }
}
