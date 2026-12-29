using System.IO;

namespace PBShowroomStudio.Core;

/// <summary>
/// Point Blank PFN3 / IIA2 keytable chunk cipher (groups 1..3, 4096 * 3 bytes).
/// Matches PointBlank.exe 0x00447190 / 0x00464D70 used by i3IndexArray::OnLoad.
/// </summary>
public static class Pfn3Cipher
{
    public const int KeyTableSize = 4096 * 3;
    private static readonly byte[] V95Base =
    {
        0x01, 0x11, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71,
        0x81, 0x91, 0xA1, 0xB1, 0xC1, 0xD1, 0xE1, 0xF1
    };

    private static byte[]? _cachedKeyTable;
    private static bool _loaded;

    public static byte[]? GetKeyTable()
    {
        if (_loaded) return _cachedKeyTable;
        _loaded = true;

        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "Resources", "i3pack_keys.bin"),
            @"D:\PointBlank Lotus\Tools\I3PackStringTool\Resources\i3pack_keys.bin",
            @"D:\PointBlank Lotus\_work\emote_phase2\pfn3_keytable.bin"
        };
        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;
            byte[] data = File.ReadAllBytes(path);
            if (data.Length == KeyTableSize)
            {
                _cachedKeyTable = data;
                return _cachedKeyTable;
            }
        }
        return null;
    }

    public static bool IsEncryptedMask(ushort mask16)
    {
        int grp = (mask16 >> 8) & 0xFF;
        return grp is >= 1 and <= 3;
    }

    public static byte[] DecryptIia2Indices(ReadOnlySpan<byte> src, ushort mask16)
    {
        if (!IsEncryptedMask(mask16)) return src.ToArray();
        byte[]? keyTable = GetKeyTable();
        if (keyTable == null) return src.ToArray();

        int grp = (mask16 >> 8) & 0xFF;
        int idx = mask16 & 0xFF;
        int koff = 4096 * (grp - 1) + 16 * idx;
        ReadOnlySpan<byte> k = keyTable.AsSpan(koff, 16);

        int n = src.Length;
        byte v93 = (byte)(n & 0xFF);

        Span<byte> v20 = stackalloc byte[16];
        Span<byte> v21 = stackalloc byte[16];
        Span<byte> v26 = stackalloc byte[16];
        Span<byte> v31 = stackalloc byte[16];
        Span<byte> v32 = stackalloc byte[16];
        Span<byte> v40 = stackalloc byte[16];
        Span<byte> v41 = stackalloc byte[16];
        Span<byte> v42 = stackalloc byte[16];
        Span<byte> v47 = stackalloc byte[16];
        Span<byte> v52 = stackalloc byte[16];
        Span<byte> v58 = stackalloc byte[16];
        Span<byte> v65 = stackalloc byte[16];
        Span<byte> v66 = stackalloc byte[16];
        Span<byte> v68 = stackalloc byte[16];
        Span<byte> v71 = stackalloc byte[16];
        Span<byte> v73 = stackalloc byte[16];
        Span<byte> v80 = stackalloc byte[16];
        Span<byte> v80n = stackalloc byte[16];

        for (int c = 0; c < 16; c++)
        {
            byte b95 = V95Base[c];
            v20[c] = (byte)(b95 + 1);
            v21[c] = (byte)(v20[c] + 1);
            v26[c] = (byte)(v93 - v21[c]);
            v31[c] = (byte)(v21[c] + 1);
            v32[c] = (byte)(v31[c] + 1);
            v40[c] = (byte)(v32[c] + 1);
            v41[c] = (byte)(v40[c] + 1);
            v42[c] = (byte)(v41[c] + 1);
            v47[c] = (byte)(v42[c] + 1);
            v52[c] = (byte)(v47[c] + 1);
            v58[c] = (byte)(v52[c] + 1);
            v65[c] = (byte)(v58[c] ^ v93);
            v66[c] = (byte)(v58[c] + 1);
            v68[c] = (byte)(v66[c] + 1);
            v71[c] = (byte)(v68[c] + v93);
            v73[c] = (byte)(v68[c] + 1);
            v80[c] = (byte)(v73[c] + 1);
            v80n[c] = (byte)(v80[c] + 1);
        }

        byte[] output = new byte[n];
        byte[] buf = new byte[256];
        byte[] mat = new byte[256];
        byte[] dst = new byte[256];

        int pos = 0;
        while (pos < n)
        {
            int blk = Math.Min(256, n - pos);
            Array.Clear(buf);
            src.Slice(pos, blk).CopyTo(buf);

            for (int r = 0; r < 16; r++)
                for (int c = 0; c < 16; c++)
                    mat[c * 16 + r] = buf[r * 16 + c];

            for (int c = 0; c < 16; c++)
            {
                mat[0 * 16 + c]  = (byte)((byte)(mat[0 * 16 + c] - k[0]) ^ V95Base[c]);
                mat[1 * 16 + c]  = (byte)((byte)(mat[1 * 16 + c] - k[1] - V95Base[c]) ^ v20[c]);
                mat[2 * 16 + c]  = (byte)((byte)(mat[2 * 16 + c] - k[2] + v20[c]) ^ v21[c]);
                mat[3 * 16 + c]  = (byte)((byte)(mat[3 * 16 + c] - k[3] - v26[c]) ^ v31[c]);
                mat[4 * 16 + c]  = (byte)((byte)(mat[4 * 16 + c] - k[4] + (byte)(v93 - v31[c])) ^ v32[c]);
                mat[5 * 16 + c]  = (byte)((byte)(mat[5 * 16 + c] - k[5] - v93) ^ v40[c]);
                mat[6 * 16 + c]  = (byte)((byte)(mat[6 * 16 + c] - k[6] + v93) ^ v41[c]);
                mat[7 * 16 + c]  = (byte)((byte)((mat[7 * 16 + c] ^ v93) - k[7]) ^ v42[c]);
                mat[8 * 16 + c]  = (byte)((byte)((mat[8 * 16 + c] ^ v42[c]) - k[8]) ^ v47[c]);
                mat[9 * 16 + c]  = (byte)((byte)((mat[9 * 16 + c] ^ (byte)(v93 - v47[c])) - k[9]) ^ v52[c]);
                mat[10 * 16 + c] = (byte)((byte)(mat[10 * 16 + c] - k[10] - (byte)(v52[c] ^ v93)) ^ v58[c]);
                mat[11 * 16 + c] = (byte)((byte)(mat[11 * 16 + c] - k[11] + v65[c]) ^ v66[c]);
                mat[12 * 16 + c] = (byte)((byte)((mat[12 * 16 + c] ^ (byte)(v66[c] ^ v93)) - k[12]) ^ v68[c]);
                mat[13 * 16 + c] = (byte)((byte)(mat[13 * 16 + c] - k[13] - v71[c]) ^ v73[c]);
                mat[14 * 16 + c] = (byte)((byte)(mat[14 * 16 + c] - k[14] + (byte)(v73[c] + v93)) ^ v80[c]);
                mat[15 * 16 + c] = (byte)((byte)(((byte)(v80[c] + v93) ^ mat[15 * 16 + c]) - k[15]) ^ v80n[c]);
            }

            for (int r = 0; r < 16; r++)
                for (int c = 0; c < 16; c++)
                    dst[r * 16 + c] = mat[c * 16 + r];

            Buffer.BlockCopy(dst, 0, output, pos, blk);
            pos += blk;
        }
        return output;
    }

    private const int Pfn3EntrySize = 0x5C;
    private const uint FlagEncrypted = 0x08000000u;

    /// <summary>
    /// Reads all files from a Point Blank .i3Pack archive (supports both RAW and PFN3-encrypted entries).
    /// </summary>
    public static Dictionary<string, byte[]> ExtractPfn3Pack(string packPath)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(packPath)) return result;

        byte[] pb = File.ReadAllBytes(packPath);
        if (pb.Length < 64) return result;

        uint dirCnt = BitConverter.ToUInt32(pb, 32);
        ulong dirOff = BitConverter.ToUInt64(pb, 36);

        for (int n = 0; n < dirCnt; n++)
        {
            int eo = (int)dirOff + n * 28;
            if (eo + 28 > pb.Length) break;
            ulong nodeOff = BitConverter.ToUInt64(pb, eo + 12);
            ulong nodeSz = BitConverter.ToUInt64(pb, eo + 20);
            if (nodeOff + nodeSz > (ulong)pb.Length || nodeSz < 16) continue;

            byte[] node = pb[(int)nodeOff..(int)(nodeOff + nodeSz)];
            int tpos = IndexOfSignature(node, 0x334E5254u); // "TRN3"
            int mpos = tpos >= 0 ? tpos + 0x4C : -1;
            if (mpos < 0 || mpos + 10 > node.Length) continue;

            byte[] hdrDec = RorBuf(node.AsSpan(mpos, 8), 3);
            if (hdrDec[0] != 'P' || hdrDec[1] != 'F' || hdrDec[2] != 'N' || hdrDec[3] != '3') continue;
            uint fileCnt = BitConverter.ToUInt32(hdrDec, 4);
            ushort mask16 = BitConverter.ToUInt16(node, mpos + 8);
            int tblOff = mpos + 10;
            if (tblOff + (long)fileCnt * Pfn3EntrySize > node.Length) continue;

            for (int f = 0; f < fileCnt; f++)
            {
                byte[] ent = DecryptIia2Indices(node.AsSpan(tblOff + f * Pfn3EntrySize, Pfn3EntrySize), mask16);
                int z = Array.IndexOf(ent, (byte)0, 0, 64);
                string fname = System.Text.Encoding.ASCII.GetString(ent, 0, z >= 0 ? z : 64);
                uint attr = BitConverter.ToUInt32(ent, 0x40);
                ushort w46 = BitConverter.ToUInt16(ent, 0x46);
                ushort w48 = BitConverter.ToUInt16(ent, 0x48);
                ushort w4a = BitConverter.ToUInt16(ent, 0x4A);
                ushort w50 = BitConverter.ToUInt16(ent, 0x50);

                uint foff = ((uint)w48 << 16) | w50;
                uint fsize = ((uint)w4a << 16) | w46;
                if (foff + (ulong)fsize > (ulong)pb.Length) continue;

                byte[] raw = pb[(int)foff..(int)(foff + fsize)];
                if ((attr & 0x08010000u) == 0x08010000u && IsEncryptedMask((ushort)(attr & 0xFFFF)))
                {
                    result[fname] = DecryptChunked64K(raw, (ushort)(attr & 0xFFFF));
                }
                else
                {
                    result[fname] = raw;
                }
            }
        }
        return result;
    }

    private static byte[] DecryptChunked64K(byte[] raw, ushort mask16)
    {
        if (!IsEncryptedMask(mask16)) return raw;
        byte[] outBuf = new byte[raw.Length];
        const int chunk = 65536;
        for (int off = 0; off < raw.Length; off += chunk)
        {
            int len = Math.Min(chunk, raw.Length - off);
            byte[] dec = DecryptIia2Indices(raw.AsSpan(off, len), mask16);
            Buffer.BlockCopy(dec, 0, outBuf, off, len);
        }
        return outBuf;
    }

    private static int IndexOfSignature(byte[] data, uint sig)
    {
        byte b0 = (byte)(sig & 0xFF);
        byte b1 = (byte)((sig >> 8) & 0xFF);
        byte b2 = (byte)((sig >> 16) & 0xFF);
        byte b3 = (byte)((sig >> 24) & 0xFF);
        for (int i = 0; i <= data.Length - 4; i++)
            if (data[i] == b0 && data[i + 1] == b1 && data[i + 2] == b2 && data[i + 3] == b3)
                return i;
        return -1;
    }

    private static byte[] RorBuf(ReadOnlySpan<byte> buf, int shift)
    {
        int n = buf.Length;
        byte[] res = new byte[n];
        int inv = 8 - shift;
        byte last = buf[n - 1];
        for (int i = n - 1; i > 0; i--)
            res[i] = (byte)((buf[i] >> shift) | (buf[i - 1] << inv));
        res[0] = (byte)((buf[0] >> shift) | (last << inv));
        return res;
    }
}
