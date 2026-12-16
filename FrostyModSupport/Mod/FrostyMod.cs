using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Frosty.ModSupport.Interfaces;
using Frosty.ModSupport.Mod.Resources;
using Frosty.Sdk;
using Frosty.Sdk.IO;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Infos;
using Frosty.Sdk.Utils;

namespace Frosty.ModSupport.Mod;

public class FrostyMod : IResourceContainer
{
    /// <summary>
    /// Mod Format Versions:
    /// <para>  FBMOD   - Initial Version</para>
    /// <para>  FBMODV1 - (Unknown)</para>
    /// <para>  FBMODV2 - Special action added for chunks bundles</para>
    ///
    /// <para>  1 - Start of new binary format</para>
    /// <para>    - Support for custom data handlers (only for legacy files for now)</para>
    /// <para>  2 - Merging of defined res files (eg. ShaderBlockDepot)</para>
    /// <para>  3 - Added user data</para>
    /// <para>  4 - Various structural changes as well as removal of modifiedBundles</para>
    /// <para>  5 - Added link for the ModPage</para>
    /// <para>  6 - Storing of Added/Removed Bundles and SuperBundles</para>
    /// </summary>
    public const uint Version = 6;
    public const ulong Magic = 0x01005954534F5246;


    public IEnumerable<BaseModResource> Resources => m_resources;

    public FrostyModDetails ModDetails { get; }

    public uint Head { get; }

    public Sha1 Sha1 { get; }

    private BaseModResource[] m_resources;
    private ResourceData[] m_data;

    private FrostyMod(FrostyModDetails inModDetails, uint inHead, Sha1 inSha1, BaseModResource[] inResources, ResourceData[] inData)
    {
        ModDetails = inModDetails;
        Head = inHead;
        Sha1 = inSha1;
        m_resources = inResources;
        m_data = inData;
    }

    public ResourceData GetData(int inIndex)
    {
        return m_data[inIndex];
    }

    /// <summary>
    /// Loads a mod from a file.
    /// </summary>
    /// <param name="inPath">The path to the file.</param>
    /// <returns>The mod or null if the file does not exist, its not a fbmod, its an older format or it was made for another profile.</returns>
    /// <exception cref="Exception">When the mod file is corrupted.</exception>
    public static FrostyMod? Load(string inPath)
    {
        FileInfo fileInfo = new(inPath);
        if (!fileInfo.Exists)
        {
            return null;
        }

        using (BlockStream stream = BlockStream.FromFile(fileInfo.FullName, false))
        {
            // read header
            if (Magic != stream.ReadUInt64())
            {
                return null;
            }

            if (Version != stream.ReadUInt32())
            {
                return null;
            }

            long dataOffset = stream.ReadInt64();
            int dataCount = stream.ReadInt32();

            if (ProfilesLibrary.ProfileName != stream.ReadNullTerminatedString())
            {
                return null;
            }

            uint head = stream.ReadUInt32();

            FrostyModDetails modDetails = new(stream.ReadNullTerminatedString(), stream.ReadNullTerminatedString(),
                stream.ReadNullTerminatedString(), stream.ReadNullTerminatedString(), stream.ReadNullTerminatedString(),
                stream.ReadNullTerminatedString());

            // read resources
            Sha1 sha1 = stream.ReadSha1();
            int resourceCount = stream.ReadInt32();
            BaseModResource[] resources = new BaseModResource[resourceCount];
            for (int i = 0; i < resourceCount; i++)
            {
                ModResourceType type = (ModResourceType)stream.ReadByte();
                switch (type)
                {
                    case ModResourceType.Embedded:
                        resources[i] = new EmbeddedModResource(stream);
                        break;
                    case ModResourceType.Bundle:
                        resources[i] = new BundleModResource(stream);
                        break;
                    case ModResourceType.Ebx:
                        resources[i] = new EbxModResource(stream);
                        break;
                    case ModResourceType.Res:
                        resources[i] = new ResModResource(stream);
                        break;
                    case ModResourceType.Chunk:
                        resources[i] = new ChunkModResource(stream);
                        break;
                    case ModResourceType.FsFile:
                        resources[i] = new FsFileModResource(stream);
                        break;
                    case ModResourceType.Invalid:
                        // idk
                        break;
                    default:
                        throw new Exception("Unknown mod resource type");
                }
            }

            // read data
            stream.Position = dataOffset;
            ResourceData[] data = new ResourceData[dataCount];
            long offset = dataOffset + dataCount * 12;
            for (int i = 0; i < dataCount; i++)
            {
                data[i] = new ResourceData(fileInfo.FullName, offset + stream.ReadInt64(), stream.ReadInt32());
            }

            return new FrostyMod(modDetails, head, sha1, resources, data);
        }
    }

    /// <summary>
    /// Gets the ModDetails of a mod.
    /// </summary>
    /// <param name="inPath">The file path of the mod.</param>
    /// <returns>The <see cref="FrostyModDetails"/> of that mod or null if the file doesnt exist, its not an fbmod or an older version of the format.</returns>
    public static FrostyModDetails? GetModDetails(string inPath)
    {
        if (!File.Exists(inPath))
        {
            return null;
        }

        using (BlockStream stream = BlockStream.FromFile(inPath, false))
        {
            // read header
            if (Magic != stream.ReadUInt64())
            {
                return null;
            }

            if (Version != stream.ReadUInt32())
            {
                return null;
            }

            stream.Position += sizeof(long) + sizeof(int);

            if (ProfilesLibrary.ProfileName != stream.ReadNullTerminatedString())
            {
                return null;
            }

            stream.Position += sizeof(uint);

            return new FrostyModDetails(stream.ReadNullTerminatedString(),
                stream.ReadNullTerminatedString(), stream.ReadNullTerminatedString(), stream.ReadNullTerminatedString(),
                stream.ReadNullTerminatedString(), stream.ReadNullTerminatedString());
        }
    }

    /// <summary>
    /// Saves a mod to a file.
    /// </summary>
    /// <param name="inPath">The path of the file.</param>
    /// <param name="inResources">The resources of the mod.</param>
    /// <param name="inData">The data of the resources.</param>
    /// <param name="inModDetails">The details of the mod.</param>
    public static void Save(string inPath, BaseModResource[] inResources, Block<byte>[] inData,
        FrostyModDetails inModDetails)
    {
        Save(inPath, inResources, inData, inModDetails, FileSystemManager.Head);
    }

    internal static void Save(string inPath, BaseModResource[] inResources, Block<byte>[] inData,
        FrostyModDetails inModDetails, uint inHead)
    {
        int headerSize = sizeof(ulong) + sizeof(uint) +
                   sizeof(long) + sizeof(int) +
                   Encoding.UTF8.GetByteCount(ProfilesLibrary.ProfileName) + 1 + sizeof(uint) +
                   Encoding.UTF8.GetByteCount(inModDetails.Title) + 1 + Encoding.UTF8.GetByteCount(inModDetails.Author) + 1 +
                   Encoding.UTF8.GetByteCount(inModDetails.Version) + 1 + Encoding.UTF8.GetByteCount(inModDetails.Description) + 1 +
                   Encoding.UTF8.GetByteCount(inModDetails.Category) + 1 + Encoding.UTF8.GetByteCount(inModDetails.ModPageLink) + 1 + 20;

        Block<byte> resources = new(0);
        using (BlockStream stream = new(resources, true))
        {
            stream.WriteInt32(inResources.Length);

            foreach (BaseModResource resource in inResources)
            {
                resource.Write(stream);
            }
        }

        Block<byte> data = new(0);
        Block<byte> dataHeader = new(inData.Length * (sizeof(long) + sizeof(int)));
        using (BlockStream stream = new(dataHeader, true))
        using (BlockStream dataStream = new(data, true))
        {
            foreach (Block<byte> subData in inData)
            {
                stream.WriteInt64(dataStream.Position);
                stream.WriteInt32(subData.Size);

                dataStream.Write(subData);
            }
        }

        Block<byte> file = new(headerSize + resources.Size + dataHeader.Size + data.Size);
        using (BlockStream stream = new(file, true))
        {
            stream.WriteUInt64(Magic);
            stream.WriteUInt32(Version);

            stream.WriteInt64(headerSize + resources.Size);
            stream.WriteInt32(inData.Length);

            stream.WriteNullTerminatedString(ProfilesLibrary.ProfileName);
            stream.WriteUInt32(inHead);

            stream.WriteNullTerminatedString(inModDetails.Title);
            stream.WriteNullTerminatedString(inModDetails.Author);
            stream.WriteNullTerminatedString(inModDetails.Category);
            stream.WriteNullTerminatedString(inModDetails.Version);
            stream.WriteNullTerminatedString(inModDetails.Description);
            stream.WriteNullTerminatedString(inModDetails.ModPageLink);

            stream.WriteSha1(Frosty.Sdk.Utils.Utils.GenerateSha1(resources));

            stream.Write(resources);
            resources.Dispose();

            stream.Write(dataHeader);
            stream.Write(data);
            dataHeader.Dispose();
            data.Dispose();
        }

        using (FileStream stream = new(inPath, FileMode.Create, FileAccess.Write))
        {
            stream.Write(file);
            file.Dispose();
        }
    }

    /// <summary>
    /// Saves a mod in the legacy Frosty v1 binary format (version 5) for compatibility with Frosty Mod Manager 1.0.6.x.
    /// Note: bundle removals and FsFile entries are not supported by the v5 format and are omitted.
    /// </summary>
    public static void SaveV5(string inPath, BaseModResource[] inResources, Block<byte>[] inData,
        FrostyModDetails inModDetails, uint? inHead = null)
    {
        uint head = inHead ?? FileSystemManager.Head;
        Dictionary<int, int> bundleIdToNameHash = new();
        Dictionary<int, string> superBundleIdToName = new();

        if (AssetManager.IsInitialized)
        {
            foreach (BundleInfo b in AssetManager.EnumerateBundleInfos())
            {
                bundleIdToNameHash[b.Id] = Frosty.Sdk.Utils.Utils.HashString(b.Name, true);
            }
        }
        if (FileSystemManager.IsInitialized)
        {
            foreach (SuperBundleInstallChunk sbIc in FileSystemManager.EnumerateSuperBundleInstallChunks())
            {
                superBundleIdToName[sbIc.Id] = sbIc.Name;
            }
        }

        // Also register newly added bundles from this mod so their v1 name hash resolves cleanly
        foreach (BaseModResource res in inResources)
        {
            if (res is BundleModResource bmr)
            {
                bundleIdToNameHash[bmr.BundleHash] = Frosty.Sdk.Utils.Utils.HashString(bmr.Name, true);
            }
        }

        List<BaseModResource> v5Resources = inResources
            .Where(r => r.Type != ModResourceType.FsFile && r.Type != ModResourceType.Invalid)
            .ToList();

        Block<byte> resources = new(0);
        using (BlockStream stream = new(resources, true))
        {
            stream.WriteInt32(v5Resources.Count);
            foreach (BaseModResource resource in v5Resources)
            {
                stream.WriteByte((byte)resource.Type);
                stream.WriteInt32(resource.ResourceIndex);
                stream.WriteNullTerminatedString(resource.Name);

                if (resource.ResourceIndex != -1)
                {
                    stream.WriteSha1(resource.Sha1);
                    stream.WriteInt64(resource.OriginalSize);
                    stream.WriteByte((byte)resource.Flags);
                    stream.WriteInt32(resource.HandlerHash);
                    stream.WriteNullTerminatedString(resource.UserData);
                }

                List<int> addedHashes = new();
                foreach (int bid in resource.AddedBundles)
                {
                    int h = bundleIdToNameHash.TryGetValue(bid, out int mapped) ? mapped : bid;
                    if (!addedHashes.Contains(h))
                    {
                        addedHashes.Add(h);
                    }
                }
                if (resource is ChunkModResource cmrForBundle && addedHashes.Count == 0 && cmrForBundle.AddedSuperBundles.Any())
                {
                    addedHashes.Add(Frosty.Sdk.Utils.Utils.HashString("chunks"));
                }

                stream.WriteInt32(addedHashes.Count);
                foreach (int h in addedHashes)
                {
                    stream.WriteInt32(h);
                }

                switch (resource)
                {
                    case BundleModResource bundle:
                    {
                        string sbName = superBundleIdToName.TryGetValue(bundle.SuperBundleHash, out string? n) ? n : string.Empty;
                        stream.WriteNullTerminatedString(sbName);
                        stream.WriteInt32(string.IsNullOrEmpty(sbName) ? bundle.SuperBundleHash : Frosty.Sdk.Utils.Utils.HashStringA(sbName, true));
                        break;
                    }
                    case ResModResource res:
                    {
                        stream.WriteUInt32(res.ResType);
                        stream.WriteUInt64(res.ResRid);
                        byte[] meta = res.ResMeta.Length == 0x10 ? res.ResMeta : new byte[0x10];
                        stream.WriteInt32(meta.Length);
                        stream.Write(meta);
                        break;
                    }
                    case ChunkModResource chunk:
                    {
                        stream.WriteUInt32(chunk.RangeStart);
                        stream.WriteUInt32(chunk.RangeEnd);
                        stream.WriteUInt32(chunk.LogicalOffset);
                        stream.WriteUInt32(chunk.LogicalSize);
                        stream.WriteInt32(chunk.H32);
                        stream.WriteInt32(chunk.FirstMip);
                        break;
                    }
                }
            }
        }

        Block<byte> data = new(0);
        Block<byte> dataHeader = new(0);
        using (BlockStream stream = new(dataHeader, true))
        using (BlockStream dataStream = new(data, true))
        {
            foreach (Block<byte> subData in inData)
            {
                stream.WriteInt64(dataStream.Position);
                stream.WriteInt64(subData.Size);
                dataStream.Write(subData);
            }
        }

        Block<byte> header = new(0);
        using (BlockStream stream = new(header, true))
        {
            stream.WriteUInt64(Magic);
            stream.WriteUInt32(5);
            stream.WriteInt64(0); // placeholder for dataOffset
            stream.WriteInt32(inData.Length);
            // Frosty 1.0.6.x NativeWriter.WriteSizedString writes length + UTF-8 bytes without a trailing NUL.
            byte[] profileBytes = Encoding.UTF8.GetBytes(ProfilesLibrary.ProfileName);
            stream.Write7BitEncodedInt32(profileBytes.Length);
            stream.Write(profileBytes);
            stream.WriteUInt32(head);
            stream.WriteNullTerminatedString(inModDetails.Title);
            stream.WriteNullTerminatedString(inModDetails.Author);
            stream.WriteNullTerminatedString(inModDetails.Category);
            stream.WriteNullTerminatedString(inModDetails.Version);
            stream.WriteNullTerminatedString(inModDetails.Description);
            stream.WriteNullTerminatedString(inModDetails.ModPageLink);

            long dataOffset = stream.Length + resources.Size;
            stream.Position = sizeof(ulong) + sizeof(uint);
            stream.WriteInt64(dataOffset);
        }

        using (FileStream fs = new(inPath, FileMode.Create, FileAccess.Write))
        {
            fs.Write(header);
            fs.Write(resources);
            if (inData.Length > 0)
            {
                fs.Write(dataHeader.ToSpan(0, inData.Length * sizeof(long) * 2));
                fs.Write(data);
            }
        }

        header.Dispose();
        resources.Dispose();
        dataHeader.Dispose();
        data.Dispose();
    }
}