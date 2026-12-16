using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Frosty.Ai.Core.Project;
using Frosty.Sdk;
using Frosty.Sdk.IO;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Utils;

namespace Frosty.Ai.Core.Index;

/// <summary>
/// Cached forward and reverse EBX dependency index (since upstream Frosty cache v3 does not persist DependentAssets).
/// Also overlays the active AiProject's modified and added EBX entries dynamically.
/// </summary>
public sealed class ReferenceIndex
{
    private const uint c_magic = 0x58444952; // "RIDX"
    private const uint c_version = 1;

    private readonly Dictionary<Guid, Guid[]> m_forward = new();
    private readonly Dictionary<Guid, List<Guid>> m_reverse = new();
    public bool IsLoaded { get; private set; }
    public int IndexedAssetCount => m_forward.Count;

    public bool LoadOrBuild(string inCachePath, uint inHead, bool inBuildIfMissing, Action<string>? onProgress = null)
    {
        if (IsLoaded)
        {
            return true;
        }
        if (TryLoad(inCachePath, inHead))
        {
            return true;
        }
        if (!inBuildIfMissing)
        {
            return false;
        }
        Build(inCachePath, inHead, onProgress);
        return true;
    }

    public bool TryLoad(string inCachePath, uint inHead)
    {
        if (!File.Exists(inCachePath))
        {
            return false;
        }
        try
        {
            using FileStream fs = File.OpenRead(inCachePath);
            using BinaryReader br = new(fs);
            if (br.ReadUInt32() != c_magic || br.ReadUInt32() != c_version || br.ReadUInt32() != inHead)
            {
                return false;
            }
            int count = br.ReadInt32();
            m_forward.Clear();
            m_reverse.Clear();
            for (int i = 0; i < count; i++)
            {
                Guid src = new(br.ReadBytes(16));
                int depCount = br.ReadInt32();
                Guid[] deps = depCount == 0 ? Array.Empty<Guid>() : new Guid[depCount];
                for (int d = 0; d < depCount; d++)
                {
                    Guid dep = new(br.ReadBytes(16));
                    deps[d] = dep;
                    if (!m_reverse.TryGetValue(dep, out List<Guid>? rev))
                    {
                        rev = new List<Guid>();
                        m_reverse[dep] = rev;
                    }
                    rev.Add(src);
                }
                m_forward[src] = deps;
            }
            IsLoaded = true;
            return true;
        }
        catch
        {
            m_forward.Clear();
            m_reverse.Clear();
            IsLoaded = false;
            return false;
        }
    }

    public void Build(string inCachePath, uint inHead, Action<string>? onProgress = null)
    {
        m_forward.Clear();
        m_reverse.Clear();

        List<EbxAssetEntry> entries = AssetManager.EnumerateEbxAssetEntries().ToList();
        onProgress?.Invoke($"Building reference index for {entries.Count} EBX assets...");

        for (int i = 0; i < entries.Count; i++)
        {
            EbxAssetEntry e = entries[i];
            Guid[] deps;
            if (e.DependentAssets.Count > 0)
            {
                deps = e.DependentAssets.ToArray();
            }
            else
            {
                deps = ReadDependenciesFast(e);
            }
            m_forward[e.Guid] = deps;
            foreach (Guid dep in deps)
            {
                if (!m_reverse.TryGetValue(dep, out List<Guid>? rev))
                {
                    rev = new List<Guid>();
                    m_reverse[dep] = rev;
                }
                rev.Add(e.Guid);
            }
            if ((i + 1) % 25000 == 0)
            {
                onProgress?.Invoke($"Indexed references {i + 1}/{entries.Count}...");
            }
        }

        string? dir = Path.GetDirectoryName(inCachePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        using (FileStream fs = File.Create(inCachePath))
        using (BinaryWriter bw = new(fs))
        {
            bw.Write(c_magic);
            bw.Write(c_version);
            bw.Write(inHead);
            bw.Write(m_forward.Count);
            foreach (KeyValuePair<Guid, Guid[]> kv in m_forward)
            {
                bw.Write(kv.Key.ToByteArray());
                bw.Write(kv.Value.Length);
                foreach (Guid dep in kv.Value)
                {
                    bw.Write(dep.ToByteArray());
                }
            }
        }
        IsLoaded = true;
    }

    public static Guid[] ReadDependenciesFast(EbxAssetEntry entry)
    {
        try
        {
            using Block<byte> blk = AssetManager.GetAsset(entry);
            using BlockStream bs = new(blk, true);
            uint magic = bs.ReadUInt32();
            if (magic == (uint)EbxVersion.Version2 || magic == (uint)EbxVersion.Version4)
            {
                bs.Position = 0x0C;
                int importCount = bs.ReadInt32();
                if (importCount <= 0)
                {
                    return Array.Empty<Guid>();
                }
                bs.Position = magic == (uint)EbxVersion.Version4 ? 0x40 : 0x40;
                HashSet<Guid> deps = new(importCount);
                for (int i = 0; i < importCount; i++)
                {
                    deps.Add(bs.ReadGuid());
                    bs.Position += 16; // skip instanceGuid
                }
                return deps.ToArray();
            }
            bs.Position = 0;
            BaseEbxReader reader = BaseEbxReader.CreateReader(bs);
            return reader.GetDependencies().ToArray();
        }
        catch
        {
            return Array.Empty<Guid>();
        }
    }

    public IReadOnlyList<Guid> GetVanillaDependencies(Guid partitionGuid)
    {
        if (m_forward.TryGetValue(partitionGuid, out Guid[]? deps))
        {
            return deps;
        }
        EbxAssetEntry? entry = AssetManager.GetEbxAssetEntry(partitionGuid);
        if (entry is not null)
        {
            Guid[] read = ReadDependenciesFast(entry);
            m_forward[partitionGuid] = read;
            return read;
        }
        return Array.Empty<Guid>();
    }

    public IReadOnlyList<Guid> GetVanillaDependents(Guid partitionGuid)
    {
        return m_reverse.TryGetValue(partitionGuid, out List<Guid>? list) ? list : Array.Empty<Guid>();
    }
}

/// <summary>
/// Maps Frostbite 32-bit hashes (djb2-xor seed 5381 for EBX fields/events/properties, and FsLocalization hashes)
/// back to readable names whenever known.
/// </summary>
public sealed class StringHashResolver
{
    private readonly Dictionary<uint, string> m_fieldHashes = new();
    private readonly Dictionary<uint, string> m_locHashes = new();

    private static readonly string[] s_commonSchematicNames =
    {
        "In", "Out", "Start", "Stop", "Reset", "Enable", "Disable", "Activate", "Deactivate",
        "True", "False", "OnTrue", "OnFalse", "OnEnter", "OnExit", "OnLeave", "OnUpdate",
        "OnSpawn", "OnSpawned", "OnDeath", "OnKilled", "OnDestroyed", "OnDamaged", "OnHealed",
        "OnFinished", "OnCompleted", "OnStarted", "OnStopped", "OnChanged", "OnTriggered",
        "OnPressed", "OnReleased", "OnClicked", "OnSelected", "OnDeselected", "OnOpened", "OnClosed",
        "OnShow", "OnHide", "Show", "Hide", "Trigger", "Execute", "Update", "Fire", "Spawn", "Despawn",
        "Value", "A", "B", "Result", "Count", "Index", "Enabled", "Disabled", "Active", "Visible",
        "Text", "Title", "Description", "Icon", "Color", "Alpha", "Scale", "Position", "Rotation",
        "Transform", "Health", "MaxHealth", "Ammo", "MaxAmmo", "Progress", "Time", "Delay", "Duration",
        "Player", "LocalPlayer", "Soldier", "Character", "Team", "TeamId", "Score", "Damage", "Owner",
        "Target", "Source", "Parent", "Child", "Entity", "Object", "Blueprint", "Weapon", "Ability",
        "Increment", "Decrement", "Set", "Get", "Add", "Remove", "Clear", "Toggle", "Open", "Close",
        "Play", "Pause", "Resume", "Done", "Fail", "Success", "Timeout", "Tick", "Frame", "Default",
        "Min", "Max", "Current", "Input", "Output", "Condition", "Check", "Compare", "Equal", "NotEqual",
        "Less", "Greater", "LessOrEqual", "GreaterOrEqual", "And", "Or", "Not", "X", "Y", "Z", "W",
        "RoundStart", "RoundEnd", "MatchStart", "MatchEnd", "WaveStart", "WaveEnd", "Captured", "Lost"
    };

    public StringHashResolver()
    {
        foreach (string s in s_commonSchematicNames)
        {
            RegisterFieldName(s);
        }
    }

    public void RegisterFieldName(string name)
    {
        if (string.IsNullOrEmpty(name)) return;
        uint h = unchecked((uint)Utils.HashString(name, false));
        m_fieldHashes.TryAdd(h, name);
    }

    public void RegisterLocId(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        uint h = Codecs.LocalizedStringCodec.HashStringId(id);
        m_locHashes.TryAdd(h, id);
    }

    public void RegisterFromSchema(EbxSchemaCatalog catalog)
    {
        foreach (EbxSchemaType t in catalog.Types.Values)
        {
            RegisterFieldName(t.BinaryName ?? t.Name);
            foreach (EbxSchemaField f in t.Fields)
            {
                RegisterFieldName(f.Name);
            }
            foreach (EbxSchemaEnumValue e in t.EnumValues)
            {
                RegisterFieldName(e.Name);
            }
        }
    }

    public string? ResolveFieldHash(int hash) =>
        m_fieldHashes.TryGetValue(unchecked((uint)hash), out string? name) ? name : null;

    public string? ResolveLocHash(uint hash) =>
        m_locHashes.TryGetValue(hash, out string? id) ? id : null;
}
