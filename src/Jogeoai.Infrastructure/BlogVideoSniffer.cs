namespace Jogeoai.Infrastructure;

/// <summary>识别 MP4 的 ftyp 品牌和 WebM 的 EBML 头部 DocType，不采用客户端 MIME 或文件名。</summary>
internal static class BlogVideoSniffer
{
    internal static async Task<string?> DetectAsync(Stream input, CancellationToken cancellationToken = default)
    {
        var window = new byte[4096];
        long windowStart = -1;
        int count = 0;

        // 每个元素只需要 ID、尺寸与四字节 DocType。跳过 Void 等大字段，无需把整个 EBML 头读入内存。
        async ValueTask<ReadOnlyMemory<byte>> PeekAsync(long position, long end)
        {
            var needed = (int)Math.Min(16, end - position);
            if (windowStart < 0 || position < windowStart || position + needed > windowStart + count)
            {
                input.Position = position;
                windowStart = position;
                count = (int)Math.Min(window.Length, end - position);
                await input.ReadExactlyAsync(window.AsMemory(0, count), cancellationToken);
            }
            return window.AsMemory((int)(position - windowStart), needed);
        }

        var start = input.Position;
        var bytes = (await PeekAsync(start, input.Length)).Span;
        if (bytes.Length >= 8 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8))
            return await IsBrowserMp4Async(input, start, cancellationToken) ? "video/mp4" : null;
        if (!bytes.StartsWith(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 })) return null;
        var fields = bytes[4..];
        if (!TakeVint(ref fields, isId: false, out var size)) return null;
        var cursor = start + bytes.Length - fields.Length;
        if (size > (ulong)(input.Length - cursor)) return null;
        var end = cursor + (long)size;
        while (cursor < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bytes = (await PeekAsync(cursor, end)).Span;
            fields = bytes;
            if (!TakeVint(ref fields, isId: true, out var id) || !TakeVint(ref fields, isId: false, out size)) return null;
            cursor += bytes.Length - fields.Length;
            if (size > (ulong)(end - cursor)) return null;
            if (id == 0x4282) return size == 4 && fields.StartsWith("webm"u8) ? "video/webm" : null;
            cursor += (long)size;
        }
        return null;
    }

    // ISO BMFF 的 ftyp 也用于 HEIC、AVIF、QuickTime 与 3GP。只收主品牌属于浏览器可播 MP4 的文件，
    // 或主品牌未知但兼容品牌声明了 ISO/MP4 且主品牌不是已知的图片或 QuickTime 品牌。
    private static readonly HashSet<string> Mp4Brands = new(StringComparer.Ordinal)
    {
        "isom", "iso2", "iso3", "iso4", "iso5", "iso6", "iso7", "iso8", "iso9", "mp41", "mp42", "avc1", "dash", "M4V ", "mmp4", "msnv",
    };

    private static readonly HashSet<string> ExcludedMajorBrands = new(StringComparer.Ordinal)
    {
        "qt  ", "heic", "heix", "heim", "heis", "hevc", "hevx", "mif1", "msf1", "avif", "avis", "M4A ", "M4B ", "M4P ", "crx ", "jp2 ",
    };

    private static async Task<bool> IsBrowserMp4Async(Stream input, long start, CancellationToken cancellationToken)
    {
        var header = new byte[256];
        input.Position = start;
        var available = (int)Math.Min(header.Length, input.Length - start);
        await input.ReadExactlyAsync(header.AsMemory(0, available), cancellationToken);
        if (available < 16) return false;
        var boxSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
        // ftyp 至少含 size、type、主品牌与次版本；长度须落在文件内，且只解析读到的部分。
        if (boxSize < 16 || boxSize > (ulong)(input.Length - start)) return false;
        string Brand(int offset) => System.Text.Encoding.ASCII.GetString(header, offset, 4);
        var major = Brand(8);
        if (Mp4Brands.Contains(major)) return true;
        if (ExcludedMajorBrands.Contains(major)) return false;
        var end = (int)Math.Min(boxSize, (uint)available);
        for (var offset = 16; offset + 4 <= end; offset += 4)
            if (Mp4Brands.Contains(Brand(offset))) return true;
        return false;
    }

    // EBML 元素 ID 保留长度标志位，元素大小去掉该位。
    private static bool TakeVint(ref ReadOnlySpan<byte> input, bool isId, out ulong value)
    {
        value = 0;
        if (input.IsEmpty || input[0] == 0) return false;
        var marker = 0x80;
        var length = 1;
        while ((input[0] & marker) == 0) { marker >>= 1; length++; }
        if (length > input.Length || (isId && length > 4)) return false;
        value = isId ? input[0] : (byte)(input[0] & (marker - 1));
        for (var i = 1; i < length; i++) value = (value << 8) | input[i];
        input = input[length..];
        return true;
    }
}
