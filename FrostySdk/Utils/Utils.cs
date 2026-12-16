using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Frosty.Sdk.Ebx;
using Frosty.Sdk.IO;

namespace Frosty.Sdk.Utils;

public static class Utils
{
    public static string BaseDirectory { get; set; } = string.Empty;

    public static int HashString(string value, bool toLower = false)
    {
        const uint kOffset = 5381;
        const uint kPrime = 33;

        uint hash = kOffset;
        for (int i = 0; i < value.Length; i++)
        {
            hash = (hash * kPrime) ^ (byte)(toLower ? char.ToLower(value[i]) : value[i]);
        }

        return (int)hash;
    }

    public static int HashStringA(string value, bool toLower = false)
    {
        const uint kOffset = 5381;
        const uint kPrime = 33;

        uint hash = kOffset;
        for (int i = 0; i < value.Length; i++)
        {
            hash ^= (byte)(toLower ? char.ToLower(value[i]) : value[i]);
            hash *= kPrime;
        }

        return (int)hash;
    }

    public static Guid GenerateDeterministicGuid(IEnumerable<object> objects, Guid fileGuid)
    {
        Guid outGuid;

        int createCount = 0;
        HashSet<Guid> existingGuids = new();
        foreach (dynamic obj in objects)
        {
            AssetClassGuid objGuid = obj.GetInstanceGuid();
            existingGuids.Add(objGuid.ExportedGuid);
            createCount++;
        }

        Block<byte> buffer = new(stackalloc byte[20]);

        Span<byte> result = stackalloc byte[16];
        while (true)
        {
            // generate a deterministic unique guid
            using (DataStream writer = new(buffer.ToStream()))
            {
                writer.WriteGuid(fileGuid);
                writer.WriteInt32(++createCount);
            }

            MD5.HashData(buffer.ToSpan(), result);
            outGuid = new Guid(result);

            if (!existingGuids.Contains(outGuid))
            {
                break;
            }
        }

        buffer.Dispose();

        return outGuid;
    }

    public static Sha1 GenerateSha1(ReadOnlySpan<byte> buffer)
    {
        Span<byte> hashed = stackalloc byte[20];
        SHA1.HashData(buffer, hashed);
        Sha1 newSha1 = new(hashed);
        return newSha1;
    }

    public static ulong GenerateResourceId()
    {
        Random random = new();

        const ulong min = ulong.MinValue;
        const ulong max = ulong.MaxValue;

        const ulong uRange = max - min;
        ulong ulongRand;

        Span<byte> buf = stackalloc byte[8];
        do
        {
            random.NextBytes(buf);
            ulongRand = BinaryPrimitives.ReadUInt64LittleEndian(buf);

        } while (ulongRand > max - (max % uRange + 1) % uRange);

        return (ulongRand % uRange + min) | 1;
    }

    public static int CompareToBigEndian(this Guid a, Guid b)
    {
        Span<byte> bytes = stackalloc byte[0x20];

        a.TryWriteBytes(bytes);
        b.TryWriteBytes(bytes[0x10..]);

        for (int i = 0; i < 0x10; i++)
        {
            int c = bytes[i].CompareTo(bytes[i + 0x10]);
            if (c != 0)
            {
                return c;
            }
        }

        return 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>
    /// Links <paramref name="inLinkPath"/> to <paramref name="inTargetPath"/> using a symlink,
    /// falling back to a Windows hard link and finally a file copy so no elevation is required.
    /// </summary>
    public static void LinkFileOrCopy(string inLinkPath, string inTargetPath)
    {
        if (File.Exists(inLinkPath))
        {
            File.Delete(inLinkPath);
        }

        string? parent = Path.GetDirectoryName(inLinkPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        try
        {
            File.CreateSymbolicLink(inLinkPath, inTargetPath);
            return;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (PlatformNotSupportedException) { }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && CreateHardLinkW(inLinkPath, inTargetPath, IntPtr.Zero))
        {
            return;
        }

        File.Copy(inTargetPath, inLinkPath, true);
    }

    /// <summary>
    /// Links <paramref name="inLinkPath"/> to <paramref name="inTargetPath"/> using a symlink,
    /// falling back to a Windows directory junction (no admin needed) and finally a recursive copy.
    /// </summary>
    public static void LinkDirectoryOrCopy(string inLinkPath, string inTargetPath)
    {
        if (Directory.Exists(inLinkPath))
        {
            if ((System.IO.File.GetAttributes(inLinkPath) & FileAttributes.ReparsePoint) != 0)
            {
                System.IO.Directory.Delete(inLinkPath, false);
            }
            else
            {
                System.IO.Directory.Delete(inLinkPath, true);
            }
        }

        string? parent = Path.GetDirectoryName(inLinkPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        try
        {
            Directory.CreateSymbolicLink(inLinkPath, inTargetPath);
            return;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (PlatformNotSupportedException) { }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                ProcessStartInfo psi = new()
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{inLinkPath}\" \"{Path.GetFullPath(inTargetPath)}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process? proc = Process.Start(psi))
                {
                    proc?.WaitForExit(15000);
                    if (proc?.ExitCode == 0 && Directory.Exists(inLinkPath))
                    {
                        return;
                    }
                }
            }
            catch
            {
                // fall through to copy
            }
        }

        CopyDirectoryRecursive(inTargetPath, inLinkPath);
    }

    private static void CopyDirectoryRecursive(string inSourceDir, string inDestDir)
    {
        Directory.CreateDirectory(inDestDir);
        foreach (string file in Directory.EnumerateFiles(inSourceDir))
        {
            LinkFileOrCopy(Path.Combine(inDestDir, Path.GetFileName(file)), file);
        }
        foreach (string dir in Directory.EnumerateDirectories(inSourceDir))
        {
            CopyDirectoryRecursive(dir, Path.Combine(inDestDir, Path.GetFileName(dir)));
        }
    }
}