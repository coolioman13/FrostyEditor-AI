using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Project;
using Frosty.Ai.Core.Workspace;
using Frosty.Sdk;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Managers.Infos;
using Frosty.Sdk.Utils;
using static Frosty.Sdk.Sdk.TypeFlags;

namespace Frosty.Ai.Core.Ebx;

public sealed class EbxEditorService
{
    private readonly ModWorkspace m_ws;

    public EbxEditorService(ModWorkspace inWorkspace)
    {
        m_ws = inWorkspace;
    }

    public JsonObject Read(string name, string? instanceId = null, int? instanceIndex = null,
        string? instanceType = null, string? fieldPath = null, bool summaryOnly = false,
        int maxDepth = 16, int arrayLimit = 200, int arrayOffset = 0, bool resolveNames = true, bool vanilla = false)
    {
        DynamicEbxDocument doc = m_ws.LoadEbxDocument(name, fromVanillaOnly: vanilla);
        JsonObject res = new()
        {
            ["name"] = name.ToLowerInvariant(),
            ["partitionGuid"] = doc.PartitionGuid.ToString("D"),
            ["primaryInstanceGuid"] = doc.PrimaryInstanceGuid.ToString("D"),
            ["instanceCount"] = doc.Instances.Count,
            ["ebxVersion"] = doc.Version == EbxVersion.Version4 ? 4 : 2
        };

        if (summaryOnly)
        {
            JsonArray arr = new();
            for (int i = 0; i < doc.Instances.Count; i++)
            {
                DynamicEbxInstance inst = doc.Instances[i];
                if (!string.IsNullOrEmpty(instanceType) && !inst.TypeName.Contains(instanceType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                arr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["id"] = inst.Id,
                    ["type"] = inst.TypeName,
                    ["exported"] = inst.IsExported,
                    ["fieldCount"] = inst.Fields.Count,
                    ["nameField"] = inst.Fields["Name"]?.DeepClone() ?? inst.Fields["DebugName"]?.DeepClone()
                });
            }
            res["instances"] = arr;
            return res;
        }

        IEnumerable<(int Index, DynamicEbxInstance Inst)> selected = doc.Instances.Select((inst, i) => (i, inst));
        if (!string.IsNullOrEmpty(instanceId))
        {
            selected = selected.Where(x => x.Inst.Id.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
        }
        else if (instanceIndex.HasValue)
        {
            selected = selected.Where(x => x.Index == instanceIndex.Value);
        }
        else if (!string.IsNullOrEmpty(instanceType))
        {
            selected = selected.Where(x => x.Inst.TypeName.Contains(instanceType, StringComparison.OrdinalIgnoreCase));
        }

        List<(int Index, DynamicEbxInstance Inst)> list = selected.ToList();
        if (!string.IsNullOrEmpty(fieldPath) && list.Count == 1)
        {
            JsonNode? target = Navigate(list[0].Inst.Fields, fieldPath);
            res["instanceId"] = list[0].Inst.Id;
            res["fieldPath"] = fieldPath;
            res["value"] = ProjectNode(target, 0, maxDepth, arrayOffset, arrayLimit, resolveNames);
            return res;
        }

        JsonArray outInstances = new();
        foreach ((int idx, DynamicEbxInstance inst) in list)
        {
            outInstances.Add(new JsonObject
            {
                ["index"] = idx,
                ["id"] = inst.Id,
                ["type"] = inst.TypeName,
                ["exported"] = inst.IsExported,
                ["fields"] = ProjectNode(inst.Fields, 0, maxDepth, arrayOffset, arrayLimit, resolveNames)
            });
        }
        res["instances"] = outInstances;
        return res;
    }

    private JsonNode? ProjectNode(JsonNode? node, int depth, int maxDepth, int arrOffset, int arrLimit, bool resolveNames)
    {
        if (node is null) return null;
        if (node is JsonObject obj)
        {
            if (DynamicEbxDocument.TryReadPointer(obj, out var kind, out Guid pg, out Guid ig, out string iid))
            {
                if (kind == DynamicEbxDocument.PointerKind.External && resolveNames)
                {
                    return DynamicEbxDocument.MakeExternalPointer(pg, ig, m_ws.ResolveEbxNameByGuid(pg) ?? obj["asset"]?.GetValue<string>());
                }
                return obj.DeepClone();
            }
            if (depth >= maxDepth)
            {
                return JsonValue.Create($"<object {obj.Count} fields>");
            }
            JsonObject copy = new();
            foreach (KeyValuePair<string, JsonNode?> kv in obj)
            {
                copy[kv.Key] = ProjectNode(kv.Value, depth + 1, maxDepth, arrOffset, arrLimit, resolveNames);
            }
            return copy;
        }
        if (node is JsonArray arr)
        {
            if (depth >= maxDepth)
            {
                return JsonValue.Create($"<array {arr.Count} items>");
            }
            JsonArray copy = new();
            int start = Math.Clamp(arrOffset, 0, arr.Count);
            int end = arrLimit <= 0 ? arr.Count : Math.Min(arr.Count, start + arrLimit);
            for (int i = start; i < end; i++)
            {
                copy.Add(ProjectNode(arr[i], depth + 1, maxDepth, 0, arrLimit, resolveNames));
            }
            if (end < arr.Count)
            {
                copy.Add(JsonValue.Create($"<truncated: showing {start}..{end - 1} of {arr.Count}>"));
            }
            return copy;
        }
        return node.DeepClone();
    }

    public JsonObject Patch(string name, JsonArray operations, bool dryRun = false)
    {
        m_ws.RequireProject();
        DynamicEbxDocument doc = m_ws.LoadEbxDocument(name);
        List<string> applied = new();
        List<string> createdIds = new();

        for (int i = 0; i < operations.Count; i++)
        {
            JsonObject opObj = operations[i]?.AsObject() ?? throw new InvalidDataException($"Operation {i} must be an object.");
            string op = (opObj["op"]?.GetValue<string>() ?? throw new InvalidDataException($"Operation {i} missing 'op'.")).ToLowerInvariant();

            switch (op)
            {
                case "set":
                case "set_cstring":
                case "set_enum":
                {
                    DynamicEbxInstance inst = ResolveInstance(doc, opObj);
                    string path = opObj["path"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'path'.");
                    JsonNode? val = opObj["value"]?.DeepClone();
                    SetAtPath(inst.Fields, path, val);
                    applied.Add($"{op} {inst.Id}.{path}");
                    break;
                }
                case "set_hash":
                {
                    DynamicEbxInstance inst = ResolveInstance(doc, opObj);
                    string path = opObj["path"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'path'.");
                    string text = opObj["text"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'text'.");
                    string algo = (opObj["algorithm"]?.GetValue<string>() ?? "djb2").ToLowerInvariant();
                    int hash = algo switch
                    {
                        "djb2_lower" => Utils.HashString(text, true),
                        "djb2a" => Utils.HashStringA(text, false),
                        "loc" or "stringid" => unchecked((int)LocalizedStringCodec.HashStringId(text)),
                        _ => Utils.HashString(text, false)
                    };
                    m_ws.Hashes.RegisterFieldName(text);
                    SetAtPath(inst.Fields, path, JsonValue.Create(hash));
                    applied.Add($"set_hash {inst.Id}.{path} = 0x{hash:X8} ('{text}')");
                    break;
                }
                case "set_pointer":
                {
                    DynamicEbxInstance inst = ResolveInstance(doc, opObj);
                    string path = opObj["path"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'path'.");
                    JsonNode? ptr = BuildPointerFromArgs(doc, opObj);
                    SetAtPath(inst.Fields, path, ptr);
                    applied.Add($"set_pointer {inst.Id}.{path}");
                    break;
                }
                case "set_resource_ref":
                {
                    DynamicEbxInstance inst = ResolveInstance(doc, opObj);
                    string path = opObj["path"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'path'.");
                    string ridHex;
                    if (opObj["res"] is JsonNode rn)
                    {
                        (_, _, ulong rid, _, _) = m_ws.LoadRes(rn.GetValue<string>());
                        ridHex = rid.ToString("X16");
                    }
                    else
                    {
                        string raw = opObj["rid"]?.GetValue<string>() ?? "0";
                        ridHex = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..].PadLeft(16, '0').ToUpperInvariant() : raw.PadLeft(16, '0').ToUpperInvariant();
                    }
                    SetAtPath(inst.Fields, path, JsonValue.Create(ridHex));
                    applied.Add($"set_resource_ref {inst.Id}.{path} = {ridHex}");
                    break;
                }
                case "add_item":
                case "insert_item":
                {
                    DynamicEbxInstance inst = ResolveInstance(doc, opObj);
                    string path = opObj["path"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'path'.");
                    JsonArray arr = EnsureArrayAtPath(inst.Fields, path);
                    JsonNode? item = opObj.ContainsKey("pointer") && opObj["pointer"] is JsonObject po
                        ? BuildPointerFromArgs(doc, po)
                        : opObj["value"]?.DeepClone();
                    if (op == "insert_item" && opObj["index"] is JsonNode idxN)
                    {
                        int at = Math.Clamp(idxN.GetValue<int>(), 0, arr.Count);
                        arr.Insert(at, item);
                    }
                    else
                    {
                        arr.Add(item);
                    }
                    applied.Add($"{op} {inst.Id}.{path} (len={arr.Count})");
                    break;
                }
                case "remove_item":
                {
                    DynamicEbxInstance inst = ResolveInstance(doc, opObj);
                    string path = opObj["path"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'path'.");
                    int at = opObj["index"]?.GetValue<int>() ?? throw new InvalidDataException($"Op {i} missing 'index'.");
                    JsonArray arr = Navigate(inst.Fields, path)?.AsArray() ?? throw new InvalidDataException($"Array not found at '{path}'.");
                    if (at < 0 || at >= arr.Count) throw new ArgumentOutOfRangeException(nameof(at), $"Index {at} out of range 0..{arr.Count - 1}.");
                    arr.RemoveAt(at);
                    applied.Add($"remove_item {inst.Id}.{path}[{at}]");
                    break;
                }
                case "move_item":
                {
                    DynamicEbxInstance inst = ResolveInstance(doc, opObj);
                    string path = opObj["path"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'path'.");
                    int from = opObj["from"]?.GetValue<int>() ?? throw new InvalidDataException($"Op {i} missing 'from'.");
                    int to = opObj["to"]?.GetValue<int>() ?? throw new InvalidDataException($"Op {i} missing 'to'.");
                    JsonArray arr = Navigate(inst.Fields, path)?.AsArray() ?? throw new InvalidDataException($"Array not found at '{path}'.");
                    JsonNode? moving = arr[from]?.DeepClone();
                    arr.RemoveAt(from);
                    arr.Insert(Math.Clamp(to, 0, arr.Count), moving);
                    applied.Add($"move_item {inst.Id}.{path} {from}->{to}");
                    break;
                }
                case "clear_array":
                {
                    DynamicEbxInstance inst = ResolveInstance(doc, opObj);
                    string path = opObj["path"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'path'.");
                    EnsureArrayAtPath(inst.Fields, path).Clear();
                    applied.Add($"clear_array {inst.Id}.{path}");
                    break;
                }
                case "add_instance":
                {
                    string typeName = opObj["type"]?.GetValue<string>() ?? throw new InvalidDataException($"Op {i} missing 'type'.");
                    bool exported = opObj["exported"]?.GetValue<bool>() ?? false;
                    Guid expGuid = exported
                        ? (Guid.TryParse(opObj["id"]?.GetValue<string>(), out Guid g) ? g : Guid.NewGuid())
                        : Guid.Empty;
                    DynamicEbxInstance created = CreateInstanceFromSchema(doc, typeName, exported, expGuid, opObj["fields"] as JsonObject);
                    doc.Instances.Add(created);
                    createdIds.Add(created.Id);
                    if (opObj["attachTo"] is JsonObject att)
                    {
                        DynamicEbxInstance parent = ResolveInstance(doc, att);
                        string attPath = att["path"]?.GetValue<string>() ?? throw new InvalidDataException("attachTo missing 'path'.");
                        bool append = att["append"]?.GetValue<bool>() ?? true;
                        JsonObject ptr = DynamicEbxDocument.MakeInternalPointer(created.Id);
                        if (append) EnsureArrayAtPath(parent.Fields, attPath).Add(ptr);
                        else SetAtPath(parent.Fields, attPath, ptr);
                    }
                    applied.Add($"add_instance {typeName} id={created.Id}");
                    break;
                }
                case "clone_instance":
                {
                    string? srcAsset = opObj["sourceAsset"]?.GetValue<string>();
                    DynamicEbxDocument srcDoc = string.IsNullOrEmpty(srcAsset) ? doc : m_ws.LoadEbxDocument(srcAsset);
                    DynamicEbxInstance src = ResolveInstance(srcDoc, opObj);
                    if (!ReferenceEquals(srcDoc, doc))
                    {
                        // Copy schema types closure from source doc.
                        Dictionary<string, EbxSchemaType> existing = doc.LocalTypes.ToDictionary(t => t.Name, t => t);
                        foreach (EbxSchemaType st in srcDoc.LocalTypes)
                        {
                            if (!existing.ContainsKey(st.Name))
                            {
                                doc.LocalTypes.Add(st.Clone());
                                existing[st.Name] = st;
                            }
                        }
                    }
                    bool exported = opObj["exported"]?.GetValue<bool>() ?? src.IsExported;
                    Guid newGuid = exported ? Guid.NewGuid() : Guid.Empty;
                    string newId = exported ? newGuid.ToString("D") : doc.NextInternalId();
                    JsonObject clonedFields = src.Fields.DeepClone().AsObject();
                    if (opObj["fields"] is JsonObject overrides)
                    {
                        foreach (KeyValuePair<string, JsonNode?> kv in overrides)
                        {
                            clonedFields[kv.Key] = kv.Value?.DeepClone();
                        }
                    }
                    DynamicEbxInstance clone = new()
                    {
                        Id = newId,
                        ExportedGuid = newGuid,
                        IsExported = exported,
                        TypeName = src.TypeName,
                        Fields = clonedFields
                    };
                    doc.Instances.Add(clone);
                    createdIds.Add(clone.Id);
                    applied.Add($"clone_instance {src.TypeName} {src.Id} -> {clone.Id}");
                    break;
                }
                case "remove_instance":
                {
                    DynamicEbxInstance target = ResolveInstance(doc, opObj);
                    if (target.IsExported && target.ExportedGuid == doc.PrimaryInstanceGuid)
                    {
                        throw new InvalidOperationException("Cannot remove the primary instance of an EBX partition.");
                    }
                    bool nullRefs = opObj["nullReferences"]?.GetValue<bool>() ?? true;
                    doc.Instances.Remove(target);
                    int nulled = 0;
                    if (nullRefs)
                    {
                        foreach (DynamicEbxInstance other in doc.Instances)
                        {
                            nulled += NullInternalReferences(other.Fields, target.Id);
                        }
                    }
                    applied.Add($"remove_instance {target.Id} (nulledRefs={nulled})");
                    break;
                }
                default:
                    throw new InvalidDataException($"Unknown patch op '{op}'.");
            }
        }

        // Keep NetworkRegistryAsset.Objects sorted by big-endian InstanceGuid to match Frostbite vanilla invariants.
        if (EnsureNetworkRegistrySorted(doc))
        {
            applied.Add("auto_sorted_network_registry_objects");
        }

        // Verify binary serialization succeeds BEFORE saving!
        byte[] compiled = doc.ToBytes(m_ws.Schema);
        if (!dryRun)
        {
            m_ws.SaveEbxDocument(name, doc);
        }

        return new JsonObject
        {
            ["name"] = name.ToLowerInvariant(),
            ["dryRun"] = dryRun,
            ["applied"] = new JsonArray(applied.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["createdInstanceIds"] = new JsonArray(createdIds.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["compiledSize"] = compiled.Length,
            ["instanceCount"] = doc.Instances.Count
        };
    }

    public JsonObject Create(string newName, string rootTypeName, IEnumerable<string>? bundles = null,
        Guid? partitionGuid = null, Guid? primaryInstanceGuid = null, JsonObject? initialFields = null)
    {
        m_ws.RequireProject();
        string lower = newName.Trim().ToLowerInvariant();
        if (m_ws.IsGameLoaded && AssetManager.GetEbxAssetEntry(lower) is not null)
        {
            throw new InvalidOperationException($"Vanilla EBX already exists at '{lower}'. Use ebx_patch or choose a new path.");
        }
        if (m_ws.Project!.FindEbx(lower) is not null)
        {
            throw new InvalidOperationException($"Project EBX already exists at '{lower}'.");
        }

        EbxSchemaType? rootType = m_ws.Schema.GetType(rootTypeName);
        if (rootType is null)
        {
            // Try loading schema automatically from a sample vanilla asset of this type!
            if (m_ws.IsGameLoaded)
            {
                EbxAssetEntry? sample = AssetManager.EnumerateEbxAssetEntries()
                    .FirstOrDefault(e => e.Type.Equals(rootTypeName, StringComparison.OrdinalIgnoreCase));
                if (sample is not null)
                {
                    DynamicEbxDocument sdoc = m_ws.LoadEbxDocument(sample.Name, true);
                    foreach (EbxSchemaType t in sdoc.LocalTypes) m_ws.Schema.MergeType(t);
                    rootType = m_ws.Schema.GetType(rootTypeName);
                }
            }
        }
        if (rootType is null)
        {
            throw new InvalidOperationException($"Unknown EBX type '{rootTypeName}'. Run generate_schema first to index all game types.");
        }

        Guid pGuid = partitionGuid ?? DeterministicGuid($"partition:{lower}");
        Guid iGuid = primaryInstanceGuid ?? DeterministicGuid($"primary:{lower}");

        DynamicEbxDocument doc = new()
        {
            Version = ProfilesLibrary.EbxVersion >= 4 ? EbxVersion.Version4 : EbxVersion.Version2,
            PartitionGuid = pGuid,
            PrimaryInstanceGuid = iGuid
        };
        DynamicEbxInstance root = CreateInstanceFromSchema(doc, rootType.Name, true, iGuid, initialFields);
        if (root.Fields.ContainsKey("Name") && (initialFields is null || !initialFields.ContainsKey("Name")))
        {
            root.Fields["Name"] = JsonValue.Create(newName.Trim());
        }
        doc.Instances.Add(root);

        // Verify serialization before saving.
        byte[] bytes = doc.ToBytes(m_ws.Schema);
        ProjectEbxEntry entry = m_ws.SaveEbxDocument(lower, doc, isAdded: true);
        if (bundles is not null)
        {
            foreach (string b in bundles)
            {
                if (!entry.AddedBundles.Contains(b, StringComparer.OrdinalIgnoreCase))
                {
                    entry.AddedBundles.Add(b);
                }
            }
            m_ws.SaveProject();
        }

        return new JsonObject
        {
            ["name"] = lower,
            ["type"] = rootType.Name,
            ["partitionGuid"] = pGuid.ToString("D"),
            ["primaryInstanceGuid"] = iGuid.ToString("D"),
            ["compiledSize"] = bytes.Length,
            ["bundles"] = new JsonArray(entry.AddedBundles.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray())
        };
    }

    public JsonObject Duplicate(string sourceName, string newName, bool duplicateLinkedRes = true,
        bool copyBundles = true, IEnumerable<string>? targetBundles = null, bool recursive = false,
        string? recursivePathPrefix = null, int maxRecursiveAssets = 25)
    {
        AiProject proj = m_ws.RequireProject();
        m_ws.PushUndoCheckpoint();

        string srcLower = sourceName.Trim().ToLowerInvariant();
        string dstLower = newName.Trim().ToLowerInvariant();

        List<(string Src, string Dst)> pairs = new() { (srcLower, dstLower) };
        if (recursive && !string.IsNullOrEmpty(recursivePathPrefix))
        {
            string srcPrefix = recursivePathPrefix.Trim().ToLowerInvariant();
            string srcDir = srcLower.Contains('/') ? srcLower[..srcLower.LastIndexOf('/')] : string.Empty;
            string dstDir = dstLower.Contains('/') ? dstLower[..dstLower.LastIndexOf('/')] : string.Empty;
            Queue<string> q = new();
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase) { srcLower };
            q.Enqueue(srcLower);
            while (q.Count > 0 && pairs.Count < maxRecursiveAssets)
            {
                string cur = q.Dequeue();
                DynamicEbxDocument curDoc = m_ws.LoadEbxDocument(cur);
                foreach (Guid depGuid in curDoc.GetExternalDependencies())
                {
                    string? depName = m_ws.ResolveEbxNameByGuid(depGuid);
                    if (depName is null || !seen.Add(depName)) continue;
                    if (!depName.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string mapped = depName.StartsWith(srcDir + "/", StringComparison.OrdinalIgnoreCase)
                        ? dstDir + depName[srcDir.Length..]
                        : $"{dstDir}/deps/{depName.Split('/')[^1]}";
                    pairs.Add((depName, mapped.ToLowerInvariant()));
                    q.Enqueue(depName);
                    if (pairs.Count >= maxRecursiveAssets) break;
                }
            }
        }

        // Map old (PartitionGuid, InstanceGuid) -> new (PartitionGuid, InstanceGuid, NewName)
        Dictionary<Guid, Guid> partGuidMap = new();
        Dictionary<(Guid, Guid), (Guid, Guid, string)> extRefMap = new();
        List<DynamicEbxDocument> clonedDocs = new();

        foreach ((string src, string dst) in pairs)
        {
            DynamicEbxDocument doc = m_ws.LoadEbxDocument(src).DeepClone();
            Guid oldPart = doc.PartitionGuid;
            Guid newPart = DeterministicGuid($"partition:{dst}");
            partGuidMap[oldPart] = newPart;

            foreach (DynamicEbxInstance inst in doc.Instances)
            {
                if (inst.IsExported)
                {
                    Guid oldInst = inst.ExportedGuid;
                    Guid newInst = DeterministicGuid($"inst:{dst}:{oldInst:D}");
                    extRefMap[(oldPart, oldInst)] = (newPart, newInst, dst);
                    if (oldInst == doc.PrimaryInstanceGuid)
                    {
                        doc.PrimaryInstanceGuid = newInst;
                    }
                    inst.ExportedGuid = newInst;
                    inst.Id = newInst.ToString("D");
                }
            }
            doc.PartitionGuid = newPart;
            if (doc.Instances.Count > 0 && doc.Instances[0].Fields.ContainsKey("Name"))
            {
                doc.Instances[0].Fields["Name"] = JsonValue.Create(dst);
            }
            clonedDocs.Add(doc);
        }

        JsonArray createdEbx = new();
        JsonArray createdRes = new();
        JsonArray createdChunks = new();

        for (int i = 0; i < pairs.Count; i++)
        {
            (string src, string dst) = pairs[i];
            DynamicEbxDocument doc = clonedDocs[i];

            // Remap internal-to-duplicated-set external pointers and also internal pointers that used old exported GUIDs.
            Dictionary<string, string> localIdRemap = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<(Guid, Guid), (Guid, Guid, string)> kv in extRefMap)
            {
                if (kv.Value.Item1 == doc.PartitionGuid)
                {
                    localIdRemap[kv.Key.Item2.ToString("D")] = kv.Value.Item2.ToString("D");
                }
            }
            foreach (DynamicEbxInstance inst in doc.Instances)
            {
                RemapPointers(inst.Fields, localIdRemap, extRefMap);
            }

            List<string> bundles = DetermineBundles(src, copyBundles, targetBundles);

            if (duplicateLinkedRes)
            {
                ResAssetEntry? linkedRes = AssetManager.IsInitialized ? AssetManager.GetResAssetEntry(src) : null;
                if (linkedRes is not null)
                {
                    (byte[] resData, uint resType, ulong oldRid, byte[] resMeta, _) = m_ws.LoadRes(src);
                    ulong newRid = Utils.GenerateResourceId();
                    byte[] updatedRes = (byte[])resData.Clone();

                    // Duplicate linked Texture chunk (or any referenced chunk in MeshSet/AtlasTexture).
                    if ((ResourceType)resType == ResourceType.Texture && updatedRes.Length >= FrostbiteTextureHeader.ResSize2014)
                    {
                        FrostbiteTextureHeader th = TextureCodec.ParseHeader(updatedRes);
                        th.AssetNameHash = (uint)Utils.HashString(dst, true);
                        if (th.ChunkId != Guid.Empty && m_ws.ChunkExists(th.ChunkId))
                        {
                            Guid newCid = DeterministicGuid($"chunk:{dst}");
                            byte[] cBytes = m_ws.LoadChunk(th.ChunkId);
                            ChunkAssetEntry? origChunk = AssetManager.GetChunkAssetEntry(th.ChunkId);
                            ProjectChunkEntry pce = m_ws.SaveChunk(newCid, cBytes,
                                h32: Utils.HashString(dst, true),
                                firstMip: th.FirstMip,
                                logicalOffset: origChunk?.LogicalOffset ?? 0,
                                logicalSize: origChunk?.LogicalSize ?? (uint)cBytes.Length,
                                isAdded: true, checkpoint: false);
                            pce.AddedBundles.AddRange(bundles);
                            if (origChunk is not null && origChunk.SuperBundleInstallChunks.Count > 0)
                            {
                                foreach (int sbId in origChunk.SuperBundleInstallChunks)
                                {
                                    if (FileSystemManager.TryGetSuperBundleInstallChunk(sbId, out var sbIc))
                                    {
                                        pce.AddedSuperBundles.Add(sbIc.Name);
                                    }
                                }
                            }
                            else
                            {
                                string? defSb = m_ws.FindDefaultChunksSuperBundle();
                                if (defSb is not null) pce.AddedSuperBundles.Add(defSb);
                            }
                            th.ChunkId = newCid;
                            createdChunks.Add(newCid.ToString("D"));
                        }
                        updatedRes = TextureCodec.SerializeHeader(th);
                    }
                    else if ((ResourceType)resType == ResourceType.MeshSet || (ResourceType)resType == ResourceType.AtlasTexture)
                    {
                        List<Guid> refChunks = MeshSetCodec.FindReferencedChunkIds(updatedRes, m_ws.ChunkExists);
                        foreach (Guid oldCid in refChunks)
                        {
                            Guid newCid = DeterministicGuid($"chunk:{dst}:{oldCid:D}");
                            byte[] cBytes = m_ws.LoadChunk(oldCid);
                            ChunkAssetEntry? origChunk = AssetManager.GetChunkAssetEntry(oldCid);
                            ProjectChunkEntry pce = m_ws.SaveChunk(newCid, cBytes,
                                logicalOffset: origChunk?.LogicalOffset ?? 0,
                                logicalSize: origChunk?.LogicalSize ?? (uint)cBytes.Length,
                                isAdded: true, checkpoint: false);
                            pce.AddedBundles.AddRange(bundles);
                            if (origChunk is not null)
                            {
                                foreach (int sbId in origChunk.SuperBundleInstallChunks)
                                {
                                    if (FileSystemManager.TryGetSuperBundleInstallChunk(sbId, out var sbIc))
                                    {
                                        pce.AddedSuperBundles.Add(sbIc.Name);
                                    }
                                }
                            }
                            MeshSetCodec.ReplaceGuid(updatedRes, oldCid, newCid);
                            createdChunks.Add(newCid.ToString("D"));
                        }
                    }

                    ProjectResEntry pre = m_ws.SaveRes(dst, updatedRes, resType, newRid, resMeta, isAdded: true, checkpoint: false);
                    pre.AddedBundles.AddRange(bundles);
                    ReplaceResourceRef(doc, oldRid.ToString("X16"), newRid.ToString("X16"));
                    createdRes.Add(new JsonObject { ["name"] = dst, ["resRid"] = newRid.ToString("X16"), ["resType"] = pre.ResTypeName });
                }
            }

            // Ensure binary compiles cleanly.
            _ = doc.ToBytes(m_ws.Schema);
            ProjectEbxEntry pe = m_ws.SaveEbxDocument(dst, doc, isAdded: true, checkpoint: false);
            pe.AddedBundles.AddRange(bundles);
            createdEbx.Add(new JsonObject
            {
                ["source"] = src,
                ["name"] = dst,
                ["partitionGuid"] = doc.PartitionGuid.ToString("D"),
                ["primaryInstanceGuid"] = doc.PrimaryInstanceGuid.ToString("D"),
                ["bundles"] = new JsonArray(bundles.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray())
            });
        }

        proj.Save();
        m_ws.NotifyChanged($"ebx_duplicated:{dstLower}");
        return new JsonObject
        {
            ["ebx"] = createdEbx,
            ["res"] = createdRes,
            ["chunks"] = createdChunks
        };
    }

    public JsonObject ListConnections(string name, string? instanceId = null)
    {
        DynamicEbxDocument doc = m_ws.LoadEbxDocument(name);
        DynamicEbxInstance inst = string.IsNullOrEmpty(instanceId)
            ? doc.Instances.FirstOrDefault(i => i.Fields.ContainsKey("PropertyConnections") || i.Fields.ContainsKey("EventConnections") || i.Fields.ContainsKey("LinkConnections"))
              ?? doc.Instances[0]
            : doc.Instances.First(i => i.Id.Equals(instanceId, StringComparison.OrdinalIgnoreCase));

        Dictionary<string, string> idToType = doc.Instances.ToDictionary(i => i.Id, i => i.TypeName, StringComparer.OrdinalIgnoreCase);

        JsonArray Format(string field, string srcField, string dstField)
        {
            JsonArray outArr = new();
            if (inst.Fields[field] is not JsonArray arr) return outArr;
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject c) continue;
                string? sId = c["Source"]?["id"]?.GetValue<string>();
                string? tId = c["Target"]?["id"]?.GetValue<string>();
                int? sHash = ReadOptionalHash(c[srcField]);
                int? tHash = ReadOptionalHash(c[dstField]);
                JsonObject row = new()
                {
                    ["index"] = i,
                    ["source"] = sId is not null ? $"{sId} ({idToType.GetValueOrDefault(sId, "?")})" : c["Source"]?.ToJsonString(),
                    ["sourceField"] = sHash.HasValue ? (m_ws.Hashes.ResolveFieldHash(sHash.Value) ?? $"0x{sHash.Value:X8}") : c[srcField]?.ToJsonString(),
                    ["target"] = tId is not null ? $"{tId} ({idToType.GetValueOrDefault(tId, "?")})" : c["Target"]?.ToJsonString(),
                    ["targetField"] = tHash.HasValue ? (m_ws.Hashes.ResolveFieldHash(tHash.Value) ?? $"0x{tHash.Value:X8}") : c[dstField]?.ToJsonString(),
                    ["raw"] = c.DeepClone()
                };
                outArr.Add(row);
            }
            return outArr;
        }

        return new JsonObject
        {
            ["name"] = name.ToLowerInvariant(),
            ["instanceId"] = inst.Id,
            ["instanceType"] = inst.TypeName,
            ["propertyConnections"] = Format("PropertyConnections", "SourceFieldId", "TargetFieldId"),
            ["eventConnections"] = Format("EventConnections", "SourceEvent", "TargetEvent"),
            ["linkConnections"] = Format("LinkConnections", "SourceFieldId", "TargetFieldId")
        };
    }

    public JsonObject AddConnection(string name, string kind, string sourceInstanceId, string targetInstanceId,
        string sourceFieldOrHash, string targetFieldOrHash, string? busInstanceId = null, uint flags = 0, string targetType = "EventConnectionTargetType_ClientAndServer")
    {
        m_ws.RequireProject();
        DynamicEbxDocument doc = m_ws.LoadEbxDocument(name);
        DynamicEbxInstance bus = string.IsNullOrEmpty(busInstanceId)
            ? doc.Instances.First(i => i.Fields.ContainsKey("PropertyConnections") || i.Fields.ContainsKey("EventConnections") || i.Fields.ContainsKey("LinkConnections"))
            : doc.Instances.First(i => i.Id.Equals(busInstanceId, StringComparison.OrdinalIgnoreCase));

        int sHash = ParseFieldHash(sourceFieldOrHash);
        int tHash = ParseFieldHash(targetFieldOrHash);
        string arrayField = kind.ToLowerInvariant() switch
        {
            "property" or "prop" => "PropertyConnections",
            "event" or "evt" => "EventConnections",
            "link" => "LinkConnections",
            _ => throw new InvalidDataException($"Unknown connection kind '{kind}'. Expected property, event, or link.")
        };

        JsonArray arr = EnsureArrayAtPath(bus.Fields, arrayField);
        JsonObject conn = new()
        {
            ["Source"] = DynamicEbxDocument.MakeInternalPointer(sourceInstanceId),
            ["Target"] = DynamicEbxDocument.MakeInternalPointer(targetInstanceId)
        };
        if (arrayField == "EventConnections")
        {
            conn["SourceEvent"] = new JsonObject { ["Id"] = sHash };
            conn["TargetEvent"] = new JsonObject { ["Id"] = tHash };
            conn["TargetType"] = targetType;
        }
        else
        {
            conn["SourceFieldId"] = sHash;
            conn["TargetFieldId"] = tHash;
            if (arrayField == "PropertyConnections")
            {
                conn["Flags"] = flags == 0 ? 1u : flags;
            }
        }
        arr.Add(conn);

        _ = doc.ToBytes(m_ws.Schema);
        m_ws.SaveEbxDocument(name, doc);
        return new JsonObject
        {
            ["name"] = name.ToLowerInvariant(),
            ["kind"] = kind,
            ["index"] = arr.Count - 1,
            ["sourceFieldId"] = $"0x{sHash:X8}",
            ["targetFieldId"] = $"0x{tHash:X8}"
        };
    }

    public JsonObject RemoveConnection(string name, string kind, int index, string? busInstanceId = null)
    {
        m_ws.RequireProject();
        DynamicEbxDocument doc = m_ws.LoadEbxDocument(name);
        DynamicEbxInstance bus = string.IsNullOrEmpty(busInstanceId)
            ? doc.Instances.First(i => i.Fields.ContainsKey("PropertyConnections") || i.Fields.ContainsKey("EventConnections") || i.Fields.ContainsKey("LinkConnections"))
            : doc.Instances.First(i => i.Id.Equals(busInstanceId, StringComparison.OrdinalIgnoreCase));
        string arrayField = kind.ToLowerInvariant() switch
        {
            "property" or "prop" => "PropertyConnections",
            "event" or "evt" => "EventConnections",
            "link" => "LinkConnections",
            _ => throw new InvalidDataException($"Unknown connection kind '{kind}'.")
        };
        JsonArray arr = bus.Fields[arrayField]?.AsArray() ?? throw new InvalidDataException($"Missing {arrayField}.");
        arr.RemoveAt(index);
        _ = doc.ToBytes(m_ws.Schema);
        m_ws.SaveEbxDocument(name, doc);
        return new JsonObject { ["removed"] = true, ["kind"] = kind, ["index"] = index, ["remaining"] = arr.Count };
    }

    public JsonObject Diff(string name)
    {
        string lower = name.Trim().ToLowerInvariant();
        ProjectEbxEntry? pe = m_ws.Project?.FindEbx(lower);
        if (pe is null || !pe.IsModified)
        {
            return new JsonObject { ["name"] = lower, ["status"] = "unmodified", ["changes"] = new JsonArray() };
        }
        if (pe.IsAdded)
        {
            DynamicEbxDocument added = m_ws.LoadEbxDocument(lower);
            return new JsonObject { ["name"] = lower, ["status"] = "added", ["instanceCount"] = added.Instances.Count, ["changes"] = new JsonArray() };
        }

        DynamicEbxDocument orig = m_ws.LoadEbxDocument(lower, fromVanillaOnly: true);
        DynamicEbxDocument mod = m_ws.LoadEbxDocument(lower, fromVanillaOnly: false);

        Dictionary<string, DynamicEbxInstance> origMap = orig.Instances.ToDictionary(i => i.Id, i => i, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, DynamicEbxInstance> modMap = mod.Instances.ToDictionary(i => i.Id, i => i, StringComparer.OrdinalIgnoreCase);

        JsonArray changes = new();
        foreach (DynamicEbxInstance oi in orig.Instances)
        {
            if (!modMap.TryGetValue(oi.Id, out DynamicEbxInstance? mi))
            {
                changes.Add(new JsonObject { ["op"] = "instance_removed", ["id"] = oi.Id, ["type"] = oi.TypeName });
                continue;
            }
            DiffNodes($"{oi.Id} ({oi.TypeName})", oi.Fields, mi.Fields, changes, 250);
        }
        foreach (DynamicEbxInstance mi in mod.Instances)
        {
            if (!origMap.ContainsKey(mi.Id))
            {
                changes.Add(new JsonObject { ["op"] = "instance_added", ["id"] = mi.Id, ["type"] = mi.TypeName });
            }
        }
        return new JsonObject
        {
            ["name"] = lower,
            ["status"] = changes.Count == 0 ? "identical" : "modified",
            ["changeCount"] = changes.Count,
            ["changes"] = changes
        };
    }

    public JsonObject Validate(string name, bool checkRoundTrip = true)
    {
        string lower = name.Trim().ToLowerInvariant();
        JsonArray errors = new();
        JsonArray warnings = new();
        try
        {
            DynamicEbxDocument doc = m_ws.LoadEbxDocument(lower);
            if (doc.PartitionGuid == Guid.Empty) errors.Add("PartitionGuid is empty.");
            if (doc.Instances.Count == 0) errors.Add("EBX has zero instances.");

            HashSet<string> ids = doc.Instances.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ids.Count != doc.Instances.Count) errors.Add("Duplicate instance IDs detected.");

            foreach (DynamicEbxInstance inst in doc.Instances)
            {
                CheckPointers(inst.Fields, ids, errors, warnings);
            }

            if (doc.Instances.Count > 0 && string.Equals(doc.Instances[0].TypeName, "NetworkRegistryAsset", StringComparison.Ordinal))
            {
                ValidateNetworkRegistry(doc.Instances[0], errors, warnings);
            }

            if (m_ws.Project?.FindEbx(lower) is ProjectEbxEntry pe && pe.IsAdded)
            {
                if (pe.AddedBundles.Count == 0 && pe.AddedBundleIds.Count == 0)
                {
                    warnings.Add("Added EBX is not assigned to any bundle; the game will not load it unless added to a bundle.");
                }
                if (m_ws.IsGameLoaded && AssetManager.GetEbxAssetEntry(doc.PartitionGuid) is EbxAssetEntry clash &&
                    !clash.Name.Equals(lower, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"PartitionGuid {doc.PartitionGuid} collides with vanilla asset '{clash.Name}'.");
                }
            }

            if (checkRoundTrip)
            {
                byte[] bin = doc.ToBytes(m_ws.Schema);
                _ = DynamicEbxDocument.FromBytes(bin);
            }
        }
        catch (Exception ex)
        {
            errors.Add($"Exception: {ex.Message}");
        }

        return new JsonObject
        {
            ["name"] = lower,
            ["valid"] = errors.Count == 0,
            ["errors"] = errors,
            ["warnings"] = warnings
        };
    }

    private void CheckPointers(JsonNode? node, HashSet<string> localIds, JsonArray errors, JsonArray warnings)
    {
        if (node is JsonObject obj)
        {
            if (DynamicEbxDocument.TryReadPointer(obj, out var kind, out Guid pg, out Guid ig, out string iid))
            {
                if (kind == DynamicEbxDocument.PointerKind.Internal && !localIds.Contains(iid))
                {
                    errors.Add($"Dangling internal pointer: {iid}");
                }
                else if (kind == DynamicEbxDocument.PointerKind.External)
                {
                    if (pg == Guid.Empty || ig == Guid.Empty)
                    {
                        errors.Add($"External pointer has empty GUID: {pg:D}\\{ig:D}");
                    }
                    else if (m_ws.IsGameLoaded && m_ws.ResolveEbxNameByGuid(pg) is null)
                    {
                        warnings.Add($"Unresolved external partition reference: {pg:D}\\{ig:D}");
                    }
                }
                return;
            }
            foreach (KeyValuePair<string, JsonNode?> kv in obj)
            {
                CheckPointers(kv.Value, localIds, errors, warnings);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr) CheckPointers(item, localIds, errors, warnings);
        }
    }

    private static void ValidateNetworkRegistry(DynamicEbxInstance root, JsonArray errors, JsonArray warnings)
    {
        if (root.Fields["Objects"] is not JsonArray arr) return;
        HashSet<(Guid, Guid)> seen = new();
        Guid prevIg = Guid.Empty;
        bool hasPrev = false;
        int outOfOrder = 0;
        int duplicates = 0;
        int nullOrInvalid = 0;
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject jo ||
                !DynamicEbxDocument.TryReadPointer(jo, out var kind, out Guid pg, out Guid ig, out _) ||
                kind != DynamicEbxDocument.PointerKind.External || pg == Guid.Empty || ig == Guid.Empty)
            {
                nullOrInvalid++;
                continue;
            }
            if (!seen.Add((pg, ig)))
            {
                duplicates++;
            }
            if (hasPrev && prevIg.CompareToBigEndian(ig) > 0)
            {
                outOfOrder++;
            }
            prevIg = ig;
            hasPrev = true;
        }
        if (nullOrInvalid > 0) warnings.Add($"NetworkRegistryAsset.Objects contains {nullOrInvalid} null or non-external entry/entries.");
        if (duplicates > 0) errors.Add($"NetworkRegistryAsset.Objects contains {duplicates} duplicate (PartitionGuid, InstanceGuid) entry/entries.");
        if (outOfOrder > 0) errors.Add($"NetworkRegistryAsset.Objects is not sorted by big-endian InstanceGuid ({outOfOrder} out-of-order pair(s)). Patch with ebx_patch (or sort by Guid.CompareToBigEndian) to match vanilla.");
    }

    public static bool EnsureNetworkRegistrySorted(DynamicEbxDocument doc)
    {
        if (doc.Instances.Count == 0 ||
            !string.Equals(doc.Instances[0].TypeName, "NetworkRegistryAsset", StringComparison.Ordinal) ||
            doc.Instances[0].Fields["Objects"] is not JsonArray arr ||
            arr.Count <= 1)
        {
            return false;
        }

        List<(JsonNode? Node, bool IsExt, Guid Ig, Guid Pg)> items = new(arr.Count);
        bool needsSort = false;
        bool hasPrev = false;
        (bool IsExt, Guid Ig, Guid Pg) prev = default;

        for (int i = 0; i < arr.Count; i++)
        {
            JsonNode? node = arr[i];
            Guid pg = Guid.Empty;
            Guid ig = Guid.Empty;
            bool isExt = node is JsonObject jo &&
                         DynamicEbxDocument.TryReadPointer(jo, out var kind, out pg, out ig, out _) &&
                         kind == DynamicEbxDocument.PointerKind.External;
            if (!isExt)
            {
                pg = Guid.Empty;
                ig = Guid.Empty;
            }
            if (hasPrev)
            {
                int cmp = CompareNrKey(prev.IsExt, prev.Ig, prev.Pg, isExt, ig, pg);
                if (cmp > 0) needsSort = true;
            }
            prev = (isExt, ig, pg);
            hasPrev = true;
            items.Add((node, isExt, ig, pg));
        }

        if (!needsSort) return false;

        items.Sort((a, b) => CompareNrKey(a.IsExt, a.Ig, a.Pg, b.IsExt, b.Ig, b.Pg));
        JsonArray sorted = new();
        foreach (var item in items) sorted.Add(item.Node?.DeepClone());
        doc.Instances[0].Fields["Objects"] = sorted;
        return true;
    }

    private static int CompareNrKey(bool aExt, Guid aIg, Guid aPg, bool bExt, Guid bIg, Guid bPg)
    {
        if (aExt != bExt) return aExt ? -1 : 1;
        int c = aIg.CompareToBigEndian(bIg);
        return c != 0 ? c : aPg.CompareToBigEndian(bPg);
    }

    private static void DiffNodes(string path, JsonNode? a, JsonNode? b, JsonArray changes, int limit)
    {
        if (changes.Count >= limit) return;
        if (a is null && b is null) return;
        if (a is null || b is null || a.GetValueKind() != b.GetValueKind())
        {
            changes.Add(new JsonObject { ["path"] = path, ["before"] = a?.DeepClone(), ["after"] = b?.DeepClone() });
            return;
        }
        if (a is JsonObject ao && b is JsonObject bo)
        {
            HashSet<string> keys = ao.Select(k => k.Key).Concat(bo.Select(k => k.Key)).ToHashSet(StringComparer.Ordinal);
            foreach (string k in keys)
            {
                if (k == "asset" && ao.ContainsKey("$ref") && bo.ContainsKey("$ref")) continue;
                DiffNodes($"{path}.{k}", ao[k], bo[k], changes, limit);
            }
            return;
        }
        if (a is JsonArray aa && b is JsonArray ba)
        {
            if (aa.Count != ba.Count)
            {
                changes.Add(new JsonObject { ["path"] = path, ["beforeCount"] = aa.Count, ["afterCount"] = ba.Count });
            }
            int min = Math.Min(aa.Count, ba.Count);
            for (int i = 0; i < min; i++) DiffNodes($"{path}[{i}]", aa[i], ba[i], changes, limit);
            return;
        }
        if (a.ToJsonString() != b.ToJsonString())
        {
            changes.Add(new JsonObject { ["path"] = path, ["before"] = a.DeepClone(), ["after"] = b.DeepClone() });
        }
    }

    private DynamicEbxInstance CreateInstanceFromSchema(DynamicEbxDocument doc, string typeName, bool exported, Guid expGuid, JsonObject? overrides)
    {
        doc.ImportTypeClosureFromCatalog(typeName, m_ws.Schema);
        EbxSchemaType? st = doc.ResolveType(typeName, m_ws.Schema)
            ?? throw new InvalidOperationException($"Unknown EBX type '{typeName}'. Run generate_schema first.");
        JsonObject fields = m_ws.Schema.CreateDefaultObject(st, n => doc.ResolveType(n, m_ws.Schema));
        if (overrides is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in overrides)
            {
                fields[kv.Key] = kv.Value?.DeepClone();
            }
        }
        return new DynamicEbxInstance
        {
            Id = exported ? expGuid.ToString("D") : doc.NextInternalId(),
            ExportedGuid = exported ? expGuid : Guid.Empty,
            IsExported = exported,
            TypeName = st.Name,
            Fields = fields
        };
    }

    private DynamicEbxInstance ResolveInstance(DynamicEbxDocument doc, JsonObject opObj)
    {
        if (opObj["instanceId"] is JsonNode idNode)
        {
            string id = idNode.GetValue<string>();
            if (id.Equals("primary", StringComparison.OrdinalIgnoreCase))
            {
                return doc.Instances[0];
            }
            return doc.Instances.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"Instance '{id}' not found.");
        }
        if (opObj["instanceIndex"] is JsonNode idxNode)
        {
            int idx = idxNode.GetValue<int>();
            return doc.Instances[idx];
        }
        return doc.Instances[0];
    }

    private JsonNode? BuildPointerFromArgs(DynamicEbxDocument doc, JsonObject opObj)
    {
        if (!opObj.ContainsKey("kind") && opObj.ContainsKey("target"))
        {
            JsonNode? targetNode = opObj["target"];
            if (targetNode is null)
            {
                return null;
            }
            string target = targetNode.GetValue<string>().Trim();
            if (string.IsNullOrEmpty(target) || target.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            if (target.Equals("primary", StringComparison.OrdinalIgnoreCase))
            {
                return DynamicEbxDocument.MakeInternalPointer(doc.Instances[0].Id);
            }
            if (int.TryParse(target, NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetIdx) &&
                targetIdx >= 0 && targetIdx < doc.Instances.Count)
            {
                return DynamicEbxDocument.MakeInternalPointer(doc.Instances[targetIdx].Id);
            }
            DynamicEbxInstance? localMatch = doc.Instances.FirstOrDefault(i => i.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (localMatch is not null)
            {
                return DynamicEbxDocument.MakeInternalPointer(localMatch.Id);
            }
            string assetPath = target;
            string? fragGuid = null;
            int hashIdx = target.IndexOf('#');
            if (hashIdx >= 0)
            {
                assetPath = target[..hashIdx];
                fragGuid = target[(hashIdx + 1)..];
            }
            (Guid pg, Guid pig, string resolvedName) = m_ws.ResolveEbxGuidsByName(assetPath)
                ?? throw new FileNotFoundException($"Target external EBX not found: {assetPath}");
            Guid ig = string.IsNullOrEmpty(fragGuid) || fragGuid.Equals("primary", StringComparison.OrdinalIgnoreCase)
                ? pig
                : Guid.Parse(fragGuid);
            return DynamicEbxDocument.MakeExternalPointer(pg, ig, resolvedName);
        }

        string kind = (opObj["kind"]?.GetValue<string>()
            ?? throw new InvalidDataException("set_pointer requires 'target' (null / internal id / externalPath[#instanceGuid]) or explicit 'kind' (null | internal | external)."))
            .ToLowerInvariant();
        if (kind == "null") return null;
        if (kind == "internal")
        {
            string id = opObj["targetId"]?.GetValue<string>() ?? opObj["id"]?.GetValue<string>()
                ?? throw new InvalidDataException("Internal pointer requires 'targetId' or 'id'.");
            if (id.Equals("primary", StringComparison.OrdinalIgnoreCase)) id = doc.Instances[0].Id;
            return DynamicEbxDocument.MakeInternalPointer(id);
        }
        if (kind == "external")
        {
            if (opObj["asset"] is JsonNode an)
            {
                string assetName = an.GetValue<string>();
                (Guid pg, Guid pig, string resolvedName) = m_ws.ResolveEbxGuidsByName(assetName)
                    ?? throw new FileNotFoundException($"Target external EBX not found: {assetName}");
                string? targetInstStr = opObj["targetInstanceGuid"]?.GetValue<string>() ?? opObj["instanceGuid"]?.GetValue<string>();
                Guid ig = (string.IsNullOrEmpty(targetInstStr) || targetInstStr.Equals("primary", StringComparison.OrdinalIgnoreCase))
                    ? pig
                    : Guid.Parse(targetInstStr);
                return DynamicEbxDocument.MakeExternalPointer(pg, ig, resolvedName);
            }
            Guid pGuid = Guid.Parse(opObj["partitionGuid"]?.GetValue<string>() ?? throw new InvalidDataException("External pointer requires 'asset' or 'partitionGuid'."));
            Guid iGuid = Guid.Parse(opObj["instanceGuid"]?.GetValue<string>() ?? throw new InvalidDataException("External pointer requires 'instanceGuid'."));
            return DynamicEbxDocument.MakeExternalPointer(pGuid, iGuid, m_ws.ResolveEbxNameByGuid(pGuid));
        }
        throw new InvalidDataException($"Unknown pointer kind '{kind}'.");
    }

    private List<string> DetermineBundles(string srcEbx, bool copyBundles, IEnumerable<string>? targetBundles)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        if (targetBundles is not null)
        {
            foreach (string b in targetBundles) result.Add(b);
            return result.ToList();
        }
        if (copyBundles && m_ws.IsGameLoaded)
        {
            EbxAssetEntry? ve = AssetManager.GetEbxAssetEntry(srcEbx);
            if (ve is not null)
            {
                foreach (int bid in ve.Bundles)
                {
                    BundleInfo? bi = AssetManager.GetBundleInfo(bid);
                    if (bi is not null) result.Add(bi.Name);
                }
            }
        }
        return result.ToList();
    }

    private static void RemapPointers(JsonNode? node, Dictionary<string, string> localRemap, Dictionary<(Guid, Guid), (Guid, Guid, string)> extRemap)
    {
        if (node is JsonObject obj)
        {
            if (DynamicEbxDocument.TryReadPointer(obj, out var kind, out Guid pg, out Guid ig, out string iid))
            {
                if (kind == DynamicEbxDocument.PointerKind.Internal && localRemap.TryGetValue(iid, out string? newId))
                {
                    obj["id"] = newId;
                }
                else if (kind == DynamicEbxDocument.PointerKind.External && extRemap.TryGetValue((pg, ig), out var mapped))
                {
                    obj["partitionGuid"] = mapped.Item1.ToString("D");
                    obj["instanceGuid"] = mapped.Item2.ToString("D");
                    obj["asset"] = mapped.Item3;
                }
                return;
            }
            foreach (KeyValuePair<string, JsonNode?> kv in obj) RemapPointers(kv.Value, localRemap, extRemap);
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr) RemapPointers(item, localRemap, extRemap);
        }
    }

    private static void ReplaceResourceRef(DynamicEbxDocument doc, string oldHex, string newHex)
    {
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                foreach (string k in o.Select(kv => kv.Key).ToList())
                {
                    if (o[k] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String &&
                        v.GetValue<string>().Equals(oldHex, StringComparison.OrdinalIgnoreCase))
                    {
                        o[k] = JsonValue.Create(newHex);
                    }
                    else
                    {
                        Walk(o[k]);
                    }
                }
            }
            else if (n is JsonArray a)
            {
                for (int i = 0; i < a.Count; i++)
                {
                    if (a[i] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String &&
                        v.GetValue<string>().Equals(oldHex, StringComparison.OrdinalIgnoreCase))
                    {
                        a[i] = JsonValue.Create(newHex);
                    }
                    else
                    {
                        Walk(a[i]);
                    }
                }
            }
        }
        foreach (DynamicEbxInstance inst in doc.Instances) Walk(inst.Fields);
    }

    private static int NullInternalReferences(JsonNode? node, string targetId)
    {
        int count = 0;
        if (node is JsonObject obj)
        {
            foreach (string k in obj.Select(kv => kv.Key).ToList())
            {
                if (obj[k] is JsonObject co && DynamicEbxDocument.TryReadPointer(co, out var kind, out _, out _, out string iid) &&
                    kind == DynamicEbxDocument.PointerKind.Internal && iid.Equals(targetId, StringComparison.OrdinalIgnoreCase))
                {
                    obj[k] = null;
                    count++;
                }
                else
                {
                    count += NullInternalReferences(obj[k], targetId);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is JsonObject co && DynamicEbxDocument.TryReadPointer(co, out var kind, out _, out _, out string iid) &&
                    kind == DynamicEbxDocument.PointerKind.Internal && iid.Equals(targetId, StringComparison.OrdinalIgnoreCase))
                {
                    arr[i] = null;
                    count++;
                }
                else
                {
                    count += NullInternalReferences(arr[i], targetId);
                }
            }
        }
        return count;
    }

    private int ParseFieldHash(string textOrHash)
    {
        string s = textOrHash.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hx))
        {
            return hx;
        }
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dec))
        {
            return dec;
        }
        m_ws.Hashes.RegisterFieldName(s);
        return Utils.HashString(s, false);
    }

    private static int? ReadOptionalHash(JsonNode? n)
    {
        if (n is null) return null;
        if (n is JsonObject o && o["Id"] is JsonNode idn) return ReadOptionalHash(idn);
        if (n.GetValueKind() == System.Text.Json.JsonValueKind.Number)
        {
            string raw = n.ToJsonString();
            if (int.TryParse(raw, out int iv)) return iv;
            if (uint.TryParse(raw, out uint uv)) return unchecked((int)uv);
        }
        return null;
    }

    public static List<(string? Key, int? Index)> ParsePath(string path)
    {
        List<(string?, int?)> segs = new();
        int i = 0;
        while (i < path.Length)
        {
            if (path[i] == '.') { i++; continue; }
            if (path[i] == '[')
            {
                int close = path.IndexOf(']', i);
                if (close < 0) throw new InvalidDataException($"Unclosed '[' in path '{path}'.");
                segs.Add((null, int.Parse(path.AsSpan(i + 1, close - i - 1), CultureInfo.InvariantCulture)));
                i = close + 1;
            }
            else
            {
                int start = i;
                while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
                segs.Add((path[start..i], null));
            }
        }
        return segs;
    }

    public static JsonNode? Navigate(JsonNode? root, string path)
    {
        JsonNode? cur = root;
        foreach ((string? key, int? idx) in ParsePath(path))
        {
            if (cur is null) return null;
            if (key is not null)
            {
                cur = cur.AsObject().TryGetPropertyValue(key, out JsonNode? next) ? next : null;
            }
            else if (idx.HasValue)
            {
                JsonArray arr = cur.AsArray();
                cur = idx.Value >= 0 && idx.Value < arr.Count ? arr[idx.Value] : null;
            }
        }
        return cur;
    }

    public static void SetAtPath(JsonObject root, string path, JsonNode? value)
    {
        List<(string? Key, int? Index)> segs = ParsePath(path);
        if (segs.Count == 0) throw new InvalidDataException("Empty field path.");
        JsonNode cur = root;
        for (int i = 0; i < segs.Count - 1; i++)
        {
            (string? key, int? idx) = segs[i];
            if (key is not null)
            {
                JsonObject obj = cur.AsObject();
                if (!obj.TryGetPropertyValue(key, out JsonNode? next) || next is null)
                {
                    next = segs[i + 1].Index.HasValue ? new JsonArray() : new JsonObject();
                    obj[key] = next;
                }
                cur = next;
            }
            else
            {
                cur = cur.AsArray()[idx!.Value]!;
            }
        }
        (string? lastKey, int? lastIdx) = segs[^1];
        if (lastKey is not null)
        {
            cur.AsObject()[lastKey] = value;
        }
        else
        {
            cur.AsArray()[lastIdx!.Value] = value;
        }
    }

    public static JsonArray EnsureArrayAtPath(JsonObject root, string path)
    {
        JsonNode? existing = Navigate(root, path);
        if (existing is JsonArray arr) return arr;
        JsonArray created = new();
        SetAtPath(root, path, created);
        return created;
    }

    public static Guid DeterministicGuid(string seed)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(seed));
        return new Guid(hash);
    }
}
