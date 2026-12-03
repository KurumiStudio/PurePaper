namespace PurePaper.Core.Services;

/// <summary>
/// HTTP Range 请求解析结果（RFC 7233）。
/// </summary>
public readonly record struct HttpRangeResult(
    bool IsSatisfiable,
    long Start,
    long End,
    long ContentLength,
    long TotalLength);

/// <summary>
/// 准备好的本地媒体流响应描述（供 WebView2 创建 200 / 206 / 416 响应复用）。
/// </summary>
public sealed record PreparedMediaResponse(
    int StatusCode,
    string ReasonPhrase,
    Stream? BodyStream,
    string Headers,
    long ContentLength,
    string RangeApplied);

/// <summary>
/// 本地媒体流工具：MIME 映射、HTTP Range 解析与受限文件切片流。
/// </summary>
public static class MediaStreamHelper
{
    public const long DefaultMaxOpenEndedChunkBytes = 4L * 1024 * 1024;

    /// <summary>
    /// 统一为本地媒体构造 200 / 206 / 416 HTTP 流响应。
    /// </summary>
    public static PreparedMediaResponse PrepareFileResponse(
        string filePath,
        string? rangeHeader,
        string extraHeadersPrefix = "")
    {
        var fi = new FileInfo(filePath);
        long totalLength = fi.Length;
        string mime = GetMimeType(filePath);

        if (!string.IsNullOrWhiteSpace(rangeHeader))
        {
            var range = ParseHttpRange(rangeHeader, totalLength);
            if (!range.IsSatisfiable)
            {
                return new PreparedMediaResponse(
                    416,
                    "Range Not Satisfiable",
                    null,
                    extraHeadersPrefix + $"Content-Range: bytes */{totalLength}",
                    0,
                    rangeHeader);
            }

            var partialStream = new BoundedFileStream(filePath, range.Start, range.ContentLength);
            string headers =
                extraHeadersPrefix +
                $"Content-Type: {mime}\r\n" +
                "Accept-Ranges: bytes\r\n" +
                $"Content-Range: bytes {range.Start}-{range.End}/{range.TotalLength}\r\n" +
                $"Content-Length: {range.ContentLength}\r\n" +
                "Cache-Control: no-store";

            return new PreparedMediaResponse(206, "Partial Content", partialStream, headers, range.ContentLength, rangeHeader);
        }

        var fullStream = new BoundedFileStream(filePath, 0, totalLength);
        string fullHeaders =
            extraHeadersPrefix +
            $"Content-Type: {mime}\r\n" +
            "Accept-Ranges: bytes\r\n" +
            $"Content-Length: {totalLength}\r\n" +
            "Cache-Control: no-store";

        return new PreparedMediaResponse(200, "OK", fullStream, fullHeaders, totalLength, "<none>");
    }

    public static string GetMimeType(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".mov" => "video/quicktime",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => "application/octet-stream"
        };
    }

    /// <summary>
    /// 解析 HTTP Range 请求头（支持 bytes=start-、bytes=start-end、bytes=-suffix）。
    /// 对开放区间自动限制单次切片大小，确保超大 4K 视频快速起播且不撑爆内存。
    /// </summary>
    public static HttpRangeResult ParseHttpRange(
        string? rangeHeader,
        long totalLength,
        long maxOpenEndedChunkBytes = DefaultMaxOpenEndedChunkBytes)
    {
        if (totalLength <= 0 || string.IsNullOrWhiteSpace(rangeHeader))
        {
            return new HttpRangeResult(false, 0, 0, 0, totalLength);
        }

        string trimmed = rangeHeader.Trim();
        if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return new HttpRangeResult(false, 0, 0, 0, totalLength);
        }

        string spec = trimmed["bytes=".Length..].Trim();
        int commaIdx = spec.IndexOf(',');
        if (commaIdx >= 0)
        {
            spec = spec[..commaIdx].Trim();
        }

        int dashIdx = spec.IndexOf('-');
        if (dashIdx < 0)
        {
            return new HttpRangeResult(false, 0, 0, 0, totalLength);
        }

        string startStr = spec[..dashIdx].Trim();
        string endStr = spec[(dashIdx + 1)..].Trim();

        long start;
        long end;

        if (string.IsNullOrEmpty(startStr))
        {
            // 后缀范围: bytes=-suffix
            if (!long.TryParse(endStr, out long suffix) || suffix <= 0)
            {
                return new HttpRangeResult(false, 0, 0, 0, totalLength);
            }
            start = Math.Max(0, totalLength - suffix);
            end = totalLength - 1;
        }
        else
        {
            if (!long.TryParse(startStr, out start) || start < 0 || start >= totalLength)
            {
                return new HttpRangeResult(false, 0, 0, 0, totalLength);
            }

            if (string.IsNullOrEmpty(endStr))
            {
                // 开放范围: bytes=start-
                end = maxOpenEndedChunkBytes > 0
                    ? Math.Min(totalLength - 1, start + maxOpenEndedChunkBytes - 1)
                    : totalLength - 1;
            }
            else
            {
                if (!long.TryParse(endStr, out end) || end < start)
                {
                    return new HttpRangeResult(false, 0, 0, 0, totalLength);
                }
                end = Math.Min(end, totalLength - 1);
            }
        }

        long contentLength = (end - start) + 1;
        return new HttpRangeResult(true, start, end, contentLength, totalLength);
    }
}

/// <summary>
/// 将文件流严格约束在 [startOffset, startOffset + length) 区间内的只读可定位流。
/// 保证向 WebView2 COM IStream 报告精准的分片 Length，防止读取越界或长度不匹配。
/// </summary>
public sealed class BoundedFileStream : Stream
{
    private readonly FileStream _inner;
    private readonly long _startOffset;
    private readonly long _length;
    private long _position;

    public BoundedFileStream(string filePath, long startOffset, long length)
    {
        if (startOffset < 0) throw new ArgumentOutOfRangeException(nameof(startOffset));
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));

        _inner = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            useAsync: false);

        _startOffset = startOffset;
        _length = Math.Min(length, Math.Max(0, _inner.Length - startOffset));
        _inner.Seek(_startOffset, SeekOrigin.Begin);
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        long remaining = _length - _position;
        if (remaining <= 0 || count <= 0) return 0;

        int toRead = (int)Math.Min(count, remaining);
        int read = _inner.Read(buffer, offset, toRead);
        _position += read;
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        long remaining = _length - _position;
        if (remaining <= 0 || buffer.IsEmpty) return 0;

        int toRead = (int)Math.Min(buffer.Length, remaining);
        int read = _inner.Read(buffer[..toRead]);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (target < 0) throw new IOException("尝试定位到切片起点之前");
        target = Math.Min(target, _length);

        _position = target;
        _inner.Seek(_startOffset + _position, SeekOrigin.Begin);
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
