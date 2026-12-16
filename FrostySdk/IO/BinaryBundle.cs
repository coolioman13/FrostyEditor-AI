using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using Frosty.Sdk.Exceptions;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Profiles;

namespace Frosty.Sdk.IO;

public class BinaryBundle
{
    public enum Magic : uint
    {
        Standard = 0xED1CEDB8,
        Kelvin = 0xC3889333,
        Encrypted = 0xC3E5D5C3
    }

    public EbxAssetEntry[] EbxList { get; }
    public ResAssetEntry[] ResList { get; }
    public ChunkAssetEntry[] ChunkList { get; }

    private BinaryBundle(DataStream stream)
    {
        // we use big endian for default
        Endian endian = Endian.Big;

        uint size = stream.ReadUInt32(Endian.Big);

        long startPos = stream.Position;

        Magic magic = (Magic)(stream.ReadUInt32(endian) ^ GetSalt());

        // check what endian its written in
        if (!IsValidMagic(magic))
        {
            endian = Endian.Little;
            uint value = (uint)magic ^ GetSalt();
            magic = (Magic)(BinaryPrimitives.ReverseEndianness(value) ^ GetSalt());

            if (!IsValidMagic(magic))
            {
                throw new InvalidDataException("magic");
            }
        }

        bool containsSha1 = magic == Magic.Standard;

        uint totalCount = stream.ReadUInt32(endian);
        int ebxCount = stream.ReadInt32(endian);
        int resCount = stream.ReadInt32(endian);
        int chunkCount = stream.ReadInt32(endian);
        long stringsOffset = stream.ReadUInt32(endian) + startPos;
        stream.Position += sizeof(uint) + sizeof(int); // metaOffset + metaSize

        EbxList = new EbxAssetEntry[ebxCount];
        ResList = new ResAssetEntry[resCount];
        ChunkList = new ChunkAssetEntry[chunkCount];

        Sha1[] sha1 = new Sha1[totalCount];

        // decrypt the data
        if (magic == Magic.Encrypted)
        {
            if (stream is not BlockStream blockStream)
            {
                throw new Exception("Encrypted bundle. The bundle needs to be passed in as a BlockStream.");
            }

            if (!KeyManager.HasKey("BundleEncryptionKey"))
            {
                throw new MissingEncryptionKeyException("bundles");
            }

            blockStream.Decrypt(KeyManager.GetKey("BundleEncryptionKey"), (int)(size - 0x20), PaddingMode.None);
        }

        // read sha1s
        for (int i = 0; i < totalCount; i++)
        {
            sha1[i] = containsSha1 ? stream.ReadSha1() : Sha1.Zero;
        }

        int j = 0;
        for (int i = 0; i < ebxCount; i++, j++)
        {
            uint nameOffset = stream.ReadUInt32(endian);
            uint originalSize = stream.ReadUInt32(endian);

            long currentPos = stream.Position;
            stream.Position = stringsOffset + nameOffset;
            string name = stream.ReadNullTerminatedString();

            EbxList[i] = new EbxAssetEntry(name, sha1[j], originalSize);

            stream.Position = currentPos;
        }

        long resTypeOffset = stream.Position + resCount * 2 * sizeof(uint);
        long resMetaOffset = stream.Position + resCount * 2 * sizeof(uint) + resCount * sizeof(uint);
        long resRidOffset = stream.Position + resCount * 2 * sizeof(uint) + resCount * sizeof(uint) + resCount * 0x10;
        for (int i = 0; i < resCount; i++, j++)
        {
            uint nameOffset = stream.ReadUInt32(endian);
            uint originalSize = stream.ReadUInt32(endian);

            long currentPos = stream.Position;
            stream.Position = stringsOffset + nameOffset;
            string name = stream.ReadNullTerminatedString();

            stream.Position = resTypeOffset + i * sizeof(uint);
            uint resType = stream.ReadUInt32(endian);

            stream.Position = resMetaOffset + i * 0x10;
            byte[] resMeta = stream.ReadBytes(0x10);

            stream.Position = resRidOffset + i * sizeof(ulong);
            ulong resRid = stream.ReadUInt64(endian);

            ResList[i] = new ResAssetEntry(name, sha1[j], originalSize, resRid, resType, resMeta);

            stream.Position = currentPos;
        }

        stream.Position = resRidOffset + resCount * sizeof(ulong);
        for (int i = 0; i < chunkCount; i++, j++)
        {
            ChunkList[i] = new ChunkAssetEntry(stream.ReadGuid(endian), sha1[j], stream.ReadUInt32(endian),
                stream.ReadUInt32(endian));
        }

        // we need to set the correct position, since the string table comes after the meta
        stream.Position = startPos + size;
    }

    /// <summary>
    /// Dependent on the FB version, games use different salts.
    /// If the game uses a version newer than 2017 it uses "pecn", else it uses "pecm".
    /// <see cref="ProfileVersion.Battlefield5"/> is the only game that uses "arie".
    /// </summary>
    /// <returns>The salt, that the current game uses.</returns>
    public static uint GetSalt()
    {
        const uint pecm = 0x7065636D;
        const uint pecn = 0x7065636E;
        const uint arie = 0x61726965;

        if (ProfilesLibrary.IsLoaded(ProfileVersion.Battlefield5))
        {
            return arie;
        }

        if (ProfilesLibrary.FrostbiteVersion >= "2017")
        {
            return pecn;
        }

        return pecm;
    }

    /// <summary>
    /// Only the games using the <see cref="BundleFormat.Kelvin"/> format have their own magic, the rest uses <see cref="Magic.Standard"/>.
    /// </summary>
    /// <returns>The magic the current game uses.</returns>
    public static Magic GetMagic()
    {
        switch (FileSystemManager.BundleFormat)
        {
            case BundleFormat.Kelvin:
                return Magic.Kelvin;
            default:
                return Magic.Standard;
        }
    }

    public static bool IsValidMagic(Magic magic) =>
        magic == Magic.Standard || magic == Magic.Kelvin || magic == Magic.Encrypted;

    /// <summary>
    /// Deserialize a binary stored bundle.
    /// </summary>
    public static BinaryBundle Deserialize(DataStream stream)
    {
        return new BinaryBundle(stream);
    }

    /// <summary>
    /// Reconstructs the full uncompressed BinaryBundle metadata block from a delta-patched bundle header.
    /// Advances both streams past their metadata headers (to the start of block data).
    /// </summary>
    public static Utils.Block<byte> ReconstructDeltaMeta(DataStream deltaStream, DataStream? baseStream, out uint baseBundleSize)
    {
        uint magic = deltaStream.ReadUInt32(Endian.Big);
        uint reserved = deltaStream.ReadUInt32(Endian.Big);
        if (magic != 1 || reserved != 0)
        {
            throw new InvalidDataException($"Invalid delta bundle magic ({magic}, {reserved}).");
        }

        uint patchedSize = deltaStream.ReadUInt32(Endian.Big);
        deltaStream.ReadUInt32(Endian.Big); // size of data after binary bundle

        long startOffset = deltaStream.Position;

        int bundleSize = deltaStream.ReadInt32(Endian.Big);
        baseBundleSize = baseStream?.ReadUInt32(Endian.Big) ?? 0;
        long baseBundleOffset = baseStream?.Position ?? -1;

        Utils.Block<byte> result = new(bundleSize + 4);
        using (BlockStream stream = new(result, true))
        {
            stream.WriteInt32(bundleSize, Endian.Big);

            while (deltaStream.Position < patchedSize + startOffset)
            {
                uint packed = deltaStream.ReadUInt32(Endian.Big);
                uint instructionType = (packed & 0xF0000000) >> 28;
                int blockData = (int)(packed & 0x0FFFFFFF);

                switch (instructionType)
                {
                    case 0:
                        stream.Write(baseStream!.ReadBytes(blockData));
                        break;
                    case 4:
                        baseStream!.Position += blockData;
                        break;
                    case 8:
                        stream.Write(deltaStream.ReadBytes(blockData));
                        break;
                    default:
                        throw new InvalidDataException($"Unknown delta bundle meta instruction {instructionType}.");
                }
            }

            if (baseStream is not null)
            {
                baseStream.Position = baseBundleOffset + baseBundleSize;
            }
        }

        return result;
    }
}