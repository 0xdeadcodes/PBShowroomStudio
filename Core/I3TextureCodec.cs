using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PBShowroomStudio.Core;

public enum I3PixelFormat : uint
{
    Dxt1Opaque = 0x80000680u,
    Dxt1Alpha  = 0xA0000681u,
    Dxt3       = 0xA0000602u,
    Dxt5       = 0xA0000604u,
    Dxt5Norm   = 0xA0000605u,
    Bgra32     = 0x20000406u,
}

public sealed class I3ImageInfo
{
    public ushort Version { get; init; }
    public ushort Width { get; init; }
    public ushort Height { get; init; }
    public uint FormatCode { get; init; }
    public ushort MipCount { get; init; }
    public bool IsCubeMap { get; init; }
    public string InternalName { get; init; } = string.Empty;
    public int DataOffset { get; init; }
    public int TotalBytes { get; init; }

    public string FormatLabel => FormatCode switch
    {
        (uint)I3PixelFormat.Dxt1Alpha  => "DXT1 (BC1)",
        (uint)I3PixelFormat.Dxt1Opaque => "DXT1 Opaque",
        (uint)I3PixelFormat.Dxt3       => "DXT3 (BC2)",
        (uint)I3PixelFormat.Dxt5       => "DXT5 (BC3)",
        (uint)I3PixelFormat.Dxt5Norm   => "DXT5 Norm",
        (uint)I3PixelFormat.Bgra32     => "BGRA32",
        _ => $"0x{FormatCode:X8}"
    };

    public bool IsPowerOfTwo => Width > 0 && Height > 0 && (Width & (Width - 1)) == 0 && (Height & (Height - 1)) == 0;
}

/// <summary>
/// Pure C# I3IB texture codec for Point Blank 3.123 / 3.126 showrooms.
/// Supports decoding DXT1/DXT3/DXT5/BGRA32 to WPF BitmapSource and encoding
/// PNG/BitmapSource to I3IB (DXT1, DXT5, or BGRA32) with box-filtered mipmaps.
/// </summary>
public static class I3TextureCodec
{
    public const int HeaderSize = 60;

    public static I3ImageInfo? ReadHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize) return null;
        if (bytes[0] != 'I' || bytes[1] != '3' || bytes[2] != 'I' || bytes[3] != 'B') return null;

        ushort ver = BitConverter.ToUInt16(bytes.Slice(4, 2));
        ushort w = BitConverter.ToUInt16(bytes.Slice(6, 2));
        ushort h = BitConverter.ToUInt16(bytes.Slice(8, 2));
        uint fmt = BitConverter.ToUInt32(bytes.Slice(10, 4));
        ushort cubeFlag = BitConverter.ToUInt16(bytes.Slice(16, 2));
        ushort mips = BitConverter.ToUInt16(bytes.Slice(24, 2));
        ushort nameLen = BitConverter.ToUInt16(bytes.Slice(26, 2));
        if (w == 0 || h == 0 || w > 8192 || h > 8192) return null;

        int dataOff = HeaderSize + nameLen;
        if (dataOff > bytes.Length) return null;

        string name = nameLen > 0
            ? Encoding.ASCII.GetString(bytes.Slice(HeaderSize, nameLen)).TrimEnd('\0')
            : string.Empty;

        return new I3ImageInfo
        {
            Version = ver,
            Width = w,
            Height = h,
            FormatCode = fmt,
            MipCount = mips == 0 ? (ushort)1 : mips,
            IsCubeMap = cubeFlag == 1,
            InternalName = name,
            DataOffset = dataOff,
            TotalBytes = bytes.Length
        };
    }

    public static BitmapSource? DecodeToBitmap(byte[] bytes)
    {
        var info = ReadHeader(bytes);
        if (info == null) return null;

        byte[]? bgra = DecodeMip0ToBgra32(bytes, info);
        if (bgra == null) return null;

        var bmp = BitmapSource.Create(info.Width, info.Height, 96, 96, PixelFormats.Bgra32, null, bgra, info.Width * 4);
        bmp.Freeze();
        return bmp;
    }

    public static byte[]? DecodeMip0ToBgra32(byte[] bytes, I3ImageInfo info)
    {
        int w = info.Width;
        int h = info.Height;
        int off = info.DataOffset;
        int bw = Math.Max(1, (w + 3) / 4);
        int bh = Math.Max(1, (h + 3) / 4);

        switch (info.FormatCode)
        {
            case (uint)I3PixelFormat.Dxt1Alpha:
            case (uint)I3PixelFormat.Dxt1Opaque:
            {
                int need = bw * bh * 8;
                if (off + need > bytes.Length) return null;
                return DecodeDxt1(bytes.AsSpan(off, need), w, h);
            }
            case (uint)I3PixelFormat.Dxt3:
            {
                int need = bw * bh * 16;
                if (off + need > bytes.Length) return null;
                return DecodeDxt3(bytes.AsSpan(off, need), w, h);
            }
            case (uint)I3PixelFormat.Dxt5:
            case (uint)I3PixelFormat.Dxt5Norm:
            {
                int need = bw * bh * 16;
                if (off + need > bytes.Length) return null;
                return DecodeDxt5(bytes.AsSpan(off, need), w, h);
            }
            case (uint)I3PixelFormat.Bgra32:
            {
                int need = w * h * 4;
                if (off + need > bytes.Length) return null;
                byte[] copy = new byte[need];
                Buffer.BlockCopy(bytes, off, copy, 0, need);
                return copy;
            }
            default:
            {
                // Fallback heuristic by payload size for rare format codes
                int avail = bytes.Length - off;
                if (avail >= bw * bh * 16) return DecodeDxt5(bytes.AsSpan(off, bw * bh * 16), w, h);
                if (avail >= bw * bh * 8)  return DecodeDxt1(bytes.AsSpan(off, bw * bh * 8), w, h);
                return null;
            }
        }
    }

    public static void SaveBitmapAsPng(BitmapSource bmp, string outPath)
    {
        string? dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(outPath);
        enc.Save(fs);
    }

    /// <summary>
    /// Encodes a PNG/JPG/BMP image file into a PB-compatible I3IB binary blob.
    /// Preserves original internalName and optional header flags when replacing an existing texture.
    /// </summary>
    public static byte[] EncodeImageFileToI3ib(
        string imagePath,
        string internalName,
        I3PixelFormat? requestedFormat = null,
        int mipCount = 1,
        byte[]? originalI3ibHeader = null)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.UriSource = new Uri(Path.GetFullPath(imagePath));
        bi.EndInit();
        bi.Freeze();

        var converted = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
        int w = converted.PixelWidth;
        int h = converted.PixelHeight;
        byte[] bgra = new byte[w * h * 4];
        converted.CopyPixels(bgra, w * 4, 0);

        return EncodeBgra32ToI3ib(bgra, w, h, internalName, requestedFormat, mipCount, originalI3ibHeader);
    }

    public static byte[] EncodeBgra32ToI3ib(
        byte[] bgra,
        int width,
        int height,
        string internalName,
        I3PixelFormat? requestedFormat = null,
        int mipCount = 1,
        byte[]? originalI3ibHeader = null)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            throw new ArgumentException("Dimensi atau buffer BGRA32 tidak valid.");

        I3PixelFormat fmt = requestedFormat ?? (HasTranslucentAlpha(bgra) ? I3PixelFormat.Dxt5 : I3PixelFormat.Dxt1Alpha);

        int maxPossibleMips = 1;
        {
            int mw = width, mh = height;
            while (mw > 4 || mh > 4)
            {
                mw = Math.Max(1, mw / 2);
                mh = Math.Max(1, mh / 2);
                maxPossibleMips++;
            }
        }
        int actualMips = Math.Clamp(mipCount, 1, maxPossibleMips);

        byte[] nameBytes = Encoding.ASCII.GetBytes(internalName ?? string.Empty);
        byte[] hdr = new byte[HeaderSize];
        if (originalI3ibHeader != null && originalI3ibHeader.Length >= HeaderSize &&
            originalI3ibHeader[0] == 'I' && originalI3ibHeader[1] == '3' &&
            originalI3ibHeader[2] == 'I' && originalI3ibHeader[3] == 'B')
        {
            Buffer.BlockCopy(originalI3ibHeader, 0, hdr, 0, HeaderSize);
        }
        else
        {
            hdr[0] = (byte)'I'; hdr[1] = (byte)'3'; hdr[2] = (byte)'I'; hdr[3] = (byte)'B';
            BitConverter.GetBytes((ushort)5).CopyTo(hdr, 4);
        }

        BitConverter.GetBytes((ushort)width).CopyTo(hdr, 6);
        BitConverter.GetBytes((ushort)height).CopyTo(hdr, 8);
        BitConverter.GetBytes((uint)fmt).CopyTo(hdr, 10);
        BitConverter.GetBytes((ushort)actualMips).CopyTo(hdr, 24);
        BitConverter.GetBytes((ushort)nameBytes.Length).CopyTo(hdr, 26);

        using var ms = new MemoryStream();
        ms.Write(hdr, 0, hdr.Length);
        ms.Write(nameBytes, 0, nameBytes.Length);

        byte[] curPixels = bgra;
        int cw = width, ch = height;
        for (int m = 0; m < actualMips; m++)
        {
            byte[] encoded = fmt switch
            {
                I3PixelFormat.Dxt1Alpha or I3PixelFormat.Dxt1Opaque => EncodeDxt1(curPixels, cw, ch),
                I3PixelFormat.Dxt5 or I3PixelFormat.Dxt5Norm        => EncodeDxt5(curPixels, cw, ch),
                I3PixelFormat.Bgra32                                => curPixels,
                _                                                   => EncodeDxt5(curPixels, cw, ch)
            };
            ms.Write(encoded, 0, encoded.Length);

            if (m + 1 < actualMips)
            {
                int nw = Math.Max(1, cw / 2);
                int nh = Math.Max(1, ch / 2);
                curPixels = DownsampleBox2x(curPixels, cw, ch, nw, nh);
                cw = nw;
                ch = nh;
            }
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Converts an equirectangular environment image into an official Point Blank I3IB CubeMap
    /// (256x256x6, DXT1, 4 mips, Mip-Major face layout, CubeMap flag=1 at header offset 16).
    /// Face order matches D3D9 D3DCUBEMAP_FACES: 0:+X, 1:-X, 2:+Y, 3:-Y, 4:+Z, 5:-Z.
    /// </summary>
    public static byte[] EncodeEquirectangularToCubeMapI3ib(
        string imagePath,
        string internalName,
        int faceSize = 256,
        I3PixelFormat format = I3PixelFormat.Dxt1Alpha,
        int mipCount = 4)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.UriSource = new Uri(Path.GetFullPath(imagePath));
        bi.EndInit();
        bi.Freeze();

        var converted = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
        int sw = converted.PixelWidth;
        int sh = converted.PixelHeight;
        byte[] srcBgra = new byte[sw * sh * 4];
        converted.CopyPixels(srcBgra, sw * 4, 0);

        byte[][] faces = new byte[6][];
        for (int face = 0; face < 6; face++)
        {
            byte[] dst = new byte[faceSize * faceSize * 4];
            for (int py = 0; py < faceSize; py++)
            {
                double v = 2.0 * (py + 0.5) / faceSize - 1.0; // -1 (top) .. +1 (bottom)
                for (int px = 0; px < faceSize; px++)
                {
                    double u = 2.0 * (px + 0.5) / faceSize - 1.0; // -1 (left) .. +1 (right)
                    double dx, dy, dz;
                    switch (face)
                    {
                        case 0: dx =  1.0; dy = -v;   dz = -u;   break; // +X
                        case 1: dx = -1.0; dy = -v;   dz =  u;   break; // -X
                        case 2: dx =  u;   dy =  1.0; dz =  v;   break; // +Y (Sky)
                        case 3: dx =  u;   dy = -1.0; dz = -v;   break; // -Y (Floor)
                        case 4: dx =  u;   dy = -v;   dz =  1.0; break; // +Z
                        default: dx = -u;  dy = -v;   dz = -1.0; break; // -Z
                    }
                    double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    dx /= len; dy /= len; dz /= len;

                    double lon = Math.Atan2(dx, dz); // [-pi, pi]
                    double lat = Math.Asin(Math.Clamp(dy, -1.0, 1.0)); // [-pi/2, pi/2]
                    double eqU = lon / (2.0 * Math.PI) + 0.5;
                    double eqV = 0.5 - lat / Math.PI;

                    double fx = eqU * sw - 0.5;
                    double fy = Math.Clamp(eqV * sh - 0.5, 0.0, sh - 1.0);
                    int x0 = ((int)Math.Floor(fx) % sw + sw) % sw;
                    int x1 = (x0 + 1) % sw;
                    int y0 = Math.Clamp((int)Math.Floor(fy), 0, sh - 1);
                    int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
                    double tx = fx - Math.Floor(fx);
                    double ty = fy - Math.Floor(fy);

                    int i00 = (y0 * sw + x0) * 4;
                    int i10 = (y0 * sw + x1) * 4;
                    int i01 = (y1 * sw + x0) * 4;
                    int i11 = (y1 * sw + x1) * 4;
                    int o = (py * faceSize + px) * 4;
                    for (int c = 0; c < 3; c++)
                    {
                        double top = srcBgra[i00 + c] * (1.0 - tx) + srcBgra[i10 + c] * tx;
                        double bot = srcBgra[i01 + c] * (1.0 - tx) + srcBgra[i11 + c] * tx;
                        dst[o + c] = (byte)Math.Clamp((int)Math.Round(top * (1.0 - ty) + bot * ty), 0, 255);
                    }
                    dst[o + 3] = 255;
                }
            }
            faces[face] = dst;
        }

        return EncodeCubeFacesToI3ib(faces, faceSize, internalName, format, mipCount);
    }

    public static byte[] EncodeCubeFacesToI3ib(
        byte[][] facesBgra,
        int faceSize,
        string internalName,
        I3PixelFormat format = I3PixelFormat.Dxt1Alpha,
        int mipCount = 4)
    {
        if (facesBgra == null || facesBgra.Length != 6)
            throw new ArgumentException("CubeMap harus memiliki tepat 6 face BGRA32.");
        if (faceSize <= 0 || (faceSize & (faceSize - 1)) != 0)
            throw new ArgumentException("Dimensi face CubeMap harus power-of-two.");

        int maxPossibleMips = 1;
        for (int s = faceSize; s > 4; s >>= 1) maxPossibleMips++;
        int actualMips = Math.Clamp(mipCount, 1, maxPossibleMips);

        byte[] nameBytes = Encoding.ASCII.GetBytes(internalName ?? string.Empty);
        byte[] hdr = new byte[HeaderSize];
        hdr[0] = (byte)'I'; hdr[1] = (byte)'3'; hdr[2] = (byte)'I'; hdr[3] = (byte)'B';
        BitConverter.GetBytes((ushort)5).CopyTo(hdr, 4);
        BitConverter.GetBytes((ushort)faceSize).CopyTo(hdr, 6);
        BitConverter.GetBytes((ushort)faceSize).CopyTo(hdr, 8);
        BitConverter.GetBytes((uint)format).CopyTo(hdr, 10);
        BitConverter.GetBytes((ushort)1).CopyTo(hdr, 16); // CubeMap surface flag (matches official PB *_Ref.i3i)
        BitConverter.GetBytes((ushort)actualMips).CopyTo(hdr, 24);
        BitConverter.GetBytes((ushort)nameBytes.Length).CopyTo(hdr, 26);

        using var ms = new MemoryStream();
        ms.Write(hdr, 0, hdr.Length);
        ms.Write(nameBytes, 0, nameBytes.Length);

        // Official PB I3IB CubeMap layout is Mip-Major: Mip0[F0..F5], Mip1[F0..F5], ...
        byte[][] curFaces = new byte[6][];
        for (int f = 0; f < 6; f++) curFaces[f] = facesBgra[f];

        int cw = faceSize;
        for (int m = 0; m < actualMips; m++)
        {
            for (int f = 0; f < 6; f++)
            {
                byte[] encoded = format switch
                {
                    I3PixelFormat.Dxt1Alpha or I3PixelFormat.Dxt1Opaque => EncodeDxt1(curFaces[f], cw, cw),
                    I3PixelFormat.Dxt5 or I3PixelFormat.Dxt5Norm        => EncodeDxt5(curFaces[f], cw, cw),
                    I3PixelFormat.Bgra32                                => curFaces[f],
                    _                                                   => EncodeDxt1(curFaces[f], cw, cw)
                };
                ms.Write(encoded, 0, encoded.Length);
            }

            if (m + 1 < actualMips)
            {
                int nw = Math.Max(1, cw / 2);
                for (int f = 0; f < 6; f++)
                    curFaces[f] = DownsampleBox2x(curFaces[f], cw, cw, nw, nw);
                cw = nw;
            }
        }
        return ms.ToArray();
    }

    private static bool HasTranslucentAlpha(byte[] bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] < 250) return true;
        }
        return false;
    }

    private static byte[] DownsampleBox2x(byte[] src, int sw, int sh, int dw, int dh)
    {
        byte[] dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            int sy0 = Math.Min(y * 2, sh - 1);
            int sy1 = Math.Min(y * 2 + 1, sh - 1);
            for (int x = 0; x < dw; x++)
            {
                int sx0 = Math.Min(x * 2, sw - 1);
                int sx1 = Math.Min(x * 2 + 1, sw - 1);
                int i00 = (sy0 * sw + sx0) * 4;
                int i10 = (sy0 * sw + sx1) * 4;
                int i01 = (sy1 * sw + sx0) * 4;
                int i11 = (sy1 * sw + sx1) * 4;
                int o = (y * dw + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    dst[o + c] = (byte)((src[i00 + c] + src[i10 + c] + src[i01 + c] + src[i11 + c] + 2) >> 2);
                }
            }
        }
        return dst;
    }

    // -----------------------------------------------------------------------
    // DXT1 / DXT3 / DXT5 Decoders
    // -----------------------------------------------------------------------
    private static byte[] DecodeDxt1(ReadOnlySpan<byte> dxt, int width, int height)
    {
        int bw = Math.Max(1, (width + 3) / 4);
        int bh = Math.Max(1, (height + 3) / 4);
        var outBgra = new byte[width * height * 4];
        Span<byte> pal = stackalloc byte[16];
        int src = 0;

        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ushort c0 = (ushort)(dxt[src] | (dxt[src + 1] << 8));
                ushort c1 = (ushort)(dxt[src + 2] | (dxt[src + 3] << 8));
                uint bits = (uint)(dxt[src + 4] | (dxt[src + 5] << 8) | (dxt[src + 6] << 16) | (dxt[src + 7] << 24));
                src += 8;

                BuildColorPalette(c0, c1, allowTransparent: true, pal);
                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) break;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        if (x >= width) break;
                        int pi = (int)((bits >> ((py * 4 + px) * 2)) & 0x3) * 4;
                        int dst = (y * width + x) * 4;
                        outBgra[dst + 0] = pal[pi + 0];
                        outBgra[dst + 1] = pal[pi + 1];
                        outBgra[dst + 2] = pal[pi + 2];
                        outBgra[dst + 3] = pal[pi + 3];
                    }
                }
            }
        }
        return outBgra;
    }

    private static byte[] DecodeDxt3(ReadOnlySpan<byte> dxt, int width, int height)
    {
        int bw = Math.Max(1, (width + 3) / 4);
        int bh = Math.Max(1, (height + 3) / 4);
        var outBgra = new byte[width * height * 4];
        Span<byte> pal = stackalloc byte[16];
        int src = 0;

        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ulong alphaBits = BitConverter.ToUInt64(dxt.Slice(src, 8));
                ushort c0 = (ushort)(dxt[src + 8] | (dxt[src + 9] << 8));
                ushort c1 = (ushort)(dxt[src + 10] | (dxt[src + 11] << 8));
                uint bits = BitConverter.ToUInt32(dxt.Slice(src + 12, 4));
                src += 16;

                BuildColorPalette(c0, c1, allowTransparent: false, pal);
                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) break;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        if (x >= width) break;
                        int idx = py * 4 + px;
                        int pi = (int)((bits >> (idx * 2)) & 0x3) * 4;
                        byte a4 = (byte)((alphaBits >> (idx * 4)) & 0xF);
                        int dst = (y * width + x) * 4;
                        outBgra[dst + 0] = pal[pi + 0];
                        outBgra[dst + 1] = pal[pi + 1];
                        outBgra[dst + 2] = pal[pi + 2];
                        outBgra[dst + 3] = (byte)((a4 << 4) | a4);
                    }
                }
            }
        }
        return outBgra;
    }

    private static byte[] DecodeDxt5(ReadOnlySpan<byte> dxt, int width, int height)
    {
        int bw = Math.Max(1, (width + 3) / 4);
        int bh = Math.Max(1, (height + 3) / 4);
        var outBgra = new byte[width * height * 4];
        Span<byte> pal = stackalloc byte[16];
        Span<byte> aPal = stackalloc byte[8];
        int src = 0;

        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                byte a0 = dxt[src];
                byte a1 = dxt[src + 1];
                ulong aBits = (ulong)dxt[src + 2] | ((ulong)dxt[src + 3] << 8) | ((ulong)dxt[src + 4] << 16) |
                              ((ulong)dxt[src + 5] << 24) | ((ulong)dxt[src + 6] << 32) | ((ulong)dxt[src + 7] << 40);
                ushort c0 = (ushort)(dxt[src + 8] | (dxt[src + 9] << 8));
                ushort c1 = (ushort)(dxt[src + 10] | (dxt[src + 11] << 8));
                uint bits = BitConverter.ToUInt32(dxt.Slice(src + 12, 4));
                src += 16;

                aPal[0] = a0;
                aPal[1] = a1;
                if (a0 > a1)
                {
                    for (int k = 1; k <= 6; k++)
                        aPal[k + 1] = (byte)(((7 - k) * a0 + k * a1 + 3) / 7);
                }
                else
                {
                    for (int k = 1; k <= 4; k++)
                        aPal[k + 1] = (byte)(((5 - k) * a0 + k * a1 + 2) / 5);
                    aPal[6] = 0;
                    aPal[7] = 255;
                }

                BuildColorPalette(c0, c1, allowTransparent: false, pal);
                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) break;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        if (x >= width) break;
                        int idx = py * 4 + px;
                        int pi = (int)((bits >> (idx * 2)) & 0x3) * 4;
                        int ai = (int)((aBits >> (idx * 3)) & 0x7);
                        int dst = (y * width + x) * 4;
                        outBgra[dst + 0] = pal[pi + 0];
                        outBgra[dst + 1] = pal[pi + 1];
                        outBgra[dst + 2] = pal[pi + 2];
                        outBgra[dst + 3] = aPal[ai];
                    }
                }
            }
        }
        return outBgra;
    }

    private static void BuildColorPalette(ushort c0, ushort c1, bool allowTransparent, Span<byte> pal)
    {
        Rgb565ToBgr(c0, out byte b0, out byte g0, out byte r0);
        Rgb565ToBgr(c1, out byte b1, out byte g1, out byte r1);
        pal[0] = b0; pal[1] = g0; pal[2] = r0; pal[3] = 255;
        pal[4] = b1; pal[5] = g1; pal[6] = r1; pal[7] = 255;

        if (!allowTransparent || c0 > c1)
        {
            pal[8]  = (byte)((2 * b0 + b1 + 1) / 3);
            pal[9]  = (byte)((2 * g0 + g1 + 1) / 3);
            pal[10] = (byte)((2 * r0 + r1 + 1) / 3);
            pal[11] = 255;
            pal[12] = (byte)((b0 + 2 * b1 + 1) / 3);
            pal[13] = (byte)((g0 + 2 * g1 + 1) / 3);
            pal[14] = (byte)((r0 + 2 * r1 + 1) / 3);
            pal[15] = 255;
        }
        else
        {
            pal[8]  = (byte)((b0 + b1) >> 1);
            pal[9]  = (byte)((g0 + g1) >> 1);
            pal[10] = (byte)((r0 + r1) >> 1);
            pal[11] = 255;
            pal[12] = 0; pal[13] = 0; pal[14] = 0; pal[15] = 0;
        }
    }

    // -----------------------------------------------------------------------
    // DXT1 & DXT5 Encoders (Bounding-box + Inset + Optimal Index Matching)
    // -----------------------------------------------------------------------
    private static byte[] EncodeDxt1(byte[] bgra, int width, int height)
    {
        int bw = Math.Max(1, (width + 3) / 4);
        int bh = Math.Max(1, (height + 3) / 4);
        byte[] dst = new byte[bw * bh * 8];
        Span<byte> block = stackalloc byte[64];
        int dstOff = 0;

        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ExtractBlock(bgra, width, height, bx * 4, by * 4, block);
                EncodeColorBlock(block, dst.AsSpan(dstOff, 8));
                dstOff += 8;
            }
        }
        return dst;
    }

    private static byte[] EncodeDxt5(byte[] bgra, int width, int height)
    {
        int bw = Math.Max(1, (width + 3) / 4);
        int bh = Math.Max(1, (height + 3) / 4);
        byte[] dst = new byte[bw * bh * 16];
        Span<byte> block = stackalloc byte[64];
        int dstOff = 0;

        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ExtractBlock(bgra, width, height, bx * 4, by * 4, block);
                EncodeAlphaBlockDxt5(block, dst.AsSpan(dstOff, 8));
                EncodeColorBlock(block, dst.AsSpan(dstOff + 8, 8));
                dstOff += 16;
            }
        }
        return dst;
    }

    private static void ExtractBlock(byte[] bgra, int width, int height, int x0, int y0, Span<byte> block)
    {
        for (int py = 0; py < 4; py++)
        {
            int sy = Math.Min(y0 + py, height - 1);
            for (int px = 0; px < 4; px++)
            {
                int sx = Math.Min(x0 + px, width - 1);
                int s = (sy * width + sx) * 4;
                int d = (py * 4 + px) * 4;
                block[d + 0] = bgra[s + 0];
                block[d + 1] = bgra[s + 1];
                block[d + 2] = bgra[s + 2];
                block[d + 3] = bgra[s + 3];
            }
        }
    }

    private static void EncodeAlphaBlockDxt5(ReadOnlySpan<byte> block, Span<byte> out8)
    {
        byte minA = 255, maxA = 0;
        for (int i = 0; i < 16; i++)
        {
            byte a = block[i * 4 + 3];
            if (a < minA) minA = a;
            if (a > maxA) maxA = a;
        }

        if (maxA == minA)
        {
            out8[0] = maxA;
            out8[1] = minA;
            for (int k = 2; k < 8; k++) out8[k] = 0;
            return;
        }

        out8[0] = maxA;
        out8[1] = minA;
        Span<byte> aPal = stackalloc byte[8];
        aPal[0] = maxA;
        aPal[1] = minA;
        for (int k = 1; k <= 6; k++)
            aPal[k + 1] = (byte)(((7 - k) * maxA + k * minA + 3) / 7);

        ulong bits = 0;
        for (int i = 0; i < 16; i++)
        {
            int a = block[i * 4 + 3];
            int bestIdx = 0;
            int bestDist = int.MaxValue;
            for (int k = 0; k < 8; k++)
            {
                int d = Math.Abs(a - aPal[k]);
                if (d < bestDist) { bestDist = d; bestIdx = k; }
            }
            bits |= ((ulong)bestIdx) << (i * 3);
        }

        for (int b = 0; b < 6; b++)
            out8[2 + b] = (byte)((bits >> (b * 8)) & 0xFF);
    }

    private static void EncodeColorBlock(ReadOnlySpan<byte> block, Span<byte> out8)
    {
        int minB = 255, minG = 255, minR = 255;
        int maxB = 0, maxG = 0, maxR = 0;

        for (int i = 0; i < 16; i++)
        {
            int b = block[i * 4 + 0], g = block[i * 4 + 1], r = block[i * 4 + 2];
            if (b < minB) minB = b; if (b > maxB) maxB = b;
            if (g < minG) minG = g; if (g > maxG) maxG = g;
            if (r < minR) minR = r; if (r > maxR) maxR = r;
        }

        // Standard 1/16 bounding-box inset reduces outlier distortion
        int inB = (maxB - minB) >> 4;
        int inG = (maxG - minG) >> 4;
        int inR = (maxR - minR) >> 4;
        minB = Math.Min(255, minB + inB); maxB = Math.Max(0, maxB - inB);
        minG = Math.Min(255, minG + inG); maxG = Math.Max(0, maxG - inG);
        minR = Math.Min(255, minR + inR); maxR = Math.Max(0, maxR - inR);

        ushort c0 = BgrToRgb565((byte)maxB, (byte)maxG, (byte)maxR);
        ushort c1 = BgrToRgb565((byte)minB, (byte)minG, (byte)minR);
        if (c0 < c1) (c0, c1) = (c1, c0);
        if (c0 == c1)
        {
            out8[0] = (byte)(c0 & 0xFF); out8[1] = (byte)(c0 >> 8);
            out8[2] = (byte)(c1 & 0xFF); out8[3] = (byte)(c1 >> 8);
            out8[4] = out8[5] = out8[6] = out8[7] = 0;
            return;
        }

        Span<byte> pal = stackalloc byte[16];
        BuildColorPalette(c0, c1, allowTransparent: false, pal);

        uint bits = 0;
        for (int i = 0; i < 16; i++)
        {
            int b = block[i * 4 + 0], g = block[i * 4 + 1], r = block[i * 4 + 2];
            int bestIdx = 0;
            int bestErr = int.MaxValue;
            for (int k = 0; k < 4; k++)
            {
                int db = b - pal[k * 4 + 0];
                int dg = g - pal[k * 4 + 1];
                int dr = r - pal[k * 4 + 2];
                int err = dr * dr * 3 + dg * dg * 6 + db * db;
                if (err < bestErr) { bestErr = err; bestIdx = k; }
            }
            bits |= ((uint)bestIdx) << (i * 2);
        }

        out8[0] = (byte)(c0 & 0xFF);
        out8[1] = (byte)(c0 >> 8);
        out8[2] = (byte)(c1 & 0xFF);
        out8[3] = (byte)(c1 >> 8);
        out8[4] = (byte)(bits & 0xFF);
        out8[5] = (byte)((bits >> 8) & 0xFF);
        out8[6] = (byte)((bits >> 16) & 0xFF);
        out8[7] = (byte)((bits >> 24) & 0xFF);
    }

    private static void Rgb565ToBgr(ushort c, out byte b, out byte g, out byte r)
    {
        int r5 = (c >> 11) & 0x1F;
        int g6 = (c >> 5) & 0x3F;
        int b5 = c & 0x1F;
        r = (byte)((r5 * 255 + 15) / 31);
        g = (byte)((g6 * 255 + 31) / 63);
        b = (byte)((b5 * 255 + 15) / 31);
    }

    private static ushort BgrToRgb565(byte b, byte g, byte r) =>
        (ushort)(((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3));
}
