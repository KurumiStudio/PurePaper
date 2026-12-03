namespace PurePaper.Core.Models;

/// <summary>
/// 性能守护：全屏或最大化窗口自动暂停策略。
/// </summary>
public enum PauseRule
{
    FullscreenOnly = 0,
    MaximizedOrFullscreen = 1,
    Never = 2
}

/// <summary>
/// 壁纸画面填充模式。
/// </summary>
public enum ScaleMode
{
    Cover = 0,
    Contain = 1,
    Fill = 2
}

/// <summary>
/// 净壁全局配置。
/// </summary>
public sealed class AppSettings
{
    public string LibraryPath { get; set; } = string.Empty;
    public PauseRule PauseRule { get; set; } = PauseRule.FullscreenOnly;
    public double Volume { get; set; } = 0.3;
    public bool Muted { get; set; } = true;
    public double PlaybackRate { get; set; } = 1.0;
    public ScaleMode ScaleMode { get; set; } = ScaleMode.Cover;
    public bool AutoStart { get; set; } = false;
    public string? ActiveWallpaperId { get; set; }
    public int BlockedThreatCount { get; set; } = 0;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public string TargetMonitorDeviceName { get; set; } = string.Empty;
    public string Theme { get; set; } = "rainbowStarCat";
}
