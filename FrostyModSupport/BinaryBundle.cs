using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Frosty.ModSupport.Interfaces;
using Frosty.ModSupport.ModEntries;
using Frosty.ModSupport.ModInfos;
using Frosty.Sdk;
using Frosty.Sdk.DbObjectElements;
using Frosty.Sdk.Exceptions;
using Frosty.Sdk.IO;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Utils;

namespace Frosty.ModSupport;

public static class BinaryBundle
{
    public static Block<byte> Modify(BlockStream inStream, BundleModInfo inModInfo,
        Dictionary<string, EbxModEntry> inModifiedEbx, Dictionary<string, ResModEntry> inModifiedRes,
        Dictionary<Guid, ChunkModEntry> inModifiedChunks,
        Action<IModEntry, int, bool, bool, uint> onEntry)
    {
        return Modify(inStream, inModInfo, inModifiedEbx, inModifiedRes, inModifiedChunks,
            (entry, idx, isAdded, isModified, isRemoved, origSize) =>
            {
                if (!isRemoved)
                {
                    onEntry(entry, idx, isAdded, isModified, origSize);
                }
            }, out _);
    }

    /// <summary>
    /// Modifies an existing BinaryBundle metadata header, invoking <paramref name="onEntry"/> for every original and added entry
    /// with parameters: (entry, newIndex, isAdded, isModified, isRemoved, originalUncompressedSize).
    /// </summary>
    public static Block<byte> Modify(BlockStream inStream, BundleModInfo inModInfo,
        Dictionary<string, EbxModEntry> inModifiedEbx, Dictionary<string, ResModEntry> inModifiedRes,
        Dictionary<Guid, ChunkModEntry> inModifiedChunks,
        Action<IModEntry, int, bool, bool, bool, uint> onEntry,
        out Endian outEndian)
    {
        Endian endian = Endian.Big;

        uint size = inStream.ReadUInt32(Endian.Big);
        long startPos = inStream.Position;

        Sdk.IO.BinaryBundle.Magic magic = (Sdk.IO.BinaryBundle.Magic)(inStream.ReadUInt32(endian) ^ Sdk.IO.BinaryBundle.GetSalt());
        if (!Sdk.IO.BinaryBundle.IsValidMagic(magic))
        {
            endian = Endian.Little;
            uint value = (uint)magic ^ Sdk.IO.BinaryBundle.GetSalt();
            magic = (Sdk.IO.BinaryBundle.Magic)(BinaryPrimitives.ReverseEndianness(value) ^ Sdk.IO.BinaryBundle.GetSalt());

            if (!Sdk.IO.BinaryBundle.IsValidMagic(magic))
            {
                throw new InvalidDataException("Invalid BinaryBundle magic.");
            }
        }
        outEndian = endian;

        bool containsSha1 = magic == Sdk.IO.BinaryBundle.Magic.Standard;

        uint totalCount = inStream.ReadUInt32(endian);
        int ebxCount = inStream.ReadInt32(endian);
        int resCount = inStream.ReadInt32(endian);
        int chunkCount = inStream.ReadInt32(endian);
        long stringsOffset = inStream.ReadUInt32(endian) + startPos;
        long metaOffset = inStream.ReadUInt32(endian) + startPos;
        uint metaSize = inStream.ReadUInt32(endian);

        if (magic == Sdk.IO.BinaryBundle.Magic.Encrypted)
        {
            if (!KeyManager.HasKey("BundleEncryptionKey"))
            {
                throw new MissingEncryptionKeyException("bundles");
            }

            inStream.Decrypt(KeyManager.GetKey("BundleEncryptionKey"), (int)(size - 0x20), PaddingMode.None);
        }

        Sha1[] origSha1 = new Sha1[totalCount];
        for (int i = 0; i < totalCount; i++)
        {
            origSha1[i] = containsSha1 ? inStream.ReadSha1() : Sha1.Zero;
        }

        List<EbxModEntry> ebx = new(ebxCount + inModInfo.Added.Ebx.Count);
        List<ResModEntry> res = new(resCount + inModInfo.Added.Res.Count);
        List<ChunkModEntry> chunks = new(chunkCount + inModInfo.Added.Chunks.Count);
        List<Sha1> sha1 = new((int)totalCount + inModInfo.Added.Ebx.Count + inModInfo.Added.Res.Count + inModInfo.Added.Chunks.Count);

        uint strOffset = 0;
        Dictionary<string, uint> strings = new(ebxCount + resCount + inModInfo.Added.Ebx.Count + inModInfo.Added.Res.Count);
        void AddString(string s)
        {
            if (strings.TryAdd(s, strOffset))
            {
                strOffset += (uint)Encoding.UTF8.GetByteCount(s) + 1;
            }
        }

        int origIdx = 0;
        int newIdx = 0;
        HashSet<string> seenEbx = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < ebxCount; i++, origIdx++)
        {
            uint nameOffset = inStream.ReadUInt32(endian);
            uint originalSize = inStream.ReadUInt32(endian);

            long currentPos = inStream.Position;
            inStream.Position = stringsOffset + nameOffset;
            string name = inStream.ReadNullTerminatedString();
            inStream.Position = currentPos;

            seenEbx.Add(name);
            string key = name.ToLowerInvariant();

            if (inModInfo.Removed.Ebx.Contains(name) || inModInfo.Removed.Ebx.Contains(key))
            {
                onEntry(new EbxModEntry(name, origSha1[origIdx], originalSize), -1, false, false, true, originalSize);
                continue;
            }

            if ((inModInfo.Modified.Ebx.Contains(name) || inModInfo.Modified.Ebx.Contains(key)) &&
                (inModifiedEbx.TryGetValue(name, out EbxModEntry? modEntry) || inModifiedEbx.TryGetValue(key, out modEntry)))
            {
                ebx.Add(modEntry);
                sha1.Add(modEntry.Sha1);
                onEntry(modEntry, newIdx++, false, true, false, originalSize);
            }
            else
            {
                EbxModEntry origEntry = new(name, origSha1[origIdx], originalSize);
                ebx.Add(origEntry);
                sha1.Add(origSha1[origIdx]);
                onEntry(origEntry, newIdx++, false, false, false, originalSize);
            }

            AddString(name);
        }

        foreach (string name in inModInfo.Added.Ebx)
        {
            if (seenEbx.Contains(name) || !inModifiedEbx.TryGetValue(name, out EbxModEntry? modEntry))
            {
                continue;
            }
            ebx.Add(modEntry);
            sha1.Add(modEntry.Sha1);
            onEntry(modEntry, newIdx++, true, true, false, 0);
            AddString(modEntry.Name);
        }

        long resTypeOffset = inStream.Position + resCount * 2L * sizeof(uint);
        long resMetaOffset = resTypeOffset + resCount * (long)sizeof(uint);
        long resRidOffset = resMetaOffset + resCount * 0x10L;
        HashSet<string> seenRes = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < resCount; i++, origIdx++)
        {
            uint nameOffset = inStream.ReadUInt32(endian);
            uint originalSize = inStream.ReadUInt32(endian);

            long currentPos = inStream.Position;
            inStream.Position = stringsOffset + nameOffset;
            string name = inStream.ReadNullTerminatedString();

            inStream.Position = resTypeOffset + i * (long)sizeof(uint);
            uint resType = inStream.ReadUInt32(endian);

            inStream.Position = resMetaOffset + i * 0x10L;
            byte[] resMeta = inStream.ReadBytes(0x10);

            inStream.Position = resRidOffset + i * (long)sizeof(ulong);
            ulong resRid = inStream.ReadUInt64(endian);
            inStream.Position = currentPos;

            seenRes.Add(name);
            string key = name.ToLowerInvariant();

            if (inModInfo.Removed.Res.Contains(name) || inModInfo.Removed.Res.Contains(key))
            {
                onEntry(new ResModEntry(name, origSha1[origIdx], originalSize, resRid, resType, resMeta), -1, false, false, true, originalSize);
                continue;
            }

            if ((inModInfo.Modified.Res.Contains(name) || inModInfo.Modified.Res.Contains(key)) &&
                (inModifiedRes.TryGetValue(name, out ResModEntry? modEntry) || inModifiedRes.TryGetValue(key, out modEntry)))
            {
                res.Add(modEntry);
                sha1.Add(modEntry.Sha1);
                onEntry(modEntry, newIdx++, false, true, false, originalSize);
            }
            else
            {
                ResModEntry origEntry = new(name, origSha1[origIdx], originalSize, resRid, resType, resMeta);
                res.Add(origEntry);
                sha1.Add(origSha1[origIdx]);
                onEntry(origEntry, newIdx++, false, false, false, originalSize);
            }

            AddString(name);
        }

        foreach (string name in inModInfo.Added.Res)
        {
            if (seenRes.Contains(name) || !inModifiedRes.TryGetValue(name, out ResModEntry? modEntry))
            {
                continue;
            }
            res.Add(modEntry);
            sha1.Add(modEntry.Sha1);
            onEntry(modEntry, newIdx++, true, true, false, 0);
            AddString(modEntry.Name);
        }

        DbObjectList? chunkMeta = null;
        if (metaSize > 0)
        {
            inStream.Position = metaOffset;
            chunkMeta = DbObject.Deserialize(inStream)?.AsList();
        }

        inStream.Position = resRidOffset + resCount * (long)sizeof(ulong);
        HashSet<Guid> seenChunks = new();

        for (int i = 0; i < chunkCount; i++, origIdx++)
        {
            Guid id = inStream.ReadGuid(endian);
            uint logicalOffset = inStream.ReadUInt32(endian);
            uint logicalSize = inStream.ReadUInt32(endian);
            uint origBundledSize = (logicalOffset & (uint)(ProfilesLibrary.MaxBufferSize - 1)) + logicalSize;

            seenChunks.Add(id);

            if (inModInfo.Removed.Chunks.Contains(id))
            {
                onEntry(new ChunkModEntry(id, origSha1[origIdx], logicalOffset, logicalSize), -1, false, false, true, origBundledSize);
                continue;
            }

            if (inModInfo.Modified.Chunks.Contains(id) && inModifiedChunks.TryGetValue(id, out ChunkModEntry? modEntry))
            {
                chunks.Add(modEntry);
                sha1.Add(modEntry.Sha1);
                onEntry(modEntry, newIdx++, false, true, false, origBundledSize);

                if (modEntry.FirstMip != -1 && modEntry.H32 != 0)
                {
                    DbObjectDict? meta = chunkMeta?.FirstOrDefault(m => m.AsDict().AsInt("h32") == modEntry.H32)?.AsDict();
                    if (meta is null)
                    {
                        meta = DbObject.CreateDict(2);
                        meta.Set("h32", modEntry.H32);
                        meta.Set("meta", DbObject.CreateDict("meta", 1));
                        chunkMeta ??= DbObject.CreateList(1);
                        chunkMeta.Add(meta);
                    }
                    meta.AsDict("meta").Set("firstMip", modEntry.FirstMip);
                }
            }
            else
            {
                ChunkModEntry origEntry = new(id, origSha1[origIdx], logicalOffset, logicalSize);
                chunks.Add(origEntry);
                sha1.Add(origSha1[origIdx]);
                onEntry(origEntry, newIdx++, false, false, false, origBundledSize);
            }
        }

        foreach (Guid id in inModInfo.Added.Chunks)
        {
            if (seenChunks.Contains(id) || !inModifiedChunks.TryGetValue(id, out ChunkModEntry? modEntry))
            {
                continue;
            }
            chunks.Add(modEntry);
            sha1.Add(modEntry.Sha1);
            onEntry(modEntry, newIdx++, true, true, false, 0);

            chunkMeta ??= DbObject.CreateList(1);
            DbObjectDict meta = DbObject.CreateDict(2);
            meta.Set("h32", modEntry.H32);
            DbObjectDict inner = DbObject.CreateDict("meta", 1);
            if (modEntry.FirstMip != -1)
            {
                inner.Set("firstMip", modEntry.FirstMip);
            }
            meta.Set("meta", inner);
            chunkMeta.Add(meta);
        }

        inStream.Position = startPos + size;

        return WriteMetaBlock(endian, magic, containsSha1, sha1, ebx, res, chunks, chunkMeta, strings);
    }

    public static Block<byte> Create(Endian inEndian, IEnumerable<string> inEbx, IEnumerable<string> inRes,
        IEnumerable<Guid> inChunks, Dictionary<string, EbxModEntry> inModifiedEbx,
        Dictionary<string, ResModEntry> inModifiedRes, Dictionary<Guid, ChunkModEntry> inModifiedChunks)
    {
        Sdk.IO.BinaryBundle.Magic magic = Sdk.IO.BinaryBundle.GetMagic();
        bool containsSha1 = magic == Sdk.IO.BinaryBundle.Magic.Standard;

        Dictionary<string, uint> strings = new();
        List<Sha1> sha1 = new();
        List<EbxModEntry> ebx = new();
        List<ResModEntry> res = new();
        List<ChunkModEntry> chunks = new();
        uint strOffset = 0;

        void AddString(string s)
        {
            if (strings.TryAdd(s, strOffset))
            {
                strOffset += (uint)Encoding.UTF8.GetByteCount(s) + 1;
            }
        }

        foreach (string name in inEbx)
        {
            EbxModEntry entry = inModifiedEbx[name];
            sha1.Add(entry.Sha1);
            ebx.Add(entry);
            AddString(entry.Name);
        }

        foreach (string name in inRes)
        {
            ResModEntry entry = inModifiedRes[name];
            sha1.Add(entry.Sha1);
            res.Add(entry);
            AddString(entry.Name);
        }

        DbObjectList? chunkMeta = null;
        foreach (Guid id in inChunks)
        {
            ChunkModEntry entry = inModifiedChunks[id];
            sha1.Add(entry.Sha1);
            chunks.Add(entry);

            chunkMeta ??= DbObject.CreateList(1);
            DbObjectDict meta = DbObject.CreateDict(2);
            meta.Set("h32", entry.H32);
            DbObjectDict inner = DbObject.CreateDict("meta", 1);
            if (entry.FirstMip != -1)
            {
                inner.Set("firstMip", entry.FirstMip);
            }
            meta.Set("meta", inner);
            chunkMeta.Add(meta);
        }

        return WriteMetaBlock(inEndian, magic, containsSha1, sha1, ebx, res, chunks, chunkMeta, strings);
    }

    private static Block<byte> WriteMetaBlock(Endian inEndian, Sdk.IO.BinaryBundle.Magic inMagic, bool inContainsSha1,
        List<Sha1> inSha1, List<EbxModEntry> inEbx, List<ResModEntry> inRes, List<ChunkModEntry> inChunks,
        DbObjectList? inChunkMeta, Dictionary<string, uint> inStrings)
    {
        Block<byte> retVal = new(0);
        using (BlockStream stream = new(retVal, true))
        {
            stream.WriteUInt32(0xDEADBEEF, Endian.Big);
            stream.WriteUInt32((uint)inMagic ^ Sdk.IO.BinaryBundle.GetSalt(), inEndian);

            stream.WriteInt32(inSha1.Count, inEndian);
            stream.WriteInt32(inEbx.Count, inEndian);
            stream.WriteInt32(inRes.Count, inEndian);
            stream.WriteInt32(inChunks.Count, inEndian);

            stream.WriteUInt32(0xDEADBEEF, inEndian);
            stream.WriteUInt32(0xDEADBEEF, inEndian);
            stream.WriteUInt32(0xDEADBEEF, inEndian);

            if (inContainsSha1)
            {
                foreach (Sha1 value in inSha1)
                {
                    stream.WriteSha1(value);
                }
            }

            foreach (EbxModEntry entry in inEbx)
            {
                stream.WriteUInt32(inStrings[entry.Name], inEndian);
                stream.WriteUInt32((uint)entry.OriginalSize, inEndian);
            }

            long resTypeOffset = stream.Position + inRes.Count * 2L * sizeof(uint);
            long resMetaOffset = resTypeOffset + inRes.Count * (long)sizeof(uint);
            long resRidOffset = resMetaOffset + inRes.Count * 0x10L;
            for (int i = 0; i < inRes.Count; i++)
            {
                ResModEntry entry = inRes[i];
                stream.WriteUInt32(inStrings[entry.Name], inEndian);
                stream.WriteUInt32((uint)entry.OriginalSize, inEndian);

                long currentPos = stream.Position;
                stream.Position = resTypeOffset + i * (long)sizeof(uint);
                stream.WriteUInt32(entry.ResType, inEndian);

                stream.Position = resMetaOffset + i * 0x10L;
                byte[] meta = entry.ResMeta.Length == 0x10 ? entry.ResMeta : new byte[0x10];
                stream.Write(meta);

                stream.Position = resRidOffset + i * (long)sizeof(ulong);
                stream.WriteUInt64(entry.ResRid, inEndian);
                stream.Position = currentPos;
            }

            stream.Position = resRidOffset + inRes.Count * (long)sizeof(ulong);

            foreach (ChunkModEntry entry in inChunks)
            {
                stream.WriteGuid(entry.Id, inEndian);
                stream.WriteUInt32(entry.LogicalOffset, inEndian);
                stream.WriteUInt32(entry.LogicalSize, inEndian);
            }

            uint chunkMetaOffset = (uint)stream.Position - 4;
            if (inChunkMeta is not null && inChunkMeta.Count > 0)
            {
                DbObject.Serialize(stream, inChunkMeta);
            }
            uint chunkMetaSize = (uint)(stream.Position - 4 - chunkMetaOffset);

            foreach (KeyValuePair<string, uint> pair in inStrings)
            {
                stream.WriteNullTerminatedString(pair.Key);
            }

            while ((stream.Position & 15) != 0)
            {
                stream.WriteByte(0);
            }

            stream.Position = 0;
            stream.WriteUInt32((uint)stream.Length - 4, Endian.Big);

            stream.Position = 0x18;
            stream.WriteUInt32(chunkMetaOffset + chunkMetaSize, inEndian);
            stream.WriteUInt32(chunkMetaOffset, inEndian);
            stream.WriteUInt32(chunkMetaSize, inEndian);
        }

        return retVal;
    }
}
