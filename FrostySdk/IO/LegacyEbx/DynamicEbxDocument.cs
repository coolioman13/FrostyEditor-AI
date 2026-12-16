using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Frosty.Sdk.IO.Ebx;
using Frosty.Sdk.Sdk;
using Frosty.Sdk.Utils;
using static Frosty.Sdk.Sdk.TypeFlags;

namespace Frosty.Sdk.IO.LegacyEbx;

public sealed class DynamicEbxInstance
{
    public string Id { get; set; } = string.Empty;
    public Guid ExportedGuid { get; set; }
    public bool IsExported { get; set; }
    public string TypeName { get; set; } = string.Empty;
    public JsonObject Fields { get; set; } = new();
}

/// <summary>
/// Lossless, schema-preserving, SDK-free reader/writer for unstripped Legacy EBX (v2 / v4) partitions.
/// Stores all embedded type descriptors (sizes, alignments, offsets, flags, enum values) so edits,
/// additions, and duplications round-trip with exact Frostbite binary layout without a memory-dumped TypeSDK.
/// </summary>
public sealed class DynamicEbxDocument
{
    public EbxVersion Version { get; set; } = EbxVersion.Version2;
    public Guid PartitionGuid { get; set; }
    public Guid PrimaryInstanceGuid { get; set; }
    public List<EbxSchemaType> LocalTypes { get; set; } = new();
    public List<DynamicEbxInstance> Instances { get; set; } = new();

    private Dictionary<string, EbxSchemaType> BuildLocalTypeMap()
    {
        Dictionary<string, EbxSchemaType> map = new(StringComparer.Ordinal);
        foreach (EbxSchemaType t in LocalTypes)
        {
            if (!map.ContainsKey(t.Name))
            {
                map[t.Name] = t;
            }
        }
        return map;
    }

    public EbxSchemaType? ResolveType(string name, EbxSchemaCatalog? catalog = null)
    {
        foreach (EbxSchemaType t in LocalTypes)
        {
            if (t.Name == name)
            {
                return t;
            }
        }
        return catalog?.GetType(name);
    }

    public static DynamicEbxDocument FromBytes(byte[] inData, Func<Guid, string?>? inPartitionNameResolver = null)
    {
        using MemoryStream ms = new(inData, false);
        using DataStream ds = new(ms);
        return Read(ds, inPartitionNameResolver);
    }

    public static DynamicEbxDocument FromBlock(Block<byte> inData, Func<Guid, string?>? inPartitionNameResolver = null)
    {
        using BlockStream bs = new(inData, true);
        return Read(bs, inPartitionNameResolver);
    }

    public static DynamicEbxDocument Read(DataStream inStream, Func<Guid, string?>? inPartitionNameResolver = null)
    {
        EbxHeader header = EbxHeader.ReadHeader(inStream);
        if (header.TypeNameTableLength == 0)
        {
            throw new NotSupportedException("DynamicEbxDocument requires unstripped EBX type descriptors (TypeNameTableLength > 0). Load a TypeSDK for stripped-name games.");
        }

        DynamicEbxDocument doc = new()
        {
            Version = header.Magic,
            PartitionGuid = header.PartitionGuid,
            LocalTypes = EbxSchemaCatalog.ExtractTypes(header)
        };

        int totalInstances = 0;
        foreach (EbxInstance inst in header.Instances)
        {
            totalInstances += inst.Count;
        }

        // First pass: capture instance guids, types, and start offsets so internal pointers resolve cleanly.
        string[] instanceIds = new string[totalInstances];
        Guid[] instanceExportGuids = new Guid[totalInstances];
        bool[] instanceExported = new bool[totalInstances];
        int[] instanceTypeIdx = new int[totalInstances];
        long[] instanceStartOffsets = new long[totalInstances];

        inStream.Position = header.StringsOffset + header.StringTableLength;
        int idx = 0;
        foreach (EbxInstance inst in header.Instances)
        {
            EbxTypeDescriptor td = header.TypeDescriptors[inst.TypeDescriptorRef];
            byte align = td.GetAlignment();
            for (int j = 0; j < inst.Count; j++)
            {
                inStream.Pad(align);
                Guid expGuid = inst.IsExported ? inStream.ReadGuid() : Guid.Empty;
                if (align != 4)
                {
                    inStream.Position += 8;
                }
                long startOffset = inStream.Position - 8;

                instanceExportGuids[idx] = expGuid;
                instanceExported[idx] = inst.IsExported;
                instanceTypeIdx[idx] = inst.TypeDescriptorRef;
                instanceStartOffsets[idx] = startOffset;
                instanceIds[idx] = inst.IsExported ? expGuid.ToString("D") : $"00000000-0000-0000-0000-{idx:x12}";
                idx++;

                inStream.Position = startOffset + td.Size;
            }
        }

        if (totalInstances > 0 && instanceExported[0])
        {
            doc.PrimaryInstanceGuid = instanceExportGuids[0];
        }

        ReaderState state = new(inStream, header, doc.LocalTypes, instanceIds, inPartitionNameResolver);

        for (int i = 0; i < totalInstances; i++)
        {
            inStream.Position = instanceStartOffsets[i] + 8;
            JsonObject fields = state.ReadObject(instanceTypeIdx[i], instanceStartOffsets[i], true);
            doc.Instances.Add(new DynamicEbxInstance
            {
                Id = instanceIds[i],
                ExportedGuid = instanceExportGuids[i],
                IsExported = instanceExported[i],
                TypeName = doc.LocalTypes[instanceTypeIdx[i]].Name,
                Fields = fields
            });
        }

        return doc;
    }

    public byte[] ToBytes(EbxSchemaCatalog? inCatalog = null)
    {
        using Block<byte> block = ToBlock(inCatalog);
        return block.ToArray();
    }

    public Block<byte> ToBlock(EbxSchemaCatalog? inCatalog = null)
    {
        Block<byte> output = new(0);
        using (BlockStream stream = new(output, true))
        {
            Write(stream, inCatalog);
        }
        return output;
    }

    public void Write(DataStream inStream, EbxSchemaCatalog? inCatalog = null)
    {
        WriterState writer = new(this, inCatalog);
        writer.Write(inStream);
    }

    public HashSet<Guid> GetExternalDependencies()
    {
        HashSet<Guid> deps = new();
        foreach (DynamicEbxInstance inst in Instances)
        {
            CollectDependencies(inst.Fields, deps);
        }
        deps.Remove(Guid.Empty);
        deps.Remove(PartitionGuid);
        return deps;
    }

    private static void CollectDependencies(JsonNode? node, HashSet<Guid> deps)
    {
        if (node is JsonObject obj)
        {
            if (TryReadPointer(obj, out PointerKind kind, out Guid partGuid, out _, out _) && kind == PointerKind.External)
            {
                deps.Add(partGuid);
                return;
            }
            foreach (KeyValuePair<string, JsonNode?> kv in obj)
            {
                CollectDependencies(kv.Value, deps);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                CollectDependencies(item, deps);
            }
        }
    }

    public static JsonObject MakeInternalPointer(string instanceId) => new()
    {
        ["$ref"] = "internal",
        ["id"] = instanceId
    };

    public static JsonObject MakeExternalPointer(Guid partitionGuid, Guid instanceGuid, string? assetPath = null)
    {
        JsonObject obj = new()
        {
            ["$ref"] = "external",
            ["partitionGuid"] = partitionGuid.ToString("D"),
            ["instanceGuid"] = instanceGuid.ToString("D")
        };
        if (!string.IsNullOrEmpty(assetPath))
        {
            obj["asset"] = assetPath;
        }
        return obj;
    }

    public enum PointerKind { Null, Internal, External }

    public static bool TryReadPointer(JsonObject obj, out PointerKind kind, out Guid partitionGuid, out Guid instanceGuid, out string internalId)
    {
        kind = PointerKind.Null;
        partitionGuid = Guid.Empty;
        instanceGuid = Guid.Empty;
        internalId = string.Empty;

        if (!obj.TryGetPropertyValue("$ref", out JsonNode? refNode) || refNode is null)
        {
            return false;
        }
        string? refKind = refNode.GetValue<string>();
        if (refKind == "internal")
        {
            kind = PointerKind.Internal;
            internalId = obj["id"]?.GetValue<string>() ?? string.Empty;
            return true;
        }
        if (refKind == "external")
        {
            kind = PointerKind.External;
            string pStr = obj["partitionGuid"]?.GetValue<string>() ?? string.Empty;
            string iStr = obj["instanceGuid"]?.GetValue<string>() ?? string.Empty;
            Guid.TryParse(pStr, out partitionGuid);
            Guid.TryParse(iStr, out instanceGuid);
            return true;
        }
        if (refKind == "null")
        {
            kind = PointerKind.Null;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Serializes this document to a clean, AI-friendly JSON string (includes $schema types table for lossless editing).
    /// </summary>
    public string ToJsonString(bool includeSchema = true, bool indented = true)
    {
        JsonObject root = ToJsonObject(includeSchema);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
    }

    public JsonObject ToJsonObject(bool includeSchema = true)
    {
        JsonObject root = new()
        {
            ["format"] = "frosty-ebx-json",
            ["formatVersion"] = 1,
            ["ebxVersion"] = Version == EbxVersion.Version4 ? 4 : 2,
            ["partitionGuid"] = PartitionGuid.ToString("D"),
            ["primaryInstanceGuid"] = PrimaryInstanceGuid.ToString("D")
        };

        JsonArray instArr = new();
        foreach (DynamicEbxInstance inst in Instances)
        {
            JsonObject io = new()
            {
                ["id"] = inst.Id,
                ["type"] = inst.TypeName,
                ["exported"] = inst.IsExported,
                ["fields"] = inst.Fields.DeepClone()
            };
            instArr.Add(io);
        }
        root["instances"] = instArr;

        if (includeSchema)
        {
            root["$types"] = JsonSerializer.SerializeToNode(LocalTypes);
        }

        return root;
    }

    public static DynamicEbxDocument FromJsonString(string json, EbxSchemaCatalog? catalog = null)
    {
        JsonObject root = JsonNode.Parse(json)?.AsObject()
            ?? throw new InvalidDataException("Invalid EBX JSON document.");
        return FromJsonObject(root, catalog);
    }

    public static DynamicEbxDocument FromJsonObject(JsonObject root, EbxSchemaCatalog? catalog = null)
    {
        int ver = root["ebxVersion"]?.GetValue<int>() ?? 2;
        DynamicEbxDocument doc = new()
        {
            Version = ver >= 4 ? EbxVersion.Version4 : EbxVersion.Version2,
            PartitionGuid = Guid.Parse(root["partitionGuid"]?.GetValue<string>() ?? throw new InvalidDataException("Missing partitionGuid.")),
            PrimaryInstanceGuid = Guid.TryParse(root["primaryInstanceGuid"]?.GetValue<string>(), out Guid pg) ? pg : Guid.Empty
        };

        if (root["$types"] is JsonArray typesArr)
        {
            List<EbxSchemaType>? parsed = typesArr.Deserialize<List<EbxSchemaType>>();
            if (parsed is not null)
            {
                doc.LocalTypes = parsed;
            }
        }

        if (root["instances"] is JsonArray instArr)
        {
            for (int i = 0; i < instArr.Count; i++)
            {
                JsonObject io = instArr[i]!.AsObject();
                bool exported = io["exported"]?.GetValue<bool>() ?? (i == 0);
                string id = io["id"]?.GetValue<string>() ?? (exported ? Guid.NewGuid().ToString("D") : $"00000000-0000-0000-0000-{i:x12}");
                Guid expGuid = exported && Guid.TryParse(id, out Guid g) ? g : Guid.Empty;
                string typeName = io["type"]?.GetValue<string>() ?? throw new InvalidDataException($"Instance {i} missing type.");
                JsonObject fields = io["fields"]?.AsObject().DeepClone().AsObject() ?? new JsonObject();

                doc.Instances.Add(new DynamicEbxInstance
                {
                    Id = id,
                    ExportedGuid = expGuid,
                    IsExported = exported,
                    TypeName = typeName,
                    Fields = fields
                });

                if (doc.PrimaryInstanceGuid == Guid.Empty && exported)
                {
                    doc.PrimaryInstanceGuid = expGuid;
                }

                if (catalog is not null && doc.ResolveType(typeName) is null)
                {
                    doc.ImportTypeClosureFromCatalog(typeName, catalog);
                }
            }
        }

        return doc;
    }

    public void ImportTypeClosureFromCatalog(string typeName, EbxSchemaCatalog catalog)
    {
        Dictionary<string, EbxSchemaType> localMap = BuildLocalTypeMap();
        Queue<string> queue = new();
        queue.Enqueue(typeName);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (localMap.ContainsKey(cur))
            {
                continue;
            }
            EbxSchemaType? t = catalog.GetType(cur);
            if (t is null)
            {
                continue;
            }
            EbxSchemaType clone = t.Clone();
            LocalTypes.Add(clone);
            localMap[clone.Name] = clone;
            foreach (EbxSchemaField f in clone.Fields)
            {
                if (!string.IsNullOrEmpty(f.TypeName) && !localMap.ContainsKey(f.TypeName))
                {
                    queue.Enqueue(f.TypeName);
                }
            }
        }
    }

    /// <summary>
    /// Ensures all transitive types for a given instance exist in LocalTypes (from catalog if needed).
    /// </summary>
    public DynamicEbxDocument DeepClone() => FromJsonObject(ToJsonObject(true));

    public string NextInternalId()
    {
        HashSet<string> used = Instances.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int n = Instances.Count;
        while (true)
        {
            string candidate = $"00000000-0000-0000-0000-{n:x12}";
            if (!used.Contains(candidate))
            {
                return candidate;
            }
            n++;
        }
    }

    /// <summary>
    /// Exports a DBX-like XML representation (compatible with human/AI inspection even without a TypeSDK).
    /// </summary>
    public string ToDbxXml()
    {
        StringBuilder sb = new();
        using System.Xml.XmlWriter xw = System.Xml.XmlWriter.Create(sb, new System.Xml.XmlWriterSettings
        {
            Indent = true,
            IndentChars = "\t",
            NewLineChars = "\n",
            OmitXmlDeclaration = false
        });
        xw.WriteStartDocument();
        xw.WriteStartElement("partition");
        xw.WriteAttributeString("guid", PartitionGuid.ToString("D"));
        xw.WriteAttributeString("primaryInstance", PrimaryInstanceGuid.ToString("D"));
        foreach (DynamicEbxInstance inst in Instances)
        {
            xw.WriteStartElement("instance");
            xw.WriteAttributeString("guid", inst.Id);
            xw.WriteAttributeString("type", inst.TypeName);
            xw.WriteAttributeString("exported", inst.IsExported.ToString());
            WriteXmlFields(xw, inst.Fields, inst.TypeName);
            xw.WriteEndElement();
        }
        xw.WriteEndElement();
        xw.Flush();
        return sb.ToString();
    }

    private void WriteXmlFields(System.Xml.XmlWriter xw, JsonObject obj, string typeName)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            WriteXmlNode(xw, kv.Key, kv.Value, isArrayItem: false);
        }
    }

    private static void WriteXmlNode(System.Xml.XmlWriter xw, string? name, JsonNode? node, bool isArrayItem)
    {
        if (node is null)
        {
            xw.WriteStartElement(isArrayItem ? "item" : "field");
            if (!isArrayItem && name is not null) xw.WriteAttributeString("name", name);
            xw.WriteAttributeString("ref", "null");
            xw.WriteEndElement();
            return;
        }
        if (node is JsonObject jo)
        {
            if (TryReadPointer(jo, out PointerKind kind, out Guid pg, out Guid ig, out string iid))
            {
                xw.WriteStartElement(isArrayItem ? "item" : "field");
                if (!isArrayItem && name is not null) xw.WriteAttributeString("name", name);
                if (kind == PointerKind.Internal)
                {
                    xw.WriteAttributeString("ref", iid);
                }
                else if (kind == PointerKind.External)
                {
                    string asset = jo["asset"]?.GetValue<string>() ?? "unknown";
                    xw.WriteAttributeString("ref", $"{asset}\\{ig:D}");
                    xw.WriteAttributeString("partitionGuid", pg.ToString("D"));
                }
                else
                {
                    xw.WriteAttributeString("ref", "null");
                }
                xw.WriteEndElement();
                return;
            }
            if (jo.ContainsKey("$boxed"))
            {
                xw.WriteStartElement("boxed");
                if (name is not null) xw.WriteAttributeString("name", name);
                string? tn = jo["typeName"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(tn)) xw.WriteAttributeString("typeName", tn);
                WriteXmlNode(xw, null, jo["value"], isArrayItem: false);
                xw.WriteEndElement();
                return;
            }
            xw.WriteStartElement("complex");
            if (!isArrayItem && name is not null) xw.WriteAttributeString("name", name);
            foreach (KeyValuePair<string, JsonNode?> kv in jo)
            {
                WriteXmlNode(xw, kv.Key, kv.Value, isArrayItem: false);
            }
            xw.WriteEndElement();
            return;
        }
        if (node is JsonArray arr)
        {
            xw.WriteStartElement("array");
            if (name is not null) xw.WriteAttributeString("name", name);
            foreach (JsonNode? item in arr)
            {
                WriteXmlNode(xw, null, item, isArrayItem: true);
            }
            xw.WriteEndElement();
            return;
        }
        xw.WriteStartElement(isArrayItem ? "item" : "field");
        if (!isArrayItem && name is not null) xw.WriteAttributeString("name", name);
        string text = node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : node.ToJsonString();
        // Strip XML 1.0 illegal control characters
        foreach (char c in text)
        {
            if (c == '\t' || c == '\n' || c == '\r' || c >= 0x20)
            {
                xw.WriteString(c.ToString());
            }
        }
        xw.WriteEndElement();
    }

    private sealed class ReaderState
    {
        private readonly DataStream m_stream;
        private readonly EbxHeader m_header;
        private readonly List<EbxSchemaType> m_types;
        private readonly string[] m_instanceIds;
        private readonly Func<Guid, string?>? m_nameResolver;

        public ReaderState(DataStream inStream, EbxHeader inHeader, List<EbxSchemaType> inTypes,
            string[] inInstanceIds, Func<Guid, string?>? inNameResolver)
        {
            m_stream = inStream;
            m_header = inHeader;
            m_types = inTypes;
            m_instanceIds = inInstanceIds;
            m_nameResolver = inNameResolver;
        }

        public JsonObject ReadObject(int typeIdx, long startOffset, bool isClass)
        {
            // Collect inheritance chain (base -> derived) with exact descriptor indices.
            List<int> chain = new();
            if (isClass)
            {
                int cur = typeIdx;
                HashSet<int> visited = new();
                while (cur >= 0 && cur < m_header.TypeDescriptors.Length && visited.Add(cur))
                {
                    chain.Add(cur);
                    EbxTypeDescriptor td = m_header.TypeDescriptors[cur];
                    int next = -1;
                    ushort fc = td.GetFieldCount();
                    for (int i = 0; i < fc; i++)
                    {
                        EbxFieldDescriptor fd = m_header.FieldDescriptors[td.FieldIndex + i];
                        if (fd.Flags.GetTypeEnum() == TypeEnum.Void)
                        {
                            next = fd.TypeDescriptorRef;
                            break;
                        }
                    }
                    cur = next;
                }
                chain.Reverse();
            }
            else
            {
                chain.Add(typeIdx);
            }

            // Determine shadowed field names (most-derived owns bare name; base gets "Base::Name").
            HashSet<string> claimed = new(StringComparer.Ordinal);
            Dictionary<(int TypeIdx, int FieldLocalIdx), string> fieldKeys = new();
            for (int c = chain.Count - 1; c >= 0; c--)
            {
                int ti = chain[c];
                EbxTypeDescriptor td = m_header.TypeDescriptors[ti];
                string tName = m_types[ti].Name;
                ushort fc = td.GetFieldCount();
                for (int f = 0; f < fc; f++)
                {
                    EbxFieldDescriptor fd = m_header.FieldDescriptors[td.FieldIndex + f];
                    if (fd.Flags.GetTypeEnum() == TypeEnum.Void)
                    {
                        continue;
                    }
                    string fName = string.IsNullOrEmpty(fd.Name) ? $"__Field_{fd.NameHash:X8}" : fd.Name;
                    string key = claimed.Add(fName) ? fName : $"{tName}::{fName}";
                    if (!claimed.Contains(key))
                    {
                        claimed.Add(key);
                    }
                    fieldKeys[(ti, f)] = key;
                }
            }

            JsonObject obj = new();
            foreach (int ti in chain)
            {
                EbxTypeDescriptor td = m_header.TypeDescriptors[ti];
                ushort fc = td.GetFieldCount();
                for (int f = 0; f < fc; f++)
                {
                    EbxFieldDescriptor fd = m_header.FieldDescriptors[td.FieldIndex + f];
                    TypeEnum te = fd.Flags.GetTypeEnum();
                    if (te == TypeEnum.Void)
                    {
                        continue;
                    }
                    m_stream.Position = startOffset + fd.DataOffset;
                    string key = fieldKeys[(ti, f)];
                    obj[key] = ReadFieldValue(te, fd.TypeDescriptorRef);
                }
            }

            EbxTypeDescriptor leaf = m_header.TypeDescriptors[typeIdx];
            m_stream.Position = startOffset + leaf.Size;
            return obj;
        }

        private JsonNode? ReadFieldValue(TypeEnum typeEnum, ushort typeDescRef)
        {
            switch (typeEnum)
            {
                case TypeEnum.Boolean: return JsonValue.Create(m_stream.ReadBoolean());
                case TypeEnum.Int8: return JsonValue.Create((sbyte)m_stream.ReadByte());
                case TypeEnum.UInt8: return JsonValue.Create(m_stream.ReadByte());
                case TypeEnum.Int16: return JsonValue.Create(m_stream.ReadInt16());
                case TypeEnum.UInt16: return JsonValue.Create(m_stream.ReadUInt16());
                case TypeEnum.Int32: return JsonValue.Create(m_stream.ReadInt32());
                case TypeEnum.UInt32: return JsonValue.Create(m_stream.ReadUInt32());
                case TypeEnum.Int64: return JsonValue.Create(m_stream.ReadInt64());
                case TypeEnum.UInt64: return JsonValue.Create(m_stream.ReadUInt64());
                case TypeEnum.Float32:
                {
                    float v = m_stream.ReadSingle();
                    if (float.IsNaN(v)) return JsonValue.Create("NaN");
                    if (float.IsPositiveInfinity(v)) return JsonValue.Create("Infinity");
                    if (float.IsNegativeInfinity(v)) return JsonValue.Create("-Infinity");
                    return JsonValue.Create(v);
                }
                case TypeEnum.Float64:
                {
                    double v = m_stream.ReadDouble();
                    if (double.IsNaN(v)) return JsonValue.Create("NaN");
                    if (double.IsPositiveInfinity(v)) return JsonValue.Create("Infinity");
                    if (double.IsNegativeInfinity(v)) return JsonValue.Create("-Infinity");
                    return JsonValue.Create(v);
                }
                case TypeEnum.Guid: return JsonValue.Create(m_stream.ReadGuid().ToString("D"));
                case TypeEnum.Sha1: return JsonValue.Create(m_stream.ReadSha1().ToString());
                case TypeEnum.ResourceRef: return JsonValue.Create(m_stream.ReadUInt64().ToString("X16"));
                case TypeEnum.String: return JsonValue.Create(m_stream.ReadFixedSizedString(32));
                case TypeEnum.CString: return JsonValue.Create(ReadString(m_stream.ReadUInt32()));
                case TypeEnum.FileRef: return JsonValue.Create(ReadString((uint)m_stream.ReadUInt64()));
                case TypeEnum.Delegate:
                case TypeEnum.TypeRef:
                    return JsonValue.Create(ReadString(m_stream.ReadUInt32()));
                case TypeEnum.Enum:
                {
                    int raw = m_stream.ReadInt32();
                    if (typeDescRef < m_types.Count)
                    {
                        EbxSchemaType et = m_types[typeDescRef];
                        EbxSchemaEnumValue? match = et.EnumValues.FirstOrDefault(e => e.Value == raw);
                        if (match is not null)
                        {
                            return JsonValue.Create(match.Name);
                        }
                    }
                    return JsonValue.Create(raw);
                }
                case TypeEnum.Class:
                {
                    uint p = m_stream.ReadUInt32();
                    if (p == 0)
                    {
                        return null;
                    }
                    if ((p & 0x80000000u) != 0)
                    {
                        int impIdx = (int)(p & 0x7FFFFFFFu);
                        if (impIdx >= m_header.Imports.Length)
                        {
                            return null;
                        }
                        EbxImportReference imp = m_header.Imports[impIdx];
                        string? assetPath = m_nameResolver?.Invoke(imp.PartitionGuid);
                        return MakeExternalPointer(imp.PartitionGuid, imp.InstanceGuid, assetPath);
                    }
                    int instIdx = (int)(p - 1);
                    if (instIdx < 0 || instIdx >= m_instanceIds.Length)
                    {
                        return null;
                    }
                    return MakeInternalPointer(m_instanceIds[instIdx]);
                }
                case TypeEnum.Struct:
                {
                    EbxTypeDescriptor st = m_header.TypeDescriptors[typeDescRef];
                    m_stream.Pad(st.GetAlignment());
                    return ReadObject(typeDescRef, m_stream.Position, false);
                }
                case TypeEnum.Array:
                {
                    int arrIdx = m_stream.ReadInt32();
                    JsonArray arr = new();
                    if (arrIdx < 0 || arrIdx >= m_header.Arrays.Length)
                    {
                        return arr;
                    }
                    EbxArray ea = m_header.Arrays[arrIdx];
                    if (ea.Count == 0)
                    {
                        return arr;
                    }
                    EbxTypeDescriptor atd = m_header.TypeDescriptors[typeDescRef];
                    EbxFieldDescriptor elemFd = m_header.FieldDescriptors[atd.FieldIndex];
                    TypeEnum elemType = elemFd.Flags.GetTypeEnum();

                    m_stream.StepIn(m_header.ArrayOffset + ea.Offset);
                    for (int i = 0; i < ea.Count; i++)
                    {
                        arr.Add(ReadFieldValue(elemType, elemFd.TypeDescriptorRef));
                    }
                    m_stream.StepOut();
                    return arr;
                }
                case TypeEnum.BoxedValueRef:
                {
                    int bvIdx = m_stream.ReadInt32();
                    m_stream.Position += 12;
                    if (bvIdx < 0 || bvIdx >= m_header.BoxedValues.Length)
                    {
                        return null;
                    }
                    EbxBoxedValue bv = m_header.BoxedValues[bvIdx];
                    TypeEnum bvType = (TypeEnum)bv.Type;
                    long saved = m_stream.Position;
                    m_stream.Position = m_header.BoxedValueOffset + bv.Offset;
                    JsonNode? val = ReadFieldValue(bvType, bv.TypeDescriptorRef);
                    m_stream.Position = saved;
                    JsonObject bo = new()
                    {
                        ["$boxed"] = true,
                        ["type"] = bvType.ToString(),
                        ["typeCode"] = bv.Type,
                        ["value"] = val
                    };
                    if ((bvType == TypeEnum.Struct || bvType == TypeEnum.Enum || bvType == TypeEnum.Array) && bv.TypeDescriptorRef < m_types.Count)
                    {
                        bo["typeName"] = m_types[bv.TypeDescriptorRef].Name;
                    }
                    return bo;
                }
                default:
                    throw new InvalidDataException($"Unsupported Legacy EBX field type: {typeEnum}");
            }
        }

        private string ReadString(uint offset)
        {
            if (offset == 0xFFFFFFFFu)
            {
                return string.Empty;
            }
            long saved = m_stream.Position;
            m_stream.Position = m_header.StringsOffset + offset;
            string s = m_stream.ReadNullTerminatedString();
            m_stream.Position = saved;
            return s;
        }
    }

    private sealed class WriterState
    {
        private readonly DynamicEbxDocument m_doc;
        private readonly EbxSchemaCatalog? m_catalog;
        private readonly Dictionary<string, EbxSchemaType> m_localByName = new(StringComparer.Ordinal);

        private readonly List<EbxTypeDescriptor> m_typeDescs = new();
        private readonly List<EbxSchemaType> m_typeSchemas = new();
        private readonly List<EbxFieldDescriptor> m_fieldDescs = new();
        private readonly Dictionary<string, int> m_typeNameToIdx = new(StringComparer.Ordinal);
        private readonly HashSet<string> m_typeNames = new(StringComparer.Ordinal);

        private readonly SortedSet<EbxImportReference> m_imports = new();
        private readonly Dictionary<EbxImportReference, int> m_importIndex = new();

        private readonly List<string> m_strings = new();
        private readonly Dictionary<string, uint> m_stringOffsets = new(StringComparer.Ordinal);
        private uint m_stringsLength;

        private readonly List<EbxArray> m_arrays = new();
        private readonly List<Block<byte>> m_arrayData = new();

        private readonly List<EbxBoxedValue> m_boxedValues = new();
        private readonly List<Block<byte>> m_boxedData = new();

        private readonly List<DynamicEbxInstance> m_sortedInstances = new();
        private readonly Dictionary<string, int> m_instanceIdToIndex = new(StringComparer.OrdinalIgnoreCase);

        public WriterState(DynamicEbxDocument inDoc, EbxSchemaCatalog? inCatalog)
        {
            m_doc = inDoc;
            m_catalog = inCatalog;
            foreach (EbxSchemaType t in inDoc.LocalTypes)
            {
                m_localByName.TryAdd(t.Name, t);
            }
        }

        public void Write(DataStream outStream)
        {
            // 1. Order instances: primary exported first, other exported sorted by GUID, then internal sorted by type name.
            List<DynamicEbxInstance> exported = new();
            List<DynamicEbxInstance> intern = new();
            foreach (DynamicEbxInstance inst in m_doc.Instances)
            {
                if (inst.IsExported)
                {
                    if (inst.ExportedGuid == Guid.Empty)
                    {
                        inst.ExportedGuid = Guid.TryParse(inst.Id, out Guid g) && g != Guid.Empty ? g : Guid.NewGuid();
                        inst.Id = inst.ExportedGuid.ToString("D");
                    }
                    exported.Add(inst);
                }
                else
                {
                    intern.Add(inst);
                }
            }

            Guid primary = m_doc.PrimaryInstanceGuid;
            if (primary == Guid.Empty && exported.Count > 0)
            {
                primary = exported[0].ExportedGuid;
            }

            exported.Sort((a, b) =>
            {
                if (a.ExportedGuid == b.ExportedGuid) return 0;
                if (a.ExportedGuid == primary) return -1;
                if (b.ExportedGuid == primary) return 1;
                return a.ExportedGuid.CompareTo(b.ExportedGuid);
            });
            intern.Sort((a, b) => string.Compare(a.TypeName, b.TypeName, StringComparison.Ordinal));

            m_sortedInstances.AddRange(exported);
            m_sortedInstances.AddRange(intern);
            for (int i = 0; i < m_sortedInstances.Count; i++)
            {
                m_instanceIdToIndex[m_sortedInstances[i].Id] = i;
            }

            // 2. Register all local types first (in original order if still present) plus any newly referenced types from catalog.
            foreach (EbxSchemaType lt in m_doc.LocalTypes)
            {
                EnsureType(lt.Name);
            }
            foreach (DynamicEbxInstance inst in m_sortedInstances)
            {
                EnsureType(inst.TypeName);
                CollectImportsAndBoxedTypes(inst.Fields);
            }

            int impIdx = 0;
            foreach (EbxImportReference imp in m_imports)
            {
                m_importIndex[imp] = impIdx++;
            }

            // 3. Serialize instance data block and group consecutive instances into EbxInstance headers.
            List<EbxInstance> instHeaders = new();
            ushort numExportHeaders = 0;
            HashSet<int> uniqueTypes = new();

            using Block<byte> dataBlock = new(0);
            using (BlockStream dataStream = new(dataBlock, true))
            {
                if (m_sortedInstances.Count > 0)
                {
                    EbxInstance curHeader = new()
                    {
                        TypeDescriptorRef = (ushort)m_typeNameToIdx[m_sortedInstances[0].TypeName],
                        Count = 0,
                        IsExported = m_sortedInstances[0].IsExported
                    };
                    if (curHeader.IsExported)
                    {
                        numExportHeaders++;
                    }

                    for (int i = 0; i < m_sortedInstances.Count; i++)
                    {
                        DynamicEbxInstance inst = m_sortedInstances[i];
                        int tdIdx = m_typeNameToIdx[inst.TypeName];
                        EbxTypeDescriptor td = m_typeDescs[tdIdx];
                        uniqueTypes.Add(tdIdx);

                        if (tdIdx != curHeader.TypeDescriptorRef || (curHeader.IsExported != inst.IsExported))
                        {
                            instHeaders.Add(curHeader);
                            curHeader = new EbxInstance
                            {
                                TypeDescriptorRef = (ushort)tdIdx,
                                Count = 0,
                                IsExported = inst.IsExported
                            };
                            if (curHeader.IsExported)
                            {
                                numExportHeaders++;
                            }
                        }

                        byte align = td.GetAlignment();
                        if (align == 0) align = 4;
                        dataStream.Pad(align);
                        if (inst.IsExported)
                        {
                            dataStream.WriteGuid(inst.ExportedGuid);
                        }
                        if (align != 4)
                        {
                            dataStream.WriteUInt64(0);
                        }

                        long startPos = dataStream.Position - 8;
                        // Pre-zero the full object slice so trailing bytes up to td.Size are allocated and zeroed.
                        long endPos = startPos + td.Size;
                        if (endPos > dataStream.Position)
                        {
                            long curPos = dataStream.Position;
                            int zeroLen = (int)(endPos - curPos);
                            dataStream.Write(new byte[zeroLen]);
                            dataStream.Position = curPos;
                        }

                        WriteObject(inst.Fields, tdIdx, dataStream, startPos, isClass: true);
                        curHeader.Count++;
                    }
                    instHeaders.Add(curHeader);
                }
            }

            // 4. Write EBX header & tables (matching EbxHeader.ReadHeader exact layout).
            outStream.WriteUInt32((uint)m_doc.Version);
            long stringsOffsetPos = outStream.Position;
            outStream.WriteUInt32(0); // stringsOffset
            outStream.WriteUInt32(0); // stringsAndDataLen
            outStream.WriteInt32(m_imports.Count);
            outStream.WriteUInt16((ushort)instHeaders.Count);
            outStream.WriteUInt16(numExportHeaders);
            outStream.WriteUInt16((ushort)uniqueTypes.Count);
            outStream.WriteUInt16((ushort)m_typeDescs.Count);
            outStream.WriteUInt16((ushort)m_fieldDescs.Count);
            long typeNamesLenPos = outStream.Position;
            outStream.WriteUInt16(0); // typeNamesLen
            outStream.WriteUInt32(0); // stringsLen
            outStream.WriteInt32(m_arrays.Count);
            long dataLenPos = outStream.Position;
            outStream.WriteUInt32(0); // dataLen
            outStream.WriteGuid(m_doc.PartitionGuid);

            long boxedValuesHeaderPos = outStream.Position;
            if (m_doc.Version == EbxVersion.Version4)
            {
                outStream.WriteInt32(m_boxedValues.Count);
                outStream.WriteUInt32(0); // boxedValueOffset
            }
            else
            {
                outStream.Pad(16);
            }

            foreach (EbxImportReference imp in m_imports)
            {
                outStream.WriteGuid(imp.PartitionGuid);
                outStream.WriteGuid(imp.InstanceGuid);
            }
            outStream.Pad(16);

            long tnStart = outStream.Position;
            foreach (string tn in m_typeNames)
            {
                outStream.WriteNullTerminatedString(tn);
            }
            outStream.Pad(16);
            ushort typeNamesLen = (ushort)(outStream.Position - tnStart);

            foreach (EbxFieldDescriptor fd in m_fieldDescs)
            {
                outStream.WriteUInt32(fd.NameHash);
                outStream.WriteUInt16(fd.Flags);
                outStream.WriteUInt16(fd.TypeDescriptorRef);
                outStream.WriteUInt32(fd.DataOffset);
                outStream.WriteUInt32(fd.SecondOffset);
            }

            foreach (EbxTypeDescriptor td in m_typeDescs)
            {
                outStream.WriteUInt32(td.NameHash);
                outStream.WriteInt32(td.FieldIndex);
                outStream.WriteByte(td.FieldCount);
                outStream.WriteByte(td.Alignment);
                outStream.WriteUInt16(td.Flags);
                outStream.WriteUInt16(td.Size);
                outStream.WriteUInt16(td.SecondSize);
            }

            foreach (EbxInstance ih in instHeaders)
            {
                outStream.WriteUInt16(ih.TypeDescriptorRef);
                outStream.WriteUInt16(ih.Count);
            }
            outStream.Pad(16);

            long arraysTablePos = outStream.Position;
            foreach (EbxArray ea in m_arrays)
            {
                outStream.WriteUInt32(ea.Offset);
                outStream.WriteInt32(ea.Count);
                outStream.WriteInt32(ea.TypeDescriptorRef);
            }
            outStream.Pad(16);

            long boxedTablePos = outStream.Position;
            if (m_doc.Version == EbxVersion.Version4)
            {
                foreach (EbxBoxedValue bv in m_boxedValues)
                {
                    outStream.WriteUInt32(bv.Offset);
                    outStream.WriteUInt16(bv.TypeDescriptorRef);
                    outStream.WriteUInt16(bv.Type);
                }
                outStream.Pad(16);
            }

            uint stringsOffset = (uint)outStream.Position;
            foreach (string s in m_strings)
            {
                outStream.WriteNullTerminatedString(s);
            }
            outStream.Pad(16);
            uint stringsLen = (uint)(outStream.Position - stringsOffset);

            long dataStart = outStream.Position;
            outStream.Write(dataBlock);
            outStream.WriteByte(0);
            outStream.Pad(16);
            uint dataLen = (uint)(outStream.Position - dataStart);

            if (m_arrayData.Count > 0)
            {
                long arrDataStart = outStream.Position;
                for (int i = 0, j = 0; i < m_arrays.Count; i++)
                {
                    EbxArray ea = m_arrays[i];
                    if (ea.Count > 0)
                    {
                        outStream.Position += sizeof(int);
                        outStream.Pad(16);
                        outStream.Position -= sizeof(int);
                        outStream.WriteInt32(ea.Count);

                        ea.Offset = (uint)(outStream.Position - arrDataStart);
                        outStream.StepIn(arraysTablePos + i * 12L);
                        outStream.WriteUInt32(ea.Offset);
                        outStream.StepOut();

                        outStream.Write(m_arrayData[j]);
                        m_arrayData[j].Dispose();
                        j++;
                    }
                }
                outStream.Pad(16);
            }

            uint boxedValueOffset = (uint)(outStream.Position - stringsOffset - stringsLen);
            if (m_boxedValues.Count > 0)
            {
                for (int i = 0; i < m_boxedValues.Count; i++)
                {
                    outStream.Pad(16);
                    uint rel = (uint)(outStream.Position - stringsOffset - stringsLen - boxedValueOffset);
                    outStream.StepIn(boxedTablePos + i * 8L);
                    outStream.WriteUInt32(rel);
                    outStream.StepOut();

                    outStream.Write(m_boxedData[i]);
                    m_boxedData[i].Dispose();
                }
            }
            outStream.Pad(16);

            long endOfFile = outStream.Position;
            uint stringsAndDataLen = (uint)(endOfFile - stringsOffset);

            outStream.Position = stringsOffsetPos;
            outStream.WriteUInt32(stringsOffset);
            outStream.WriteUInt32(stringsAndDataLen);

            outStream.Position = typeNamesLenPos;
            outStream.WriteUInt16(typeNamesLen);
            outStream.WriteUInt32(stringsLen);

            outStream.Position = dataLenPos;
            outStream.WriteUInt32(dataLen);

            if (m_doc.Version == EbxVersion.Version4)
            {
                outStream.Position = boxedValuesHeaderPos + sizeof(int);
                outStream.WriteUInt32(boxedValueOffset);
            }

            outStream.Position = endOfFile;
        }

        private EbxSchemaType GetSchema(string name)
        {
            if (m_localByName.TryGetValue(name, out EbxSchemaType? t))
            {
                return t;
            }
            t = m_catalog?.GetType(name);
            if (t is not null)
            {
                m_localByName[name] = t;
                return t;
            }
            throw new InvalidDataException($"Unknown EBX type '{name}'. Generate or load the schema catalog first.");
        }

        private int EnsureType(string name)
        {
            if (m_typeNameToIdx.TryGetValue(name, out int existing))
            {
                return existing;
            }

            EbxSchemaType st = GetSchema(name);
            int idx = m_typeDescs.Count;
            m_typeNameToIdx[name] = idx;

            string binName = st.BinaryName ?? st.Name;
            if (!binName.StartsWith("__Type_", StringComparison.Ordinal))
            {
                m_typeNames.Add(binName);
            }

            bool isEnum = st.TypeEnum == TypeEnum.Enum;
            int fieldCount = isEnum ? st.EnumValues.Count : st.Fields.Count;
            int fieldStart = m_fieldDescs.Count;

            EbxTypeDescriptor td = new()
            {
                Name = binName,
                NameHash = st.NameHash != 0 ? st.NameHash : (uint)Utils.Utils.HashString(binName),
                FieldIndex = fieldStart,
                Flags = st.Flags,
                Size = st.Size,
                SecondSize = st.SecondSize,
                Index = -1
            };
            td.SetAlignment(st.Alignment == 0 ? (byte)4 : st.Alignment);
            td.SetFieldCount((ushort)fieldCount);

            m_typeDescs.Add(td);
            m_typeSchemas.Add(st);

            for (int i = 0; i < fieldCount; i++)
            {
                m_fieldDescs.Add(new EbxFieldDescriptor());
            }

            if (isEnum)
            {
                for (int i = 0; i < fieldCount; i++)
                {
                    EbxSchemaEnumValue ev = st.EnumValues[i];
                    if (!ev.Name.StartsWith("__Field_", StringComparison.Ordinal))
                    {
                        m_typeNames.Add(ev.Name);
                    }
                    m_fieldDescs[fieldStart + i] = new EbxFieldDescriptor
                    {
                        Name = ev.Name,
                        NameHash = ev.NameHash != 0 ? ev.NameHash : (uint)Utils.Utils.HashString(ev.Name),
                        Flags = ev.Flags,
                        TypeDescriptorRef = 0,
                        DataOffset = unchecked((uint)ev.Value),
                        SecondOffset = unchecked((uint)ev.Value)
                    };
                }
            }
            else
            {
                for (int i = 0; i < fieldCount; i++)
                {
                    EbxSchemaField f = st.Fields[i];
                    if (!f.Name.StartsWith("__Field_", StringComparison.Ordinal))
                    {
                        m_typeNames.Add(f.Name);
                    }
                    ushort refIdx = 0;
                    TypeEnum fe = f.TypeEnum;
                    if (!string.IsNullOrEmpty(f.TypeName) &&
                        (fe == TypeEnum.Void || fe == TypeEnum.Struct || fe == TypeEnum.Enum || fe == TypeEnum.Array ||
                         (fe == TypeEnum.Class && (m_localByName.ContainsKey(f.TypeName) || m_catalog?.GetType(f.TypeName) is not null))))
                    {
                        refIdx = (ushort)EnsureType(f.TypeName);
                    }
                    m_fieldDescs[fieldStart + i] = new EbxFieldDescriptor
                    {
                        Name = f.Name,
                        NameHash = f.NameHash != 0 ? f.NameHash : (uint)Utils.Utils.HashString(f.Name),
                        Flags = f.Flags,
                        TypeDescriptorRef = refIdx,
                        DataOffset = f.DataOffset,
                        SecondOffset = f.SecondOffset
                    };
                }
            }

            return idx;
        }

        private void CollectImportsAndBoxedTypes(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (TryReadPointer(obj, out PointerKind kind, out Guid pg, out Guid ig, out _) && kind == PointerKind.External)
                {
                    m_imports.Add(new EbxImportReference { PartitionGuid = pg, InstanceGuid = ig });
                    return;
                }
                if (obj.ContainsKey("$boxed"))
                {
                    string? tn = obj["typeName"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(tn))
                    {
                        EnsureType(tn);
                    }
                    CollectImportsAndBoxedTypes(obj["value"]);
                    return;
                }
                foreach (KeyValuePair<string, JsonNode?> kv in obj)
                {
                    CollectImportsAndBoxedTypes(kv.Value);
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (JsonNode? item in arr)
                {
                    CollectImportsAndBoxedTypes(item);
                }
            }
        }

        private void WriteObject(JsonObject fields, int typeIdx, DataStream writer, long startPos, bool isClass)
        {
            List<int> chain = new();
            if (isClass)
            {
                int cur = typeIdx;
                HashSet<int> visited = new();
                while (cur >= 0 && cur < m_typeDescs.Count && visited.Add(cur))
                {
                    chain.Add(cur);
                    EbxTypeDescriptor td = m_typeDescs[cur];
                    int next = -1;
                    ushort fc = td.GetFieldCount();
                    for (int i = 0; i < fc; i++)
                    {
                        EbxFieldDescriptor fd = m_fieldDescs[td.FieldIndex + i];
                        if (fd.Flags.GetTypeEnum() == TypeEnum.Void)
                        {
                            next = fd.TypeDescriptorRef;
                            break;
                        }
                    }
                    cur = next;
                }
                chain.Reverse();
            }
            else
            {
                chain.Add(typeIdx);
            }

            foreach (int ti in chain)
            {
                EbxTypeDescriptor td = m_typeDescs[ti];
                string tName = m_typeSchemas[ti].Name;
                ushort fc = td.GetFieldCount();
                for (int f = 0; f < fc; f++)
                {
                    EbxFieldDescriptor fd = m_fieldDescs[td.FieldIndex + f];
                    TypeEnum te = fd.Flags.GetTypeEnum();
                    if (te == TypeEnum.Void)
                    {
                        continue;
                    }
                    string scoped = $"{tName}::{fd.Name}";
                    JsonNode? val;
                    if (!fields.TryGetPropertyValue(scoped, out val) && !fields.TryGetPropertyValue(fd.Name, out val))
                    {
                        val = null;
                    }
                    writer.Position = startPos + fd.DataOffset;
                    WriteField(val, te, fd.TypeDescriptorRef, writer);
                }
            }

            writer.Position = startPos + m_typeDescs[typeIdx].Size;
        }

        private void WriteField(JsonNode? val, TypeEnum typeEnum, ushort typeDescRef, DataStream writer)
        {
            switch (typeEnum)
            {
                case TypeEnum.Boolean: writer.WriteBoolean(ReadBool(val)); break;
                case TypeEnum.Int8: writer.WriteSByte(checked((sbyte)ReadInt64(val))); break;
                case TypeEnum.UInt8: writer.WriteByte(checked((byte)ReadUInt64(val))); break;
                case TypeEnum.Int16: writer.WriteInt16(checked((short)ReadInt64(val))); break;
                case TypeEnum.UInt16: writer.WriteUInt16(checked((ushort)ReadUInt64(val))); break;
                case TypeEnum.Int32: writer.WriteInt32(checked((int)ReadInt64(val))); break;
                case TypeEnum.UInt32: writer.WriteUInt32(checked((uint)ReadUInt64(val))); break;
                case TypeEnum.Int64: writer.WriteInt64(ReadInt64(val)); break;
                case TypeEnum.UInt64: writer.WriteUInt64(ReadUInt64(val)); break;
                case TypeEnum.Float32: writer.WriteSingle(ReadFloat(val)); break;
                case TypeEnum.Float64: writer.WriteDouble(ReadDouble(val)); break;
                case TypeEnum.Guid: writer.WriteGuid(val is null ? Guid.Empty : Guid.Parse(val.GetValue<string>())); break;
                case TypeEnum.Sha1: writer.WriteSha1(val is null ? Sha1.Zero : new Sha1(val.GetValue<string>())); break;
                case TypeEnum.ResourceRef: writer.WriteUInt64(ReadResourceRef(val)); break;
                case TypeEnum.String: writer.WriteFixedSizedString(val?.GetValue<string>() ?? string.Empty, 32); break;
                case TypeEnum.CString: writer.WriteUInt32(AddString(val?.GetValue<string>() ?? string.Empty)); break;
                case TypeEnum.FileRef:
                {
                    uint off = AddString(val?.GetValue<string>() ?? string.Empty);
                    writer.WriteUInt64(off == 0xFFFFFFFFu ? 0xFFFFFFFFul : off);
                    break;
                }
                case TypeEnum.Delegate:
                case TypeEnum.TypeRef:
                    writer.WriteUInt32(AddString(val?.GetValue<string>() ?? string.Empty));
                    break;
                case TypeEnum.Enum:
                {
                    int enumVal = 0;
                    if (val is not null)
                    {
                        if (val.GetValueKind() == JsonValueKind.String)
                        {
                            string s = val.GetValue<string>();
                            if (typeDescRef < m_typeSchemas.Count)
                            {
                                EbxSchemaEnumValue? match = m_typeSchemas[typeDescRef].EnumValues
                                    .FirstOrDefault(e => e.Name.Equals(s, StringComparison.OrdinalIgnoreCase));
                                if (match is not null)
                                {
                                    enumVal = match.Value;
                                }
                                else if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out enumVal))
                                {
                                    throw new InvalidDataException($"Unknown enum value '{s}' for {m_typeSchemas[typeDescRef].Name}.");
                                }
                            }
                            else
                            {
                                enumVal = int.Parse(s, CultureInfo.InvariantCulture);
                            }
                        }
                        else
                        {
                            enumVal = (int)ReadInt64(val);
                        }
                    }
                    writer.WriteInt32(enumVal);
                    break;
                }
                case TypeEnum.Class:
                {
                    uint ptr = 0;
                    if (val is JsonObject po && TryReadPointer(po, out PointerKind kind, out Guid pg, out Guid ig, out string iid))
                    {
                        if (kind == PointerKind.External)
                        {
                            int impIdx = m_importIndex[new EbxImportReference { PartitionGuid = pg, InstanceGuid = ig }];
                            ptr = (uint)impIdx | 0x80000000u;
                        }
                        else if (kind == PointerKind.Internal && m_instanceIdToIndex.TryGetValue(iid, out int targetIdx))
                        {
                            ptr = (uint)(targetIdx + 1);
                        }
                        else if (kind == PointerKind.Internal)
                        {
                            throw new InvalidDataException($"Dangling internal pointer to instance '{iid}'.");
                        }
                    }
                    writer.WriteUInt32(ptr);
                    break;
                }
                case TypeEnum.Struct:
                {
                    EbxTypeDescriptor st = m_typeDescs[typeDescRef];
                    byte align = st.GetAlignment();
                    if (align > 1)
                    {
                        writer.Pad(align);
                    }
                    JsonObject so = val as JsonObject ?? new JsonObject();
                    WriteObject(so, typeDescRef, writer, writer.Position, isClass: false);
                    break;
                }
                case TypeEnum.Array:
                {
                    if (m_arrays.Count == 0)
                    {
                        m_arrays.Add(new EbxArray { Count = 0, Offset = 0, TypeDescriptorRef = typeDescRef });
                    }
                    int arrIdx = 0;
                    if (val is JsonArray arr && arr.Count > 0)
                    {
                        arrIdx = m_arrays.Count;
                        m_arrays.Add(new EbxArray { Count = arr.Count, Offset = 0, TypeDescriptorRef = typeDescRef });
                        EbxTypeDescriptor atd = m_typeDescs[typeDescRef];
                        EbxFieldDescriptor elemFd = m_fieldDescs[atd.FieldIndex];
                        TypeEnum elemType = elemFd.Flags.GetTypeEnum();

                        Block<byte> elemBlock = new(0);
                        m_arrayData.Add(elemBlock);
                        using (BlockStream aw = new(elemBlock, true))
                        {
                            foreach (JsonNode? item in arr)
                            {
                                WriteField(item, elemType, elemFd.TypeDescriptorRef, aw);
                            }
                        }
                    }
                    writer.WriteInt32(arrIdx);
                    break;
                }
                case TypeEnum.BoxedValueRef:
                {
                    int bvIdx = -1;
                    if (val is JsonObject bo && bo.ContainsKey("$boxed"))
                    {
                        ushort typeCode = bo["typeCode"]?.GetValue<ushort>() ?? (ushort)Enum.Parse<TypeEnum>(bo["type"]?.GetValue<string>() ?? "Void", true);
                        TypeEnum bvType = (TypeEnum)typeCode;
                        ushort bvTdRef = 0;
                        string? tn = bo["typeName"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(tn))
                        {
                            bvTdRef = (ushort)EnsureType(tn);
                        }
                        bvIdx = m_boxedValues.Count;
                        m_boxedValues.Add(new EbxBoxedValue { Type = typeCode, TypeDescriptorRef = bvTdRef, Offset = 0 });
                        Block<byte> bvBlock = new(0);
                        m_boxedData.Add(bvBlock);
                        using (BlockStream bw = new(bvBlock, true))
                        {
                            WriteField(bo["value"], bvType, bvTdRef, bw);
                        }
                    }
                    writer.WriteInt32(bvIdx);
                    writer.WriteUInt64(0);
                    writer.WriteUInt32(0);
                    break;
                }
                default:
                    throw new InvalidDataException($"Unsupported Legacy EBX field type: {typeEnum}");
            }
        }

        private uint AddString(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return 0xFFFFFFFFu;
            }
            if (m_stringOffsets.TryGetValue(s, out uint off))
            {
                return off;
            }
            off = m_stringsLength;
            m_strings.Add(s);
            m_stringOffsets[s] = off;
            m_stringsLength += (uint)Encoding.UTF8.GetByteCount(s) + 1;
            return off;
        }

        private static bool ReadBool(JsonNode? n)
        {
            if (n is null) return false;
            return n.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.Parse(n.GetValue<string>()),
                JsonValueKind.Number => n.GetValue<long>() != 0,
                _ => false
            };
        }

        private static long ReadInt64(JsonNode? n)
        {
            if (n is null) return 0;
            if (n.GetValueKind() == JsonValueKind.String)
            {
                string s = n.GetValue<string>().Trim();
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    return unchecked((long)ulong.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                }
                return long.Parse(s, CultureInfo.InvariantCulture);
            }
            string raw = n.ToJsonString().Trim();
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return l;
            if (ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ul)) return unchecked((long)ul);
            return (long)double.Parse(raw, CultureInfo.InvariantCulture);
        }

        private static ulong ReadUInt64(JsonNode? n)
        {
            if (n is null) return 0;
            if (n.GetValueKind() == JsonValueKind.String)
            {
                string s = n.GetValue<string>().Trim();
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    return ulong.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                }
                return ulong.Parse(s, CultureInfo.InvariantCulture);
            }
            string raw = n.ToJsonString().Trim();
            if (ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ul)) return ul;
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return unchecked((ulong)l);
            return (ulong)double.Parse(raw, CultureInfo.InvariantCulture);
        }

        private static float ReadFloat(JsonNode? n)
        {
            if (n is null) return 0f;
            if (n.GetValueKind() == JsonValueKind.String)
            {
                string s = n.GetValue<string>().Trim();
                if (s == "NaN") return float.NaN;
                if (s == "Infinity") return float.PositiveInfinity;
                if (s == "-Infinity") return float.NegativeInfinity;
                return float.Parse(s, CultureInfo.InvariantCulture);
            }
            return float.Parse(n.ToJsonString().Trim(), CultureInfo.InvariantCulture);
        }

        private static double ReadDouble(JsonNode? n)
        {
            if (n is null) return 0d;
            if (n.GetValueKind() == JsonValueKind.String)
            {
                string s = n.GetValue<string>().Trim();
                if (s == "NaN") return double.NaN;
                if (s == "Infinity") return double.PositiveInfinity;
                if (s == "-Infinity") return double.NegativeInfinity;
                return double.Parse(s, CultureInfo.InvariantCulture);
            }
            return double.Parse(n.ToJsonString().Trim(), CultureInfo.InvariantCulture);
        }

        private static ulong ReadResourceRef(JsonNode? n)
        {
            if (n is null) return 0;
            if (n.GetValueKind() == JsonValueKind.String)
            {
                string s = n.GetValue<string>().Trim();
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    s = s[2..];
                }
                return string.IsNullOrEmpty(s) ? 0ul : ulong.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return ReadUInt64(n);
        }
    }
}
