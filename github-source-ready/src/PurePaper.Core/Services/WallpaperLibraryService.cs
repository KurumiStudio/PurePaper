using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PurePaper.Core.Models;

namespace PurePaper.Core.Services;

/// <summary>
/// 单个壁纸导入结果。
/// </summary>
public sealed record ImportResult(
    bool Success,
    WallpaperItem? Item,
    bool IsThreatBlocked,
    bool IsDuplicate,
    string Message);

/// <summary>
/// 壁纸库、缩略图与用户配置的本地持久化管理器。
/// 全部采用无 BOM UTF-8 与原子临时文件替换写入，防止意外断电损坏配置。
/// </summary>
public sealed class WallpaperLibraryService
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly object _syncLock = new();

    public string AppDataDir { get; }
    public string ThumbnailsDir { get; }
    public string SettingsFilePath { get; }
    public string LibraryFilePath { get; }

    public AppSettings Settings { get; private set; } = new();
    public List<WallpaperItem> Items { get; private set; } = new();

    public WallpaperLibraryService(string? customAppDataDir = null)
    {
        AppDataDir = string.IsNullOrWhiteSpace(customAppDataDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PurePaper")
            : Path.GetFullPath(customAppDataDir);

        ThumbnailsDir = Path.Combine(AppDataDir, "Thumbnails");
        SettingsFilePath = Path.Combine(AppDataDir, "settings.json");
        LibraryFilePath = Path.Combine(AppDataDir, "library.json");

        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(ThumbnailsDir);
    }

    /// <summary>
    /// 加载本地配置与壁纸库清单。
    /// </summary>
    public void Load()
    {
        lock (_syncLock)
        {
            if (File.Exists(SettingsFilePath))
            {
                try
                {
                    string json = File.ReadAllText(SettingsFilePath, Utf8NoBom);
                    Settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                }
                catch
                {
                    Settings = new AppSettings();
                }
            }

            if (string.IsNullOrWhiteSpace(Settings.LibraryPath))
            {
                Settings.LibraryPath = Path.Combine(AppDataDir, "Library");
            }

            Directory.CreateDirectory(Settings.LibraryPath);

            if (File.Exists(LibraryFilePath))
            {
                try
                {
                    string json = File.ReadAllText(LibraryFilePath, Utf8NoBom);
                    Items = JsonSerializer.Deserialize<List<WallpaperItem>>(json, JsonOptions) ?? new List<WallpaperItem>();
                }
                catch
                {
                    Items = new List<WallpaperItem>();
                }
            }

            // 过滤掉已彻底缺失的无效条目路径（保留标记或自动清理无对应文件的记录前先稳妥保留，仅确保集合非空）
            Items = Items
                .Where(i => !string.IsNullOrWhiteSpace(i.Id) && !string.IsNullOrWhiteSpace(i.FilePath))
                .ToList();
        }
    }

    public void SaveSettings()
    {
        lock (_syncLock)
        {
            WriteJsonAtomic(SettingsFilePath, Settings);
        }
    }

    public void SaveLibrary()
    {
        lock (_syncLock)
        {
            WriteJsonAtomic(LibraryFilePath, Items);
        }
    }

    /// <summary>
    /// 经过三层安全校验后导入本地或小红车壁纸。
    /// </summary>
    public ImportResult ImportFile(
        string sourcePath,
        StorageMode mode,
        string? customTitle = null,
        string? sourceWorkshopId = null,
        string? previewImagePath = null)
    {
        var validation = MediaSecurityValidator.ValidateMediaFile(sourcePath);
        if (!validation.IsValid || validation.Kind == null)
        {
            lock (_syncLock)
            {
                Settings.BlockedThreatCount++;
                WriteJsonAtomic(SettingsFilePath, Settings);
            }

            return new ImportResult(
                Success: false,
                Item: null,
                IsThreatBlocked: true,
                IsDuplicate: false,
                Message: validation.Reason);
        }

        string fullSourcePath = Path.GetFullPath(sourcePath);
        FileInfo fi = new(fullSourcePath);
        string ext = fi.Extension.ToLowerInvariant();
        string title = !string.IsNullOrWhiteSpace(customTitle)
            ? customTitle.Trim()
            : Path.GetFileNameWithoutExtension(fi.Name);

        lock (_syncLock)
        {
            // 按 WorkshopId 或原始路径去重
            WallpaperItem? existing = null;
            if (!string.IsNullOrWhiteSpace(sourceWorkshopId))
            {
                existing = Items.FirstOrDefault(x =>
                    string.Equals(x.SourceWorkshopId, sourceWorkshopId, StringComparison.OrdinalIgnoreCase));
            }
            existing ??= Items.FirstOrDefault(x =>
                string.Equals(x.OriginalSourcePath, fullSourcePath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.FilePath, fullSourcePath, StringComparison.OrdinalIgnoreCase));

            if (existing != null && File.Exists(existing.FilePath))
            {
                return new ImportResult(true, existing, false, true, $"「{existing.Title}」已在壁纸库中");
            }

            string id = Guid.NewGuid().ToString("N");
            string finalFilePath = fullSourcePath;

            if (mode == StorageMode.Copied)
            {
                Directory.CreateDirectory(Settings.LibraryPath);
                finalFilePath = Path.Combine(Settings.LibraryPath, $"{id}{ext}");
                File.Copy(fullSourcePath, finalFilePath, overwrite: true);
            }

            string? savedThumbPath = TryCopyPreviewThumbnail(id, previewImagePath, fullSourcePath, validation.Kind.Value, ext);

            var item = new WallpaperItem
            {
                Id = id,
                Title = title,
                FilePath = finalFilePath,
                MediaKind = validation.Kind.Value,
                StorageMode = mode,
                ThumbnailPath = savedThumbPath,
                FileSizeBytes = fi.Length,
                Extension = ext,
                AddedAt = DateTimeOffset.UtcNow,
                SourceWorkshopId = string.IsNullOrWhiteSpace(sourceWorkshopId) ? null : sourceWorkshopId.Trim(),
                OriginalSourcePath = fullSourcePath,
                IsFavorite = false
            };

            Items.Insert(0, item);
            WriteJsonAtomic(LibraryFilePath, Items);

            return new ImportResult(true, item, false, false, $"成功导入「{item.Title}」");
        }
    }

    /// <summary>
    /// 移除壁纸条目；仅当存储模式为 Copied 时清理副本，绝不误删 Referenced 用户的原始文件。
    /// </summary>
    public bool DeleteWallpaper(string id, bool deleteCopiedFile = true)
    {
        lock (_syncLock)
        {
            var item = Items.FirstOrDefault(x => x.Id == id);
            if (item == null) return false;

            Items.Remove(item);
            if (string.Equals(Settings.ActiveWallpaperId, id, StringComparison.Ordinal))
            {
                Settings.ActiveWallpaperId = null;
                WriteJsonAtomic(SettingsFilePath, Settings);
            }

            if (deleteCopiedFile && item.StorageMode == StorageMode.Copied)
            {
                TryDeleteFileQuietly(item.FilePath);
            }

            if (!string.IsNullOrWhiteSpace(item.ThumbnailPath))
            {
                TryDeleteFileQuietly(item.ThumbnailPath);
            }

            WriteJsonAtomic(LibraryFilePath, Items);
            return true;
        }
    }

    public WallpaperItem? ToggleFavorite(string id)
    {
        lock (_syncLock)
        {
            var item = Items.FirstOrDefault(x => x.Id == id);
            if (item == null) return null;
            item.IsFavorite = !item.IsFavorite;
            WriteJsonAtomic(LibraryFilePath, Items);
            return item;
        }
    }

    public WallpaperItem? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_syncLock)
        {
            return Items.FirstOrDefault(x => x.Id == id);
        }
    }

    public WallpaperItem? GetNextWallpaper(string? currentId)
    {
        lock (_syncLock)
        {
            if (Items.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(currentId)) return Items[0];

            int idx = Items.FindIndex(x => x.Id == currentId);
            if (idx < 0 || idx + 1 >= Items.Count)
            {
                return Items[0];
            }
            return Items[idx + 1];
        }
    }

    public WallpaperItem? GetPreviousWallpaper(string? currentId)
    {
        lock (_syncLock)
        {
            if (Items.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(currentId)) return Items[0];

            int idx = Items.FindIndex(x => x.Id == currentId);
            if (idx <= 0)
            {
                return Items[^1];
            }
            return Items[idx - 1];
        }
    }

    /// <summary>
    /// 更改壁纸脱管存储目录（仅切换后续新复制的文件位置，并确保目录可写）。
    /// </summary>
    public void UpdateLibraryPath(string newPath)
    {
        if (string.IsNullOrWhiteSpace(newPath)) return;
        string fullPath = Path.GetFullPath(newPath);
        Directory.CreateDirectory(fullPath);
        lock (_syncLock)
        {
            Settings.LibraryPath = fullPath;
            WriteJsonAtomic(SettingsFilePath, Settings);
        }
    }

    /// <summary>
    /// 保存前端离屏抽帧生成的 JPEG/PNG 缩略图。
    /// </summary>
    public string? SaveThumbnailBase64(string wallpaperId, string dataUrl)
    {
        if (string.IsNullOrWhiteSpace(wallpaperId) || string.IsNullOrWhiteSpace(dataUrl))
        {
            return null;
        }

        string base64 = dataUrl;
        string ext = ".jpg";
        if (dataUrl.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase))
        {
            base64 = dataUrl["data:image/png;base64,".Length..];
            ext = ".png";
        }
        else if (dataUrl.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase))
        {
            base64 = dataUrl["data:image/jpeg;base64,".Length..];
            ext = ".jpg";
        }
        else if (dataUrl.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase))
        {
            base64 = dataUrl["data:image/webp;base64,".Length..];
            ext = ".webp";
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch
        {
            return null;
        }

        // 限制缩略图最大 1MB
        if (bytes.Length < 12 || bytes.Length > 1024 * 1024)
        {
            return null;
        }

        Directory.CreateDirectory(ThumbnailsDir);
        string destPath = Path.Combine(ThumbnailsDir, $"{wallpaperId}{ext}");
        File.WriteAllBytes(destPath, bytes);

        var check = MediaSecurityValidator.ValidateMediaFile(destPath);
        if (!check.IsValid || check.Kind != MediaKind.Image)
        {
            TryDeleteFileQuietly(destPath);
            return null;
        }

        lock (_syncLock)
        {
            var item = Items.FirstOrDefault(x => x.Id == wallpaperId);
            if (item != null)
            {
                item.ThumbnailPath = destPath;
                WriteJsonAtomic(LibraryFilePath, Items);
            }
        }

        return destPath;
    }

    public IReadOnlySet<string> GetImportedWorkshopIds()
    {
        lock (_syncLock)
        {
            return Items
                .Where(x => !string.IsNullOrWhiteSpace(x.SourceWorkshopId))
                .Select(x => x.SourceWorkshopId!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    private string? TryCopyPreviewThumbnail(
        string id,
        string? previewImagePath,
        string fullSourcePath,
        MediaKind kind,
        string sourceExt)
    {
        // 情况1：传入了合法的预览图（例如小红车自带的 preview.jpg/gif）
        if (!string.IsNullOrWhiteSpace(previewImagePath) && File.Exists(previewImagePath))
        {
            var thumbCheck = MediaSecurityValidator.ValidateMediaFile(previewImagePath);
            if (thumbCheck.IsValid && thumbCheck.Kind == MediaKind.Image)
            {
                string thumbExt = Path.GetExtension(previewImagePath).ToLowerInvariant();
                string destThumb = Path.Combine(ThumbnailsDir, $"{id}{thumbExt}");
                File.Copy(previewImagePath, destThumb, overwrite: true);
                return destThumb;
            }
        }

        // 情况2：导入的本身就是静态图且 <= 25MB，直接留作缩略图供前端展示
        if (kind == MediaKind.Image)
        {
            var fi = new FileInfo(fullSourcePath);
            if (fi.Length <= 25 * 1024 * 1024)
            {
                string destThumb = Path.Combine(ThumbnailsDir, $"{id}{sourceExt}");
                File.Copy(fullSourcePath, destThumb, overwrite: true);
                return destThumb;
            }
        }

        return null;
    }

    private static void WriteJsonAtomic<T>(string path, T data)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = path + ".tmp";
        string json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(tempPath, json, Utf8NoBom);
        File.Move(tempPath, path, overwrite: true);
    }

    private static void TryDeleteFileQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 文件正在占用时忽略删除异常
        }
    }
}
