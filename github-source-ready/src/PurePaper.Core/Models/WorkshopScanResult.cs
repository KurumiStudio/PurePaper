namespace PurePaper.Core.Models;

/// <summary>
/// 小红车（Wallpaper Engine）中经三层安全校验通过的可迁移纯媒体壁纸。
/// </summary>
public sealed class WorkshopCandidateItem
{
    public string WorkshopId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string MainMediaPath { get; set; } = string.Empty;
    public string? PreviewImagePath { get; set; }
    public MediaKind MediaKind { get; set; }
    public long FileSizeBytes { get; set; }
    public string Extension { get; set; } = string.Empty;
    public bool AlreadyImported { get; set; }
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// 小红车扫描过程中拦截到的高危/可执行/伪装文件。
/// </summary>
public sealed class WorkshopThreatItem
{
    public string WorkshopId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string ThreatReason { get; set; } = string.Empty;
}

/// <summary>
/// 因属于私有场景引擎或网页脚本等非纯媒体形式而跳过的条目。
/// </summary>
public sealed class WorkshopSkippedItem
{
    public string WorkshopId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string DeclaredType { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// 小红车创意工坊只读体检结果汇总。
/// </summary>
public sealed class WorkshopScanResult
{
    public string WorkshopPath { get; set; } = string.Empty;
    public int TotalFolders { get; set; }
    public List<WorkshopCandidateItem> SafeItems { get; set; } = new();
    public List<WorkshopThreatItem> ThreatItems { get; set; } = new();
    public List<WorkshopSkippedItem> SkippedItems { get; set; } = new();
}
