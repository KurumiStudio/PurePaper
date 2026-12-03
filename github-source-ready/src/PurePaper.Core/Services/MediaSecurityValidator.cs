using System.Text;
using PurePaper.Core.Models;

namespace PurePaper.Core.Services;

/// <summary>
/// 媒体文件魔数及安全性校验结果。
/// </summary>
public sealed record MediaValidationResult(
    bool IsValid,
    MediaKind? Kind,
    bool IsDisguisedExecutable,
    string Reason);

/// <summary>
/// 三层物理防毒校验器：白名单扩展名 + 文件魔数头验真 + 严禁可执行/伪装文件。
/// </summary>
public static class MediaSecurityValidator
{
    public static readonly IReadOnlySet<string> AllowedVideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov"
    };

    public static readonly IReadOnlySet<string> AllowedImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"
    };

    public static readonly IReadOnlySet<string> DangerousExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".vbs", ".vbe", ".ps1", ".msi", ".scr",
        ".com", ".pif", ".dll", ".hta", ".jar", ".wsf", ".lnk", ".reg"
    };

    /// <summary>
    /// 判断扩展名是否在纯媒体白名单中。
    /// </summary>
    public static bool IsAllowedExtension(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return false;
        return AllowedVideoExtensions.Contains(ext) || AllowedImageExtensions.Contains(ext);
    }

    /// <summary>
    /// 检查是否为高危黑名单后缀。
    /// </summary>
    public static bool IsDangerousExtension(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return false;
        return DangerousExtensions.Contains(ext);
    }

    /// <summary>
    /// 仅检测文件头部是否带有明显可执行程序/压缩包/脚本特征（用于跨目录全文件兜底排查）。
    /// </summary>
    public static bool HasExecutableMagicHeader(string path, out string detectedLabel)
    {
        detectedLabel = string.Empty;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < 2) return false;

            Span<byte> buf = stackalloc byte[32];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(buf);
            return CheckDangerousHeader(buf[..read], out detectedLabel);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 对任意本地媒体文件执行扩展名白名单与魔数签名双重校验。
    /// </summary>
    public static MediaValidationResult ValidateMediaFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new MediaValidationResult(false, null, false, "文件路径为空");
        }

        FileInfo fi;
        try
        {
            fi = new FileInfo(path);
        }
        catch (Exception ex)
        {
            return new MediaValidationResult(false, null, false, $"无法访问文件：{ex.Message}");
        }

        if (!fi.Exists)
        {
            return new MediaValidationResult(false, null, false, "目标文件不存在");
        }

        string ext = fi.Extension.ToLowerInvariant();

        if (fi.Length < 12)
        {
            return new MediaValidationResult(false, null, false, "文件体积过小（不足 12 字节），无法作为有效媒体文件");
        }

        byte[] header = new byte[32];
        int read;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            read = fs.Read(header, 0, header.Length);
        }
        catch (Exception ex)
        {
            return new MediaValidationResult(false, null, false, $"读取文件头失败：{ex.Message}");
        }

        if (read < 12)
        {
            return new MediaValidationResult(false, null, false, "文件头读取不完整，已拒绝导入");
        }

        ReadOnlySpan<byte> span = header.AsSpan(0, read);

        // 第一优先级：拦截所有伪装的可执行文件、ELF、压缩包或脚本头
        if (CheckDangerousHeader(span, out string dangerousLabel))
        {
            string extDisplay = string.IsNullOrEmpty(ext) ? "无后缀" : ext;
            bool disguised = IsAllowedExtension(ext);
            string msg = disguised
                ? $"检测到伪装成 {extDisplay} 媒体的 {dangerousLabel}，已物理拦截！"
                : $"检测到高危 {dangerousLabel}，纯媒体引擎严禁导入！";
            return new MediaValidationResult(false, null, true, msg);
        }

        if (IsDangerousExtension(ext))
        {
            return new MediaValidationResult(false, null, true, $"高危可执行或脚本后缀（{ext}），已拒绝导入");
        }

        if (!IsAllowedExtension(ext))
        {
            return new MediaValidationResult(false, null, false, $"不在纯媒体白名单内（不支持 {ext} 格式）");
        }

        // 第二优先级：严格匹配对应扩展名的文件魔数签名
        if (AllowedVideoExtensions.Contains(ext))
        {
            if (MatchesVideoSignature(ext, span))
            {
                return new MediaValidationResult(true, MediaKind.Video, false, "通过视频文件魔数校验");
            }
            return new MediaValidationResult(false, null, false, $"文件头签名与 {ext} 视频格式不符，可能损坏或被篡改，已拒绝导入");
        }

        if (MatchesImageSignature(ext, span))
        {
            return new MediaValidationResult(true, MediaKind.Image, false, "通过图片文件魔数校验");
        }

        return new MediaValidationResult(false, null, false, $"文件头签名与 {ext} 图片格式不符，已拒绝导入");
    }

    private static bool CheckDangerousHeader(ReadOnlySpan<byte> span, out string label)
    {
        // Windows PE (.exe / .dll / .scr / .sys)
        if (span.Length >= 2 && span[0] == 0x4D && span[1] == 0x5A)
        {
            label = "Windows 可执行程序（MZ 文件头）";
            return true;
        }

        // Linux ELF
        if (span.Length >= 4 && span[0] == 0x7F && span[1] == (byte)'E' && span[2] == (byte)'L' && span[3] == (byte)'F')
        {
            label = "ELF 可执行程序";
            return true;
        }

        // ZIP / JAR / APK
        if (span.Length >= 4 && span[0] == 0x50 && span[1] == 0x4B && span[2] == 0x03 && span[3] == 0x04)
        {
            label = "ZIP/JAR 压缩包容器";
            return true;
        }

        // 脚本特征 @echo / #!
        if (span.Length >= 5)
        {
            string headAscii = Encoding.ASCII.GetString(span[..Math.Min(16, span.Length)]).TrimStart();
            if (headAscii.StartsWith("@echo", StringComparison.OrdinalIgnoreCase) || headAscii.StartsWith("#!"))
            {
                label = "批处理或脚本代码";
                return true;
            }
        }

        label = string.Empty;
        return false;
    }

    private static bool MatchesVideoSignature(string ext, ReadOnlySpan<byte> span)
    {
        if (ext is ".mp4" or ".mov")
        {
            if (span.Length < 8) return false;
            return MatchesAsciiAt(span, 4, "ftyp")
                || MatchesAsciiAt(span, 4, "moov")
                || MatchesAsciiAt(span, 4, "mdat")
                || MatchesAsciiAt(span, 4, "wide")
                || MatchesAsciiAt(span, 4, "free");
        }

        if (ext is ".webm" or ".mkv")
        {
            // EBML Header: 1A 45 DF A3
            return span.Length >= 4 && span[0] == 0x1A && span[1] == 0x45 && span[2] == 0xDF && span[3] == 0xA3;
        }

        return false;
    }

    private static bool MatchesImageSignature(string ext, ReadOnlySpan<byte> span)
    {
        return ext switch
        {
            ".png" => span.Length >= 8
                      && span[0] == 0x89 && span[1] == 0x50 && span[2] == 0x4E && span[3] == 0x47
                      && span[4] == 0x0D && span[5] == 0x0A && span[6] == 0x1A && span[7] == 0x0A,
            ".jpg" or ".jpeg" => span.Length >= 3 && span[0] == 0xFF && span[1] == 0xD8 && span[2] == 0xFF,
            ".gif" => span.Length >= 6 && (MatchesAsciiAt(span, 0, "GIF87a") || MatchesAsciiAt(span, 0, "GIF89a")),
            ".webp" => span.Length >= 12 && MatchesAsciiAt(span, 0, "RIFF") && MatchesAsciiAt(span, 8, "WEBP"),
            ".bmp" => span.Length >= 2 && span[0] == (byte)'B' && span[1] == (byte)'M',
            _ => false
        };
    }

    private static bool MatchesAsciiAt(ReadOnlySpan<byte> span, int offset, string ascii)
    {
        if (span.Length < offset + ascii.Length) return false;
        for (int i = 0; i < ascii.Length; i++)
        {
            if (span[offset + i] != (byte)ascii[i]) return false;
        }
        return true;
    }
}
