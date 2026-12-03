using System.IO;
using System.Windows.Forms;
using PurePaper.Core.Models;
using PurePaper.Core.Services;
using PurePaper.Native;
using PurePaper.Windows;
using WpfApp = System.Windows.Application;

namespace PurePaper.Services;

/// <summary>
/// 全局壁纸播放与状态协调中心（串联壁纸库、桌面底层渲染窗口、性能守护与托盘）。
/// </summary>
public sealed class WallpaperController : IDisposable
{
    public WallpaperLibraryService Library { get; }
    public PerformanceMonitor PerfMonitor { get; }

    private WallpaperHostForm? _hostForm;
    private bool _manualPaused;
    private bool _perfPaused;
    private string _perfPauseReason = string.Empty;
    private string _lastPlaybackError = string.Empty;
    private bool _disposed;

    public bool IsPlaying => !string.IsNullOrEmpty(Library.Settings.ActiveWallpaperId) && !_manualPaused;
    public bool IsManualPaused => _manualPaused;
    public bool IsPausedByPerf => _perfPaused;
    public string PerfPauseReason => _perfPauseReason;

    public event Action? StateChanged;

    public WallpaperController()
    {
        Library = new WallpaperLibraryService();
        Library.Load();

        PerfMonitor = new PerformanceMonitor();
        PerfMonitor.UpdateConfig(Library.Settings.PauseRule, Library.Settings.TargetMonitorDeviceName);
        PerfMonitor.AutoPauseStateChanged += OnPerfAutoPauseChanged;
        PerfMonitor.SessionUnlocked += OnSessionUnlocked;
    }

    public async Task RestoreLastWallpaperIfConfiguredAsync()
    {
        string? activeId = Library.Settings.ActiveWallpaperId;
        if (string.IsNullOrWhiteSpace(activeId)) return;

        var item = Library.GetById(activeId);
        if (item == null || !File.Exists(item.FilePath))
        {
            Library.Settings.ActiveWallpaperId = null;
            Library.SaveSettings();
            return;
        }

        await ApplyWallpaperAsync(item.Id);
    }

    public async Task<(bool Ok, string Message)> ApplyWallpaperAsync(string wallpaperId)
    {
        var item = Library.GetById(wallpaperId);
        if (item == null)
        {
            return (false, "未找到该壁纸条目");
        }

        var check = MediaSecurityValidator.ValidateMediaFile(item.FilePath);
        if (!check.IsValid)
        {
            Library.Settings.BlockedThreatCount++;
            Library.SaveSettings();
            NotifyStateChanged();
            return (false, $"安全校验拦截：{check.Reason}");
        }

        _manualPaused = false;
        _lastPlaybackError = string.Empty;
        Library.Settings.ActiveWallpaperId = item.Id;
        Library.SaveSettings();

        var host = EnsureHostForm();
        bool ok = await host.PlayMediaAsync(item, Library.Settings, EffectivePaused);
        NotifyStateChanged();
        return ok
            ? (true, $"已应用壁纸：{item.Title}")
            : (false, "桌面壁纸加载失败，请检查文件是否完整");
    }

    public async Task StopWallpaperAsync()
    {
        _manualPaused = false;
        _lastPlaybackError = string.Empty;
        Library.Settings.ActiveWallpaperId = null;
        Library.SaveSettings();

        if (_hostForm != null)
        {
            try
            {
                _hostForm.PlaybackError -= OnHostPlaybackError;
                await _hostForm.ClearAsync();
                _hostForm.Close();
                _hostForm.Dispose();
            }
            catch
            {
                // 忽略窗体关闭期间异常
            }
            _hostForm = null;
        }

        DesktopEmbedder.RestoreSystemWallpaper();
        NotifyStateChanged();
    }

    public async Task ToggleManualPauseAsync()
    {
        if (string.IsNullOrEmpty(Library.Settings.ActiveWallpaperId))
        {
            if (Library.Items.Count > 0)
            {
                await ApplyWallpaperAsync(Library.Items[0].Id);
            }
            return;
        }

        _manualPaused = !_manualPaused;
        if (_hostForm != null)
        {
            await _hostForm.SetPausedAsync(EffectivePaused);
        }
        NotifyStateChanged();
    }

    public async Task NextWallpaperAsync()
    {
        var next = Library.GetNextWallpaper(Library.Settings.ActiveWallpaperId);
        if (next != null)
        {
            await ApplyWallpaperAsync(next.Id);
        }
    }

    public async Task PrevWallpaperAsync()
    {
        var prev = Library.GetPreviousWallpaper(Library.Settings.ActiveWallpaperId);
        if (prev != null)
        {
            await ApplyWallpaperAsync(prev.Id);
        }
    }

    public async Task UpdatePlaybackAsync(bool? muted, double? volume, double? playbackRate, ScaleMode? scaleMode)
    {
        if (muted.HasValue) Library.Settings.Muted = muted.Value;
        if (volume.HasValue) Library.Settings.Volume = Math.Clamp(volume.Value, 0.0, 1.0);
        if (playbackRate.HasValue) Library.Settings.PlaybackRate = Math.Clamp(playbackRate.Value, 0.25, 2.0);
        if (scaleMode.HasValue) Library.Settings.ScaleMode = scaleMode.Value;

        Library.SaveSettings();

        if (_hostForm != null)
        {
            if (muted.HasValue || volume.HasValue)
            {
                await _hostForm.UpdateAudioAsync(Library.Settings.Muted, Library.Settings.Volume);
            }
            if (playbackRate.HasValue)
            {
                await _hostForm.UpdatePlaybackRateAsync(Library.Settings.PlaybackRate);
            }
            if (scaleMode.HasValue)
            {
                await _hostForm.UpdateScaleModeAsync(Library.Settings.ScaleMode);
            }
        }

        NotifyStateChanged();
    }

    public void UpdateSettings(PauseRule? pauseRule, bool? autoStart, bool? minimizeToTray, string? targetMonitorDeviceName, string? theme = null)
    {
        if (pauseRule.HasValue) Library.Settings.PauseRule = pauseRule.Value;
        if (minimizeToTray.HasValue) Library.Settings.MinimizeToTrayOnClose = minimizeToTray.Value;
        if (targetMonitorDeviceName != null)
        {
            Library.Settings.TargetMonitorDeviceName = targetMonitorDeviceName;
            _hostForm?.UpdateTargetMonitor(targetMonitorDeviceName);
        }

        if (!string.IsNullOrWhiteSpace(theme))
        {
            Library.Settings.Theme = string.Equals(theme, "emeraldObsidian", StringComparison.OrdinalIgnoreCase)
                ? "emeraldObsidian"
                : "rainbowStarCat";
        }

        if (autoStart.HasValue)
        {
            Library.Settings.AutoStart = autoStart.Value;
            AutoStartHelper.SetAutoStart(autoStart.Value);
        }

        Library.SaveSettings();
        PerfMonitor.UpdateConfig(Library.Settings.PauseRule, Library.Settings.TargetMonitorDeviceName);
        NotifyStateChanged();
    }

    public async Task DeleteWallpaperAsync(string id)
    {
        bool wasActive = string.Equals(Library.Settings.ActiveWallpaperId, id, StringComparison.Ordinal);
        Library.DeleteWallpaper(id, deleteCopiedFile: true);
        if (wasActive)
        {
            await StopWallpaperAsync();
        }
        else
        {
            NotifyStateChanged();
        }
    }

    public object BuildSnapshotDto(string? detectedWorkshopPath = null)
    {
        var activeItem = Library.GetById(Library.Settings.ActiveWallpaperId);
        var monitors = Screen.AllScreens.Select((s, idx) => new
        {
            deviceName = s.DeviceName,
            friendlyName = $"显示器 {idx + 1}",
            isPrimary = s.Primary,
            width = s.Bounds.Width,
            height = s.Bounds.Height
        }).ToArray();

        return new
        {
            settings = new
            {
                libraryPath = Library.Settings.LibraryPath,
                pauseRule = ToCamel(Library.Settings.PauseRule.ToString()),
                volume = Library.Settings.Volume,
                muted = Library.Settings.Muted,
                playbackRate = Library.Settings.PlaybackRate,
                scaleMode = ToCamel(Library.Settings.ScaleMode.ToString()),
                autoStart = Library.Settings.AutoStart,
                activeWallpaperId = Library.Settings.ActiveWallpaperId,
                blockedThreatCount = Library.Settings.BlockedThreatCount,
                minimizeToTrayOnClose = Library.Settings.MinimizeToTrayOnClose,
                targetMonitorDeviceName = Library.Settings.TargetMonitorDeviceName,
                theme = string.Equals(Library.Settings.Theme, "emeraldObsidian", StringComparison.OrdinalIgnoreCase)
                    ? "emeraldObsidian"
                    : "rainbowStarCat"
            },
            items = Library.Items.Select(ToItemDto).ToArray(),
            activeItem = activeItem != null ? ToItemDto(activeItem) : null,
            isPlaying = IsPlaying,
            isPausedByPerf = IsPausedByPerf,
            pauseReason = _perfPauseReason,
            lastPlaybackError = _lastPlaybackError,
            monitors,
            workshopPath = detectedWorkshopPath,
            isWallpaperEngineRunning = DesktopEmbedder.IsWallpaperEngineRunning()
        };
    }

    public static object ToItemDto(WallpaperItem x) => new
    {
        id = x.Id,
        title = x.Title,
        mediaKind = x.MediaKind == MediaKind.Video ? "video" : "image",
        storageMode = x.StorageMode == StorageMode.Copied ? "copied" : "referenced",
        thumbnailFileName = string.IsNullOrWhiteSpace(x.ThumbnailPath) ? null : Path.GetFileName(x.ThumbnailPath),
        fileSizeBytes = x.FileSizeBytes,
        extension = x.Extension,
        addedAt = x.AddedAt,
        sourceWorkshopId = x.SourceWorkshopId,
        isFavorite = x.IsFavorite
    };

    private bool EffectivePaused => _manualPaused || _perfPaused;

    private WallpaperHostForm EnsureHostForm()
    {
        if (_hostForm != null && !_hostForm.IsDisposed) return _hostForm;
        _hostForm = new WallpaperHostForm();
        _hostForm.PlaybackError += OnHostPlaybackError;
        _hostForm.UpdateTargetMonitor(Library.Settings.TargetMonitorDeviceName);
        _hostForm.Show();
        return _hostForm;
    }

    private void OnHostPlaybackError(string message)
    {
        _lastPlaybackError = message;
        WpfApp.Current?.Dispatcher.BeginInvoke(NotifyStateChanged);
    }

    private void OnPerfAutoPauseChanged(bool shouldPause, string reason)
    {
        _perfPaused = shouldPause;
        _perfPauseReason = reason;

        WpfApp.Current?.Dispatcher.BeginInvoke(async () =>
        {
            if (_hostForm != null)
            {
                await _hostForm.SetPausedAsync(EffectivePaused);
            }
            NotifyStateChanged();
        });
    }

    private void OnSessionUnlocked()
    {
        WpfApp.Current?.Dispatcher.BeginInvoke(() =>
        {
            _hostForm?.AttachNow();
        });
    }

    public void NotifyStateChanged()
    {
        StateChanged?.Invoke();
    }

    private static string ToCamel(string s)
        => string.IsNullOrEmpty(s) ? s : char.ToLowerInvariant(s[0]) + s[1..];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        PerfMonitor.AutoPauseStateChanged -= OnPerfAutoPauseChanged;
        PerfMonitor.SessionUnlocked -= OnSessionUnlocked;
        PerfMonitor.Dispose();

        bool hadActive = _hostForm != null;
        if (_hostForm != null)
        {
            try
            {
                _hostForm.PlaybackError -= OnHostPlaybackError;
                _hostForm.Close();
                _hostForm.Dispose();
            }
            catch
            {
                // 忽略退出释放异常
            }
            _hostForm = null;
        }

        if (hadActive)
        {
            DesktopEmbedder.RestoreSystemWallpaper();
        }
    }
}
