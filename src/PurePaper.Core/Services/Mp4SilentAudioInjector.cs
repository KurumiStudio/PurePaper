using System.Buffers.Binary;
using System.Text;

namespace PurePaper.Core.Services;

/// <summary>
/// 纯内存虚拟 MP4 流描述：在不改写磁盘原文件的前提下，于 HTTP 响应流中追加极简静音 AAC 音轨作为主播放时钟。
/// </summary>
public sealed record VirtualMp4StreamInfo(
    string SourceFilePath,
    long SourceLength,
    DateTime SourceLastWriteUtc,
    long PatchOffset,
    byte[] PatchBytes,
    byte[] TailBytes,
    int SilentFrameCount)
{
    public long VirtualLength => SourceLength + TailBytes.Length;
}

/// <summary>
/// 零依赖 MP4/MOV 容器级静音音轨注入器：
/// 为无音轨（仅视频轨）MP4 在内存尾部拼接一条极简 48kHz 立体声 AAC-LC 静音音轨与重定位后的 moov 盒，
/// 使 Chromium 改由音频时钟驱动渲染管线，从而规避无音轨 4K+ 高码率视频在 D3D11VideoDecoder 下的 BUFFERING_HAVE_NOTHING 环形死锁。
/// </summary>
public static class Mp4SilentAudioInjector
{
    private const int SampleRate = 48000;
    private const int FrameSamples = 1024;
    private const int MaxMoovBytes = 16 * 1024 * 1024;
    private const double MaxDurationSeconds = 3600.0;

    // 标准 48kHz 立体声 AAC-LC 静音原始帧（6 字节，无编码器元数据）
    private static readonly byte[] SilentAacFrame = [0x21, 0x10, 0x04, 0x60, 0x8C, 0x1C];

    // MPEG-4 AudioSpecificConfig: AAC-LC (2), 48000Hz (index=3), 2ch (2) => 0x11 0x90
    private static readonly byte[] EsdsPayload =
    [
        0x03, 0x19,             // ES_DescrTag, len=25
        0x00, 0x02, 0x00,       // ES_ID=2, flags=0
        0x04, 0x11,             // DecoderConfigDescrTag, len=17
        0x40,                   // objectTypeIndication = Audio ISO/IEC 14496-3 (AAC)
        0x15,                   // streamType = AudioStream (5 << 2 | 1)
        0x00, 0x00, 0x00,       // bufferSizeDB
        0x00, 0x00, 0x7D, 0x00, // maxBitrate = 32000
        0x00, 0x00, 0x7D, 0x00, // avgBitrate = 32000
        0x05, 0x02,             // DecSpecificInfoTag, len=2
        0x11, 0x90,             // AudioSpecificConfig: AAC-LC 48kHz stereo
        0x06, 0x01, 0x02        // SLConfigDescrTag
    ];

    private static readonly byte[] HandlerNameBytes = Encoding.ASCII.GetBytes("PurePaper Silent Clock\0");

    /// <summary>
    /// 检测本地 MP4/MOV 文件是否为无音轨纯视频；若是则构建纯内存虚拟补丁与尾部音轨数据。
    /// 已包含音轨、分段 fMP4 或任何非标准盒结构将安全返回 null，回退到原始文件流。
    /// </summary>
    public static VirtualMp4StreamInfo? TryBuild(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;

        string ext = Path.GetExtension(filePath);
        if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".mov", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length < 32) return null;

            long fileLength = fi.Length;
            DateTime lastWriteUtc = fi.LastWriteTimeUtc;

            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: false);

            Span<byte> head16 = stackalloc byte[16];
            if (fs.Read(head16[..8]) < 8) return null;
            if (!IsType(head16[4..8], "ftyp"u8)) return null;

            // 扫描顶层 ISO BMFF 盒（仅读取 8~16 字节头并跳转，绝不加载视频正文）
            long pos = 0;
            long moovPos = -1;
            long moovSize = 0;
            int moovHeaderLen = 8;
            bool moovIsOpenEnded = false;

            while (pos + 8 <= fileLength)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                int read = fs.Read(head16);
                if (read < 8) break;

                uint rawSize = BinaryPrimitives.ReadUInt32BigEndian(head16[..4]);
                ReadOnlySpan<byte> boxType = head16.Slice(4, 4);
                int headerLen = 8;
                long boxSize;
                bool openEnded = false;

                if (rawSize == 1)
                {
                    if (read < 16) break;
                    ulong extSize = BinaryPrimitives.ReadUInt64BigEndian(head16.Slice(8, 8));
                    if (extSize < 16 || extSize > (ulong)(fileLength - pos)) break;
                    boxSize = (long)extSize;
                    headerLen = 16;
                }
                else if (rawSize == 0)
                {
                    boxSize = fileLength - pos;
                    openEnded = true;
                }
                else
                {
                    boxSize = rawSize;
                }

                if (boxSize < headerLen || pos + boxSize > fileLength) break;

                if (IsType(boxType, "moov"u8))
                {
                    moovPos = pos;
                    moovSize = boxSize;
                    moovHeaderLen = headerLen;
                    moovIsOpenEnded = openEnded;
                    break;
                }

                pos += boxSize;
            }

            if (moovPos < 0 || moovSize <= moovHeaderLen || moovSize > MaxMoovBytes)
            {
                return null;
            }

            if (moovIsOpenEnded && moovSize > uint.MaxValue)
            {
                return null;
            }

            byte[] moovBytes = new byte[(int)moovSize];
            fs.Seek(moovPos, SeekOrigin.Begin);
            if (!ReadExact(fs, moovBytes)) return null;

            var topChildren = ParseChildBoxes(moovBytes, moovHeaderLen, moovBytes.Length);
            bool hasAudio = false;
            bool hasVideo = false;
            uint maxTrackId = 0;
            uint mvhdTimescale = 0;
            ulong mvhdDuration = 0;
            int mvhdOffset = -1;
            int mvhdSize = 0;
            int mvhdHeaderLen = 8;
            byte mvhdVersion = 0;

            foreach (var child in topChildren)
            {
                ReadOnlySpan<byte> cType = moovBytes.AsSpan(child.Offset + 4, 4);
                if (IsType(cType, "mvex"u8))
                {
                    // 分段 fMP4 不做注入
                    return null;
                }

                if (IsType(cType, "mvhd"u8))
                {
                    int payloadStart = child.Offset + child.HeaderLen;
                    if (child.Size < child.HeaderLen + 20) return null;
                    byte ver = moovBytes[payloadStart];
                    if (ver == 0)
                    {
                        if (child.Size < child.HeaderLen + 20) return null;
                        mvhdTimescale = BinaryPrimitives.ReadUInt32BigEndian(moovBytes.AsSpan(payloadStart + 12, 4));
                        mvhdDuration = BinaryPrimitives.ReadUInt32BigEndian(moovBytes.AsSpan(payloadStart + 16, 4));
                    }
                    else if (ver == 1)
                    {
                        if (child.Size < child.HeaderLen + 32) return null;
                        mvhdTimescale = BinaryPrimitives.ReadUInt32BigEndian(moovBytes.AsSpan(payloadStart + 20, 4));
                        mvhdDuration = BinaryPrimitives.ReadUInt64BigEndian(moovBytes.AsSpan(payloadStart + 24, 8));
                    }
                    else
                    {
                        return null;
                    }

                    mvhdOffset = child.Offset;
                    mvhdSize = child.Size;
                    mvhdHeaderLen = child.HeaderLen;
                    mvhdVersion = ver;
                }
                else if (IsType(cType, "trak"u8))
                {
                    var trakChildren = ParseChildBoxes(moovBytes, child.Offset + child.HeaderLen, child.Offset + child.Size);
                    foreach (var tc in trakChildren)
                    {
                        ReadOnlySpan<byte> tcType = moovBytes.AsSpan(tc.Offset + 4, 4);
                        if (IsType(tcType, "tkhd"u8))
                        {
                            int pStart = tc.Offset + tc.HeaderLen;
                            if (tc.Size >= tc.HeaderLen + 16)
                            {
                                byte ver = moovBytes[pStart];
                                int tidOff = ver == 0 ? 12 : 20;
                                if (tc.Size >= tc.HeaderLen + tidOff + 4)
                                {
                                    uint tid = BinaryPrimitives.ReadUInt32BigEndian(moovBytes.AsSpan(pStart + tidOff, 4));
                                    if (tid > maxTrackId) maxTrackId = tid;
                                }
                            }
                        }
                        else if (IsType(tcType, "mdia"u8))
                        {
                            var mdiaChildren = ParseChildBoxes(moovBytes, tc.Offset + tc.HeaderLen, tc.Offset + tc.Size);
                            foreach (var mc in mdiaChildren)
                            {
                                ReadOnlySpan<byte> mcType = moovBytes.AsSpan(mc.Offset + 4, 4);
                                if (IsType(mcType, "hdlr"u8))
                                {
                                    int pStart = mc.Offset + mc.HeaderLen;
                                    // hdlr: version/flags(4) + pre_defined(4) + handler_type(4)
                                    if (mc.Size >= mc.HeaderLen + 12)
                                    {
                                        ReadOnlySpan<byte> hType = moovBytes.AsSpan(pStart + 8, 4);
                                        if (IsType(hType, "soun"u8)) hasAudio = true;
                                        else if (IsType(hType, "vide"u8)) hasVideo = true;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if (hasAudio || !hasVideo || mvhdTimescale == 0 || mvhdDuration == 0)
            {
                return null;
            }

            double durationSec = (double)mvhdDuration / mvhdTimescale;
            if (durationSec <= 0 || durationSec > MaxDurationSeconds || double.IsNaN(durationSec) || double.IsInfinity(durationSec))
            {
                return null;
            }

            int frameCount = Math.Max(1, (int)Math.Floor(durationSec * SampleRate / FrameSamples));
            ulong audioDurationTs = (ulong)frameCount * FrameSamples;
            uint newTrackId = maxTrackId + 1;

            // 1. 构造尾部静音 AAC mdat 盒
            int audioPayloadLen = frameCount * SilentAacFrame.Length;
            byte[] audioMdatBox = new byte[8 + audioPayloadLen];
            BinaryPrimitives.WriteUInt32BigEndian(audioMdatBox.AsSpan(0, 4), (uint)audioMdatBox.Length);
            "mdat"u8.CopyTo(audioMdatBox.AsSpan(4, 4));
            for (int i = 0; i < frameCount; i++)
            {
                SilentAacFrame.CopyTo(audioMdatBox.AsSpan(8 + i * SilentAacFrame.Length));
            }

            ulong audioDataOffset = (ulong)fileLength + 8UL;

            // 2. 构造静音 AAC trak 盒
            byte[] newTrak = BuildSilentAudioTrak(newTrackId, mvhdDuration, audioDurationTs, frameCount, audioDataOffset);

            // 3. 构造新 moov 盒（复制原 moov 子盒并更新 mvhd.next_track_ID + 追加静音 trak）
            int oldMoovBodyLen = moovBytes.Length - moovHeaderLen;
            byte[] newMoovBox = new byte[8 + oldMoovBodyLen + newTrak.Length];
            BinaryPrimitives.WriteUInt32BigEndian(newMoovBox.AsSpan(0, 4), (uint)newMoovBox.Length);
            "moov"u8.CopyTo(newMoovBox.AsSpan(4, 4));

            Buffer.BlockCopy(moovBytes, moovHeaderLen, newMoovBox, 8, oldMoovBodyLen);

            if (mvhdOffset >= moovHeaderLen)
            {
                int minMvhdPayload = mvhdVersion == 0 ? 100 : 112;
                if (mvhdSize >= mvhdHeaderLen + minMvhdPayload)
                {
                    int nextTidPosInNewMoov = 8 + (mvhdOffset - moovHeaderLen) + mvhdSize - 4;
                    uint oldNext = BinaryPrimitives.ReadUInt32BigEndian(newMoovBox.AsSpan(nextTidPosInNewMoov, 4));
                    if (oldNext <= newTrackId)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(newMoovBox.AsSpan(nextTidPosInNewMoov, 4), newTrackId + 1);
                    }
                }
            }

            Buffer.BlockCopy(newTrak, 0, newMoovBox, 8 + oldMoovBodyLen, newTrak.Length);

            // 4. 拼接尾部追加块：audioMdatBox + newMoovBox
            byte[] tailBytes = new byte[audioMdatBox.Length + newMoovBox.Length];
            Buffer.BlockCopy(audioMdatBox, 0, tailBytes, 0, audioMdatBox.Length);
            Buffer.BlockCopy(newMoovBox, 0, tailBytes, audioMdatBox.Length, newMoovBox.Length);

            // 5. 生成虚拟补丁，将原位置的 moov 盒就地替换为可跳过 free 盒
            long patchOffset;
            byte[] patchBytes;
            if (!moovIsOpenEnded)
            {
                patchOffset = moovPos + 4;
                patchBytes = "free"u8.ToArray();
            }
            else
            {
                patchOffset = moovPos;
                patchBytes = new byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(patchBytes.AsSpan(0, 4), (uint)moovSize);
                "free"u8.CopyTo(patchBytes.AsSpan(4, 4));
            }

            return new VirtualMp4StreamInfo(
                SourceFilePath: filePath,
                SourceLength: fileLength,
                SourceLastWriteUtc: lastWriteUtc,
                PatchOffset: patchOffset,
                PatchBytes: patchBytes,
                TailBytes: tailBytes,
                SilentFrameCount: frameCount);
        }
        catch
        {
            // 任何解析异常安全降级为原始文件流，不阻塞播放
            return null;
        }
    }

    /// <summary>
    /// 在传输缓冲中就地应用内存补丁（支持任意对齐与跨分块边界）。
    /// </summary>
    public static void ApplyPatchInPlace(
        Span<byte> buffer,
        long bufferStartOffset,
        long patchOffset,
        ReadOnlySpan<byte> patchBytes)
    {
        if (buffer.IsEmpty || patchBytes.IsEmpty) return;

        long bufferEnd = bufferStartOffset + buffer.Length;
        long patchEnd = patchOffset + patchBytes.Length;

        long overlapStart = Math.Max(bufferStartOffset, patchOffset);
        long overlapEnd = Math.Min(bufferEnd, patchEnd);
        if (overlapStart >= overlapEnd) return;

        int dstOffset = (int)(overlapStart - bufferStartOffset);
        int srcOffset = (int)(overlapStart - patchOffset);
        int count = (int)(overlapEnd - overlapStart);

        patchBytes.Slice(srcOffset, count).CopyTo(buffer.Slice(dstOffset, count));
    }

    private static byte[] BuildSilentAudioTrak(
        uint trackId,
        ulong mvhdDuration,
        ulong audioDurationTs,
        int frameCount,
        ulong audioDataOffset)
    {
        // tkhd (v=1, flags=3: Track_enabled | Track_in_movie) -> payload 92 bytes
        byte[] tkhdPayload = new byte[92];
        Span<byte> tk = tkhdPayload;
        BinaryPrimitives.WriteUInt32BigEndian(tk.Slice(16, 4), trackId);
        BinaryPrimitives.WriteUInt64BigEndian(tk.Slice(24, 8), mvhdDuration);
        BinaryPrimitives.WriteUInt16BigEndian(tk.Slice(44, 2), 0x0100); // volume = 1.0 (8.8 fixed point)
        BinaryPrimitives.WriteUInt32BigEndian(tk.Slice(48, 4), 0x00010000); // unity matrix a
        BinaryPrimitives.WriteUInt32BigEndian(tk.Slice(64, 4), 0x00010000); // unity matrix d
        BinaryPrimitives.WriteUInt32BigEndian(tk.Slice(80, 4), 0x40000000); // unity matrix w
        byte[] tkhd = MakeFullBox("tkhd"u8, 1, 3, tkhdPayload);

        // mdhd (v=1, flags=0) -> payload 32 bytes
        byte[] mdhdPayload = new byte[32];
        Span<byte> md = mdhdPayload;
        BinaryPrimitives.WriteUInt32BigEndian(md.Slice(16, 4), SampleRate);
        BinaryPrimitives.WriteUInt64BigEndian(md.Slice(20, 8), audioDurationTs);
        BinaryPrimitives.WriteUInt16BigEndian(md.Slice(28, 2), 0x55C4); // language = "und"
        byte[] mdhd = MakeFullBox("mdhd"u8, 1, 0, mdhdPayload);

        // hdlr (v=0, flags=0)
        byte[] hdlrPayload = new byte[20 + HandlerNameBytes.Length];
        "soun"u8.CopyTo(hdlrPayload.AsSpan(4, 4));
        HandlerNameBytes.CopyTo(hdlrPayload.AsSpan(20));
        byte[] hdlr = MakeFullBox("hdlr"u8, 0, 0, hdlrPayload);

        // smhd (v=0, flags=0)
        byte[] smhd = MakeFullBox("smhd"u8, 0, 0, new byte[4]);

        // dinf -> dref -> url (flags=1: self-contained)
        byte[] urlBox = MakeFullBox("url "u8, 0, 1, []);
        byte[] drefPayload = new byte[4 + urlBox.Length];
        BinaryPrimitives.WriteUInt32BigEndian(drefPayload.AsSpan(0, 4), 1);
        urlBox.CopyTo(drefPayload.AsSpan(4));
        byte[] dinf = MakeBox("dinf"u8, MakeFullBox("dref"u8, 0, 0, drefPayload));

        // esds -> mp4a -> stsd
        byte[] esds = MakeFullBox("esds"u8, 0, 0, EsdsPayload);
        byte[] mp4aPayload = new byte[28 + esds.Length];
        Span<byte> mp = mp4aPayload;
        BinaryPrimitives.WriteUInt16BigEndian(mp.Slice(6, 2), 1);  // data_reference_index
        BinaryPrimitives.WriteUInt16BigEndian(mp.Slice(16, 2), 2); // channelcount = 2
        BinaryPrimitives.WriteUInt16BigEndian(mp.Slice(18, 2), 16); // samplesize = 16
        BinaryPrimitives.WriteUInt32BigEndian(mp.Slice(24, 4), (uint)SampleRate << 16); // 48000.0 (16.16)
        esds.CopyTo(mp.Slice(28));
        byte[] mp4a = MakeBox("mp4a"u8, mp4aPayload);

        byte[] stsdPayload = new byte[4 + mp4a.Length];
        BinaryPrimitives.WriteUInt32BigEndian(stsdPayload.AsSpan(0, 4), 1);
        mp4a.CopyTo(stsdPayload.AsSpan(4));
        byte[] stsd = MakeFullBox("stsd"u8, 0, 0, stsdPayload);

        // stts: entry_count=1, sample_count=frameCount, sample_delta=1024
        byte[] sttsPayload = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(sttsPayload.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(sttsPayload.AsSpan(4, 4), (uint)frameCount);
        BinaryPrimitives.WriteUInt32BigEndian(sttsPayload.AsSpan(8, 4), FrameSamples);
        byte[] stts = MakeFullBox("stts"u8, 0, 0, sttsPayload);

        // stsc: entry_count=1, first_chunk=1, samples_per_chunk=frameCount, sample_description_index=1
        byte[] stscPayload = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(stscPayload.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stscPayload.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stscPayload.AsSpan(8, 4), (uint)frameCount);
        BinaryPrimitives.WriteUInt32BigEndian(stscPayload.AsSpan(12, 4), 1);
        byte[] stsc = MakeFullBox("stsc"u8, 0, 0, stscPayload);

        // stsz: constant sample_size=6, sample_count=frameCount
        byte[] stszPayload = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(stszPayload.AsSpan(0, 4), (uint)SilentAacFrame.Length);
        BinaryPrimitives.WriteUInt32BigEndian(stszPayload.AsSpan(4, 4), (uint)frameCount);
        byte[] stsz = MakeFullBox("stsz"u8, 0, 0, stszPayload);

        // co64: entry_count=1, chunk_offset=audioDataOffset
        byte[] co64Payload = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(co64Payload.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt64BigEndian(co64Payload.AsSpan(4, 8), audioDataOffset);
        byte[] co64 = MakeFullBox("co64"u8, 0, 0, co64Payload);

        byte[] stbl = MakeBox("stbl"u8, Concat(stsd, stts, stsc, stsz, co64));
        byte[] minf = MakeBox("minf"u8, Concat(smhd, dinf, stbl));
        byte[] mdia = MakeBox("mdia"u8, Concat(mdhd, hdlr, minf));
        return MakeBox("trak"u8, Concat(tkhd, mdia));
    }

    private readonly record struct BoxSpan(int Offset, int Size, int HeaderLen);

    private static List<BoxSpan> ParseChildBoxes(byte[] buffer, int start, int end)
    {
        var list = new List<BoxSpan>();
        int pos = start;
        while (pos + 8 <= end)
        {
            uint rawSize = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(pos, 4));
            int headerLen = 8;
            long boxSize;

            if (rawSize == 1)
            {
                if (pos + 16 > end) break;
                ulong extSize = BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(pos + 8, 8));
                if (extSize < 16 || extSize > (ulong)(end - pos)) break;
                boxSize = (long)extSize;
                headerLen = 16;
            }
            else if (rawSize == 0)
            {
                boxSize = end - pos;
            }
            else
            {
                boxSize = rawSize;
            }

            if (boxSize < headerLen || pos + boxSize > end) break;
            list.Add(new BoxSpan(pos, (int)boxSize, headerLen));
            pos += (int)boxSize;
        }
        return list;
    }

    private static bool IsType(ReadOnlySpan<byte> fourCc, ReadOnlySpan<byte> expected)
        => fourCc.Length == 4 && fourCc.SequenceEqual(expected);

    private static bool ReadExact(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    private static byte[] MakeBox(ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        type.CopyTo(box.AsSpan(4, 4));
        payload.CopyTo(box.AsSpan(8));
        return box;
    }

    private static byte[] MakeFullBox(ReadOnlySpan<byte> type, byte version, uint flags, ReadOnlySpan<byte> payload)
    {
        byte[] box = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        type.CopyTo(box.AsSpan(4, 4));
        uint vf = ((uint)version << 24) | (flags & 0x00FF_FFFFu);
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(8, 4), vf);
        payload.CopyTo(box.AsSpan(12));
        return box;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int total = 0;
        foreach (byte[] p in parts) total += p.Length;
        byte[] dst = new byte[total];
        int pos = 0;
        foreach (byte[] p in parts)
        {
            Buffer.BlockCopy(p, 0, dst, pos, p.Length);
            pos += p.Length;
        }
        return dst;
    }
}
