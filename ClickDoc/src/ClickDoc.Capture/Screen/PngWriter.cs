using System.Buffers.Binary;
using System.IO.Compression;

namespace ClickDoc.Capture.Screen;

/// <summary>
/// 极小的 PNG 编码器（零第三方依赖）。
///
/// 为什么自己写：ClickDoc.Capture 只允许依赖 Core + FlaUI（架构 §6），
/// 既不能引 SkiaSharp（那是 Rendering 层的事），也不该为了存一张原图
/// 去拉 System.Drawing.Common。而 <see cref="ZLibStream"/> 自 .NET 6 起
/// 就能直接产出 PNG 所需的 zlib 数据流，剩下的只是 CRC 与分块，几十行足够。
///
/// 只做 8bit RGBA / RGB 无交错、filter=0 的最简格式——原图保真优先，体积其次。
/// </summary>
internal static class PngWriter
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>
    /// 把自上而下的 BGRA32 像素编码为 PNG。
    /// </summary>
    /// <param name="bgra">像素缓冲，长度至少 <paramref name="stride"/> × <paramref name="height"/>。</param>
    /// <param name="width">宽度（像素）。</param>
    /// <param name="height">高度（像素）。</param>
    /// <param name="stride">每行字节数，通常为 width × 4。</param>
    /// <param name="forceOpaque">true 时忽略源 alpha，一律写 255（GDI BitBlt 出来的 alpha 是 0）。</param>
    public static byte[] EncodeBgra32(byte[] bgra, int width, int height, int stride, bool forceOpaque = true)
    {
        ArgumentNullException.ThrowIfNull(bgra);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "PNG 尺寸必须为正数。");
        }

        if (stride < width * 4)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), "stride 小于一行像素所需字节数。");
        }

        if ((long)stride * height > bgra.Length)
        {
            throw new ArgumentException("像素缓冲长度不足。", nameof(bgra));
        }

        // 每行前面加一个 filter 字节（0 = None）
        int rawRowLength = (width * 4) + 1;
        var raw = new byte[(long)rawRowLength * height];

        for (int y = 0; y < height; y++)
        {
            int srcBase = y * stride;
            int dstBase = (y * rawRowLength) + 1;
            raw[y * rawRowLength] = 0;

            for (int x = 0; x < width; x++)
            {
                int s = srcBase + (x * 4);
                int d = dstBase + (x * 4);
                raw[d] = bgra[s + 2];       // R
                raw[d + 1] = bgra[s + 1];   // G
                raw[d + 2] = bgra[s];       // B
                raw[d + 3] = forceOpaque ? (byte)255 : bgra[s + 3];
            }
        }

        return Assemble(raw, width, height, colorType: 6);
    }

    /// <summary>把自上而下的 RGBA32 像素编码为 PNG（WGC / SoftwareBitmap 路径复用）。</summary>
    public static byte[] EncodeRgba32(byte[] rgba, int width, int height, int stride, bool forceOpaque = true)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "PNG 尺寸必须为正数。");
        }

        if (stride < width * 4)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), "stride 小于一行像素所需字节数。");
        }

        int rawRowLength = (width * 4) + 1;
        var raw = new byte[(long)rawRowLength * height];

        for (int y = 0; y < height; y++)
        {
            int srcBase = y * stride;
            int dstBase = (y * rawRowLength) + 1;
            raw[y * rawRowLength] = 0;
            Buffer.BlockCopy(rgba, srcBase, raw, dstBase, width * 4);

            if (forceOpaque)
            {
                for (int x = 0; x < width; x++)
                {
                    raw[dstBase + (x * 4) + 3] = 255;
                }
            }
        }

        return Assemble(raw, width, height, colorType: 6);
    }

    private static byte[] Assemble(byte[] rawScanlines, int width, int height, byte colorType)
    {
        using var output = new MemoryStream(rawScanlines.Length / 3);
        output.Write(Signature, 0, Signature.Length);

        // IHDR
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;            // bit depth
        ihdr[9] = colorType;    // 6 = truecolour with alpha
        ihdr[10] = 0;           // compression = deflate
        ihdr[11] = 0;           // filter method = adaptive
        ihdr[12] = 0;           // interlace = none
        WriteChunk(output, "IHDR", ihdr, 0, ihdr.Length);

        // IDAT
        byte[] compressed;
        using (var buffer = new MemoryStream(rawScanlines.Length / 4))
        {
            using (var deflate = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            {
                deflate.Write(rawScanlines, 0, rawScanlines.Length);
            }

            compressed = buffer.ToArray();
        }

        WriteChunk(output, "IDAT", compressed, 0, compressed.Length);

        // IEND
        WriteChunk(output, "IEND", Array.Empty<byte>(), 0, 0);

        return output.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data, int offset, int length)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header[..4], length);
        header[4] = (byte)type[0];
        header[5] = (byte)type[1];
        header[6] = (byte)type[2];
        header[7] = (byte)type[3];
        stream.Write(header);

        if (length > 0)
        {
            stream.Write(data, offset, length);
        }

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, header[4..8]);
        if (length > 0)
        {
            crc = UpdateCrc(crc, data.AsSpan(offset, length));
        }

        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
