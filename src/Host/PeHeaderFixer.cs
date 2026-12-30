using System;
using System.Buffers.Binary;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Fixes the PE32 OptionalHeader off-by-4 alignment bug emitted by cdph_dump.py
/// and sets COMIMAGE_FLAGS_ILONLY = 1 so CoreCLR loads Hotfix.dec.dll via LoadFromStream.
/// </summary>
public static class PeHeaderFixer
{
    public static byte[] Fix(byte[] raw)
    {
        int alignedLen = (raw.Length + 0x1FF) & ~0x1FF;
        byte[] buf = new byte[alignedLen];
        Buffer.BlockCopy(raw, 0, buf, 0, raw.Length);

        int peOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0x3c, 4));
        int opt = peOff + 24;
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(opt, 2));
        if (magic != 0x10b)
            return buf; // Only patch PE32.

        int sec = opt + 0xe0;
        uint secRawPtr = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(sec + 20, 4));
        if (secRawPtr == 0x400)
        {
            uint rawSize = (uint)(alignedLen - 0x400);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 4, 4), rawSize);       // SizeOfCode
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 24, 4), 0);            // BaseOfData
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 28, 4), 0x10000000);   // ImageBase
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 32, 4), 0x200);        // SectionAlignment
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 36, 4), 0x200);        // FileAlignment
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 56, 4), (uint)alignedLen); // SizeOfImage
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(sec + 16, 4), rawSize);      // SizeOfRawData

            uint cliRva = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(opt + 96 + 14 * 8, 4));
            if (cliRva + 0x14 <= (uint)buf.Length)
            {
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan((int)cliRva + 0x10, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan((int)cliRva + 0x10, 4), flags | 1u);
            }
        }

        return buf;
    }
}
