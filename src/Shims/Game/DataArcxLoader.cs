using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using K4os.Compression.LZ4;

/// <summary>
/// Direct 3-layer reader for Persistent_Store/Tables/data.arcx:
///   Layer 1: .arcx archive (\x1aBAR v102, flag 0x111, XOR key, LZ4 block, XXHash64 index)
///   Layer 2: per-file XXTEA (key = MD5(int32 65025))
///   Layer 3: bin/*.bytes framing (magic 0x39354, version "0.1.0.2", PK/keyType/rowCount)
/// </summary>
public sealed class DataArcxLoader : IDisposable
{
    private const uint ArcxMagic = 0x5241421Au;
    private const int FlagHeaderCompress = 1;
    private const int FlagHeaderEncrypted = 16;
    private const int FlagEntryCompress = 256;
    private const int FlagEntryEncrypted = 4096;
    private const uint XxteaDelta = 0x9E3779B9u;

    private static readonly byte[] ArchiveKey = Encoding.UTF8.GetBytes("&^^%#$#_$!@![]<_>?GHBFR_7481SDR_");
    private static readonly uint[] XxteaKeyWords = BuildXxteaKeyWords();

    private readonly FileStream _stream;
    private readonly int _flag;
    private readonly Dictionary<ulong, (uint offset, uint originSize, uint size)> _entries = new();

    public int EntryCount => _entries.Count;

    public DataArcxLoader(string arcxPath)
    {
        if (!File.Exists(arcxPath))
            throw new FileNotFoundException($"data.arcx not found: {arcxPath}", arcxPath);

        _stream = File.OpenRead(arcxPath);
        Span<byte> hdr = stackalloc byte[24];
        _stream.ReadExactly(hdr);

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
        if (magic != ArcxMagic)
            throw new InvalidDataException($"Invalid .arcx magic: 0x{magic:X8}");

        // version = hdr[4..8] (102)
        _flag = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        int originSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);
        int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr[16..20]);
        int entryCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr[20..24]);

        byte[] dirRaw = new byte[size];
        _stream.ReadExactly(dirRaw);

        if ((_flag & FlagHeaderEncrypted) != 0)
            XorInPlace(dirRaw, ArchiveKey);

        byte[] dir = dirRaw;
        if ((_flag & FlagHeaderCompress) != 0)
        {
            dir = new byte[originSize];
            int decoded = LZ4Codec.Decode(dirRaw, 0, dirRaw.Length, dir, 0, originSize);
            if (decoded != originSize)
                throw new InvalidDataException($"Directory LZ4 decode mismatch: {decoded} != {originSize}");
        }

        for (int i = 0; i < entryCount; i++)
        {
            int off = i * 20;
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(dir.AsSpan(off, 8));
            uint entryOff = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(off + 8, 4));
            uint entryOrig = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(off + 12, 4));
            uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(off + 16, 4));
            _entries[hash] = (entryOff, entryOrig, entrySize);
        }
    }

    public bool Exists(string filepath) => _entries.ContainsKey(HashPath(filepath));

    public byte[] ReadRawDecrypted(string filepath)
    {
        ulong hash = HashPath(filepath);
        if (!_entries.TryGetValue(hash, out var entry))
            return null;

        byte[] raw = new byte[entry.size];
        lock (_stream)
        {
            _stream.Position = entry.offset;
            _stream.ReadExactly(raw);
        }

        if ((_flag & FlagEntryEncrypted) != 0)
            XorInPlace(raw, ArchiveKey);

        byte[] payload = raw;
        if ((_flag & FlagEntryCompress) != 0)
        {
            payload = new byte[entry.originSize];
            int decoded = LZ4Codec.Decode(raw, 0, raw.Length, payload, 0, (int)entry.originSize);
            if (decoded != entry.originSize)
                throw new InvalidDataException($"Entry LZ4 decode mismatch for {filepath}: {decoded} != {entry.originSize}");
        }

        return XxteaDecrypt(payload, XxteaKeyWords);
    }

    public string ReadTextDecrypted(string filepath)
    {
        byte[] data = ReadRawDecrypted(filepath);
        if (data == null) return null;
        int start = 0;
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            start = 3;
        return Encoding.UTF8.GetString(data, start, data.Length - start);
    }

    public void Dispose() => _stream?.Dispose();

    private static ulong HashPath(string filepath)
    {
        string norm = filepath.ToLowerInvariant().Replace('\\', '/');
        byte[] bytes = Encoding.UTF8.GetBytes(norm);
        return XxHash64.HashToUInt64(bytes, 0);
    }

    private static void XorInPlace(byte[] data, byte[] key)
    {
        int klen = key.Length;
        for (int i = 0; i < data.Length; i++)
            data[i] ^= key[i % klen];
    }

    private static uint[] BuildXxteaKeyWords()
    {
        byte[] seed = BitConverter.GetBytes(0xFF * 0xFF); // 65025
        byte[] md5 = MD5.HashData(seed);
        var k = new uint[4];
        for (int i = 0; i < 4; i++)
            k[i] = BinaryPrimitives.ReadUInt32LittleEndian(md5.AsSpan(i * 4, 4));
        return k;
    }

    private static byte[] XxteaDecrypt(byte[] data, uint[] k)
    {
        if (data == null || data.Length == 0) return data;
        int n = data.Length / 4;
        if (n < 2) return data;

        uint[] v = new uint[n];
        for (int i = 0; i < n; i++)
            v[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4, 4));

        int rounds = 6 + 52 / n;
        uint sum = unchecked((uint)(rounds * XxteaDelta));
        uint y = v[0];

        unchecked
        {
            while (sum != 0)
            {
                uint e = (sum >> 2) & 3;
                int p;
                uint z;
                for (p = n - 1; p > 0; p--)
                {
                    z = v[p - 1];
                    v[p] -= (((z >> 5) ^ (y << 2)) + ((y >> 3) ^ (z << 4))) ^ ((sum ^ y) + (k[(p & 3) ^ e] ^ z));
                    y = v[p];
                }
                z = v[n - 1];
                v[0] -= (((z >> 5) ^ (y << 2)) + ((y >> 3) ^ (z << 4))) ^ ((sum ^ y) + (k[(0 & 3) ^ e] ^ z));
                y = v[0];
                sum -= XxteaDelta;
            }
        }

        // Last uint32 holds original plaintext length.
        int maxBytes = (n - 1) * 4;
        uint origLen = v[n - 1];
        if (origLen > (uint)maxBytes)
            origLen = (uint)maxBytes;

        byte[] outBytes = new byte[origLen];
        int copyWords = (int)(origLen / 4);
        for (int i = 0; i < copyWords; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(i * 4, 4), v[i]);
        int rem = (int)(origLen % 4);
        if (rem > 0)
        {
            Span<byte> tail = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(tail, v[copyWords]);
            tail[..rem].CopyTo(outBytes.AsSpan(copyWords * 4, rem));
        }
        return outBytes;
    }
}
