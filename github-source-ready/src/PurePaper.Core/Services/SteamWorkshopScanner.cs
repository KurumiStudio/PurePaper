using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PurePaper.Core.Models;

namespace PurePaper.Core.Services;

/// <summary>
/// 小红车（Wallpaper Engine）Steam 创意工坊纯只读扫描器。
/// 绝不修改、删除或写入 Steam 原始目录中的任何文件。
/// </summary>
public static class SteamWorkshopScanner
{
    private const string WallpaperEngineAppId = "431960";

    /// <summary>
    /// 自动探测本机 Steam 创意工坊中 Wallpaper Engine (431960) 目录路径。
    /// </summary>
    public static string? DetectWallpaperEngineWorkshopPath()
    {
        var candidateRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var steamPath = key?.GetValue("SteamPath") as string;
            if (!string.IsNullOrWhiteSpace(steamPath))
            {
                string normalized = NormalizeWindowsPath(steamPath);
                candidateRoots.Add(normalized);

                string vdfPath = Path.Combine(normalized, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdfPath))
                {
                    string vdfContent = File.ReadAllText(vdfPath);
                    var matches = Regex.Matches(vdfContent, "\"path\"\\s+\"([^\"]+)\"");
                    foreach (Match m in matches)
                    {
                        string lib = NormalizeWindowsPath(m.Groups[1].Value.Replace("\\\\", "\\"));
                        if (!string.IsNullOrWhiteSpace(lib))
                        {
                            candidateRoots.Add(lib);
                        }
                    }
                }
            }
        }
        catch
        {
            // 注册表不可用时继续走常见路径兜底
        }

        // 常见安装路径兜底
        foreach (string drive in new[] { "C:", "D:", "E:", "F:" })
        {
            candidateRoots.Add(Path.Combine(drive + "\\", "Program Files (x86)", "Steam"));
            candidateRoots.Add(Path.Combine(drive + "\\", "Program Files (x86)Steam"));
            candidateRoots.Add(Path.Combine(drive + "\\", "Steam"));
            candidateRoots.Add(Path.Combine(drive + "\\", "SteamLibrary"));
        }

        foreach (string root in candidateRoots)
        {
            try
            {
                string wsPath = Path.Combine(root, "steamapps", "workshop", "content", WallpaperEngineAppId);
                if (Directory.Exists(wsPath))
                {
                    return Path.GetFullPath(wsPath);
                }
            }
            catch
            {
                // 忽略无效路径
            }
        }

        return null;
    }

    /// <summary>
    /// 对指定 431960 创意工坊目录执行纯只读安全扫描与分类。
    /// </summary>
    public static WorkshopScanResult ScanDirectory(
        string workshop431960Path,
        IReadOnlySet<string>? existingWorkshopIds = null)
    {
        var result = new WorkshopScanResult
        {
            WorkshopPath = workshop431960Path
        };

        if (string.IsNullOrWhiteSpace(workshop431960Path) || !Directory.Exists(workshop431960Path))
        {
            return result;
        }

        string[] subDirs;
        try
        {
            subDirs = Directory.GetDirectories(workshop431960Path);
        }
        catch
        {
            return result;
        }

        result.TotalFolders = subDirs.Length;

        foreach (string dir in subDirs)
        {
            string workshopId = Path.GetFileName(dir);
            AnalyzeFolder(dir, workshopId, existingWorkshopIds, result);
        }

        // 按文件大小降序、未迁移优先排在前面，方便用户预览
        result.SafeItems = result.SafeItems
            .OrderBy(x => x.AlreadyImported)
            .ThenByDescending(x => x.FileSizeBytes)
            .ToList();

        return result;
    }

    private static void AnalyzeFolder(
        string dir,
        string workshopId,
        IReadOnlySet<string>? existingWorkshopIds,
        WorkshopScanResult result)
    {
        var projectInfo = TryReadProjectJson(Path.Combine(dir, "project.json"));
        string title = string.IsNullOrWhiteSpace(projectInfo.Title) ? $"壁纸 {workshopId}" : projectInfo.Title.Trim();
        string declaredType = projectInfo.Type?.Trim() ?? string.Empty;

        List<FileInfo> allFiles;
        try
        {
            allFiles = new DirectoryInfo(dir)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .ToList();
        }
        catch (Exception ex)
        {
            result.SkippedItems.Add(new WorkshopSkippedItem
            {
                WorkshopId = workshopId,
                Title = title,
                DeclaredType = declaredType,
                Reason = $"目录读取受限：{ex.Message}"
            });
            return;
        }

        // 第 1 步：全目录安全查杀（后缀黑名单 + 魔数头可执行伪装探测）
        var folderThreats = new List<WorkshopThreatItem>();
        foreach (var file in allFiles)
        {
            if (MediaSecurityValidator.IsDangerousExtension(file.Extension))
            {
                folderThreats.Add(new WorkshopThreatItem
                {
                    WorkshopId = workshopId,
                    Title = title,
                    FilePath = file.FullName,
                    ThreatReason = $"发现高危可执行/脚本文件（{file.Extension.ToLowerInvariant()}）"
                });
            }
            else if (MediaSecurityValidator.HasExecutableMagicHeader(file.FullName, out string detectedLabel))
            {
                // 允许项目内正常的 zip/json? 这里 ZIP 魔数只在白名单媒体后缀伪装时作为威胁，若是未知扩展名也拦截可疑可执行头
                bool isPeOrElfOrScript = detectedLabel.Contains("MZ") || detectedLabel.Contains("ELF") || detectedLabel.Contains("脚本");
                if (isPeOrElfOrScript || MediaSecurityValidator.IsAllowedExtension(file.Extension))
                {
                    folderThreats.Add(new WorkshopThreatItem
                    {
                        WorkshopId = workshopId,
                        Title = title,
                        FilePath = file.FullName,
                        ThreatReason = $"检测到伪装的 {detectedLabel}（文件：{file.Name}）"
                    });
                }
            }
        }

        if (folderThreats.Count > 0)
        {
            result.ThreatItems.AddRange(folderThreats);
            return;
        }

        if (declaredType.Equals("application", StringComparison.OrdinalIgnoreCase))
        {
            result.ThreatItems.Add(new WorkshopThreatItem
            {
                WorkshopId = workshopId,
                Title = title,
                FilePath = dir,
                ThreatReason = "声明为“应用程序（Application）”类型壁纸，存在任意代码执行风险，已拦截"
            });
            return;
        }

        string? previewImage = FindValidPreviewImage(dir, projectInfo.Preview, allFiles);
        bool alreadyImported = existingWorkshopIds != null && existingWorkshopIds.Contains(workshopId);

        // 第 2 步：若明确声明为网页壁纸或入口为 HTML，直接按零脚本策略跳过，避免误抽网页配角视频
        bool declaredAsWeb = declaredType.Equals("web", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(projectInfo.File)
                && (projectInfo.File.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                    || projectInfo.File.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)));
        if (declaredAsWeb)
        {
            result.SkippedItems.Add(new WorkshopSkippedItem
            {
                WorkshopId = workshopId,
                Title = title,
                DeclaredType = string.IsNullOrEmpty(declaredType) ? "web" : declaredType,
                Reason = "网页/脚本类交互壁纸，按零脚本安全策略跳过"
            });
            return;
        }

        // 第 3 步：优先提取合法视频文件（排除 preview.*）
        FileInfo? chosenVideo = FindBestValidVideo(dir, projectInfo.File, allFiles);
        if (chosenVideo != null)
        {
            result.SafeItems.Add(new WorkshopCandidateItem
            {
                WorkshopId = workshopId,
                Title = title,
                MainMediaPath = chosenVideo.FullName,
                PreviewImagePath = previewImage,
                MediaKind = MediaKind.Video,
                FileSizeBytes = chosenVideo.Length,
                Extension = chosenVideo.Extension.ToLowerInvariant(),
                AlreadyImported = alreadyImported,
                Reason = "纯视频流（已通过文件魔数验真）"
            });
            return;
        }

        // 第 4 步：排除小红车私有场景引擎（.pkg / scene.json）与残余网页脚本目录
        bool hasPkgOrScene = declaredType.Equals("scene", StringComparison.OrdinalIgnoreCase)
            || allFiles.Any(f => f.Extension.Equals(".pkg", StringComparison.OrdinalIgnoreCase)
                              || f.Name.Equals("scene.json", StringComparison.OrdinalIgnoreCase));

        if (hasPkgOrScene)
        {
            result.SkippedItems.Add(new WorkshopSkippedItem
            {
                WorkshopId = workshopId,
                Title = title,
                DeclaredType = string.IsNullOrEmpty(declaredType) ? "scene" : declaredType,
                Reason = "小红车独占 .pkg 场景特效壁纸（需私有渲染引擎，为保轻巧与安全已跳过）"
            });
            return;
        }

        bool hasWebScript = allFiles.Any(f => f.Extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
                                           || f.Extension.Equals(".htm", StringComparison.OrdinalIgnoreCase)
                                           || f.Extension.Equals(".js", StringComparison.OrdinalIgnoreCase));

        if (hasWebScript)
        {
            result.SkippedItems.Add(new WorkshopSkippedItem
            {
                WorkshopId = workshopId,
                Title = title,
                DeclaredType = string.IsNullOrEmpty(declaredType) ? "web" : declaredType,
                Reason = "网页/脚本类交互壁纸，按零脚本安全策略跳过"
            });
            return;
        }

        // 第 4 步：检查是否为纯静态图 / GIF 壁纸
        FileInfo? chosenImage = FindBestValidImage(dir, projectInfo.File, allFiles);
        if (chosenImage != null)
        {
            result.SafeItems.Add(new WorkshopCandidateItem
            {
                WorkshopId = workshopId,
                Title = title,
                MainMediaPath = chosenImage.FullName,
                PreviewImagePath = previewImage ?? chosenImage.FullName,
                MediaKind = MediaKind.Image,
                FileSizeBytes = chosenImage.Length,
                Extension = chosenImage.Extension.ToLowerInvariant(),
                AlreadyImported = alreadyImported,
                Reason = "纯静态/动图媒体（已通过文件魔数验真）"
            });
            return;
        }

        result.SkippedItems.Add(new WorkshopSkippedItem
        {
            WorkshopId = workshopId,
            Title = title,
            DeclaredType = string.IsNullOrEmpty(declaredType) ? "unknown" : declaredType,
            Reason = "未检测到受支持的纯视频或图片壁纸资源"
        });
    }

    private static FileInfo? FindBestValidVideo(string dir, string? declaredFile, List<FileInfo> allFiles)
    {
        if (!string.IsNullOrWhiteSpace(declaredFile))
        {
            string candidatePath = SafeCombineInsideDir(dir, declaredFile);
            if (!string.IsNullOrEmpty(candidatePath) && File.Exists(candidatePath))
            {
                var check = MediaSecurityValidator.ValidateMediaFile(candidatePath);
                if (check.IsValid && check.Kind == MediaKind.Video)
                {
                    return new FileInfo(candidatePath);
                }
            }
        }

        foreach (var file in allFiles
            .Where(f => MediaSecurityValidator.AllowedVideoExtensions.Contains(f.Extension)
                     && !f.Name.StartsWith("preview.", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Length))
        {
            var check = MediaSecurityValidator.ValidateMediaFile(file.FullName);
            if (check.IsValid && check.Kind == MediaKind.Video)
            {
                return file;
            }
        }

        return null;
    }

    private static FileInfo? FindBestValidImage(string dir, string? declaredFile, List<FileInfo> allFiles)
    {
        if (!string.IsNullOrWhiteSpace(declaredFile))
        {
            string candidatePath = SafeCombineInsideDir(dir, declaredFile);
            if (!string.IsNullOrEmpty(candidatePath) && File.Exists(candidatePath))
            {
                var check = MediaSecurityValidator.ValidateMediaFile(candidatePath);
                if (check.IsValid && check.Kind == MediaKind.Image)
                {
                    return new FileInfo(candidatePath);
                }
            }
        }

        foreach (var file in allFiles
            .Where(f => MediaSecurityValidator.AllowedImageExtensions.Contains(f.Extension)
                     && !f.Name.StartsWith("preview.", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Length))
        {
            var check = MediaSecurityValidator.ValidateMediaFile(file.FullName);
            if (check.IsValid && check.Kind == MediaKind.Image)
            {
                return file;
            }
        }

        return null;
    }

    private static string? FindValidPreviewImage(string dir, string? declaredPreview, List<FileInfo> allFiles)
    {
        if (!string.IsNullOrWhiteSpace(declaredPreview))
        {
            string candidatePath = SafeCombineInsideDir(dir, declaredPreview);
            if (!string.IsNullOrEmpty(candidatePath) && File.Exists(candidatePath))
            {
                var check = MediaSecurityValidator.ValidateMediaFile(candidatePath);
                if (check.IsValid && check.Kind == MediaKind.Image)
                {
                    return candidatePath;
                }
            }
        }

        foreach (var file in allFiles.Where(f => f.Name.StartsWith("preview.", StringComparison.OrdinalIgnoreCase)
                                              && MediaSecurityValidator.AllowedImageExtensions.Contains(f.Extension)))
        {
            var check = MediaSecurityValidator.ValidateMediaFile(file.FullName);
            if (check.IsValid && check.Kind == MediaKind.Image)
            {
                return file.FullName;
            }
        }

        return null;
    }

    private static string SafeCombineInsideDir(string baseDir, string relativePath)
    {
        try
        {
            string cleaned = relativePath.Replace('/', '\\').TrimStart('\\');
            string fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string combined = Path.GetFullPath(Path.Combine(baseDir, cleaned));
            return combined.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase) ? combined : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static (string? Title, string? Type, string? File, string? Preview) TryReadProjectJson(string jsonPath)
    {
        if (!File.Exists(jsonPath))
        {
            return (null, null, null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null, null);
            }

            string? title = GetStringIgnoreCase(doc.RootElement, "title");
            string? type = GetStringIgnoreCase(doc.RootElement, "type");
            string? file = GetStringIgnoreCase(doc.RootElement, "file");
            string? preview = GetStringIgnoreCase(doc.RootElement, "preview");
            return (title, type, file, preview);
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    private static string? GetStringIgnoreCase(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }
        return null;
    }

    private static string NormalizeWindowsPath(string raw)
    {
        string replaced = raw.Trim().Replace('/', '\\');
        return Path.GetFullPath(replaced);
    }
}
