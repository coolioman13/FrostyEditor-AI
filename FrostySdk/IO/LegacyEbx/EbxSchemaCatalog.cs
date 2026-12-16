using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Frosty.Sdk.Sdk;
using static Frosty.Sdk.Sdk.TypeFlags;

namespace Frosty.Sdk.IO.LegacyEbx;

public sealed class EbxSchemaField
{
    public string Name { get; set; } = string.Empty;
    public uint NameHash { get; set; }
    public ushort Flags { get; set; }
    public string? TypeName { get; set; }
    public uint DataOffset { get; set; }
    public uint SecondOffset { get; set; }

    [JsonIgnore]
    public TypeEnum TypeEnum => ((TypeFlags)Flags).GetTypeEnum();

    public EbxSchemaField Clone() => new()
    {
        Name = Name,
        NameHash = NameHash,
        Flags = Flags,
        TypeName = TypeName,
        DataOffset = DataOffset,
        SecondOffset = SecondOffset
    };
}

public sealed class EbxSchemaEnumValue
{
    public string Name { get; set; } = string.Empty;
    public uint NameHash { get; set; }
    public int Value { get; set; }
    public ushort Flags { get; set; }

    public EbxSchemaEnumValue Clone() => new()
    {
        Name = Name,
        NameHash = NameHash,
        Value = Value,
        Flags = Flags
    };
}

public sealed class EbxSchemaType
{
    public string Name { get; set; } = string.Empty;
    /// <summary>
    /// Original EBX descriptor name written into the typeNames table (e.g. "array" for EBX v2 arrays).
    /// </summary>
    public string? BinaryName { get; set; }
    public uint NameHash { get; set; }
    public ushort Flags { get; set; }
    public byte Alignment { get; set; }
    public ushort Size { get; set; }
    public ushort SecondSize { get; set; }
    public List<EbxSchemaField> Fields { get; set; } = new();
    public List<EbxSchemaEnumValue> EnumValues { get; set; } = new();

    [JsonIgnore]
    public TypeEnum TypeEnum => ((TypeFlags)Flags).GetTypeEnum();

    [JsonIgnore]
    public string? BaseTypeName
    {
        get
        {
            foreach (EbxSchemaField f in Fields)
            {
                if (f.Name == "$" && f.TypeEnum == TypeEnum.Void)
                {
                    return f.TypeName;
                }
            }
            return null;
        }
    }

    public EbxSchemaType Clone() => new()
    {
        Name = Name,
        BinaryName = BinaryName,
        NameHash = NameHash,
        Flags = Flags,
        Alignment = Alignment,
        Size = Size,
        SecondSize = SecondSize,
        Fields = Fields.Select(f => f.Clone()).ToList(),
        EnumValues = EnumValues.Select(e => e.Clone()).ToList()
    };
}

/// <summary>
/// Merged type/field/enum schema built directly from unstripped EBX v2/v4 embedded descriptors (no memory dump required).
/// </summary>
public sealed class EbxSchemaCatalog
{
    public string ProfileName { get; set; } = string.Empty;
    public uint Head { get; set; }
    public Dictionary<string, EbxSchemaType> Types { get; set; } = new(StringComparer.Ordinal);

    private readonly Dictionary<string, string> m_caseInsensitive = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> m_derivedCache = new(StringComparer.Ordinal);
    private bool m_indexesDirty = true;

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public int Count => Types.Count;

    public EbxSchemaType? GetType(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        if (Types.TryGetValue(name, out EbxSchemaType? t))
        {
            return t;
        }
        EnsureIndexes();
        if (m_caseInsensitive.TryGetValue(name, out string? canonical) && Types.TryGetValue(canonical, out t))
        {
            return t;
        }
        return null;
    }

    public bool TryGetType(string name, out EbxSchemaType? type)
    {
        type = GetType(name);
        return type is not null;
    }

    public void MergeType(EbxSchemaType inType)
    {
        if (string.IsNullOrEmpty(inType.Name))
        {
            return;
        }
        if (!Types.TryGetValue(inType.Name, out EbxSchemaType? existing))
        {
            Types[inType.Name] = inType.Clone();
            m_indexesDirty = true;
            return;
        }

        // Prefer the descriptor with more fields/enum entries or larger size if incomplete in one asset.
        if (inType.Fields.Count > existing.Fields.Count ||
            inType.EnumValues.Count > existing.EnumValues.Count ||
            (inType.Fields.Count == existing.Fields.Count && inType.Size > existing.Size))
        {
            Types[inType.Name] = inType.Clone();
            m_indexesDirty = true;
        }
        else if (inType.TypeEnum == TypeEnum.Enum && inType.EnumValues.Count > 0)
        {
            HashSet<string> known = existing.EnumValues.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            foreach (EbxSchemaEnumValue ev in inType.EnumValues)
            {
                if (known.Add(ev.Name))
                {
                    existing.EnumValues.Add(ev.Clone());
                }
            }
        }
    }

    public void MergeFromHeader(EbxHeader header)
    {
        if (header.TypeDescriptors is null || header.TypeNameTableLength == 0)
        {
            return;
        }

        List<EbxSchemaType> extracted = ExtractTypes(header);
        foreach (EbxSchemaType t in extracted)
        {
            MergeType(t);
        }
    }

    public static List<EbxSchemaType> ExtractTypes(EbxHeader header)
    {
        int count = header.TypeDescriptors.Length;
        string[] canonicalNames = new string[count];

        string ResolveCanonicalName(int index, HashSet<int>? visiting = null)
        {
            if (canonicalNames[index] is not null)
            {
                return canonicalNames[index];
            }
            EbxTypeDescriptor td = header.TypeDescriptors[index];
            string rawName = string.IsNullOrEmpty(td.Name) ? $"__Type_{td.NameHash:X8}" : td.Name;
            if (td.Flags.GetTypeEnum() == TypeEnum.Array && td.GetFieldCount() >= 1)
            {
                visiting ??= new HashSet<int>();
                if (visiting.Add(index))
                {
                    EbxFieldDescriptor member = header.FieldDescriptors[td.FieldIndex];
                    TypeEnum me = member.Flags.GetTypeEnum();
                    string elemLabel = me switch
                    {
                        TypeEnum.Struct or TypeEnum.Enum or TypeEnum.Array when member.TypeDescriptorRef < count =>
                            ResolveCanonicalName(member.TypeDescriptorRef, visiting),
                        TypeEnum.Class when member.TypeDescriptorRef < count &&
                            header.TypeDescriptors[member.TypeDescriptorRef].Flags.GetTypeEnum() == TypeEnum.Class =>
                            $"ref({ResolveCanonicalName(member.TypeDescriptorRef, visiting)})",
                        TypeEnum.Class => "ref(DataContainer)",
                        _ => me.ToString()
                    };
                    string arrName = $"{rawName}<{elemLabel}|0x{td.Flags:X4}|0x{(ushort)member.Flags:X4}>";
                    canonicalNames[index] = arrName;
                    return arrName;
                }
            }
            canonicalNames[index] = rawName;
            return rawName;
        }

        for (int i = 0; i < count; i++)
        {
            ResolveCanonicalName(i);
        }

        // Disambiguate rare duplicate non-array descriptors with different layouts inside the same partition.
        Dictionary<string, int> nameFirstIdx = new(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string cn = canonicalNames[i];
            if (nameFirstIdx.TryGetValue(cn, out int first))
            {
                if (header.TypeDescriptors[first].Size != header.TypeDescriptors[i].Size ||
                    header.TypeDescriptors[first].GetFieldCount() != header.TypeDescriptors[i].GetFieldCount())
                {
                    canonicalNames[i] = $"{cn}#v{i}";
                }
            }
            else
            {
                nameFirstIdx[cn] = i;
            }
        }

        List<EbxSchemaType> result = new(count);
        for (int i = 0; i < count; i++)
        {
            EbxTypeDescriptor td = header.TypeDescriptors[i];
            string rawName = string.IsNullOrEmpty(td.Name) ? $"__Type_{td.NameHash:X8}" : td.Name;
            string tName = canonicalNames[i];
            EbxSchemaType st = new()
            {
                Name = tName,
                BinaryName = tName == rawName ? null : rawName,
                NameHash = td.NameHash,
                Flags = td.Flags,
                Alignment = td.GetAlignment(),
                Size = td.Size,
                SecondSize = td.SecondSize
            };

            ushort fCount = td.GetFieldCount();
            TypeEnum tEnum = td.Flags.GetTypeEnum();
            for (int f = 0; f < fCount; f++)
            {
                EbxFieldDescriptor fd = header.FieldDescriptors[td.FieldIndex + f];
                string fName = string.IsNullOrEmpty(fd.Name) ? $"__Field_{fd.NameHash:X8}" : fd.Name;
                if (tEnum == TypeEnum.Enum)
                {
                    st.EnumValues.Add(new EbxSchemaEnumValue
                    {
                        Name = fName,
                        NameHash = fd.NameHash,
                        Value = unchecked((int)fd.DataOffset),
                        Flags = fd.Flags
                    });
                }
                else
                {
                    TypeEnum fEnum = fd.Flags.GetTypeEnum();
                    string? refTypeName = null;
                    if (fd.TypeDescriptorRef < count)
                    {
                        EbxTypeDescriptor rtd = header.TypeDescriptors[fd.TypeDescriptorRef];
                        if (fEnum == TypeEnum.Void || fEnum == TypeEnum.Struct || fEnum == TypeEnum.Enum || fEnum == TypeEnum.Array)
                        {
                            refTypeName = canonicalNames[fd.TypeDescriptorRef];
                        }
                        else if (fEnum == TypeEnum.Class && rtd.Flags.GetTypeEnum() == TypeEnum.Class)
                        {
                            refTypeName = canonicalNames[fd.TypeDescriptorRef];
                        }
                    }

                    st.Fields.Add(new EbxSchemaField
                    {
                        Name = fName,
                        NameHash = fd.NameHash,
                        Flags = fd.Flags,
                        TypeName = refTypeName,
                        DataOffset = fd.DataOffset,
                        SecondOffset = fd.SecondOffset
                    });
                }
            }

            result.Add(st);
        }

        return result;
    }

    public bool IsSubClassOf(string typeName, string baseTypeName)
    {
        if (string.Equals(typeName, baseTypeName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        string? cur = typeName;
        while (!string.IsNullOrEmpty(cur) && visited.Add(cur))
        {
            EbxSchemaType? t = GetType(cur);
            if (t is null)
            {
                return false;
            }
            string? b = t.BaseTypeName;
            if (string.Equals(b, baseTypeName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            cur = b;
        }
        return false;
    }

    public IReadOnlyList<string> GetDerivedTypes(string baseTypeName)
    {
        EnsureIndexes();
        EbxSchemaType? canonical = GetType(baseTypeName);
        if (canonical is null)
        {
            return Array.Empty<string>();
        }
        return m_derivedCache.TryGetValue(canonical.Name, out List<string>? list) ? list : Array.Empty<string>();
    }

    public List<EbxSchemaType> GetInheritanceChain(string typeName, Func<string, EbxSchemaType?>? localResolver = null)
    {
        List<EbxSchemaType> chain = new();
        HashSet<string> visited = new(StringComparer.Ordinal);
        string? cur = typeName;
        while (!string.IsNullOrEmpty(cur) && visited.Add(cur))
        {
            EbxSchemaType? t = localResolver?.Invoke(cur) ?? GetType(cur);
            if (t is null)
            {
                break;
            }
            chain.Add(t);
            cur = t.BaseTypeName;
        }
        chain.Reverse();
        return chain;
    }

    public JsonObject CreateDefaultObject(EbxSchemaType type, Func<string, EbxSchemaType?>? resolver = null, int depth = 0)
    {
        JsonObject obj = new();
        if (depth > 24)
        {
            return obj;
        }

        List<EbxSchemaType> chain = type.TypeEnum == TypeEnum.Class
            ? GetInheritanceChain(type.Name, resolver)
            : new List<EbxSchemaType> { type };

        // Most-derived gets bare field name; shadowed base field gets "BaseType::FieldName".
        HashSet<string> claimed = new(StringComparer.Ordinal);
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            foreach (EbxSchemaField f in chain[i].Fields)
            {
                if (f.Name == "$" && f.TypeEnum == TypeEnum.Void)
                {
                    continue;
                }
                string key = claimed.Add(f.Name) ? f.Name : $"{chain[i].Name}::{f.Name}";
                obj[key] = CreateDefaultFieldValue(f.TypeEnum, f.TypeName, resolver, depth + 1);
            }
        }

        // Preserve logical base-to-derived ordering in JSON for readability.
        JsonObject ordered = new();
        foreach (EbxSchemaType t in chain)
        {
            foreach (EbxSchemaField f in t.Fields)
            {
                if (f.Name == "$" && f.TypeEnum == TypeEnum.Void)
                {
                    continue;
                }
                string scoped = $"{t.Name}::{f.Name}";
                string key = obj.ContainsKey(scoped) ? scoped : f.Name;
                if (obj.TryGetPropertyValue(key, out JsonNode? val))
                {
                    obj.Remove(key);
                    ordered[key] = val;
                }
            }
        }
        return ordered;
    }

    public JsonNode? CreateDefaultFieldValue(TypeEnum typeEnum, string? typeName, Func<string, EbxSchemaType?>? resolver = null, int depth = 0)
    {
        switch (typeEnum)
        {
            case TypeEnum.Boolean: return JsonValue.Create(false);
            case TypeEnum.Int8: return JsonValue.Create((sbyte)0);
            case TypeEnum.UInt8: return JsonValue.Create((byte)0);
            case TypeEnum.Int16: return JsonValue.Create((short)0);
            case TypeEnum.UInt16: return JsonValue.Create((ushort)0);
            case TypeEnum.Int32: return JsonValue.Create(0);
            case TypeEnum.UInt32: return JsonValue.Create(0u);
            case TypeEnum.Int64: return JsonValue.Create(0L);
            case TypeEnum.UInt64: return JsonValue.Create(0ul);
            case TypeEnum.Float32: return JsonValue.Create(0.0f);
            case TypeEnum.Float64: return JsonValue.Create(0.0d);
            case TypeEnum.String:
            case TypeEnum.CString:
            case TypeEnum.FileRef:
                return JsonValue.Create(string.Empty);
            case TypeEnum.Guid:
                return JsonValue.Create(Guid.Empty.ToString("D"));
            case TypeEnum.Sha1:
                return JsonValue.Create(Sha1.Zero.ToString());
            case TypeEnum.ResourceRef:
                return JsonValue.Create("0000000000000000");
            case TypeEnum.TypeRef:
                return JsonValue.Create(string.Empty);
            case TypeEnum.Delegate:
                return JsonValue.Create(string.Empty);
            case TypeEnum.Class:
                return null;
            case TypeEnum.Array:
                return new JsonArray();
            case TypeEnum.BoxedValueRef:
                return null;
            case TypeEnum.Enum:
            {
                EbxSchemaType? et = typeName is not null ? (resolver?.Invoke(typeName) ?? GetType(typeName)) : null;
                if (et is not null && et.EnumValues.Count > 0)
                {
                    EbxSchemaEnumValue? zero = et.EnumValues.FirstOrDefault(e => e.Value == 0);
                    return JsonValue.Create((zero ?? et.EnumValues[0]).Name);
                }
                return JsonValue.Create(0);
            }
            case TypeEnum.Struct:
            {
                EbxSchemaType? st = typeName is not null ? (resolver?.Invoke(typeName) ?? GetType(typeName)) : null;
                if (st is not null)
                {
                    return CreateDefaultObject(st, resolver, depth);
                }
                return new JsonObject();
            }
            default:
                return null;
        }
    }

    public void Save(string inPath)
    {
        string? dir = Path.GetDirectoryName(inPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        using FileStream fs = File.Create(inPath);
        if (inPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            using GZipStream gz = new(fs, CompressionLevel.Fastest);
            JsonSerializer.Serialize(gz, this, s_jsonOptions);
        }
        else
        {
            JsonSerializer.Serialize(fs, this, s_jsonOptions);
        }
    }

    public static EbxSchemaCatalog? Load(string inPath)
    {
        if (!File.Exists(inPath))
        {
            return null;
        }
        using FileStream fs = File.OpenRead(inPath);
        EbxSchemaCatalog? cat;
        if (inPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            using GZipStream gz = new(fs, CompressionMode.Decompress);
            cat = JsonSerializer.Deserialize<EbxSchemaCatalog>(gz, s_jsonOptions);
        }
        else
        {
            cat = JsonSerializer.Deserialize<EbxSchemaCatalog>(fs, s_jsonOptions);
        }
        cat?.MarkDirty();
        return cat;
    }

    private void MarkDirty() => m_indexesDirty = true;

    private void EnsureIndexes()
    {
        if (!m_indexesDirty)
        {
            return;
        }
        m_caseInsensitive.Clear();
        m_derivedCache.Clear();
        foreach (KeyValuePair<string, EbxSchemaType> kv in Types)
        {
            m_caseInsensitive.TryAdd(kv.Key, kv.Key);
            string? b = kv.Value.BaseTypeName;
            if (!string.IsNullOrEmpty(b))
            {
                if (!m_derivedCache.TryGetValue(b, out List<string>? list))
                {
                    list = new List<string>();
                    m_derivedCache[b] = list;
                }
                list.Add(kv.Key);
            }
        }
        m_indexesDirty = false;
    }
}
