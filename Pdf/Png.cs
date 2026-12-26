using System.Buffers.Binary;
using System.IO.Compression;

namespace Atril.Pdf;

/// <summary>Minimal PNG writer (grayscale or RGB, 8 bits), so no imaging library is needed.</summary>
public static class Png
{
    static readonly uint[] Table = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static byte[] Encode(RgbImage img)
    {
        var gray = true;
        for (var i = 0; i < img.Pixels.Length && gray; i += 3)
            gray = img.Pixels[i] == img.Pixels[i + 1] && img.Pixels[i] == img.Pixels[i + 2];
        var bpp = gray ? 1 : 3;
        var stride = img.Width * bpp;
        var raw = img.Pixels;
        if (gray)
        {
            raw = new byte[img.Width * img.Height];
            for (var i = 0; i < raw.Length; i++) raw[i] = img.Pixels[i * 3];
        }

        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Optimal, true))
        {
            byte[] none = new byte[stride + 1], sub = new byte[stride + 1], up = new byte[stride + 1];
            sub[0] = 1; up[0] = 2;
            for (var y = 0; y < img.Height; y++)
            {
                // Picks for each row the filter that leaves the smallest values
                long cn = 0, cs = 0, cu = 0;
                for (var x = 0; x < stride; x++)
                {
                    var v = raw[y * stride + x];
                    var s = (byte)(v - (x >= bpp ? raw[y * stride + x - bpp] : 0));
                    var u = (byte)(v - (y > 0 ? raw[(y - 1) * stride + x] : 0));
                    none[x + 1] = v; sub[x + 1] = s; up[x + 1] = u;
                    cn += Math.Min(v, 256 - v); cs += Math.Min(s, 256 - s); cu += Math.Min(u, 256 - u);
                }
                z.Write(cn <= cs && cn <= cu ? none : cs <= cu ? sub : up);
            }
        }

        using var o = new MemoryStream();
        o.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var head = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, img.Width);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), img.Height);
        head[8] = 8; head[9] = (byte)(gray ? 0 : 2);
        Chunk(o, "IHDR", head); Chunk(o, "IDAT", packed.ToArray()); Chunk(o, "IEND", []);
        return o.ToArray();
    }

    static void Chunk(Stream o, string type, byte[] data)
    {
        var body = new byte[data.Length + 4];
        System.Text.Encoding.ASCII.GetBytes(type, body); data.CopyTo(body, 4);
        var crc = 0xFFFFFFFF;
        foreach (var b in body) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(n, data.Length); o.Write(n);
        o.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(n, ~crc); o.Write(n);
    }

    /// <summary>Width and height of a PNG or JPEG, or null when the bytes aren't a complete image of those types.</summary>
    public static (int Width, int Height)? Size(byte[] b)
    {
        if (b.Length > 45 && b.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return b.AsSpan(b.Length - 8, 4).SequenceEqual("IEND"u8)
                ? (BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(20))) : null;
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return null;
        for (var i = 2; i + 9 < b.Length;)
        {
            if (b[i] != 0xFF) return null;
            var m = b[i + 1];
            if (m == 0xFF) { i++; continue; }
            if (m is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return (b[i + 7] << 8 | b[i + 8], b[i + 5] << 8 | b[i + 6]);
            i += 2 + (b[i + 2] << 8 | b[i + 3]);
        }
        return null;
    }
}
