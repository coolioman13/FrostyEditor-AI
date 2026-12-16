using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BCnEncoder.Decoder;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using Frosty.Sdk;
using Frosty.Sdk.IO;
using Frosty.Sdk.Utils;
using StbImageSharp;
using StbImageWriteSharp;

namespace Frosty.Ai.Core.Codecs;

public sealed class FrostbiteTextureHeader
{
    public const int ResSize2014 = 132;

    public uint MipOffset0 { get; set; }
    public uint MipOffset1 { get; set; }
    public uint TextureType { get; set; } // 0=2D, 1=Cube, 2=3D, 3=2DArray
    public uint PixelFormat { get; set; }
    public ushort Flags { get; set; }
    public ushort Width { get; set; }
    public ushort Height { get; set; }
    public ushort Depth { get; set; }
    public ushort SliceCount { get; set; }
    public byte MipCount { get; set; }
    public byte FirstMip { get; set; }
    public Guid ChunkId { get; set; }
    public uint[] MipSizes { get; set; } = new uint[15];
    public uint ChunkSize { get; set; }
    public uint AssetNameHash { get; set; }
    public uint Unknown70 { get; set; }
    public string TextureGroup { get; set; } = "Default";
    public byte[] RawHeader { get; set; } = new byte[ResSize2014];

    public string TextureTypeName => TextureType switch
    {
        0 => "Texture2D",
        1 => "TextureCube",
        2 => "Texture3D",
        3 => "Texture2DArray",
        4 => "Texture1DArray",
        5 => "Texture1D",
        _ => $"Unknown({TextureType})"
    };

    public string PixelFormatName => TextureCodec.GetFormatInfo(PixelFormat).Name;
}

public readonly record struct TextureFormatInfo(
    uint Code,
    string Name,
    uint DxgiFormat,
    CompressionFormat? BcnFormat,
    int BitsPerPixel,
    bool IsBlockCompressed,
    bool IsSrgb);

/// <summary>
/// Reader/writer and DDS/PNG converter for Frostbite 2014 (PvZ: GW2) 132-byte Texture RES entries (0x6BDE20BA).
/// </summary>
public static class TextureCodec
{
    private static readonly Dictionary<uint, TextureFormatInfo> s_formats = new()
    {
        // All 14 pixel formats verified across all 28,824 Texture RES entries in PvZ: GW2
        [6]  = new(6,  "R8_UNORM",          61, CompressionFormat.R,         8,  false, false),
        [18] = new(18, "R8G8B8A8_UNORM",    28, CompressionFormat.Rgba,      32, false, false),
        [20] = new(20, "B8G8R8A8_UNORM",    87, CompressionFormat.Bgra,      32, false, false),
        [29] = new(29, "R11G11B10_FLOAT",   26, null,                        32, false, false),
        [54] = new(54, "BC1_UNORM",         71, CompressionFormat.Bc1,       4,  true,  false),
        [55] = new(55, "BC1A_UNORM",        71, CompressionFormat.Bc1WithAlpha, 4, true, false),
        [57] = new(57, "BC1_UNORM_SRGB",    72, CompressionFormat.Bc1,       4,  true,  true),
        [59] = new(59, "BC2_UNORM",         74, CompressionFormat.Bc2,       8,  true,  false),
        [60] = new(60, "BC3_UNORM",         77, CompressionFormat.Bc3,       8,  true,  false),
        [61] = new(61, "BC3A_UNORM",        77, CompressionFormat.Bc3,       8,  true,  false),
        [62] = new(62, "BC4_UNORM",         80, CompressionFormat.Bc4,       4,  true,  false),
        [63] = new(63, "BC5_UNORM",         83, CompressionFormat.Bc5,       8,  true,  false),
        [66] = new(66, "BC7_UNORM",         98, CompressionFormat.Bc7,       8,  true,  false),
        [67] = new(67, "BC6H_UF16",         95, CompressionFormat.Bc6U,      8,  true,  false),
    };

    public static TextureFormatInfo GetFormatInfo(uint code) =>
        s_formats.TryGetValue(code, out TextureFormatInfo info)
            ? info
            : new(code, $"Format_{code}", 0, null, 8, false, false);

    public static uint? FindFormatCode(string nameOrCode)
    {
        if (uint.TryParse(nameOrCode, out uint code))
        {
            return code;
        }
        foreach (TextureFormatInfo info in s_formats.Values)
        {
            if (info.Name.Equals(nameOrCode, StringComparison.OrdinalIgnoreCase))
            {
                return info.Code;
            }
        }
        return nameOrCode.ToUpperInvariant() switch
        {
            "DXT1" or "BC1" => 54,
            "DXT1A" or "BC1A" => 55,
            "DXT3" or "BC2" => 59,
            "DXT5" or "BC3" => 60,
            "BC4" or "ATI1" => 62,
            "BC5" or "ATI2" => 63,
            "BC7" => 66,
            "BC6" or "BC6H" => 67,
            "RGBA" or "RGBA8" => 18,
            "BGRA" or "BGRA8" => 20,
            "R8" => 6,
            _ => null
        };
    }

    public static FrostbiteTextureHeader ParseHeader(ReadOnlySpan<byte> inResData)
    {
        if (inResData.Length < FrostbiteTextureHeader.ResSize2014)
        {
            throw new InvalidDataException($"Texture RES too small ({inResData.Length} bytes; expected {FrostbiteTextureHeader.ResSize2014}).");
        }
        FrostbiteTextureHeader h = new()
        {
            MipOffset0 = BinaryPrimitives.ReadUInt32LittleEndian(inResData.Slice(0x00, 4)),
            MipOffset1 = BinaryPrimitives.ReadUInt32LittleEndian(inResData.Slice(0x04, 4)),
            TextureType = BinaryPrimitives.ReadUInt32LittleEndian(inResData.Slice(0x08, 4)),
            PixelFormat = BinaryPrimitives.ReadUInt32LittleEndian(inResData.Slice(0x0C, 4)),
            Flags = BinaryPrimitives.ReadUInt16LittleEndian(inResData.Slice(0x10, 2)),
            Width = BinaryPrimitives.ReadUInt16LittleEndian(inResData.Slice(0x12, 2)),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(inResData.Slice(0x14, 2)),
            Depth = BinaryPrimitives.ReadUInt16LittleEndian(inResData.Slice(0x16, 2)),
            SliceCount = BinaryPrimitives.ReadUInt16LittleEndian(inResData.Slice(0x18, 2)),
            MipCount = inResData[0x1A],
            FirstMip = inResData[0x1B],
            ChunkId = new Guid(inResData.Slice(0x1C, 16)),
            ChunkSize = BinaryPrimitives.ReadUInt32LittleEndian(inResData.Slice(0x68, 4)),
            AssetNameHash = BinaryPrimitives.ReadUInt32LittleEndian(inResData.Slice(0x6C, 4)),
            Unknown70 = BinaryPrimitives.ReadUInt32LittleEndian(inResData.Slice(0x70, 4)),
            TextureGroup = Encoding.ASCII.GetString(inResData.Slice(0x74, 16)).TrimEnd('\0'),
            RawHeader = inResData.ToArray()
        };
        for (int i = 0; i < 15; i++)
        {
            h.MipSizes[i] = BinaryPrimitives.ReadUInt32LittleEndian(inResData.Slice(0x2C + i * 4, 4));
        }
        return h;
    }

    public static byte[] SerializeHeader(FrostbiteTextureHeader h)
    {
        byte[] buf = h.RawHeader.Length >= FrostbiteTextureHeader.ResSize2014
            ? (byte[])h.RawHeader.Clone()
            : new byte[FrostbiteTextureHeader.ResSize2014];
        Span<byte> s = buf;
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0x00, 4), h.MipOffset0);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0x04, 4), h.MipOffset1);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0x08, 4), h.TextureType);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0x0C, 4), h.PixelFormat);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(0x10, 2), h.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(0x12, 2), h.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(0x14, 2), h.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(0x16, 2), h.Depth);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(0x18, 2), h.SliceCount);
        s[0x1A] = h.MipCount;
        s[0x1B] = h.FirstMip;
        h.ChunkId.TryWriteBytes(s.Slice(0x1C, 16));
        for (int i = 0; i < 15; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0x2C + i * 4, 4), h.MipSizes[i]);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0x68, 4), h.ChunkSize);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0x6C, 4), h.AssetNameHash);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0x70, 4), h.Unknown70);
        Array.Clear(buf, 0x74, 16);
        byte[] grp = Encoding.ASCII.GetBytes(h.TextureGroup ?? "Default");
        Array.Copy(grp, 0, buf, 0x74, Math.Min(15, grp.Length));
        return buf;
    }

    public static void ExportToDds(FrostbiteTextureHeader h, byte[] chunkData, string outPath)
    {
        TextureFormatInfo fmt = GetFormatInfo(h.PixelFormat);
        if (fmt.DxgiFormat == 0)
        {
            throw new NotSupportedException($"Unsupported texture pixel format {h.PixelFormat} for DDS export.");
        }

        string? dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using FileStream fs = File.Create(outPath);
        using BinaryWriter bw = new(fs);

        // DDS magic + DDS_HEADER (124 bytes) + DDS_HEADER_DXT10 (20 bytes)
        bw.Write(0x20534444u); // "DDS "
        bw.Write(124u); // dwSize
        uint flags = 0x1u | 0x2u | 0x4u | 0x1000u; // CAPS|HEIGHT|WIDTH|PIXELFORMAT
        if (h.MipCount > 1) flags |= 0x20000u; // MIPMAPCOUNT
        flags |= fmt.IsBlockCompressed ? 0x80000u : 0x8u; // LINEARSIZE : PITCH
        bw.Write(flags);
        bw.Write((uint)h.Height);
        bw.Write((uint)h.Width);
        uint pitchOrLinear = fmt.IsBlockCompressed
            ? h.MipSizes[0]
            : (uint)(h.Width * (fmt.BitsPerPixel / 8));
        bw.Write(pitchOrLinear);
        bw.Write((uint)Math.Max((ushort)1, h.Depth));
        bw.Write((uint)Math.Max((byte)1, h.MipCount));
        for (int i = 0; i < 11; i++) bw.Write(0u); // dwReserved1

        // DDS_PIXELFORMAT (32 bytes)
        bw.Write(32u);
        bw.Write(0x4u); // DDPF_FOURCC
        bw.Write(0x30315844u); // "DX10"
        bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);

        uint caps = 0x1000u; // TEXTURE
        if (h.MipCount > 1 || h.SliceCount > 1 || h.TextureType == 1) caps |= 0x8u; // COMPLEX
        if (h.MipCount > 1) caps |= 0x400000u; // MIPMAP
        bw.Write(caps);
        bw.Write(h.TextureType == 1 ? 0xFE00u : 0u); // caps2 cubemap all faces
        bw.Write(0u); bw.Write(0u); bw.Write(0u);

        // DDS_HEADER_DXT10 (20 bytes)
        bw.Write(fmt.DxgiFormat);
        uint resourceDim = h.TextureType == 2 ? 4u : 3u; // TEXTURE3D : TEXTURE2D
        bw.Write(resourceDim);
        bw.Write(h.TextureType == 1 ? 0x4u : 0u); // miscFlag TEXTURECUBE
        bw.Write(h.TextureType == 1 ? Math.Max(1u, h.SliceCount / 6u) : Math.Max(1u, h.SliceCount));
        bw.Write(0u); // miscFlags2

        bw.Write(chunkData);
    }

    public static void ExportToPng(FrostbiteTextureHeader h, byte[] chunkData, string outPath, int mipLevel = 0)
    {
        TextureFormatInfo fmt = GetFormatInfo(h.PixelFormat);
        if (fmt.BcnFormat is null)
        {
            throw new NotSupportedException($"Pixel format {fmt.Name} ({h.PixelFormat}) cannot be decoded to PNG; export as DDS instead.");
        }

        int mip = Math.Clamp(mipLevel, 0, Math.Max(0, h.MipCount - 1));
        int offset = 0;
        for (int i = 0; i < mip; i++)
        {
            offset += (int)h.MipSizes[i];
        }
        int mipW = Math.Max(1, h.Width >> mip);
        int mipH = Math.Max(1, h.Height >> mip);
        int slices = Math.Max(1, (int)h.SliceCount);
        int mipSize = h.MipSizes[mip] > 0 ? (int)h.MipSizes[mip] / slices : Math.Max(0, chunkData.Length - offset);
        if (offset + mipSize > chunkData.Length)
        {
            mipSize = Math.Max(0, chunkData.Length - offset);
        }

        ReadOnlySpan<byte> mipBytes = chunkData.AsSpan(offset, mipSize);
        BcDecoder decoder = new();
        BCnEncoder.Shared.ColorRgba32[] pixels = decoder.DecodeRaw(mipBytes.ToArray(), mipW, mipH, fmt.BcnFormat.Value);

        byte[] rgba = new byte[mipW * mipH * 4];
        for (int i = 0; i < pixels.Length; i++)
        {
            rgba[i * 4 + 0] = pixels[i].r;
            rgba[i * 4 + 1] = pixels[i].g;
            rgba[i * 4 + 2] = pixels[i].b;
            rgba[i * 4 + 3] = pixels[i].a;
        }

        string? dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using FileStream fs = File.Create(outPath);
        ImageWriter writer = new();
        writer.WritePng(rgba, mipW, mipH, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, fs);
    }

    public sealed record EncodedTextureResult(
        FrostbiteTextureHeader Header,
        byte[] ResBytes,
        byte[] ChunkBytes,
        uint LogicalOffset,
        uint LogicalSize,
        uint RangeStart,
        uint RangeEnd,
        int H32);

    /// <summary>
    /// Imports a PNG/JPG/BMP/TGA image into a Frostbite Texture using an existing template header.
    /// </summary>
    public static EncodedTextureResult ImportImage(string imagePath, string assetName, FrostbiteTextureHeader template,
        uint? overrideFormatCode = null, bool? generateMipmaps = null, Guid? newChunkId = null)
    {
        if (imagePath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
        {
            return ImportDds(imagePath, assetName, template, newChunkId);
        }

        using FileStream fs = File.OpenRead(imagePath);
        ImageResult img = ImageResult.FromStream(fs, StbImageSharp.ColorComponents.RedGreenBlueAlpha);

        uint fmtCode = overrideFormatCode ?? template.PixelFormat;
        TextureFormatInfo fmt = GetFormatInfo(fmtCode);
        if (fmt.BcnFormat is null)
        {
            fmtCode = 60; // default to BC3_UNORM
            fmt = GetFormatInfo(fmtCode);
        }

        bool genMips = generateMipmaps ?? (template.MipCount > 1);
        BcEncoder encoder = new();
        encoder.OutputOptions.GenerateMipMaps = genMips;
        encoder.OutputOptions.Quality = CompressionQuality.Balanced;
        encoder.OutputOptions.Format = fmt.BcnFormat!.Value;
        encoder.OutputOptions.FileFormat = OutputFileFormat.Dds;

        byte[][] mips = encoder.EncodeToRawBytes(img.Data.AsSpan(), img.Width, img.Height, BCnEncoder.Encoder.PixelFormat.Rgba32);
        return BuildTextureResult(assetName, template, fmtCode, (ushort)img.Width, (ushort)img.Height, 1, 1, mips, newChunkId);
    }

    public static EncodedTextureResult ImportDds(string ddsPath, string assetName, FrostbiteTextureHeader template, Guid? newChunkId = null)
    {
        byte[] dds = File.ReadAllBytes(ddsPath);
        if (dds.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(0, 4)) != 0x20534444u)
        {
            throw new InvalidDataException("Not a valid DDS file.");
        }

        uint height = BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(12, 4));
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(16, 4));
        uint depth = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(24, 4)));
        uint mipCount = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(28, 4)));
        uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(80, 4));
        uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(84, 4));

        int dataOffset = 128;
        uint fmtCode = template.PixelFormat;
        uint arraySize = 1;

        if ((pfFlags & 0x4u) != 0 && fourCc == 0x30315844u) // DX10
        {
            uint dxgi = BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(128, 4));
            arraySize = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(140, 4)));
            dataOffset = 148;
            foreach (TextureFormatInfo info in s_formats.Values)
            {
                if (info.DxgiFormat == dxgi)
                {
                    fmtCode = info.Code;
                    break;
                }
            }
        }
        else if ((pfFlags & 0x4u) != 0)
        {
            fmtCode = fourCc switch
            {
                0x31545844u => 54, // DXT1
                0x33545844u => 59, // DXT3
                0x35545844u => 60, // DXT5
                0x31495441u => 62, // ATI1
                0x32495441u => 63, // ATI2
                _ => template.PixelFormat
            };
        }

        TextureFormatInfo fmt = GetFormatInfo(fmtCode);
        List<byte[]> mips = new();
        int pos = dataOffset;
        int w = (int)width, h = (int)height;
        for (int i = 0; i < Math.Min(15, (int)mipCount); i++)
        {
            int size = ComputeMipByteSize(w, h, fmt) * (int)arraySize;
            if (pos + size > dds.Length)
            {
                break;
            }
            byte[] slice = new byte[size];
            Buffer.BlockCopy(dds, pos, slice, 0, size);
            mips.Add(slice);
            pos += size;
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
        }

        return BuildTextureResult(assetName, template, fmtCode, (ushort)width, (ushort)height, (ushort)depth, (ushort)arraySize, mips.ToArray(), newChunkId);
    }

    private static int ComputeMipByteSize(int w, int h, TextureFormatInfo fmt)
    {
        if (fmt.IsBlockCompressed)
        {
            int bw = Math.Max(1, (w + 3) / 4);
            int bh = Math.Max(1, (h + 3) / 4);
            int bytesPerBlock = fmt.BitsPerPixel == 4 ? 8 : 16;
            return bw * bh * bytesPerBlock;
        }
        return Math.Max(1, w) * Math.Max(1, h) * Math.Max(1, fmt.BitsPerPixel / 8);
    }

    private static EncodedTextureResult BuildTextureResult(string assetName, FrostbiteTextureHeader template,
        uint fmtCode, ushort width, ushort height, ushort depth, ushort sliceCount, byte[][] mips, Guid? newChunkId)
    {
        int count = Math.Min(15, mips.Length);
        using MemoryStream ms = new();
        uint[] mipSizes = new uint[15];
        for (int i = 0; i < count; i++)
        {
            mipSizes[i] = (uint)mips[i].Length;
            ms.Write(mips[i], 0, mips[i].Length);
        }
        byte[] chunkBytes = ms.ToArray();

        // Keep firstMip = 0 for maximum compatibility & simplicity (entire texture resident in bundle and/or superbundle chunk).
        // When matching a streaming texture with many mips, preserve template FirstMip if still within bounds.
        byte firstMip = (byte)(count > 1 && template.FirstMip < count ? template.FirstMip : 0);
        uint logicalOffset = 0;
        for (int i = 0; i < firstMip; i++)
        {
            logicalOffset += mipSizes[i];
        }
        uint logicalSize = (uint)chunkBytes.Length - logicalOffset;

        uint rangeStart = 0;
        uint rangeEnd = 0;
        if (firstMip > 0 && ProfilesLibrary.IsInitialized)
        {
            using Block<byte> rawBlock = new(chunkBytes);
            using Block<byte> comp = Cas.CompressData(rawBlock, ProfilesLibrary.TextureChunkCompression, 0);
            rangeStart = Cas.ComputeRangeStart(comp.ToSpan(0, comp.Size), logicalOffset);
            rangeEnd = (uint)comp.Size;
        }

        string lowerName = assetName.ToLowerInvariant();
        FrostbiteTextureHeader header = new()
        {
            MipOffset0 = template.MipOffset0,
            MipOffset1 = template.MipOffset1,
            TextureType = template.TextureType,
            PixelFormat = fmtCode,
            Flags = template.Flags,
            Width = width,
            Height = height,
            Depth = depth,
            SliceCount = sliceCount,
            MipCount = (byte)count,
            FirstMip = firstMip,
            ChunkId = newChunkId ?? template.ChunkId,
            MipSizes = mipSizes,
            ChunkSize = (uint)chunkBytes.Length,
            AssetNameHash = (uint)Utils.HashString(lowerName, true),
            Unknown70 = template.Unknown70,
            TextureGroup = template.TextureGroup,
            RawHeader = (byte[])template.RawHeader.Clone()
        };

        // For 2-tier mip streaming offsets, reset if single mip or non-streaming.
        if (firstMip == 0)
        {
            header.MipOffset0 = 0;
            header.MipOffset1 = 0;
        }
        else if (count >= 2 && ProfilesLibrary.IsInitialized)
        {
            header.MipOffset0 = rangeStart;
            header.MipOffset1 = rangeEnd;
        }

        byte[] resBytes = SerializeHeader(header);
        int h32 = Utils.HashString(lowerName, true);
        return new EncodedTextureResult(header, resBytes, chunkBytes, logicalOffset, logicalSize, rangeStart, rangeEnd, h32);
    }
}
