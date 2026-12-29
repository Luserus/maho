using System;
using System.Buffers.Binary;

namespace EishoCodec;

/// <summary>
/// Centralized format branding, magic bytes, section FourCCs, extensions, and hashing helpers for Eisho.
/// </summary>
public static class EishoFormat
{
    public const ushort MajorVersion = 2;
    public const ushort MinorVersion = 0;

    // File extensions
    public const string MetadataExtension = ".eim";
    public const string IlExtension = ".eil";
    public const string ExtensionFileExtension = ".eiext";
    public const string DebugExtension = ".eipdb";

    // Native executable embedded section names (ELF / PE / Mach-O)
    public const string NativeSectionPrefix = ".eisho.";
    public const string NativeDirSection = ".eisho.dir";
    public const string NativeMetaSection = ".eisho.meta";
    public const string NativeIlSection = ".eisho.il";
    public const string NativeDebugSection = ".eisho.dbg";
    public const string NativeExtSection = ".eisho.ext";

    // Mach-O segment & section names (<= 16 bytes each)
    public const string MachOSegment = "__EISHO";
    public const string MachODirSection = "__dir";
    public const string MachOMetaSection = "__meta";
    public const string MachOIlSection = "__il";
    public const string MachODebugSection = "__dbg";
    public const string MachOExtSection = "__ext";

    // Standalone file magics (4-byte ASCII, little-endian uint32)
    public static readonly uint MetaMagic = FourCc("EIMD"u8);
    public static readonly uint ExtFileMagic = FourCc("EIEX"u8);
    public static readonly uint DebugMagic = FourCc("EIDB"u8);

    // Embedded section FourCCs
    public static readonly uint SectionDir = FourCc("DIR\0"u8);
    public static readonly uint SectionMeta = FourCc("META"u8);
    public static readonly uint SectionIl = FourCc("IL\0\0"u8);
    public static readonly uint SectionStrings = FourCc("STR\0"u8);
    public static readonly uint SectionUserStrings = FourCc("US\0\0"u8);
    public static readonly uint SectionBlobs = FourCc("BLOB"u8);
    public static readonly uint SectionGuids = FourCc("GUID"u8);
    public static readonly uint SectionData = FourCc("DATA"u8);
    public static readonly uint SectionDebug = FourCc("DBG\0"u8);
    public static readonly uint SectionNativeMap = FourCc("NMAP"u8);
    public static readonly uint SectionExt = FourCc("EXT\0"u8);

    public const uint NoneIndex = uint.MaxValue;
    public const ushort NoneSlot = ushort.MaxValue;
    public const int SectionAlignment = 8;

    /// <summary>Converts a 4-byte UTF-8 ASCII literal to its little-endian <see cref="uint"/> representation.</summary>
    public static uint FourCc(ReadOnlySpan<byte> ascii)
    {
        if (ascii.Length != 4)
            throw new ArgumentException("FourCC must be exactly 4 bytes.", nameof(ascii));
        return BinaryPrimitives.ReadUInt32LittleEndian(ascii);
    }

    /// <summary>Formats a little-endian FourCC <see cref="uint"/> as printable ASCII (replacing NUL/non-ASCII with '.').</summary>
    public static string FormatFourCc(uint fourCc)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, fourCc);
        Span<char> chars = stackalloc char[4];
        for (int i = 0; i < 4; i++)
        {
            byte b = bytes[i];
            chars[i] = b is >= 0x20 and <= 0x7E ? (char)b : '.';
        }
        return new string(chars);
    }

    /// <summary>Rounds <paramref name="value"/> up to the nearest multiple of <paramref name="alignment"/> (power of two).</summary>
    public static int AlignUp(int value, int alignment = SectionAlignment)
    {
        int mask = alignment - 1;
        return (value + mask) & ~mask;
    }

    /// <summary>Rounds <paramref name="value"/> up to the nearest multiple of <paramref name="alignment"/> (power of two).</summary>
    public static ulong AlignUp(ulong value, ulong alignment = SectionAlignment)
    {
        ulong mask = alignment - 1;
        return (value + mask) & ~mask;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    /// <summary>Computes IEEE 802.3 CRC-32 over <paramref name="data"/>.</summary>
    public static uint ComputeCrc32(ReadOnlySpan<byte> data, uint seed = 0xFFFF_FFFFu)
    {
        uint crc = seed;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFFu] ^ (crc >> 8);
        return crc ^ 0xFFFF_FFFFu;
    }

    /// <summary>Continues an incremental IEEE 802.3 CRC-32 computation.</summary>
    public static uint UpdateCrc32(uint currentState, ReadOnlySpan<byte> data)
    {
        uint crc = currentState;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFFu] ^ (crc >> 8);
        return crc;
    }

    /// <summary>Computes a deterministic 64-bit FNV-1a hash.</summary>
    public static ulong ComputeHash64(ReadOnlySpan<byte> data, ulong seed = 0xCBF2_9CE4_8422_2325UL)
    {
        ulong h = seed;
        foreach (byte b in data)
        {
            h ^= b;
            h *= 0x0000_0100_0000_01B3UL;
        }
        // Final avalanche
        h ^= h >> 30;
        h *= 0xBF58_476D_1CE4_E5B9UL;
        h ^= h >> 27;
        h *= 0x94D0_49BB_1331_11EBUL;
        h ^= h >> 31;
        return h;
    }

    /// <summary>Computes a deterministic 32-bit FNV-1a hash.</summary>
    public static uint ComputeHash32(ReadOnlySpan<byte> data)
    {
        uint h = 0x811C_9DC5u;
        foreach (byte b in data)
        {
            h ^= b;
            h *= 0x0100_0193u;
        }
        h ^= h >> 16;
        h *= 0x7FEB_352Du;
        h ^= h >> 15;
        h *= 0x846C_A68Bu;
        h ^= h >> 16;
        return h;
    }

    /// <summary>Computes a deterministic 128-bit content fingerprint into <paramref name="destination"/> (16 bytes).</summary>
    public static void ComputeContentHash128(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (destination.Length < 16)
            throw new ArgumentException("Destination must be at least 16 bytes.", nameof(destination));

        ulong lo = ComputeHash64(data, 0xCBF2_9CE4_8422_2325UL);
        ulong hi = ComputeHash64(data, 0x9E37_79B9_7F4A_7C15UL ^ (ulong)data.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[..8], lo);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], hi);
    }

    /// <summary>
    /// Computes the deterministic 128-bit module global identity hash from its canonical identity tuple
    /// (<c>originScope</c>, <c>moduleName</c>, <c>moduleVersion</c>, <c>abiVersion</c>, <c>disambiguator</c>).
    /// Never incorporates content hashes.
    /// </summary>
    public static (ulong Lo, ulong Hi) ComputeModuleGlobalId128(
        string originScope,
        string moduleName,
        string moduleVersion,
        uint abiVersion,
        string disambiguator = "")
    {
        string canonical = $"{originScope}|{moduleName}|{moduleVersion}|{abiVersion}|{disambiguator}";
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(canonical);
        ulong lo = ComputeHash64(utf8, 0xCBF2_9CE4_8422_2325UL);
        ulong hi = ComputeHash64(utf8, 0x517C_C1B7_2722_0A95UL ^ (ulong)abiVersion);
        return (lo, hi);
    }
}

