using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Frosty.ModSupport.Mod;

namespace Frosty.Ai.Core.Project;

public sealed class ProjectMetadata
{
    public int SchemaVersion { get; set; } = 2;
    public string Profile { get; set; } = string.Empty;
    public uint Head { get; set; }
    public string CreatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public string UpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public string? Notes { get; set; }
}

public sealed class ProjectBundleEntry
{
    public string Name { get; set; } = string.Empty;
    public string SuperBundle { get; set; } = string.Empty;
}

public sealed class ProjectEbxEntry
{
    /// <summary>Lowercase Frostbite asset path without extension (e.g. gameplay/kits/plant_peashooter).</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Relative path inside project folder (e.g. ebx/gameplay/kits/plant_peashooter.ebx.json), or null for bundle-only edits.</summary>
    public string? File { get; set; }
    /// <summary>json, dbx, or ebx.</summary>
    public string Format { get; set; } = "json";
    public bool IsAdded { get; set; }
    public bool IsModified { get; set; } = true;
    public string? PartitionGuid { get; set; }
    public string? PrimaryInstanceGuid { get; set; }
    public string? Type { get; set; }
    public string UserData { get; set; } = string.Empty;
    public List<string> AddedBundles { get; set; } = new();
    public List<string> RemovedBundles { get; set; } = new();
    /// <summary>Optional bundle hashes retained for compatibility if a bundle name wasn't resolved.</summary>
    public List<int> AddedBundleIds { get; set; } = new();
    public List<int> RemovedBundleIds { get; set; } = new();
}

public sealed class ProjectResEntry
{
    public string Name { get; set; } = string.Empty;
    public string? File { get; set; }
    public bool IsAdded { get; set; }
    public bool IsModified { get; set; } = true;
    public uint ResType { get; set; }
    public string? ResTypeName { get; set; }
    public ulong ResRid { get; set; }
    public string ResMetaHex { get; set; } = "00000000000000000000000000000000";
    public int HandlerHash { get; set; }
    public string UserData { get; set; } = string.Empty;
    public List<string> AddedBundles { get; set; } = new();
    public List<string> RemovedBundles { get; set; } = new();
    public List<int> AddedBundleIds { get; set; } = new();
    public List<int> RemovedBundleIds { get; set; } = new();
}

public sealed class ProjectChunkEntry
{
    public string Id { get; set; } = string.Empty;
    public string? File { get; set; }
    public bool IsAdded { get; set; }
    public bool IsModified { get; set; } = true;
    public int H32 { get; set; }
    public int FirstMip { get; set; } = -1;
    public uint LogicalOffset { get; set; }
    public uint LogicalSize { get; set; }
    public uint RangeStart { get; set; }
    public uint RangeEnd { get; set; }
    public bool IsTexture { get; set; }
    public List<string> AddedBundles { get; set; } = new();
    public List<string> RemovedBundles { get; set; } = new();
    public List<string> AddedSuperBundles { get; set; } = new();
    public List<string> RemovedSuperBundles { get; set; } = new();
    public List<int> AddedBundleIds { get; set; } = new();
    public List<int> RemovedBundleIds { get; set; } = new();
}

public sealed class ProjectFsFileEntry
{
    public string Name { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public bool IsAdded { get; set; }
}

public sealed class ProjectStringOverride
{
    /// <summary>Optional source string ID (e.g. ID_M_MOD_CUSTOM_PEA). If set, HashHex is auto-derived via GW2's FsLocalization hash.</summary>
    public string? Id { get; set; }
    /// <summary>8-char uppercase hex hash (e.g. 0E1CC6D1).</summary>
    public string HashHex { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public bool Removed { get; set; }
}

public sealed class AiProject
{
    [JsonIgnore]
    public string BasePath { get; set; } = string.Empty;

    [JsonIgnore]
    public string ManifestPath => Path.Combine(BasePath, "project.json");

    public ProjectMetadata Metadata { get; set; } = new();
    public FrostyModDetails Details { get; set; } = new("Untitled Mod", "Unknown", "Misc", "1.0.0", string.Empty, string.Empty);
    public string? Icon { get; set; }
    public List<string> Screenshots { get; set; } = new();
    public List<ProjectBundleEntry> Bundles { get; set; } = new();
    public List<ProjectEbxEntry> Ebx { get; set; } = new();
    public List<ProjectResEntry> Res { get; set; } = new();
    public List<ProjectChunkEntry> Chunks { get; set; } = new();
    public List<ProjectFsFileEntry> FsFiles { get; set; } = new();
    /// <summary>Keyed by lowercase UITextDatabase EBX name (e.g. localization/us_loc).</summary>
    public Dictionary<string, List<ProjectStringOverride>> Strings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static AiProject Create(string inDirectory, string inTitle, string inAuthor, string inProfile, uint inHead)
    {
        Directory.CreateDirectory(inDirectory);
        AiProject proj = new()
        {
            BasePath = Path.GetFullPath(inDirectory),
            Metadata = new ProjectMetadata
            {
                SchemaVersion = 2,
                Profile = inProfile,
                Head = inHead
            },
            Details = new FrostyModDetails(inTitle, inAuthor, "Misc", "1.0.0", string.Empty, string.Empty)
        };
        proj.Save();
        return proj;
    }

    public static AiProject Load(string inDirectoryOrFile)
    {
        string dir = Directory.Exists(inDirectoryOrFile)
            ? Path.GetFullPath(inDirectoryOrFile)
            : Path.GetDirectoryName(Path.GetFullPath(inDirectoryOrFile))!;
        string manifest = Path.Combine(dir, "project.json");
        if (!File.Exists(manifest))
        {
            throw new FileNotFoundException($"Project manifest not found: {manifest}");
        }
        string json = File.ReadAllText(manifest);
        AiProject proj = JsonSerializer.Deserialize<AiProject>(json, JsonOptions)
            ?? throw new InvalidDataException($"Failed to parse {manifest}");
        proj.BasePath = dir;
        proj.Strings = new Dictionary<string, List<ProjectStringOverride>>(proj.Strings, StringComparer.OrdinalIgnoreCase);

        // Normalize legacy FrostyCli v1 project.json entries that omitted File/Format (assumed "<Name>.dbx").
        foreach (ProjectEbxEntry e in proj.Ebx)
        {
            e.Name = e.Name.ToLowerInvariant();
            if (e.IsModified && string.IsNullOrEmpty(e.File))
            {
                string legacyDbx = $"{e.Name}.dbx";
                if (File.Exists(Path.Combine(dir, legacyDbx)))
                {
                    e.File = legacyDbx;
                    e.Format = "dbx";
                }
            }
        }
        foreach (ProjectResEntry r in proj.Res)
        {
            r.Name = r.Name.ToLowerInvariant();
        }
        foreach (ProjectChunkEntry c in proj.Chunks)
        {
            c.Id = c.Id.ToLowerInvariant();
        }

        return proj;
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(BasePath))
        {
            throw new InvalidOperationException("Project BasePath is not set.");
        }
        Directory.CreateDirectory(BasePath);
        Metadata.UpdatedUtc = DateTime.UtcNow.ToString("O");
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(ManifestPath, json);
    }

    public ProjectEbxEntry? FindEbx(string name) =>
        Ebx.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public ProjectResEntry? FindRes(string name) =>
        Res.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public ProjectResEntry? FindResByRid(ulong rid) =>
        rid == 0 ? null : Res.FirstOrDefault(r => r.ResRid == rid);

    public ProjectChunkEntry? FindChunk(Guid id)
    {
        string s = id.ToString("D");
        return Chunks.FirstOrDefault(c => c.Id.Equals(s, StringComparison.OrdinalIgnoreCase));
    }

    public ProjectEbxEntry GetOrCreateEbx(string name, bool isAdded = false)
    {
        string lower = name.ToLowerInvariant();
        ProjectEbxEntry? existing = FindEbx(lower);
        if (existing is not null)
        {
            return existing;
        }
        ProjectEbxEntry entry = new()
        {
            Name = lower,
            IsAdded = isAdded,
            IsModified = isAdded,
            Format = "json"
        };
        Ebx.Add(entry);
        return entry;
    }

    public ProjectResEntry GetOrCreateRes(string name, bool isAdded = false)
    {
        string lower = name.ToLowerInvariant();
        ProjectResEntry? existing = FindRes(lower);
        if (existing is not null)
        {
            return existing;
        }
        ProjectResEntry entry = new()
        {
            Name = lower,
            IsAdded = isAdded,
            IsModified = isAdded
        };
        Res.Add(entry);
        return entry;
    }

    public ProjectChunkEntry GetOrCreateChunk(Guid id, bool isAdded = false)
    {
        ProjectChunkEntry? existing = FindChunk(id);
        if (existing is not null)
        {
            return existing;
        }
        ProjectChunkEntry entry = new()
        {
            Id = id.ToString("D").ToLowerInvariant(),
            IsAdded = isAdded,
            IsModified = isAdded
        };
        Chunks.Add(entry);
        return entry;
    }

    public string GetFullPath(string relativePath)
    {
        string safe = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        return Path.Combine(BasePath, safe);
    }

    public static string SanitizeAssetRelativePath(string prefix, string assetName, string extension)
    {
        string clean = assetName.Replace('\\', '/').TrimStart('/');
        string[] parts = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p == "..") p = "_up_";
            foreach (char bad in Path.GetInvalidFileNameChars())
            {
                p = p.Replace(bad, '_');
            }
            parts[i] = p;
        }
        return $"{prefix}/{string.Join("/", parts)}{extension}";
    }
}
