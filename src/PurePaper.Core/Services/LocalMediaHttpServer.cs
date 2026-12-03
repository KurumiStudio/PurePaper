using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PurePaper.Core.Services;

/// <summary>
/// 零第三方依赖的轻量级本地环回 HTTP/1.1 媒体流服务器。
/// 绑定 127.0.0.1 高位随机端口并采用 32 位会话令牌隔离，支持完整的 GET/HEAD 与无截断 Range 206 流式传输。
/// </summary>
public sealed class LocalMediaHttpServer : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly Func<string?> _getPlayerHtmlPath;
    private readonly Func<string, string?> _resolveMediaFileById;
    private readonly string? _corsAllowedOrigin;
    private readonly Action<string>? _onRequestLog;
    private readonly bool _injectSilentAudioForVideoOnlyMp4;
    private readonly object _virtualCacheLock = new();
    private VirtualMp4StreamInfo? _cachedVirtualMp4;
    private (string Path, long Length, DateTime LastWriteUtc)? _cachedNonInjected;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public string SessionToken { get; } = Guid.NewGuid().ToString("N");
    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/{SessionToken}";
    public string PlayerUrl => $"{BaseUrl}/player.html";

    public LocalMediaHttpServer(
        Func<string?> getPlayerHtmlPath,
        Func<string, string?> resolveMediaFileById,
        string? corsAllowedOrigin = null,
        Action<string>? onRequestLog = null,
        bool injectSilentAudioForVideoOnlyMp4 = true)
    {
        _getPlayerHtmlPath = getPlayerHtmlPath;
        _resolveMediaFileById = resolveMediaFileById;
        _corsAllowedOrigin = string.IsNullOrWhiteSpace(corsAllowedOrigin) ? null : corsAllowedOrigin;
        _onRequestLog = onRequestLog;
        _injectSilentAudioForVideoOnlyMp4 = injectSilentAudioForVideoOnlyMp4;

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(128);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public string BuildMediaUrl(string id, string extension)
    {
        string safeExt = string.IsNullOrWhiteSpace(extension) ? string.Empty : extension;
        if (!string.IsNullOrEmpty(safeExt) && !safeExt.StartsWith('.')) safeExt = "." + safeExt;
        return $"{BaseUrl}/media/{Uri.EscapeDataString(id)}{safeExt}?t={DateTime.UtcNow.Ticks}";
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(50, ct).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct));
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using (client)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();

            string rawHeaders;
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                readCts.CancelAfter(TimeSpan.FromSeconds(5));
                rawHeaders = await ReadHttpHeaderBlockAsync(stream, readCts.Token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            if (string.IsNullOrEmpty(rawHeaders)) return;

            string[] lines = rawHeaders.Split("\r\n", StringSplitOptions.None);
            string[] reqLineParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (reqLineParts.Length < 2) return;

            string method = reqLineParts[0].ToUpperInvariant();
            string rawTarget = reqLineParts[1];
            int qIdx = rawTarget.IndexOf('?');
            string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                if (string.IsNullOrEmpty(lines[i])) break;
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string k = lines[i][..colon].Trim();
                    string v = lines[i][(colon + 1)..].Trim();
                    headers[k] = v;
                }
            }

            try
            {
                if (method == "OPTIONS" && _corsAllowedOrigin != null)
                {
                    await SendSimpleResponseAsync(
                        stream,
                        204,
                        "No Content",
                        Array.Empty<byte>(),
                        null,
                        BuildCorsHeaders(includePreflight: true),
                        serverCt).ConfigureAwait(false);
                    return;
                }

                if (method is not ("GET" or "HEAD"))
                {
                    await SendSimpleResponseAsync(stream, 405, "Method Not Allowed", Array.Empty<byte>(), "text/plain", null, serverCt).ConfigureAwait(false);
                    return;
                }

                string expectedPrefix = $"/{SessionToken}/";
                if (!path.StartsWith(expectedPrefix, StringComparison.Ordinal))
                {
                    _onRequestLog?.Invoke($"[HTTP] {method} {path} -> 403 Forbidden (bad token)");
                    await SendSimpleResponseAsync(stream, 403, "Forbidden", Array.Empty<byte>(), "text/plain", null, serverCt).ConfigureAwait(false);
                    return;
                }

                string subPath = path[expectedPrefix.Length..];
                if (subPath.Equals("player.html", StringComparison.OrdinalIgnoreCase))
                {
                    string? playerHtml = _getPlayerHtmlPath();
                    if (string.IsNullOrWhiteSpace(playerHtml) || !File.Exists(playerHtml))
                    {
                        await SendSimpleResponseAsync(stream, 404, "Not Found", Array.Empty<byte>(), "text/plain", null, serverCt).ConfigureAwait(false);
                        return;
                    }

                    byte[] htmlBytes = await File.ReadAllBytesAsync(playerHtml, serverCt).ConfigureAwait(false);
                    byte[] body = method == "HEAD" ? Array.Empty<byte>() : htmlBytes;
                    _onRequestLog?.Invoke($"[HTTP] {method} /player.html -> 200 OK ({htmlBytes.Length}B)");
                    await SendHeadAndBytesAsync(stream, 200, "OK", htmlBytes.Length, "text/html; charset=utf-8", null, body, serverCt).ConfigureAwait(false);
                    return;
                }

                if (subPath.StartsWith("media/", StringComparison.OrdinalIgnoreCase))
                {
                    string mediaSegment = subPath["media/".Length..];
                    string id = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(mediaSegment));
                    string? mediaPath = _resolveMediaFileById(id);

                    if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
                    {
                        _onRequestLog?.Invoke($"[HTTP] {method} /{subPath} -> 404 Not Found");
                        await SendSimpleResponseAsync(stream, 404, "Not Found", Array.Empty<byte>(), "text/plain", null, serverCt).ConfigureAwait(false);
                        return;
                    }

                    headers.TryGetValue("Range", out string? rangeHeader);
                    await StreamMediaFileAsync(stream, method, subPath, mediaPath, rangeHeader, serverCt).ConfigureAwait(false);
                    return;
                }

                await SendSimpleResponseAsync(stream, 404, "Not Found", Array.Empty<byte>(), "text/plain", null, serverCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 服务已停止
            }
            catch (IOException)
            {
                // 客户端（Chromium 跳转 Range 位置时）主动断开旧连接属正常现象
            }
            catch (SocketException)
            {
                // 同上
            }
        }
    }

    private VirtualMp4StreamInfo? ResolveVirtualMp4(string mediaPath, FileInfo fi)
    {
        if (!_injectSilentAudioForVideoOnlyMp4) return null;

        string fullPath = fi.FullName;
        long len = fi.Length;
        DateTime mtime = fi.LastWriteTimeUtc;

        lock (_virtualCacheLock)
        {
            if (_cachedVirtualMp4 is { } v
                && string.Equals(v.SourceFilePath, fullPath, StringComparison.OrdinalIgnoreCase)
                && v.SourceLength == len
                && v.SourceLastWriteUtc == mtime)
            {
                return v;
            }

            if (_cachedNonInjected is { } skip
                && string.Equals(skip.Path, fullPath, StringComparison.OrdinalIgnoreCase)
                && skip.Length == len
                && skip.LastWriteUtc == mtime)
            {
                return null;
            }
        }

        VirtualMp4StreamInfo? built = Mp4SilentAudioInjector.TryBuild(fullPath);

        lock (_virtualCacheLock)
        {
            if (built != null)
            {
                _cachedVirtualMp4 = built;
                _cachedNonInjected = null;
            }
            else
            {
                _cachedNonInjected = (fullPath, len, mtime);
                if (_cachedVirtualMp4 != null
                    && string.Equals(_cachedVirtualMp4.SourceFilePath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    _cachedVirtualMp4 = null;
                }
            }
        }

        if (built != null)
        {
            _onRequestLog?.Invoke(
                $"[HTTP] VirtualSilentAudio enabled for {Path.GetFileName(mediaPath)} (+{built.TailBytes.Length}B, {built.SilentFrameCount} AAC frames)");
        }

        return built;
    }

    private async Task StreamMediaFileAsync(
        NetworkStream netStream,
        string method,
        string subPath,
        string mediaPath,
        string? rangeHeader,
        CancellationToken ct)
    {
        var fi = new FileInfo(mediaPath);
        VirtualMp4StreamInfo? virtualMp4 = ResolveVirtualMp4(mediaPath, fi);
        long sourceLength = fi.Length;
        long totalLength = virtualMp4?.VirtualLength ?? sourceLength;
        string mime = MediaStreamHelper.GetMimeType(mediaPath);
        string cors = BuildCorsHeaders(includePreflight: false);

        long start = 0;
        long end = totalLength - 1;
        int statusCode = 200;
        string reason = "OK";
        string? contentRange = null;

        if (!string.IsNullOrWhiteSpace(rangeHeader))
        {
            // 对真实 HTTP/1.1 流连接不人为限制 4MB，开放区间直达文件尾
            var range = MediaStreamHelper.ParseHttpRange(rangeHeader, totalLength, maxOpenEndedChunkBytes: 0);
            if (!range.IsSatisfiable)
            {
                _onRequestLog?.Invoke($"[HTTP] {method} /{subPath} Range={rangeHeader} -> 416");
                var extra416 = $"{cors}Content-Range: bytes */{totalLength}\r\nAccept-Ranges: bytes\r\n";
                await SendSimpleResponseAsync(netStream, 416, "Range Not Satisfiable", Array.Empty<byte>(), null, extra416, ct).ConfigureAwait(false);
                return;
            }

            statusCode = 206;
            reason = "Partial Content";
            start = range.Start;
            end = range.End;
            contentRange = $"bytes {start}-{end}/{totalLength}";
        }

        long contentLength = totalLength == 0 ? 0 : (end - start) + 1;

        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        sb.Append($"Content-Type: {mime}\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (contentRange != null)
        {
            sb.Append($"Content-Range: {contentRange}\r\n");
        }
        sb.Append($"Content-Length: {contentLength}\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Connection: close\r\n");
        if (!string.IsNullOrEmpty(cors)) sb.Append(cors);
        sb.Append("\r\n");

        _onRequestLog?.Invoke($"[HTTP] {method} /{subPath} Range={rangeHeader ?? "<none>"} -> {statusCode} ({contentRange ?? $"full {contentLength}"})");

        byte[] headerBytes = Utf8NoBom.GetBytes(sb.ToString());
        await netStream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

        if (method == "HEAD" || contentLength <= 0)
        {
            await netStream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        long cursor = start;
        long remaining = contentLength;

        if (cursor < sourceLength && remaining > 0)
        {
            await using var fs = new FileStream(
                mediaPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 65536,
                useAsync: true);

            fs.Seek(cursor, SeekOrigin.Begin);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (remaining > 0 && cursor < sourceLength && !ct.IsCancellationRequested)
                {
                    int toRead = (int)Math.Min(buffer.Length, Math.Min(remaining, sourceLength - cursor));
                    int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read <= 0) break;

                    if (virtualMp4 != null)
                    {
                        Mp4SilentAudioInjector.ApplyPatchInPlace(
                            buffer.AsSpan(0, read),
                            cursor,
                            virtualMp4.PatchOffset,
                            virtualMp4.PatchBytes);
                    }

                    await netStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    cursor += read;
                    remaining -= read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        if (virtualMp4 != null && remaining > 0 && cursor >= sourceLength && !ct.IsCancellationRequested)
        {
            int tailOffset = (int)(cursor - sourceLength);
            int tailCount = (int)Math.Min(remaining, virtualMp4.TailBytes.Length - tailOffset);
            if (tailCount > 0)
            {
                await netStream.WriteAsync(virtualMp4.TailBytes.AsMemory(tailOffset, tailCount), ct).ConfigureAwait(false);
            }
        }

        await netStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private string BuildCorsHeaders(bool includePreflight)
    {
        if (string.IsNullOrEmpty(_corsAllowedOrigin)) return string.Empty;
        var sb = new StringBuilder();
        sb.Append($"Access-Control-Allow-Origin: {_corsAllowedOrigin}\r\n");
        sb.Append("Access-Control-Expose-Headers: Content-Range, Content-Length, Accept-Ranges\r\n");
        if (includePreflight)
        {
            sb.Append("Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Range\r\n");
        }
        return sb.ToString();
    }

    private static async Task SendHeadAndBytesAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        long contentLength,
        string? contentType,
        string? extraHeaders,
        byte[] body,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        if (!string.IsNullOrEmpty(contentType)) sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {contentLength}\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Connection: close\r\n");
        if (!string.IsNullOrEmpty(extraHeaders)) sb.Append(extraHeaders);
        sb.Append("\r\n");

        byte[] headerBytes = Utf8NoBom.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static Task SendSimpleResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        byte[] body,
        string? contentType,
        string? extraHeaders,
        CancellationToken ct)
        => SendHeadAndBytesAsync(stream, statusCode, reason, body.Length, contentType, extraHeaders, body, ct);

    private static async Task<string> ReadHttpHeaderBlockAsync(NetworkStream stream, CancellationToken ct)
    {
        const int maxHeaderBytes = 16384;
        byte[] buf = new byte[4096];
        int total = 0;

        while (total < maxHeaderBytes)
        {
            if (total == buf.Length)
            {
                Array.Resize(ref buf, buf.Length * 2);
            }

            int read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;

            // 查找 \r\n\r\n 结束符
            for (int i = Math.Max(0, total - read - 3); i <= total - 4; i++)
            {
                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                {
                    return Encoding.ASCII.GetString(buf, 0, i + 4);
                }
            }
        }

        return total > 0 ? Encoding.ASCII.GetString(buf, 0, total) : string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
