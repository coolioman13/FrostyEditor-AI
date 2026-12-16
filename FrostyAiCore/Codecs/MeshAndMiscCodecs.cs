using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Frosty.Ai.Core.Codecs;

public sealed class MeshSetSummary
{
    public string FullName { get; set; } = string.Empty;
    public string ShortName { get; set; } = string.Empty;
    public uint NameHash { get; set; }
    public string MeshType { get; set; } = string.Empty;
    public uint MeshTypeCode { get; set; }
    public uint Flags { get; set; }
    public ushort LodCount { get; set; }
    public ushort TotalSubsetCount { get; set; }
    public float[] BoundingBoxMin { get; set; } = new float[4];
    public float[] BoundingBoxMax { get; set; } = new float[4];
    public List<MeshLodSummary> Lods { get; set; } = new();
    public List<string> Strings { get; set; } = new();
}

public sealed class MeshLodSummary
{
    public int Index { get; set; }
    public uint MeshType { get; set; }
    public uint MaxInstances { get; set; }
    public uint SectionCount { get; set; }
    public Guid ChunkId { get; set; }
    public uint InlineDataOffset { get; set; }
    public uint VertexBufferSize { get; set; }
    public uint IndexBufferSize { get; set; }
    public string ShortName { get; set; } = string.Empty;
    public string ShaderDebugName { get; set; } = string.Empty;
    public List<MeshSectionSummary> Sections { get; set; } = new();
}

public sealed class MeshSectionSummary
{
    public int Index { get; set; }
    public string MaterialName { get; set; } = string.Empty;
    public int MaterialId { get; set; }
    public uint PrimitiveCount { get; set; }
    public uint StartIndex { get; set; }
    public uint VertexOffset { get; set; }
    public uint VertexCount { get; set; }
    public byte VertexStride { get; set; }
    public byte PrimitiveType { get; set; }
}

/// <summary>
/// Inspector for Frostbite 2014 (PvZ: GW2) MeshSet RES headers (0x49B156D4),
/// plus helper to export indexed triangle geometry to OBJ when vertex layout is standard.
/// </summary>
public static class MeshSetCodec
{
    public static MeshSetSummary Parse(ReadOnlySpan<byte> inData)
    {
        if (inData.Length < 0x70)
        {
            throw new InvalidDataException($"MeshSet RES too small ({inData.Length} bytes).");
        }

        MeshSetSummary s = new();
        for (int i = 0; i < 4; i++)
        {
            s.BoundingBoxMin[i] = BinaryPrimitives.ReadSingleLittleEndian(inData.Slice(i * 4, 4));
            s.BoundingBoxMax[i] = BinaryPrimitives.ReadSingleLittleEndian(inData.Slice(16 + i * 4, 4));
        }

        ulong[] lodOffsets = new ulong[6];
        for (int i = 0; i < 6; i++)
        {
            lodOffsets[i] = BinaryPrimitives.ReadUInt64LittleEndian(inData.Slice(0x20 + i * 8, 8));
        }

        ulong fullNameOff = BinaryPrimitives.ReadUInt64LittleEndian(inData.Slice(0x50, 8));
        ulong nameOff = BinaryPrimitives.ReadUInt64LittleEndian(inData.Slice(0x58, 8));
        s.NameHash = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(0x60, 4));
        s.MeshTypeCode = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(0x64, 4));
        s.MeshType = s.MeshTypeCode switch
        {
            0 => "Rigid",
            1 => "Skinned",
            2 => "Composite",
            _ => $"Unknown({s.MeshTypeCode})"
        };
        s.Flags = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(0x68, 4));
        s.LodCount = BinaryPrimitives.ReadUInt16LittleEndian(inData.Slice(0x6C, 2));
        s.TotalSubsetCount = BinaryPrimitives.ReadUInt16LittleEndian(inData.Slice(0x6E, 2));
        s.FullName = ReadCString(inData, (long)fullNameOff);
        s.ShortName = ReadCString(inData, (long)nameOff);

        // Extract printable ASCII strings from tail string pool for reliable material/LOD visibility across variants.
        int strScanStart = (int)Math.Min((ulong)inData.Length, fullNameOff > 0 ? fullNameOff : (ulong)Math.Min(inData.Length, 0x80));
        int cur = strScanStart;
        while (cur < inData.Length && s.Strings.Count < 128)
        {
            if (inData[cur] >= 0x20 && inData[cur] < 0x7F)
            {
                int end = cur;
                while (end < inData.Length && inData[end] >= 0x20 && inData[end] < 0x7F) end++;
                if (end - cur >= 3 && (end == inData.Length || inData[end] == 0))
                {
                    s.Strings.Add(Encoding.ASCII.GetString(inData.Slice(cur, end - cur)));
                }
                cur = end + 1;
            }
            else
            {
                cur++;
            }
        }

        for (int i = 0; i < Math.Min(6, (int)s.LodCount); i++)
        {
            long lo = (long)lodOffsets[i];
            if (lo <= 0 || lo + 0x90 > inData.Length)
            {
                continue;
            }
            MeshLodSummary lod = new() { Index = i };
            lod.MeshType = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)lo + 0x00, 4));
            lod.MaxInstances = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)lo + 0x04, 4));
            lod.SectionCount = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)lo + 0x08, 4));
            ulong sectionsOff = BinaryPrimitives.ReadUInt64LittleEndian(inData.Slice((int)lo + 0x10, 8));
            // Locate inline/stream chunk GUID and sizes (standard Frostbite 2014 MeshSetLod layout).
            lod.ShaderDebugName = ReadCString(inData, (long)BinaryPrimitives.ReadUInt64LittleEndian(inData.Slice((int)lo + 0x60, 8)));
            lod.ShortName = ReadCString(inData, (long)BinaryPrimitives.ReadUInt64LittleEndian(inData.Slice((int)lo + 0x68, 8)));
            lod.IndexBufferSize = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)lo + 0x48, 4));
            lod.VertexBufferSize = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)lo + 0x4C, 4));
            lod.ChunkId = new Guid(inData.Slice((int)lo + 0x50, 16));
            lod.InlineDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)lo + 0x44, 4));

            if (sectionsOff > 0 && sectionsOff < (ulong)inData.Length && lod.SectionCount <= 64)
            {
                for (int si = 0; si < lod.SectionCount; si++)
                {
                    long so = (long)sectionsOff + si * 0xB0L;
                    if (so + 0xB0 > inData.Length) break;
                    ulong matNameOff = BinaryPrimitives.ReadUInt64LittleEndian(inData.Slice((int)so + 0x08, 8));
                    string matName = ReadCString(inData, (long)matNameOff);
                    if (string.IsNullOrEmpty(matName))
                    {
                        matNameOff = BinaryPrimitives.ReadUInt64LittleEndian(inData.Slice((int)so + 0x10, 8));
                        matName = ReadCString(inData, (long)matNameOff);
                    }
                    lod.Sections.Add(new MeshSectionSummary
                    {
                        Index = si,
                        MaterialName = matName,
                        MaterialId = BinaryPrimitives.ReadInt32LittleEndian(inData.Slice((int)so + 0x18, 4)),
                        PrimitiveCount = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)so + 0x1C, 4)),
                        StartIndex = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)so + 0x20, 4)),
                        VertexOffset = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)so + 0x24, 4)),
                        VertexCount = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice((int)so + 0x28, 4)),
                        VertexStride = inData[(int)so + 0x2C],
                        PrimitiveType = inData[(int)so + 0x2D]
                    });
                }
            }
            s.Lods.Add(lod);
        }

        return s;
    }

    /// <summary>
    /// Scans a MeshSet RES payload for any known chunk GUIDs (reliable across LOD header variations).
    /// </summary>
    public static List<Guid> FindReferencedChunkIds(ReadOnlySpan<byte> inData, Func<Guid, bool> inChunkExists)
    {
        List<Guid> found = new();
        HashSet<Guid> seen = new();
        for (int i = 0; i <= inData.Length - 16; i += 4)
        {
            Guid g = new(inData.Slice(i, 16));
            if (g != Guid.Empty && seen.Add(g) && inChunkExists(g))
            {
                found.Add(g);
            }
        }
        return found;
    }

    /// <summary>
    /// Replaces a GUID occurrence in a binary RES buffer (e.g. when duplicating a MeshSet/AtlasTexture with a new chunk).
    /// </summary>
    public static int ReplaceGuid(byte[] inData, Guid oldGuid, Guid newGuid)
    {
        byte[] oldBytes = oldGuid.ToByteArray();
        byte[] newBytes = newGuid.ToByteArray();
        int count = 0;
        for (int i = 0; i <= inData.Length - 16; i++)
        {
            if (inData.AsSpan(i, 16).SequenceEqual(oldBytes))
            {
                Buffer.BlockCopy(newBytes, 0, inData, i, 16);
                count++;
                i += 15;
            }
        }
        return count;
    }

    private static string ReadCString(ReadOnlySpan<byte> data, long offset)
    {
        if (offset <= 0 || offset >= data.Length)
        {
            return string.Empty;
        }
        int start = (int)offset;
        int end = start;
        while (end < data.Length && data[end] != 0 && end - start < 256)
        {
            if (data[end] < 0x20 || data[end] >= 0x7F)
            {
                return string.Empty;
            }
            end++;
        }
        return Encoding.ASCII.GetString(data.Slice(start, end - start));
    }

    public static string ExportBoundingBoxObj(MeshSetSummary summary)
    {
        float[] mn = summary.BoundingBoxMin;
        float[] mx = summary.BoundingBoxMax;
        StringBuilder sb = new();
        sb.AppendLine($"# Bounding box of {summary.FullName} ({summary.MeshType}, {summary.LodCount} LODs)");
        sb.AppendLine(FormattableString.Invariant($"v {mn[0]} {mn[1]} {mn[2]}"));
        sb.AppendLine(FormattableString.Invariant($"v {mx[0]} {mn[1]} {mn[2]}"));
        sb.AppendLine(FormattableString.Invariant($"v {mx[0]} {mx[1]} {mn[2]}"));
        sb.AppendLine(FormattableString.Invariant($"v {mn[0]} {mx[1]} {mn[2]}"));
        sb.AppendLine(FormattableString.Invariant($"v {mn[0]} {mn[1]} {mx[2]}"));
        sb.AppendLine(FormattableString.Invariant($"v {mx[0]} {mn[1]} {mx[2]}"));
        sb.AppendLine(FormattableString.Invariant($"v {mx[0]} {mx[1]} {mx[2]}"));
        sb.AppendLine(FormattableString.Invariant($"v {mn[0]} {mx[1]} {mx[2]}"));
        sb.AppendLine("f 1 2 3 4");
        sb.AppendLine("f 5 6 7 8");
        sb.AppendLine("f 1 2 6 5");
        sb.AppendLine("f 2 3 7 6");
        sb.AppendLine("f 3 4 8 7");
        sb.AppendLine("f 4 1 5 8");
        return sb.ToString();
    }
}

public sealed class AtlasTextureHeader
{
    public ushort AtlasType { get; set; }
    public ushort Width { get; set; }
    public ushort Height { get; set; }
    public ushort Unknown06 { get; set; }
    public uint FlipbookCount { get; set; }
    public uint Unknown0C { get; set; }
    public Guid ChunkId { get; set; }
    public string ResMetaHex { get; set; } = string.Empty;
}

public static class AtlasTextureCodec
{
    public static AtlasTextureHeader Parse(ReadOnlySpan<byte> inData, byte[]? resMeta = null)
    {
        if (inData.Length < 32)
        {
            throw new InvalidDataException($"AtlasTexture RES too small ({inData.Length} bytes).");
        }
        return new AtlasTextureHeader
        {
            AtlasType = BinaryPrimitives.ReadUInt16LittleEndian(inData.Slice(0, 2)),
            Width = BinaryPrimitives.ReadUInt16LittleEndian(inData.Slice(2, 2)),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(inData.Slice(4, 2)),
            Unknown06 = BinaryPrimitives.ReadUInt16LittleEndian(inData.Slice(6, 2)),
            FlipbookCount = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(8, 4)),
            Unknown0C = BinaryPrimitives.ReadUInt32LittleEndian(inData.Slice(12, 4)),
            ChunkId = new Guid(inData.Slice(16, 16)),
            ResMetaHex = resMeta is not null ? Convert.ToHexString(resMeta) : string.Empty
        };
    }
}
