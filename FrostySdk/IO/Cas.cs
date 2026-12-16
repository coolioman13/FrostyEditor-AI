using Frosty.Sdk.IO.Compression;
using System;
using System.Diagnostics;
using System.IO;
using Frosty.Sdk.Exceptions;
using Frosty.Sdk.Interfaces;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Profiles;
using Frosty.Sdk.Utils;

namespace Frosty.Sdk.IO;

public readonly record struct CasValidationResult(
    bool IsValid,
    int BlockCount,
    int UncompressedCount,
    int CompressedCount,
    int BadBlockCount,
    long TotalDecompressedSize,
    string? FirstError);

public static class Cas
{
    public static unsafe Block<byte> CompressData(Block<byte> inData, CompressionType inType, CompressionFlags inFlags)
    {
        int blockCount = (inData.Size + ProfilesLibrary.MaxBufferSize - 1) / ProfilesLibrary.MaxBufferSize;

        Block<byte> outData = new(0);
        using (BlockStream stream = new(outData, true))
        {
            for (int i = 0; i < blockCount; i++)
            {
                int decompressedSize = Math.Min(ProfilesLibrary.MaxBufferSize, inData.Size);
                Block<byte> data = new(inData.Ptr, decompressedSize);
                data.MarkMemoryAsFragile();

                ICompressionFormat? compressor = null;
                switch (inType)
                {
                    case CompressionType.None:
                        break;
                    case CompressionType.ZStd:
                        compressor = new CompressionZStd();
                        break;
                    case CompressionType.LZ4:
                        compressor = new CompressionLZ4();
                        break;
                    case CompressionType.ZLib:
                        compressor = new CompressionZLib();
                        break;
                    case CompressionType.OodleKraken:
                        compressor = new CompressionOodle();
                        inFlags = CompressionFlags.OodleKraken;
                        break;
                    case CompressionType.OodleSelkie:
                        compressor = new CompressionOodle();
                        inFlags = CompressionFlags.OodleSelkie;
                        break;
                    case CompressionType.OodleLeviathan:
                        compressor = new CompressionOodle();
                        inFlags = CompressionFlags.OodleLeviathan;
                        break;
                    default:
                        throw new UnknownValueException<CompressionType>("CompressionType", inType);
                }

                int compSize = compressor?.GetCompressBounds(decompressedSize, inFlags) ?? decompressedSize;
                Block<byte> compBuffer = inType == CompressionType.None ? data : new(compSize);

                int compressedSize = compressor?.Compress(data, ref compBuffer, inFlags) ?? decompressedSize;

                // Frostbite expects incompressible blocks (compressedSize >= decompressedSize or >= 64 KB cap)
                // to be stored uncompressed with CompressionType.None; otherwise the engine's fixed CAS block
                // scratch buffer overflows or rejects the block (causing 0xC0000005 or startup hang).
                CompressionType blockType = inType;
                CompressionFlags blockFlags = inFlags;
                Block<byte> writeBuffer = compBuffer;
                if (blockType != CompressionType.None && (compressedSize <= 0 || compressedSize >= decompressedSize || compressedSize >= ProfilesLibrary.MaxBufferSize))
                {
                    blockType = CompressionType.None;
                    blockFlags = CompressionFlags.None;
                    compressedSize = decompressedSize;
                    writeBuffer = data;
                }

                long packed = ((blockFlags == CompressionFlags.ZStdUseDicts ? 1L : 0) << 56) | ((long)decompressedSize << 32) | ((long)(byte)blockType << 24) | (0x7L << 20) | (uint)compressedSize;
                stream.WriteInt64(packed, Endian.Big);
                stream.Write(writeBuffer.ToSpan(0, compressedSize));
                if (!ReferenceEquals(compBuffer, data))
                {
                    compBuffer.Dispose();
                }
                data.Dispose();
                inData.Shift(decompressedSize);
            }
        }
        inData.ResetShift();

        return outData;
    }

    /// <summary>
    /// Validates every CAS block header and size invariant in a compressed buffer.
    /// Rejects malformed magic nibbles, truncated headers/payloads, mismatched uncompressed sizes,
    /// and compressed blocks that failed to shrink below their decompressed size (or reached MaxBufferSize).
    /// </summary>
    public static CasValidationResult ValidateCompressedBlocks(ReadOnlySpan<byte> inCompressed, int inExpectedOriginalSize = -1, int inMaxBufferSize = 0)
    {
        int maxBlock = inMaxBufferSize > 0 ? inMaxBufferSize : ProfilesLibrary.MaxBufferSize;
        int pos = 0;
        int blockIdx = 0;
        int uncompressedCount = 0;
        int compressedCount = 0;
        int badCount = 0;
        long totalDecompressed = 0;
        string? firstError = null;

        while (pos < inCompressed.Length)
        {
            if (pos + 8 > inCompressed.Length)
            {
                firstError ??= $"Block [{blockIdx}] header truncated at byte {pos}/{inCompressed.Length}.";
                badCount++;
                break;
            }
            ulong packed = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(inCompressed.Slice(pos, 8));
            pos += 8;

            int decompressedSize = (int)((packed >> 32) & 0x00FFFFFF);
            CompressionType compressionType = (CompressionType)((packed >> 24) & 0xFF);
            int magicNibble = (int)((packed >> 20) & 0xF);
            int rawBufferSize = (int)(packed & 0x000FFFFF);
            bool isNone = (compressionType & ~CompressionType.Obfuscated) == CompressionType.None;
            int payloadSize = isNone ? decompressedSize : rawBufferSize;

            if (magicNibble != 7)
            {
                firstError ??= $"Block [{blockIdx}] has invalid magic nibble {magicNibble} (expected 7).";
                badCount++;
                break;
            }
            if (decompressedSize <= 0 || (maxBlock > 0 && decompressedSize > maxBlock))
            {
                firstError ??= $"Block [{blockIdx}] has invalid decompressedSize {decompressedSize} (max {maxBlock}).";
                badCount++;
                break;
            }
            if (isNone)
            {
                if (rawBufferSize != decompressedSize)
                {
                    firstError ??= $"Block [{blockIdx}] is CompressionType.None but raw bufferSize {rawBufferSize} != decompressedSize {decompressedSize}.";
                    badCount++;
                }
                uncompressedCount++;
            }
            else
            {
                if (rawBufferSize <= 0 || rawBufferSize >= decompressedSize || (maxBlock > 0 && rawBufferSize >= maxBlock))
                {
                    firstError ??= $"Block [{blockIdx}] ({compressionType}) did not shrink (compressedSize={rawBufferSize}, decompressedSize={decompressedSize}, max={maxBlock}); must be stored as CompressionType.None.";
                    badCount++;
                }
                compressedCount++;
            }
            if (pos + payloadSize > inCompressed.Length)
            {
                firstError ??= $"Block [{blockIdx}] payload truncated at byte {pos} (need {payloadSize}, have {inCompressed.Length - pos}).";
                badCount++;
                break;
            }

            pos += payloadSize;
            totalDecompressed += decompressedSize;
            blockIdx++;
        }

        if (firstError is null && pos != inCompressed.Length)
        {
            firstError = $"Trailing bytes after CAS blocks ({inCompressed.Length - pos} byte(s)).";
            badCount++;
        }
        if (firstError is null && inExpectedOriginalSize >= 0 && totalDecompressed != inExpectedOriginalSize)
        {
            firstError = $"Decompressed size sum {totalDecompressed} != expected {inExpectedOriginalSize}.";
            badCount++;
        }

        return new CasValidationResult(badCount == 0 && firstError is null, blockIdx, uncompressedCount, compressedCount, badCount, totalDecompressed, firstError);
    }

    /// <summary>
    /// Counts the number of CAS blocks in a contiguous compressed buffer.
    /// </summary>
    public static uint CountCompressedBlocks(ReadOnlySpan<byte> inCompressed)
    {
        uint count = 0;
        int pos = 0;
        while (pos + 8 <= inCompressed.Length)
        {
            ulong packed = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(inCompressed.Slice(pos, 8));
            pos += 8;
            if (packed == 0)
            {
                break;
            }
            int decompressedSize = (int)((packed >> 32) & 0x00FFFFFF);
            CompressionType compressionType = (CompressionType)(packed >> 24);
            int bufferSize = (int)(packed & 0x000FFFFF);
            if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None)
            {
                bufferSize = decompressedSize;
            }
            pos += bufferSize;
            count++;
        }
        return count;
    }

    /// <summary>
    /// Computes the compressed byte offset where the block containing <paramref name="inLogicalOffset"/> begins.
    /// </summary>
    public static uint ComputeRangeStart(ReadOnlySpan<byte> inCompressed, uint inLogicalOffset)
    {
        if (inLogicalOffset == 0)
        {
            return 0;
        }
        uint uncomp = 0;
        int pos = 0;
        while (pos + 8 <= inCompressed.Length)
        {
            int blockStart = pos;
            ulong packed = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(inCompressed.Slice(pos, 8));
            pos += 8;
            if (packed == 0)
            {
                break;
            }
            int decompressedSize = (int)((packed >> 32) & 0x00FFFFFF);
            CompressionType compressionType = (CompressionType)(packed >> 24);
            int bufferSize = (int)(packed & 0x000FFFFF);
            if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None)
            {
                bufferSize = decompressedSize;
            }
            if (uncomp + (uint)decompressedSize > inLogicalOffset)
            {
                return (uint)blockStart;
            }
            uncomp += (uint)decompressedSize;
            pos += bufferSize;
        }
        return 0;
    }

    public static Block<byte> DecompressData(DataStream inStream, int inOriginalSize)
    {
        Block<byte> outBuffer = new(inOriginalSize);
        while (inStream.Position < inStream.Length)
        {
            ReadBlock(inStream, outBuffer);
        }

        Debug.Assert(outBuffer.Size == 0);

        outBuffer.ResetShift();

        return outBuffer;
    }

    public static Block<byte> DecompressData(DataStream inDeltaStream, DataStream? inBaseStream, int inOriginalSize)
    {
        Block<byte> outBuffer = new(inOriginalSize);
        while (inDeltaStream.Position < inDeltaStream.Length)
        {
            uint packed = inDeltaStream.ReadUInt32(Endian.Big);
            int instructionType = (int)(packed & 0xF0000000) >> 28;
            int instructionSize = (int)(packed & 0x0FFFFFFF);

            switch (instructionType)
            {
                case 0:
                {
                    Debug.Assert(inBaseStream is not null);
                    // read base blocks
                    while (instructionSize-- > 0)
                    {
                        ReadBlock(inBaseStream, outBuffer);
                    }
                    break;
                }
                case 1:
                {
                    Debug.Assert(inBaseStream is not null);
                    // make large fixes in base block
                    using (Block<byte> toPatch = ReadBlock(inBaseStream))
                    {
                        while (instructionSize-- > 0)
                        {
                            ushort offset = inDeltaStream.ReadUInt16(Endian.Big);
                            ushort skipCount = inDeltaStream.ReadUInt16(Endian.Big);

                            // use base
                            int baseSize = offset - toPatch.ShiftAmount;
                            if (baseSize > 0)
                            {
                                toPatch.CopyTo(outBuffer, baseSize);
                                toPatch.Shift(baseSize);
                                outBuffer.Shift(baseSize);
                            }

                            // use delta
                            ReadBlock(inDeltaStream, outBuffer);

                            // skip base
                            toPatch.Shift(skipCount);
                        }

                        // fill rest with base block
                        if (toPatch.Size > 0)
                        {
                            toPatch.CopyTo(outBuffer, toPatch.Size);
                            outBuffer.Shift(toPatch.Size);
                            toPatch.Shift(toPatch.Size);
                        }
                    }

                    break;
                }
                case 2:
                {
                    Debug.Assert(inBaseStream is not null);

                    // make small fixes in base block
                    int newBlockSize = inDeltaStream.ReadUInt16(Endian.Big) + 1;
                    int currentOffset = outBuffer.ShiftAmount;

                    long curPos = inDeltaStream.Position;

                    // read base block
                    using (Block<byte> toPatch = ReadBlock(inBaseStream))
                    {
                        while (inDeltaStream.Position < curPos + instructionSize)
                        {
                            ushort offset = inDeltaStream.ReadUInt16(Endian.Big);
                            byte skipCount = inDeltaStream.ReadByte();
                            byte addCount = inDeltaStream.ReadByte();

                            // use base
                            int baseSize = offset - toPatch.ShiftAmount;
                            if (baseSize > 0)
                            {
                                toPatch.CopyTo(outBuffer, baseSize);
                                toPatch.Shift(baseSize);
                                outBuffer.Shift(baseSize);
                            }

                            // skip base
                            toPatch.Shift(skipCount);

                            // add delta
                            inDeltaStream.ReadExactly(outBuffer.ToSpan(0, addCount));
                            outBuffer.Shift(addCount);
                        }

                        // fill rest with base block
                        int restSize = newBlockSize - (outBuffer.ShiftAmount - currentOffset);
                        if (restSize > 0)
                        {
                            toPatch.CopyTo(outBuffer, restSize);
                            toPatch.Shift(restSize);
                            outBuffer.Shift(restSize);
                        }

                        Debug.Assert(toPatch.Size == 0, "Didnt read base block completely");
                    }

                    Debug.Assert(outBuffer.ShiftAmount - currentOffset == newBlockSize, "Fuck");

                    break;
                }
                case 3:
                {
                    // read delta blocks
                    while (instructionSize-- > 0)
                    {
                        ReadBlock(inDeltaStream, outBuffer);
                    }
                    break;
                }
                case 4:
                {
                    Debug.Assert(inBaseStream is not null);

                    // skip base blocks
                    while (instructionSize-- > 0)
                    {
                        ReadBlock(inBaseStream, null);
                    }
                    break;
                }
                default:
                    throw new InvalidDataException("block type");
            }
        }

        Debug.Assert(inBaseStream?.Position == inBaseStream?.Length);
        Debug.Assert(outBuffer.Size == 0);

        outBuffer.ResetShift();

        return outBuffer;
    }

    public static Block<byte> DecompressData(DataStream inDeltaStream, DataStream? inBaseStream, int inOriginalSize, int inMidInstructionSize)
    {
        Block<byte> outBuffer = new(inOriginalSize);
        bool startBlock = true;
        while (inDeltaStream.Position < inDeltaStream.Length)
        {
            uint packed = inDeltaStream.ReadUInt32(Endian.Big);
            int instructionType = (int)(packed & 0xF0000000) >> 28;
            int instructionSize = (int)(packed & 0x0FFFFFFF);

            switch (instructionType)
            {
                case 0:
                {
                    // read base blocks
                    Debug.Assert(inBaseStream is not null);
                    while (instructionSize-- > 0)
                    {
                        if (startBlock && inMidInstructionSize != -1 && instructionSize >= inMidInstructionSize)
                        {
                            ReadBlock(inBaseStream, null);
                        }
                        else
                        {
                            ReadBlock(inBaseStream, outBuffer);
                        }

                        if (inBaseStream.Position >= inBaseStream.Length && inDeltaStream.Position >= inDeltaStream.Length)
                        {
                            Debug.Assert(inBaseStream.Position == inBaseStream.Length);
                            Debug.Assert(inDeltaStream.Position == inDeltaStream.Length);

                            outBuffer.ResetShift();

                            return outBuffer;
                        }
                    }
                    break;
                }
                case 1:
                {
                    // make large fixes in base block
                    Debug.Assert(inBaseStream is not null);
                    using (Block<byte> toPatch = ReadBlock(inBaseStream))
                    {
                        while (instructionSize-- > 0)
                        {
                            ushort offset = inDeltaStream.ReadUInt16(Endian.Big);
                            ushort skipCount = inDeltaStream.ReadUInt16(Endian.Big);

                            // use base
                            int baseSize = offset - toPatch.ShiftAmount;
                            if (baseSize > 0)
                            {
                                if (!startBlock || inMidInstructionSize == -1 || instructionSize < inMidInstructionSize)
                                {
                                    toPatch.CopyTo(outBuffer, baseSize);
                                    outBuffer.Shift(baseSize);
                                }

                                toPatch.Shift(baseSize);
                            }

                            // use delta
                            if (startBlock && inMidInstructionSize != -1 && instructionSize >= inMidInstructionSize)
                            {
                                ReadBlock(inDeltaStream, null);
                            }
                            else
                            {
                                ReadBlock(inDeltaStream, outBuffer);
                            }

                            // skip base
                            toPatch.Shift(skipCount);

                            if (instructionSize != 0 && inBaseStream.Position >= inBaseStream.Length && inDeltaStream.Position >= inDeltaStream.Length)
                            {
                                Debug.Assert(inBaseStream.Position == inBaseStream.Length);
                                Debug.Assert(inDeltaStream.Position == inDeltaStream.Length);

                                outBuffer.ResetShift();

                                return outBuffer;
                            }
                        }

                        // fill rest with base block
                        if (toPatch.Size > 0)
                        {
                            toPatch.CopyTo(outBuffer, toPatch.Size);
                            outBuffer.Shift(toPatch.Size);
                            toPatch.Shift(toPatch.Size);
                        }
                    }

                    break;
                }
                case 2:
                {
                    // make small fixes in base block
                    Debug.Assert(inBaseStream is not null);

                    int newBlockSize = inDeltaStream.ReadUInt16(Endian.Big) + 1;
                    int currentOffset = outBuffer.ShiftAmount;

                    long curPos = inDeltaStream.Position;

                    // read base block
                    using (Block<byte> toPatch = ReadBlock(inBaseStream))
                    {
                        while (inDeltaStream.Position < curPos + instructionSize)
                        {
                            ushort offset = inDeltaStream.ReadUInt16(Endian.Big);
                            byte skipCount = inDeltaStream.ReadByte();
                            byte addCount = inDeltaStream.ReadByte();

                            // use base
                            int baseSize = offset - toPatch.ShiftAmount;
                            if (baseSize > 0)
                            {
                                toPatch.CopyTo(outBuffer, baseSize);
                                toPatch.Shift(baseSize);
                                outBuffer.Shift(baseSize);
                            }

                            // skip base
                            toPatch.Shift(skipCount);

                            // add delta
                            inDeltaStream.ReadExactly(outBuffer.ToSpan(0, addCount));
                            outBuffer.Shift(addCount);
                        }

                        // fill rest with base block
                        int restSize = newBlockSize - (outBuffer.ShiftAmount - currentOffset);
                        if (restSize > 0)
                        {
                            toPatch.CopyTo(outBuffer, restSize);
                            toPatch.Shift(restSize);
                            outBuffer.Shift(restSize);
                        }

                        Debug.Assert(toPatch.Size == 0, "Didnt read base block completely");
                    }

                    Debug.Assert(outBuffer.ShiftAmount - currentOffset == newBlockSize, "Fuck");

                    break;
                }
                case 3:
                {
                    // read delta blocks
                    while (instructionSize-- > 0)
                    {
                        if (startBlock && inMidInstructionSize != -1 && instructionSize >= inMidInstructionSize)
                        {
                            ReadBlock(inDeltaStream, null);
                        }
                        else
                        {
                            ReadBlock(inDeltaStream, outBuffer);
                        }

                        if ((inBaseStream?.Position ?? 0) >= (inBaseStream?.Length ?? 0) && inDeltaStream.Position >= inDeltaStream.Length)
                        {
                            Debug.Assert(inBaseStream?.Position == inBaseStream?.Length);
                            Debug.Assert(inDeltaStream.Position == inDeltaStream.Length);

                            outBuffer.ResetShift();

                            return outBuffer;
                        }
                    }
                    break;
                }
                case 4:
                {
                    // skip base blocks
                    Debug.Assert(inBaseStream is not null);
                    while (instructionSize-- > 0)
                    {
                        ReadBlock(inBaseStream, null);

                        // probably not needed, but just add it just in case
                        if (inBaseStream.Position >= inBaseStream.Length && inDeltaStream.Position >= inDeltaStream.Length)
                        {
                            Debug.Assert(inBaseStream.Position == inBaseStream.Length);
                            Debug.Assert(inDeltaStream.Position == inDeltaStream.Length);

                            outBuffer.ResetShift();

                            return outBuffer;
                        }
                    }
                    break;
                }
                default:
                    throw new InvalidDataException("block type");
            }

            startBlock = false;

            if ((inBaseStream?.Position ?? 0) >= (inBaseStream?.Length ?? 0) && inDeltaStream.Position >= inDeltaStream.Length)
            {
                Debug.Assert(inBaseStream?.Position == inBaseStream?.Length);
                Debug.Assert(inDeltaStream.Position == inDeltaStream.Length);

                outBuffer.ResetShift();

                return outBuffer;
            }
        }

        while ((inBaseStream?.Position ?? 0) < (inBaseStream?.Length ?? 0))
        {
            ReadBlock(inBaseStream!, outBuffer);
        }

        Debug.Assert(outBuffer.Size == 0);

        outBuffer.ResetShift();

        return outBuffer;
    }

    public static long GetUncompressedSize(DataStream inStream)
    {
        ulong packed = inStream.ReadUInt64(Endian.Big);

        if (packed == 0)
        {
            return 0;
        }

        int decompressedSize = (int)((packed >> 32) & 0x00FFFFFF);
        CompressionType compressionType = (CompressionType)(packed >> 24);
        Debug.Assert(((packed >> 20) & 0xF) == 7, "Invalid cas data");
        int bufferSize = (int)(packed & 0x000FFFFF);

        if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None)
        {
            bufferSize = decompressedSize;
        }

        inStream.Position += bufferSize;

        return decompressedSize;
    }

    public static long GetOriginalSize(DataStream inStream)
    {
        long uncompressedSize = 0;

        while (inStream.Position < inStream.Length)
        {
            ulong packed = inStream.ReadUInt64(Endian.Big);

            if (packed == 0)
            {
                return 0;
            }

            int decompressedSize = (int)((packed >> 32) & 0x00FFFFFF);
            CompressionType compressionType = (CompressionType)(packed >> 24);
            Debug.Assert(((packed >> 20) & 0xF) == 7, "Invalid cas data");
            int bufferSize = (int)(packed & 0x000FFFFF);

            if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None)
            {
                bufferSize = decompressedSize;
            }

            inStream.Position += bufferSize;

            uncompressedSize += decompressedSize;
        }

        return uncompressedSize;
    }

    public static long GetOriginalSize(DataStream inDeltaStream, DataStream? inBaseStream)
    {
        throw new NotImplementedException();
    }

    public static long GetOriginalSize(DataStream inDeltaStream, DataStream? inBaseStream, int inMidInstructionSize)
    {
        throw new NotImplementedException();
    }

    public static long GetCompressedSize(DataStream inStream, long inUncompressedSize)
    {
        long compressedSize = 0;
        while (inStream.Position < inStream.Length)
        {
            ulong packed = inStream.ReadUInt64(Endian.Big);

            if (packed == 0)
            {
                continue;
            }

            int decompressedSize = (int)((packed >> 32) & 0x00FFFFFF);
            CompressionType compressionType = (CompressionType)(packed >> 24);
            Debug.Assert(((packed >> 20) & 0xF) == 7, "Invalid cas data");
            int bufferSize = (int)(packed & 0x000FFFFF);

            if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None)
            {
                bufferSize = decompressedSize;
            }

            compressedSize += bufferSize + sizeof(ulong);

            inStream.Position += bufferSize;

            inUncompressedSize -= decompressedSize;
            if (inUncompressedSize <= 0)
            {
                Debug.Assert(inUncompressedSize == 0);
                break;
            }
        }

        return compressedSize;
    }

    private static unsafe void ReadBlock(DataStream inStream, Block<byte>? outBuffer)
    {
        ulong packed = inStream.ReadUInt64(Endian.Big);

        if (packed == 0)
        {
            // empty block just return, no point in parsing the header
            return;
        }

        byte flags = (byte)(packed >> 56);
        int decompressedSize = (int)((packed >> 32) & 0x00FFFFFF);
        CompressionType compressionType = (CompressionType)(packed >> 24);
        Debug.Assert(((packed >> 20) & 0xF) == 7, "Invalid cas data");
        int bufferSize = (int)(packed & 0x000FFFFF);

        if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None)
        {
            bufferSize = decompressedSize;
        }

        Block<byte> compressedBuffer;
        if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None && outBuffer is not null)
        {
            compressedBuffer = new Block<byte>(outBuffer.Ptr, bufferSize);
            compressedBuffer.MarkMemoryAsFragile();
        }
        else
        {
            compressedBuffer = new Block<byte>(bufferSize);
        }

        inStream.ReadExactly(compressedBuffer);
        if (outBuffer is not null)
        {
            Decompress(compressedBuffer, compressionType, flags, decompressedSize, outBuffer);
        }

        compressedBuffer.Dispose();
        outBuffer?.Shift(decompressedSize);
    }

    private static Block<byte> ReadBlock(DataStream inStream)
    {
        ulong packed = inStream.ReadUInt64(Endian.Big);

        byte flags = (byte)(packed >> 56);
        int decompressedSize = (int)((packed >> 32) & 0x00FFFFFF);
        CompressionType compressionType = (CompressionType)(packed >> 24);
        Debug.Assert(((packed >> 20) & 0xF) == 7, "Invalid cas data");
        int bufferSize = (int)(packed & 0x000FFFFF);

        Block<byte> outBuffer = new(decompressedSize);

        if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None)
        {
            bufferSize = decompressedSize;
        }

        Block<byte> compressedBuffer;
        if ((compressionType & ~CompressionType.Obfuscated) == CompressionType.None)
        {
            compressedBuffer = outBuffer;
        }
        else
        {
            compressedBuffer = new Block<byte>(bufferSize);
        }

        inStream.ReadExactly(compressedBuffer);
        Decompress(compressedBuffer, compressionType, flags, decompressedSize, outBuffer);

        // dispose compressed buffer, unless there wasn't a compressed buffer
        if ((compressionType & ~CompressionType.Obfuscated) != CompressionType.None)
        {
            compressedBuffer.Dispose();
        }

        return outBuffer;
    }

    private static unsafe void Decompress(Block<byte> inCompressedBuffer, CompressionType inCompressionType, byte inFlags,
        int inDecompressedSize, Block<byte> outBuffer)
    {
        if (inCompressionType.HasFlag(CompressionType.Obfuscated))
        {
            // this probably only exist in FIFA 19
            // should be fine to check for it here, since i doubt they will ever have 128 different compression types
            // currently they are at 25
            if (!ProfilesLibrary.IsLoaded(ProfileVersion.Fifa19))
            {
                throw new Exception("obfuscation");
            }

            byte[] key = KeyManager.GetKey("CasObfuscationKey");
            for (int i = 0; i < inCompressedBuffer.Size; i++)
            {
                inCompressedBuffer[i] ^= key[i & 0x3FFF];
            }
        }

        ICompressionFormat? decompressor = null;
        switch (inCompressionType & ~CompressionType.Obfuscated)
        {
            case CompressionType.None:
                // we already read the data into the outBuffer so nothing to do
                break;
            case CompressionType.ZLib:
                decompressor = new CompressionZLib();
                break;
            case CompressionType.ZStd:
                decompressor = new CompressionZStd();
                break;
            case CompressionType.LZ4:
                decompressor = new CompressionLZ4();
                break;
            case CompressionType.OodleKraken:
            case CompressionType.OodleSelkie:
            case CompressionType.OodleLeviathan:
            {
                CompressionOodle oodle = new();
                // oodle being annoying, it throws an error when the buffer is bigger than the original size
                Block<byte> actualSizedOutBuffer = new(outBuffer.Ptr, inDecompressedSize);
                actualSizedOutBuffer.MarkMemoryAsFragile();
                oodle.Decompress(inCompressedBuffer, ref actualSizedOutBuffer, CompressionFlags.OodleKraken);
                actualSizedOutBuffer.Dispose();
                return;
            }
            default:
                throw new NotImplementedException($"Compression type: {inCompressionType}");
        }
        decompressor?.Decompress(inCompressedBuffer, ref outBuffer, inFlags != 0 ? CompressionFlags.ZStdUseDicts : CompressionFlags.None);
    }
}