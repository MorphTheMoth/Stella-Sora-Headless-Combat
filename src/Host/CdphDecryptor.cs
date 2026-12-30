using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Pure C# port of decompilation/hotfix/scripts/cdph_dump.py.
/// Decrypts CodePhilosophy CDPH v1 protected HybridCLR Hotfix.dll directly in memory
/// and emits a CoreCLR-loadable PE32 IL-only DLL with valid headers.
/// </summary>
public static class CdphDecryptor
{
    private readonly struct OpEntry
    {
        public readonly string Kind;
        public readonly uint C1;
        public readonly int K;
        public readonly int C2;

        public OpEntry(string kind, uint c1, int k, int c2)
        {
            Kind = kind;
            C1 = c1;
            K = k;
            C2 = c2;
        }
    }

    public static byte[] DecryptFile(string hotfixDllPath, string opstableJsonPath)
    {
        byte[] img = File.ReadAllBytes(hotfixDllPath);
        if (img.Length >= 4 && img[0] == (byte)'M' && img[1] == (byte)'Z')
        {
            // Already a decrypted PE DLL; just normalize headers.
            return PeHeaderFixer.Fix(img);
        }
        return Decrypt(img, opstableJsonPath);
    }

    public static byte[] Decrypt(byte[] img, string opstableJsonPath)
    {
        if (img.Length < 0x110 || Encoding.ASCII.GetString(img, 0, 4) != "CDPH")
            throw new InvalidDataException("Input is not a CDPH-protected assembly.");

        uint ver = BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(4, 4));
        if (ver != 1)
            throw new InvalidDataException($"Unsupported CDPH version: {ver}");

        byte[] key = new byte[256];
        Buffer.BlockCopy(img, 16, key, 0, 256);

        byte[][] instrs = new byte[8][];
        int off = 0x110;
        for (int i = 0; i < 8; i++)
        {
            int ln = (int)BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(off, 4));
            instrs[i] = new byte[ln];
            Buffer.BlockCopy(img, off + 4, instrs[i], 0, ln);
            off = (off + 4 + ln + 3) & ~3;
        }
        int cli = off;

        OpEntry[] ops = LoadOpstable(opstableJsonPath);

        // Key check: first 16 bytes decrypt to "Hello, HybridCLR" using [~0, ~1, ...].
        byte[] check = new byte[16];
        Buffer.BlockCopy(img, cli, check, 0, 16);
        byte[] table = new byte[256];
        for (int i = 0; i < 256; i++) table[i] = (byte)(~i);
        DecryptBlockInPlace(check, 0, 16, key, table, ops);
        if (Encoding.ASCII.GetString(check) != "Hello, HybridCLR")
            throw new InvalidDataException("CDPH key check failed (opstable.json may be stale for this GameAssembly/Hotfix build).");

        uint entryPoint = BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(cli + 0x10, 4));
        int mdRva = (int)BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(cli + 0x14, 4));
        int mdSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(cli + 0x18, 4));
        int nsec = (int)BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(cli + 0x1c, 4));

        var secs = new (int foff, int size)[nsec];
        int p = cli + 0x28;
        int imageEnd = 0;
        for (int i = 0; i < nsec; i++)
        {
            int foff = (int)BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(p, 4));
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(p + 4, 4));
            secs[i] = (foff, size);
            if (foff + size > imageEnd) imageEnd = foff + size;
            p += 16;
        }

        byte[] image = new byte[imageEnd];
        foreach (var (foff, size) in secs)
        {
            Buffer.BlockCopy(img, foff, image, foff, size);
        }

        byte[] meta = new byte[mdSize];
        Buffer.BlockCopy(image, mdRva, meta, 0, mdSize);

        // Layer 1: bulk decrypt 4 metadata streams (0x100-byte chunks).
        var streams = ParseStreams(meta);
        foreach (var (name, vec) in new[] { ("#~", 5), ("#Strings", 1), ("#US", 3), ("#Blob", 2) })
        {
            var (soff, ssize) = streams[name];
            DecryptChunkedInPlace(meta, soff, ssize, 0x100, key, instrs[vec], ops);
        }

        // Layer 2: per-string #US bodies (vec[4], 0x10-byte chunks).
        {
            var (soff, ssize) = streams["#US"];
            int end = soff + ssize;
            int i = soff;
            while (i + 1 < end)
            {
                byte v = meta[i];
                int i2, ln;
                if (v < 0x80)
                {
                    i2 = i + 1;
                    ln = v;
                }
                else if (v < 0xc0)
                {
                    i2 = i + 2;
                    ln = ((v & 0x3f) << 8) | meta[i + 1];
                }
                else
                {
                    if (i + 4 > end) break;
                    i2 = i + 4;
                    ln = ((v & 0x1f) << 24) | (meta[i + 1] << 16) | (meta[i + 2] << 8) | meta[i + 3];
                }
                if (i2 + ln > end) break;
                if (ln > 0)
                    DecryptChunkedInPlace(meta, i2, ln, 0x10, key, instrs[4], ops);
                i = i2 + ln;
            }
        }

        // Parse #~ table header.
        var (tOff, _) = streams["#~"];
        byte heapSizes = meta[tOff + 6];
        ulong valid = BinaryPrimitives.ReadUInt64LittleEndian(meta.AsSpan(tOff + 8, 8));
        var rows = new int[64];
        int idx = tOff + 24;
        for (int tid = 0; tid < 64; tid++)
        {
            if (((valid >> tid) & 1UL) != 0)
            {
                rows[tid] = (int)BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(idx, 4));
                idx += 4;
            }
        }
        int rowBase = idx;

        int Hs(int bit) => (heapSizes & bit) != 0 ? 4 : 2;
        int TabIdx(int tid) => rows[tid] >= 0x10000 ? 4 : 2;
        int Coded(int bits, params int[] tabs)
        {
            int max = 0;
            foreach (int t in tabs)
                if (rows[t] > max) max = rows[t];
            return max >= (0x10000 >> bits) ? 4 : 2;
        }

        int rs0 = 2 + Hs(1) + Hs(2) + 2 + 2;
        int rs1 = Coded(2, 0x00, 0x1a, 0x23, 0x01) + Hs(1) + Hs(1);
        int rs2 = 4 + Hs(1) + Hs(1) + Coded(2, 0x01, 0x02, 0x1b) + TabIdx(0x04) + TabIdx(0x06);
        int rs4 = 2 + Hs(1) + Hs(4);
        int rs6 = 4 + 2 + 2 + Hs(1) + Hs(4) + TabIdx(0x08);

        int tdBase = rowBase + rows[0] * rs0 + rows[1] * rs1;
        // Layer 3: per-row TypeDef decryption (vec[6], modulus = row size).
        for (int r = 0; r < rows[2]; r++)
        {
            DecryptBlockInPlace(meta, tdBase + r * rs2, rs2, key, instrs[6], ops);
        }

        // Layer 4: per-method IL code (vec[7], 0x10-byte chunks).
        int mdBase = tdBase + rows[2] * rs2 + rows[3] * 0 + rows[4] * rs4;
        var seenRvas = new HashSet<int>();
        for (int r = 0; r < rows[6]; r++)
        {
            int rva = (int)BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(mdBase + r * rs6, 4));
            if (rva == 0 || !seenRvas.Add(rva))
                continue;
            DecryptMethodBody(image, imageEnd, rva, key, instrs[7], ops);
        }

        // Commit decrypted metadata back into image.
        Buffer.BlockCopy(meta, 0, image, mdRva, mdSize);

        // Reconstruct PE32 with valid aligned headers & COMIMAGE_FLAGS_ILONLY = 1.
        return ReconstructPe(image, imageEnd, mdRva, mdSize, entryPoint);
    }

    private static void DecryptMethodBody(byte[] image, int imageEnd, int rva, byte[] key, byte[] opcodes, OpEntry[] ops)
    {
        if (rva + 1 > imageEnd) return;
        byte b0 = image[rva];
        int cs, codeOff;
        if ((b0 & 0x03) == 0x02)
        {
            cs = b0 >> 2;
            codeOff = rva + 1;
        }
        else
        {
            int headerLen = ((BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(rva, 2)) >> 12) & 0xF) * 4;
            if (rva + headerLen + 4 > imageEnd) return;
            cs = (int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(rva + 4, 4));
            codeOff = rva + headerLen;
        }
        if (cs <= 0 || codeOff + cs > imageEnd) return;
        DecryptChunkedInPlace(image, codeOff, cs, 0x10, key, opcodes, ops);
    }

    private static byte[] ReconstructPe(byte[] image, int imageEnd, int mdRva, int mdSize, uint entryPoint)
    {
        const int sectionRva = 0x400;
        int end = Math.Max(imageEnd, mdRva + mdSize);
        int rawUnaligned = end - sectionRva;
        int rawSize = (rawUnaligned + 0x1FF) & ~0x1FF;
        int totalSize = sectionRva + rawSize;

        byte[] pe = new byte[totalSize];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x3c, 4), 0x80);

        pe[0x80] = (byte)'P';
        pe[0x81] = (byte)'E';
        int coff = 0x84;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 0, 2), 0x14c);   // x86
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 2, 2), 1);       // 1 section
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 16, 2), 0xe0);   // optional header size
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 18, 2), 0x2102); // DLL | 32BIT | EXEC

        int opt = coff + 20; // 0x98
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 0, 2), 0x10b);       // PE32
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 4, 4), (uint)rawSize);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 20, 4), sectionRva); // BaseOfCode
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 24, 4), 0);          // BaseOfData
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 28, 4), 0x10000000); // ImageBase (64KB aligned)
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 32, 4), 0x200);      // SectionAlignment
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 36, 4), 0x200);      // FileAlignment
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 40, 2), 4);          // OS major
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 48, 2), 4);          // Subsys major
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 56, 4), (uint)totalSize); // SizeOfImage
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 60, 4), sectionRva);      // SizeOfHeaders
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 68, 2), 2);          // GUI
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 70, 2), 0x8160);     // DllCharacteristics
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 92, 4), 16);         // NumberOfRvaAndSizes

        int dd = opt + 96;
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(dd + 14 * 8, 4), sectionRva);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(dd + 14 * 8 + 4, 4), 0x48);

        int sec = opt + 0xe0; // 0x178
        Encoding.ASCII.GetBytes(".text").CopyTo(pe, sec);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sec + 8, 4), (uint)rawUnaligned);  // VirtualSize
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sec + 12, 4), sectionRva);         // VirtualAddress
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sec + 16, 4), (uint)rawSize);      // SizeOfRawData
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sec + 20, 4), sectionRva);         // PointerToRawData
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sec + 36, 4), 0x60000020);         // CODE | EXEC | READ

        // COR20 header at RVA 0x400.
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionRva + 0x00, 4), 0x48);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(sectionRva + 0x04, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(sectionRva + 0x06, 2), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionRva + 0x08, 4), (uint)mdRva);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionRva + 0x0c, 4), (uint)mdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionRva + 0x10, 4), 1); // COMIMAGE_FLAGS_ILONLY
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionRva + 0x14, 4), entryPoint);

        // Identity-mapped decrypted payload starting at 0x490.
        if (imageEnd > 0x490)
            Buffer.BlockCopy(image, 0x490, pe, 0x490, imageEnd - 0x490);

        return pe;
    }

    private static Dictionary<string, (int off, int size)> ParseStreams(byte[] meta)
    {
        if (meta[0] != 'B' || meta[1] != 'S' || meta[2] != 'J' || meta[3] != 'B')
            throw new InvalidDataException("Metadata root magic mismatch.");
        int vlen = (int)BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(12, 4));
        int nstreams = BinaryPrimitives.ReadUInt16LittleEndian(meta.AsSpan(16 + vlen + 2, 2));
        int sp = 16 + vlen + 4;
        var outMap = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        for (int s = 0; s < nstreams; s++)
        {
            int soff = (int)BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(sp, 4));
            int ssize = (int)BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(sp + 4, 4));
            int nul = Array.IndexOf(meta, (byte)0, sp + 8, 32);
            string name = Encoding.ASCII.GetString(meta, sp + 8, nul - (sp + 8));
            outMap[name] = (soff, ssize);
            sp += 8 + ((name.Length + 1 + 3) & ~3);
        }
        return outMap;
    }

    private static OpEntry[] LoadOpstable(string path)
    {
        var obj = JObject.Parse(File.ReadAllText(path));
        var ops = new OpEntry[256];
        foreach (var prop in obj.Properties())
        {
            int code = int.Parse(prop.Name);
            var arr = (JArray)prop.Value;
            ops[code] = new OpEntry(
                arr[0].Value<string>(),
                arr[1].Value<uint>(),
                arr[2].Value<int>(),
                arr[3].Value<int>());
        }
        return ops;
    }

    private static void DecryptChunkedInPlace(byte[] buf, int offset, int length, int blockLen, byte[] key, byte[] opcodes, OpEntry[] ops)
    {
        for (int pos = 0; pos < length; pos += blockLen)
        {
            int chunk = Math.Min(blockLen, length - pos);
            DecryptBlockInPlace(buf, offset + pos, chunk, key, opcodes, ops);
        }
    }

    private static void DecryptBlockInPlace(byte[] buf, int offset, int len, byte[] key, byte[] opcodes, OpEntry[] ops)
    {
        uint un = (uint)len;
        for (int j = 0; j < opcodes.Length; j++)
        {
            ref readonly var op = ref ops[opcodes[j]];
            switch (op.Kind)
            {
                case "xor":
                {
                    int i = (int)(op.C1 % un);
                    buf[offset + i] ^= (byte)(key[op.K] ^ (op.C2 & 0xFF));
                    break;
                }
                case "xor_direct":
                {
                    int i = (int)(op.C1 % un);
                    buf[offset + i] ^= key[op.K];
                    break;
                }
                case "not_xor":
                {
                    int i = (int)(op.C1 % un);
                    buf[offset + i] = (byte)(~buf[offset + i] ^ key[op.K]);
                    break;
                }
                case "combined":
                {
                    int i1 = (int)(op.C1 % un);
                    int i2 = (int)(unchecked((uint)(key[op.K] + op.C2)) % un);
                    byte t = (byte)(buf[offset + i2] - 1);
                    buf[offset + i1] = (byte)(buf[offset + i1] - t);
                    buf[offset + i2] = t;
                    break;
                }
                case "addconst":
                {
                    int i = (int)(op.C1 % un);
                    buf[offset + i] = (byte)(buf[offset + i] + ((op.C2 & 0xFF) - key[op.K]));
                    break;
                }
                case "swap":
                {
                    int i1 = (int)(op.C1 % un);
                    int i2 = (int)(unchecked((uint)(key[op.K] + op.C2)) % un);
                    (buf[offset + i1], buf[offset + i2]) = (buf[offset + i2], buf[offset + i1]);
                    break;
                }
                case "ror":
                {
                    int i = (int)(op.C1 % un);
                    int r = (key[op.K] + op.C2) & 7;
                    byte v = buf[offset + i];
                    buf[offset + i] = (byte)((v >> r) | (v << (8 - r)));
                    break;
                }
                default:
                    throw new InvalidDataException($"Unknown CDPH op kind: {op.Kind}");
            }
        }
    }
}
