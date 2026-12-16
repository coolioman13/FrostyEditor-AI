using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Frosty.Ai.Core.Codecs;

public sealed class LocalizedStringEntry
{
    public uint Hash { get; set; }
    public string HashHex => Hash.ToString("X8");
    public byte[] RawBytes { get; set; } = Array.Empty<byte>();
    public string Text { get; set; } = string.Empty;
}

public sealed class LocalizedStringTable
{
    public const uint Magic = 0x00039000;
    public string Tag { get; set; } = "Global";
    public Dictionary<uint, LocalizedStringEntry> Entries { get; set; } = new();
    public string EncodingName { get; set; } = "windows-1252";
}

/// <summary>
/// Reader/writer for Frostbite 2014 / PvZ: GW2 UITextDatabase binary chunks (magic 0x00039000).
/// Verified against real GW2 localization/us_loc: sorted (uint32 hash, uint32 byteOffset) pairs
/// referencing null-terminated strings. String IDs are hashed with: h = 0xFFFFFFFF; h = h * 33 + (byte)c.
/// </summary>
public static class LocalizedStringCodec
{
    private static readonly Lazy<Encoding> s_cp1252 = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252);
    });

    /// <summary>
    /// Exact GW2 FsLocalization string ID hash (verified: ID_M_SPAWN_PEA_TITL -> 0x0E1CC6D1 "Peashooter").
    /// </summary>
    public static uint HashStringId(string inStringId)
    {
        uint hash = 0xFFFFFFFFu;
        for (int i = 0; i < inStringId.Length; i++)
        {
            hash = unchecked(hash * 33u + (byte)inStringId[i]);
        }
        return hash;
    }

    public static uint ParseHashOrId(string inIdOrHex, out string? outStringId)
    {
        outStringId = null;
        string trimmed = inIdOrHex.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hexVal))
        {
            return hexVal;
        }
        if (trimmed.Length == 8 && !trimmed.StartsWith("ID_", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rawHex))
        {
            return rawHex;
        }
        outStringId = trimmed;
        return HashStringId(trimmed);
    }

    public static LocalizedStringTable Parse(ReadOnlySpan<byte> inData, bool inPreferUtf8 = false)
    {
        if (inData.Length < 36)
        {
            throw new InvalidDataException("Localized string chunk too small.");
        }
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(0, 4));
        if (magic != LocalizedStringTable.Magic)
        {
            throw new InvalidDataException($"Unexpected UITextDatabase chunk magic 0x{magic:X8} (expected 0x{LocalizedStringTable.Magic:X8}).");
        }

        uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(4, 4));
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(8, 4));
        uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(12, 4)) + 8;
        uint stringsOffset = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(16, 4)) + 8;
        string tag = Encoding.ASCII.GetString(inData.Slice(20, 16)).TrimEnd('\0');

        Encoding enc = inPreferUtf8 ? Encoding.UTF8 : s_cp1252.Value;
        LocalizedStringTable table = new()
        {
            Tag = string.IsNullOrEmpty(tag) ? "Global" : tag,
            EncodingName = enc.WebName
        };

        int limit = Math.Min(inData.Length, (int)(dataSize + 8));
        for (uint i = 0; i < count; i++)
        {
            int pairPos = (int)(dataOffset + i * 8);
            if (pairPos + 8 > limit)
            {
                break;
            }
            uint hash = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(pairPos, 4));
            uint relOff = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(pairPos + 4, 4));
            int strStart = (int)(stringsOffset + relOff);
            if (strStart < 0 || strStart >= limit)
            {
                continue;
            }
            int strEnd = strStart;
            while (strEnd < limit && inData[strEnd] != 0)
            {
                strEnd++;
            }
            byte[] raw = inData.Slice(strStart, strEnd - strStart).ToArray();
            string text = DecodeBestEffort(raw, enc);
            table.Entries[hash] = new LocalizedStringEntry
            {
                Hash = hash,
                RawBytes = raw,
                Text = text
            };
        }

        return table;
    }

    public static byte[] EncodeString(string inText, bool inUseUtf8 = false)
    {
        Encoding enc = inUseUtf8 ? Encoding.UTF8 : s_cp1252.Value;
        // Strip embedded NUL characters to avoid breaking null-terminated string pool.
        string safe = inText.Replace("\0", string.Empty);
        if (!inUseUtf8 && safe.Any(c => c > 0xFF))
        {
            return Encoding.UTF8.GetBytes(safe);
        }
        return enc.GetBytes(safe);
    }

    public static byte[] Serialize(LocalizedStringTable inTable)
    {
        List<LocalizedStringEntry> sorted = inTable.Entries.Values.OrderBy(e => e.Hash).ToList();
        const uint dataOffsetRel = 28; // header 36 - 8
        uint stringsOffsetRel = dataOffsetRel + (uint)(sorted.Count * 8);

        using MemoryStream pool = new();
        Dictionary<string, uint> dedup = new(StringComparer.Ordinal);
        uint[] offsets = new uint[sorted.Count];

        for (int i = 0; i < sorted.Count; i++)
        {
            byte[] raw = sorted[i].RawBytes;
            string key = Convert.ToBase64String(raw);
            if (!dedup.TryGetValue(key, out uint off))
            {
                off = (uint)pool.Position;
                dedup[key] = off;
                pool.Write(raw, 0, raw.Length);
                pool.WriteByte(0);
            }
            offsets[i] = off;
        }

        byte[] poolBytes = pool.ToArray();
        int rawTotal = 36 + sorted.Count * 8 + poolBytes.Length;
        int totalSize = (rawTotal + 3) & ~3;
        byte[] output = new byte[totalSize];
        Span<byte> span = output;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), LocalizedStringTable.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)(totalSize - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), (uint)sorted.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), dataOffsetRel);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), stringsOffsetRel);

        byte[] tagBytes = Encoding.ASCII.GetBytes(inTable.Tag);
        Array.Copy(tagBytes, 0, output, 20, Math.Min(15, tagBytes.Length));

        for (int i = 0; i < sorted.Count; i++)
        {
            int p = 36 + i * 8;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(p, 4), sorted[i].Hash);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(p + 4, 4), offsets[i]);
        }

        Buffer.BlockCopy(poolBytes, 0, output, 36 + sorted.Count * 8, poolBytes.Length);
        return output;
    }

    private static string DecodeBestEffort(byte[] raw, Encoding primary)
    {
        if (raw.Length == 0)
        {
            return string.Empty;
        }
        bool hasHigh = false;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] >= 0x80)
            {
                hasHigh = true;
                break;
            }
        }
        if (!hasHigh)
        {
            return Encoding.ASCII.GetString(raw);
        }
        if (primary.Equals(Encoding.UTF8))
        {
            try
            {
                return new UTF8Encoding(false, true).GetString(raw);
            }
            catch
            {
                return s_cp1252.Value.GetString(raw);
            }
        }
        return primary.GetString(raw);
    }
}
