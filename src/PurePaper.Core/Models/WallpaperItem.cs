namespace PurePaper.Core.Models;

/// <summary>
/// 支持的纯媒体壁纸类型（物理拒绝一切可执行程序与脚本引擎）。
/// </summary>
public enum MediaKind
{
    Video = 0,
    Image = 1
}

/// <summary>
/// 壁纸存储策略。
/// </summary>
public enum StorageMode
{
    /// <summary>
    /// 安全复制脱管到 PurePaper 本地库，彻底脱离 Steam 自动更新。
    /// </summary>
    Copied = 0,

    /// <summary>
    /// 原地引用，节省磁盘空间。
    /// </summary>
    Referenced = 1
}

/// <summary>
/// 壁纸库条目信息。
/// </summary>
public sealed class WallpaperItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public MediaKind MediaKind { get; set; } = MediaKind.Video;
    public StorageMode StorageMode { get; set; } = StorageMode.Copied;
    public string? ThumbnailPath { get; set; }
    public long FileSizeBytes { get; set; }
    public string Extension { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? SourceWorkshopId { get; set; }
    public string? OriginalSourcePath { get; set; }
    public bool IsFavorite { get; set; }
}
