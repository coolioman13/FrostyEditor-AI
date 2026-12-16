using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Project;
using Frosty.Ai.Core.Workspace;
using Frosty.ModSupport;
using Frosty.ModSupport.Mod;
using Frosty.ModSupport.Mod.Resources;
using Frosty.Sdk;
using Frosty.Sdk.Ebx;
using Frosty.Sdk.IO;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Managers.Infos;
using Frosty.Sdk.Utils;

namespace Frosty.Ai.Core.Mod;

public sealed class ModBuilderService
{
    private readonly ModWorkspace m_ws;

    public ModBuilderService(ModWorkspace inWorkspace)
    {
        m_ws = inWorkspace;
    }

    public JsonObject BuildMod(string inOutputPath, string inFormat = "v6", bool inIncludeIconPlaceholders = true)
    {
        m_ws.RequireGame();
        AiProject proj = m_ws.RequireProject();

        List<BaseModResource> resources = new();
        List<Block<byte>> datas = new();
        List<string> warnings = new();

        try
        {
            if (inIncludeIconPlaceholders)
            {
                AddEmbedded(proj, proj.Icon, "Icon", resources, datas);
                for (int i = 0; i < 4; i++)
                {
                    string? ss = i < proj.Screenshots.Count ? proj.Screenshots[i] : null;
                    AddEmbedded(proj, ss, $"Screenshot{i}", resources, datas);
                }
            }

            // 1. Added bundles
            foreach (ProjectBundleEntry b in proj.Bundles)
            {
                int sbId = m_ws.ResolveSuperBundleId(b.SuperBundle);
                int bId = Utils.HashString(b.Name + b.SuperBundle, true);
                resources.Add(new BundleModResource(b.Name, bId, sbId));
            }

            // 2. Compile pending localized string overrides into temporary chunk/EBX overlays.
            Dictionary<Guid, byte[]> compiledLocChunks = new();
            Dictionary<string, (Guid ChunkId, int NewSize)> compiledLocEbxUpdates = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<ProjectStringOverride>> kv in proj.Strings)
            {
                if (kv.Value.Count == 0) continue;
                LocalizedStringTable table = m_ws.LoadStringTable(kv.Key, out Guid chunkId, fromVanillaOnly: false);
                byte[] chunkBytes = LocalizedStringCodec.Serialize(table);
                if ((chunkBytes.Length & 3) != 0)
                {
                    throw new InvalidDataException($"Compiled UITextDatabase chunk '{kv.Key}' size {chunkBytes.Length} is not 4-byte aligned.");
                }
                compiledLocChunks[chunkId] = chunkBytes;
                compiledLocEbxUpdates[kv.Key.ToLowerInvariant()] = (chunkId, chunkBytes.Length);
            }

            HashSet<string> emittedEbx = new(StringComparer.OrdinalIgnoreCase);
            HashSet<Guid> emittedChunks = new();

            // 3. EBX entries
            foreach (ProjectEbxEntry e in proj.Ebx)
            {
                string lower = e.Name.ToLowerInvariant();
                emittedEbx.Add(lower);
                List<int> addB = m_ws.ResolveBundleIds(e.AddedBundles, e.AddedBundleIds);
                List<int> remB = m_ws.ResolveBundleIds(e.RemovedBundles, e.RemovedBundleIds);
                BaseModResource.ResourceFlags flags = (e.IsAdded || AssetManager.GetEbxAssetEntry(lower) is null)
                    ? BaseModResource.ResourceFlags.IsAdded
                    : 0;

                bool hasLocUpdate = compiledLocEbxUpdates.TryGetValue(lower, out (Guid ChunkId, int NewSize) locUpd);
                if (!e.IsModified && !hasLocUpdate)
                {
                    if (addB.Count > 0 || remB.Count > 0)
                    {
                        resources.Add(new EbxModResource(-1, lower, Sha1.Zero, 0, flags, 0, e.UserData, addB, remB));
                    }
                    continue;
                }

                byte[] uncompressed;
                if (hasLocUpdate)
                {
                    DynamicEbxDocument doc = m_ws.LoadEbxDocument(lower);
                    doc.Instances[0].Fields["BinaryChunkSize"] = JsonValue.Create((uint)locUpd.NewSize);
                    uncompressed = doc.ToBytes(m_ws.Schema);
                }
                else
                {
                    uncompressed = CompileEbxToBytes(proj, e);
                }

                Block<byte> compressed = CompressAndValidate(uncompressed, ProfilesLibrary.EbxCompression, $"EBX:{lower}");
                Sha1 sha1 = Utils.GenerateSha1(compressed.ToSpan(0, compressed.Size));
                resources.Add(new EbxModResource(datas.Count, lower, sha1, uncompressed.Length, flags, 0, e.UserData, addB, remB));
                datas.Add(compressed);
            }

            // Emit UITextDatabase EBX size updates for databases not explicitly in proj.Ebx
            foreach (KeyValuePair<string, (Guid ChunkId, int NewSize)> kv in compiledLocEbxUpdates)
            {
                if (emittedEbx.Contains(kv.Key)) continue;
                DynamicEbxDocument doc = m_ws.LoadEbxDocument(kv.Key, fromVanillaOnly: true);
                doc.Instances[0].Fields["BinaryChunkSize"] = JsonValue.Create((uint)kv.Value.NewSize);
                byte[] uncompressed = doc.ToBytes(m_ws.Schema);
                Block<byte> compressed = CompressAndValidate(uncompressed, ProfilesLibrary.EbxCompression, $"LocEBX:{kv.Key}");
                Sha1 sha1 = Utils.GenerateSha1(compressed.ToSpan(0, compressed.Size));
                resources.Add(new EbxModResource(datas.Count, kv.Key, sha1, uncompressed.Length, 0, 0, string.Empty, Array.Empty<int>(), Array.Empty<int>()));
                datas.Add(compressed);
            }

            // 4. RES entries
            foreach (ProjectResEntry r in proj.Res)
            {
                string lower = r.Name.ToLowerInvariant();
                List<int> addB = m_ws.ResolveBundleIds(r.AddedBundles, r.AddedBundleIds);
                List<int> remB = m_ws.ResolveBundleIds(r.RemovedBundles, r.RemovedBundleIds);
                BaseModResource.ResourceFlags flags = (r.IsAdded || AssetManager.GetResAssetEntry(lower) is null)
                    ? BaseModResource.ResourceFlags.IsAdded
                    : 0;
                byte[] meta = Convert.FromHexString(r.ResMetaHex);
                if (meta.Length != 16)
                {
                    byte[] padded = new byte[16];
                    Array.Copy(meta, padded, Math.Min(16, meta.Length));
                    meta = padded;
                }

                if (!r.IsModified || string.IsNullOrEmpty(r.File))
                {
                    if (addB.Count > 0 || remB.Count > 0)
                    {
                        resources.Add(new ResModResource(-1, lower, Sha1.Zero, 0, flags, r.HandlerHash, r.UserData, addB, remB, r.ResType, r.ResRid, meta));
                    }
                    continue;
                }

                byte[] uncompressed = File.ReadAllBytes(proj.GetFullPath(r.File));
                Block<byte> compressed = CompressAndValidate(uncompressed, ProfilesLibrary.ResCompression, $"RES:{lower}");
                Sha1 sha1 = Utils.GenerateSha1(compressed.ToSpan(0, compressed.Size));
                resources.Add(new ResModResource(datas.Count, lower, sha1, uncompressed.Length, flags, r.HandlerHash, r.UserData, addB, remB, r.ResType, r.ResRid, meta));
                datas.Add(compressed);
            }

            // 5. Chunk entries
            foreach (ProjectChunkEntry c in proj.Chunks)
            {
                Guid id = Guid.Parse(c.Id);
                emittedChunks.Add(id);
                List<int> addB = m_ws.ResolveBundleIds(c.AddedBundles, c.AddedBundleIds);
                List<int> remB = m_ws.ResolveBundleIds(c.RemovedBundles, c.RemovedBundleIds);
                List<int> addSb = c.AddedSuperBundles.Select(m_ws.ResolveSuperBundleId).ToList();
                List<int> remSb = c.RemovedSuperBundles.Select(m_ws.ResolveSuperBundleId).ToList();
                bool isAdded = c.IsAdded || AssetManager.GetChunkAssetEntry(id) is null;
                BaseModResource.ResourceFlags flags = isAdded ? BaseModResource.ResourceFlags.IsAdded : 0;

                byte[]? overrideLoc = compiledLocChunks.TryGetValue(id, out byte[]? lb) ? lb : null;
                if (!c.IsModified && overrideLoc is null)
                {
                    if (addB.Count > 0 || remB.Count > 0 || addSb.Count > 0 || remSb.Count > 0)
                    {
                        resources.Add(new ChunkModResource(-1, id.ToString("D"), Sha1.Zero, 0, flags, 0, string.Empty,
                            addB, remB, c.RangeStart, c.RangeEnd, c.LogicalOffset, c.LogicalSize, c.H32, c.FirstMip, addSb, remSb));
                    }
                    continue;
                }

                byte[] uncompressed = overrideLoc ?? File.ReadAllBytes(proj.GetFullPath(c.File!));
                Frosty.Sdk.IO.Compression.CompressionType compType = (c.IsTexture || c.FirstMip != -1)
                    ? ProfilesLibrary.TextureChunkCompression
                    : ProfilesLibrary.ChunkCompression;
                Block<byte> compressed = CompressAndValidate(uncompressed, compType, $"Chunk:{id:D}");
                Sha1 sha1 = Utils.GenerateSha1(compressed.ToSpan(0, compressed.Size));

                uint rangeStart = c.RangeStart;
                uint rangeEnd = c.RangeEnd;
                uint logOff = overrideLoc is not null ? 0u : c.LogicalOffset;
                uint logSize = overrideLoc is not null ? (uint)uncompressed.Length : (c.LogicalSize > 0 ? c.LogicalSize : (uint)uncompressed.Length - logOff);
                if (c.FirstMip > 0 && rangeStart == 0 && logOff > 0)
                {
                    rangeStart = Cas.ComputeRangeStart(compressed.ToSpan(0, compressed.Size), logOff);
                    rangeEnd = (uint)compressed.Size;
                }

                resources.Add(new ChunkModResource(datas.Count, id.ToString("D"), sha1, uncompressed.Length, flags, 0, string.Empty,
                    addB, remB, rangeStart, rangeEnd, logOff, logSize, c.H32, overrideLoc is not null ? -1 : c.FirstMip, addSb, remSb));
                datas.Add(compressed);
            }

            // Emit compiled UITextDatabase chunks not explicitly in proj.Chunks
            foreach (KeyValuePair<Guid, byte[]> kv in compiledLocChunks)
            {
                if (emittedChunks.Contains(kv.Key)) continue;
                Block<byte> compressed = CompressAndValidate(kv.Value, ProfilesLibrary.ChunkCompression, $"LocChunk:{kv.Key:D}");
                Sha1 sha1 = Utils.GenerateSha1(compressed.ToSpan(0, compressed.Size));
                resources.Add(new ChunkModResource(datas.Count, kv.Key.ToString("D"), sha1, kv.Value.Length, 0, 0, string.Empty,
                    Array.Empty<int>(), Array.Empty<int>(), 0, 0, 0, (uint)kv.Value.Length, 0, -1, Array.Empty<int>(), Array.Empty<int>()));
                datas.Add(compressed);
            }

            // 6. FsFile entries (InitFs)
            foreach (ProjectFsFileEntry f in proj.FsFiles)
            {
                byte[] payload = File.ReadAllBytes(proj.GetFullPath(f.File));
                Block<byte> blk = new(payload);
                Sha1 sha1 = Utils.GenerateSha1(payload);
                resources.Add(new FsFileModResource(datas.Count, f.Name, sha1, payload.Length,
                    f.IsAdded ? BaseModResource.ResourceFlags.IsAdded : 0));
                datas.Add(blk);
            }

            string? outDir = Path.GetDirectoryName(Path.GetFullPath(inOutputPath));
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            List<string> written = new();
            string fmt = inFormat.Trim().ToLowerInvariant();
            if (fmt is "v6" or "both")
            {
                string p6 = fmt == "both" ? InsertSuffix(inOutputPath, ".v6") : inOutputPath;
                FrostyMod.Save(p6, resources.ToArray(), datas.ToArray(), proj.Details);
                written.Add(Path.GetFullPath(p6));
            }
            if (fmt is "v5" or "both")
            {
                if (proj.FsFiles.Count > 0)
                {
                    warnings.Add("FsFile (InitFs) entries are not supported by .fbmod v5 and were omitted from the v5 output.");
                }
                string p5 = fmt == "both" ? InsertSuffix(inOutputPath, ".v5") : inOutputPath;
                FrostyMod.SaveV5(p5, resources.ToArray(), datas.ToArray(), proj.Details);
                written.Add(Path.GetFullPath(p5));
            }

            return new JsonObject
            {
                ["outputs"] = new JsonArray(written.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
                ["format"] = fmt,
                ["resourceCount"] = resources.Count,
                ["dataBlockCount"] = datas.Count,
                ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray())
            };
        }
        finally
        {
            foreach (Block<byte> d in datas) d.Dispose();
        }
    }

    public JsonObject ApplyMods(IEnumerable<string> modPaths, string modDataDir)
    {
        m_ws.RequireGame();
        List<string> resolved = modPaths.Select(Path.GetFullPath).ToList();
        FrostyModExecutor executor = new();
        Errors err = executor.GenerateMods(Path.GetFullPath(modDataDir), resolved);
        return new JsonObject
        {
            ["status"] = err.ToString(),
            ["success"] = err == Errors.Success || err == Errors.NoUpdateNeeded,
            ["modDataDir"] = Path.GetFullPath(modDataDir),
            ["mods"] = new JsonArray(resolved.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray())
        };
    }

    public JsonObject InspectMod(string modPath)
    {
        string full = Path.GetFullPath(modPath);
        if (!File.Exists(full)) throw new FileNotFoundException($"Mod not found: {full}");

        using BlockStream stream = BlockStream.FromFile(full, false);
        ulong magic = stream.ReadUInt64();
        if (magic != FrostyMod.Magic)
        {
            return new JsonObject { ["path"] = full, ["format"] = "legacy-dbobject-or-unknown" };
        }
        uint version = stream.ReadUInt32();
        long dataOffset = stream.ReadInt64();
        int dataCount = stream.ReadInt32();
        string profile = version >= 6 ? stream.ReadNullTerminatedString() : stream.ReadSizedString();
        uint head = stream.ReadUInt32();
        string title = stream.ReadNullTerminatedString();
        string author = stream.ReadNullTerminatedString();
        string category = stream.ReadNullTerminatedString();
        string modVer = stream.ReadNullTerminatedString();
        string desc = stream.ReadNullTerminatedString();
        string link = version >= 5 ? stream.ReadNullTerminatedString() : string.Empty;
        if (version >= 6) stream.ReadSha1();

        int resCount = stream.ReadInt32();
        JsonArray resArr = new();
        List<(string Type, string Name, int Index, Sha1 Sha1, long OrigSize)> payloadChecks = new();
        for (int i = 0; i < resCount; i++)
        {
            ModResourceType rt = (ModResourceType)stream.ReadByte();
            int rIdx = stream.ReadInt32();
            string name = (version >= 4 || rIdx != -1) ? stream.ReadNullTerminatedString() : string.Empty;
            byte flags = version >= 6 ? stream.ReadByte() : (byte)0;
            Sha1 sha1 = Sha1.Zero;
            long origSize = 0;
            int handler = 0;
            if (rIdx != -1)
            {
                sha1 = stream.ReadSha1();
                origSize = stream.ReadInt64();
                if (version < 6) flags = stream.ReadByte();
                handler = stream.ReadInt32();
                if (version > 2) _ = stream.ReadNullTerminatedString();
            }
            if (version < 4 && rIdx != -1)
            {
                int skip = stream.ReadInt32();
                stream.Position += skip * 4L;
            }
            int addCount = stream.ReadInt32();
            JsonArray addBundles = new();
            for (int b = 0; b < addCount; b++)
            {
                int bid = stream.ReadInt32();
                addBundles.Add(m_ws.GetBundleName(bid));
            }
            JsonArray remBundles = new();
            if (version >= 6)
            {
                int remCount = stream.ReadInt32();
                for (int b = 0; b < remCount; b++) remBundles.Add(m_ws.GetBundleName(stream.ReadInt32()));
            }
            JsonObject row = new()
            {
                ["type"] = rt.ToString(),
                ["name"] = name,
                ["resourceIndex"] = rIdx,
                ["isAdded"] = (flags & (byte)BaseModResource.ResourceFlags.IsAdded) != 0,
                ["originalSize"] = origSize,
                ["sha1"] = sha1.ToString(),
                ["handlerHash"] = handler,
                ["addedBundles"] = addBundles
            };
            if (remBundles.Count > 0) row["removedBundles"] = remBundles;

            switch (rt)
            {
                case ModResourceType.Bundle:
                    if (version < 6) _ = stream.ReadNullTerminatedString();
                    else _ = stream.ReadInt32();
                    row["superBundleHash"] = $"0x{stream.ReadInt32():X8}";
                    break;
                case ModResourceType.Res:
                    uint resType = stream.ReadUInt32();
                    ulong resRid = stream.ReadUInt64();
                    byte[] meta = stream.ReadBytes(stream.ReadInt32());
                    row["resType"] = ((ResourceType)resType).ToString();
                    row["resRid"] = resRid.ToString("X16");
                    row["resMetaHex"] = Convert.ToHexString(meta);
                    break;
                case ModResourceType.Chunk:
                    row["rangeStart"] = stream.ReadUInt32();
                    row["rangeEnd"] = stream.ReadUInt32();
                    row["logicalOffset"] = stream.ReadUInt32();
                    row["logicalSize"] = stream.ReadUInt32();
                    row["h32"] = stream.ReadInt32();
                    row["firstMip"] = stream.ReadInt32();
                    if (version >= 6)
                    {
                        int asb = stream.ReadInt32();
                        stream.Position += asb * 4L;
                        int rsb = stream.ReadInt32();
                        stream.Position += rsb * 4L;
                    }
                    break;
            }
            resArr.Add(row);
            if (rIdx >= 0 && rt is ModResourceType.Ebx or ModResourceType.Res or ModResourceType.Chunk)
            {
                payloadChecks.Add((rt.ToString(), name, rIdx, sha1, origSize));
            }
        }

        JsonObject verification = VerifyModPayloads(stream, version, profile, dataOffset, dataCount, payloadChecks);

        return new JsonObject
        {
            ["path"] = full,
            ["formatVersion"] = version,
            ["profile"] = profile,
            ["head"] = head,
            ["details"] = new JsonObject
            {
                ["title"] = title,
                ["author"] = author,
                ["category"] = category,
                ["version"] = modVer,
                ["description"] = desc,
                ["modPageLink"] = link
            },
            ["dataOffset"] = dataOffset,
            ["dataCount"] = dataCount,
            ["verification"] = verification,
            ["resources"] = resArr
        };
    }

    public JsonObject UnpackModToProject(string modPath, string projectDir, bool openAfter = true)
    {
        m_ws.RequireGame();
        string full = Path.GetFullPath(modPath);
        string workingMod = full;
        string? tempV6 = null;

        try
        {
            using (BlockStream probe = BlockStream.FromFile(full, false))
            {
                ulong magic = probe.ReadUInt64();
                uint ver = magic == FrostyMod.Magic ? probe.ReadUInt32() : 0;
                if (ver != FrostyMod.Version)
                {
                    tempV6 = Path.Combine(Path.GetTempPath(), $"frosty_unpack_{Guid.NewGuid():N}.fbmod");
                    if (!ModUpdater.UpdateMod(full, tempV6))
                    {
                        throw new InvalidDataException($"Could not convert {full} (v{ver}) to v{FrostyMod.Version}.");
                    }
                    workingMod = tempV6;
                }
            }

            FrostyMod mod = FrostyMod.Load(workingMod)
                ?? throw new InvalidDataException($"Failed to load {workingMod} for profile {ProfilesLibrary.ProfileName}.");

            AiProject proj = AiProject.Create(projectDir, mod.ModDetails.Title, mod.ModDetails.Author, ProfilesLibrary.ProfileName, mod.Head);
            proj.Details = mod.ModDetails;

            int ebxCount = 0, resCount = 0, chunkCount = 0, bundleCount = 0, fsCount = 0;

            foreach (BaseModResource r in mod.Resources)
            {
                switch (r)
                {
                    case EmbeddedModResource emb when emb.ResourceIndex != -1:
                    {
                        using Block<byte> blk = mod.GetData(emb.ResourceIndex).GetData();
                        string rel = $"assets/{emb.Name}.png";
                        Directory.CreateDirectory(Path.GetDirectoryName(proj.GetFullPath(rel))!);
                        File.WriteAllBytes(proj.GetFullPath(rel), blk.ToArray());
                        if (emb.Name.Equals("Icon", StringComparison.OrdinalIgnoreCase)) proj.Icon = rel;
                        else proj.Screenshots.Add(rel);
                        break;
                    }
                    case BundleModResource bmr:
                    {
                        string sbName = FileSystemManager.TryGetSuperBundleInstallChunk(bmr.SuperBundleHash, out var sbIc)
                            ? sbIc.Name
                            : bmr.SuperBundleHash.ToString(CultureInfo.InvariantCulture);
                        proj.Bundles.Add(new ProjectBundleEntry { Name = bmr.Name, SuperBundle = sbName });
                        bundleCount++;
                        break;
                    }
                    case EbxModResource emr:
                    {
                        ProjectEbxEntry pe = proj.GetOrCreateEbx(emr.Name, emr.Flags.HasFlag(BaseModResource.ResourceFlags.IsAdded));
                        pe.IsModified = emr.IsModified;
                        pe.UserData = emr.UserData;
                        foreach (int bid in emr.AddedBundles) AddBundleRef(proj, pe.AddedBundles, pe.AddedBundleIds, bid);
                        foreach (int bid in emr.RemovedBundles) AddBundleRef(proj, pe.RemovedBundles, pe.RemovedBundleIds, bid);
                        if (emr.IsModified && emr.HandlerHash == 0)
                        {
                            using Block<byte> comp = mod.GetData(emr.ResourceIndex).GetData();
                            using BlockStream cs = new(comp, true);
                            using Block<byte> uncomp = Cas.DecompressData(cs, (int)emr.OriginalSize);
                            if (ProfilesLibrary.EbxVersion < 6 && !ProfilesLibrary.HasStrippedTypeNames)
                            {
                                DynamicEbxDocument doc = DynamicEbxDocument.FromBlock(uncomp, m_ws.ResolveEbxNameByGuid);
                                pe.Format = "json";
                                pe.File = AiProject.SanitizeAssetRelativePath("ebx", emr.Name, ".ebx.json");
                                pe.PartitionGuid = doc.PartitionGuid.ToString("D");
                                pe.PrimaryInstanceGuid = doc.PrimaryInstanceGuid.ToString("D");
                                pe.Type = doc.Instances.FirstOrDefault()?.TypeName;
                                Directory.CreateDirectory(Path.GetDirectoryName(proj.GetFullPath(pe.File))!);
                                File.WriteAllText(proj.GetFullPath(pe.File), doc.ToJsonString(true, true));
                            }
                            else
                            {
                                pe.Format = "ebx";
                                pe.File = AiProject.SanitizeAssetRelativePath("ebx", emr.Name, ".ebx");
                                Directory.CreateDirectory(Path.GetDirectoryName(proj.GetFullPath(pe.File))!);
                                File.WriteAllBytes(proj.GetFullPath(pe.File), uncomp.ToArray());
                            }
                        }
                        ebxCount++;
                        break;
                    }
                    case ResModResource rmr:
                    {
                        ProjectResEntry pr = proj.GetOrCreateRes(rmr.Name, rmr.Flags.HasFlag(BaseModResource.ResourceFlags.IsAdded));
                        pr.IsModified = rmr.IsModified;
                        pr.ResType = rmr.ResType;
                        pr.ResTypeName = ((ResourceType)rmr.ResType).ToString();
                        pr.ResRid = rmr.ResRid;
                        pr.ResMetaHex = Convert.ToHexString(rmr.ResMeta);
                        pr.HandlerHash = rmr.HandlerHash;
                        pr.UserData = rmr.UserData;
                        foreach (int bid in rmr.AddedBundles) AddBundleRef(proj, pr.AddedBundles, pr.AddedBundleIds, bid);
                        foreach (int bid in rmr.RemovedBundles) AddBundleRef(proj, pr.RemovedBundles, pr.RemovedBundleIds, bid);
                        if (rmr.IsModified && rmr.HandlerHash == 0)
                        {
                            using Block<byte> comp = mod.GetData(rmr.ResourceIndex).GetData();
                            using BlockStream cs = new(comp, true);
                            using Block<byte> uncomp = Cas.DecompressData(cs, (int)rmr.OriginalSize);
                            pr.File = AiProject.SanitizeAssetRelativePath("res", rmr.Name, $".{pr.ResTypeName}.res");
                            Directory.CreateDirectory(Path.GetDirectoryName(proj.GetFullPath(pr.File))!);
                            File.WriteAllBytes(proj.GetFullPath(pr.File), uncomp.ToArray());
                        }
                        resCount++;
                        break;
                    }
                    case ChunkModResource cmr:
                    {
                        Guid cid = Guid.Parse(cmr.Name);
                        ProjectChunkEntry pc = proj.GetOrCreateChunk(cid, cmr.Flags.HasFlag(BaseModResource.ResourceFlags.IsAdded));
                        pc.IsModified = cmr.IsModified;
                        pc.H32 = cmr.H32;
                        pc.FirstMip = cmr.FirstMip;
                        pc.LogicalOffset = cmr.LogicalOffset;
                        pc.LogicalSize = cmr.LogicalSize;
                        pc.RangeStart = cmr.RangeStart;
                        pc.RangeEnd = cmr.RangeEnd;
                        pc.IsTexture = cmr.FirstMip != -1 || cmr.H32 != 0;
                        foreach (int bid in cmr.AddedBundles) AddBundleRef(proj, pc.AddedBundles, pc.AddedBundleIds, bid);
                        foreach (int bid in cmr.RemovedBundles) AddBundleRef(proj, pc.RemovedBundles, pc.RemovedBundleIds, bid);
                        foreach (int sbId in cmr.AddedSuperBundles)
                        {
                            pc.AddedSuperBundles.Add(FileSystemManager.TryGetSuperBundleInstallChunk(sbId, out var s) ? s.Name : sbId.ToString());
                        }
                        foreach (int sbId in cmr.RemovedSuperBundles)
                        {
                            pc.RemovedSuperBundles.Add(FileSystemManager.TryGetSuperBundleInstallChunk(sbId, out var s) ? s.Name : sbId.ToString());
                        }
                        if (cmr.IsModified)
                        {
                            using Block<byte> comp = mod.GetData(cmr.ResourceIndex).GetData();
                            using BlockStream cs = new(comp, true);
                            int outLen = cmr.OriginalSize > 0 ? (int)cmr.OriginalSize : (int)(cmr.LogicalOffset + cmr.LogicalSize);
                            using Block<byte> uncomp = Cas.DecompressData(cs, outLen);
                            pc.File = $"chunks/{cid:D}.chunk";
                            Directory.CreateDirectory(Path.GetDirectoryName(proj.GetFullPath(pc.File))!);
                            File.WriteAllBytes(proj.GetFullPath(pc.File), uncomp.ToArray());
                        }
                        chunkCount++;
                        break;
                    }
                    case FsFileModResource fmr when fmr.ResourceIndex != -1:
                    {
                        using Block<byte> blk = mod.GetData(fmr.ResourceIndex).GetData();
                        string rel = AiProject.SanitizeAssetRelativePath("initfs", fmr.Name, string.Empty);
                        Directory.CreateDirectory(Path.GetDirectoryName(proj.GetFullPath(rel))!);
                        File.WriteAllBytes(proj.GetFullPath(rel), blk.ToArray());
                        proj.FsFiles.Add(new ProjectFsFileEntry
                        {
                            Name = fmr.Name,
                            File = rel,
                            IsAdded = fmr.Flags.HasFlag(BaseModResource.ResourceFlags.IsAdded)
                        });
                        fsCount++;
                        break;
                    }
                }
            }

            proj.Save();
            if (openAfter) m_ws.OpenProject(proj.BasePath);
            return new JsonObject
            {
                ["projectDir"] = proj.BasePath,
                ["ebx"] = ebxCount,
                ["res"] = resCount,
                ["chunks"] = chunkCount,
                ["bundles"] = bundleCount,
                ["fsFiles"] = fsCount
            };
        }
        finally
        {
            if (tempV6 is not null && File.Exists(tempV6)) File.Delete(tempV6);
        }
    }

    private void AddBundleRef(AiProject proj, List<string> names, List<int> ids, int bundleId)
    {
        BundleInfo? bi = AssetManager.GetBundleInfo(bundleId);
        if (bi is not null)
        {
            if (!names.Contains(bi.Name, StringComparer.OrdinalIgnoreCase)) names.Add(bi.Name);
            return;
        }
        ProjectBundleEntry? pb = proj.Bundles.FirstOrDefault(b => Utils.HashString(b.Name + b.SuperBundle, true) == bundleId);
        if (pb is not null)
        {
            if (!names.Contains(pb.Name, StringComparer.OrdinalIgnoreCase)) names.Add(pb.Name);
            return;
        }
        if (!ids.Contains(bundleId)) ids.Add(bundleId);
    }

    private byte[] CompileEbxToBytes(AiProject proj, ProjectEbxEntry e)
    {
        string full = proj.GetFullPath(e.File ?? $"{e.Name}.dbx");
        if (e.Format.Equals("ebx", StringComparison.OrdinalIgnoreCase))
        {
            return File.ReadAllBytes(full);
        }
        if (e.Format.Equals("dbx", StringComparison.OrdinalIgnoreCase))
        {
            using BlockStream bs = BlockStream.FromFile(full, false);
            EbxPartition part = new DbxReader(bs).ReadAsset();
            using Block<byte> raw = new(0);
            using (BlockStream ws = new(raw, true))
            {
                BaseEbxWriter.CreateWriter(ws).WritePartition(part);
            }
            return raw.ToArray();
        }
        DynamicEbxDocument doc = DynamicEbxDocument.FromJsonString(File.ReadAllText(full), m_ws.Schema);
        return doc.ToBytes(m_ws.Schema);
    }

    private static void AddEmbedded(AiProject proj, string? relPath, string name, List<BaseModResource> resources, List<Block<byte>> datas)
    {
        if (string.IsNullOrEmpty(relPath))
        {
            resources.Add(new EmbeddedModResource(-1, name));
            return;
        }
        string full = proj.GetFullPath(relPath);
        if (!File.Exists(full))
        {
            resources.Add(new EmbeddedModResource(-1, name));
            return;
        }
        Block<byte> blk = new(File.ReadAllBytes(full));
        resources.Add(new EmbeddedModResource(datas.Count, name));
        datas.Add(blk);
    }

    private static Block<byte> CompressAndValidate(byte[] inUncompressed, Frosty.Sdk.IO.Compression.CompressionType inType, string inLabel)
    {
        using Block<byte> raw = new(inUncompressed);
        Block<byte> compressed = Cas.CompressData(raw, inType, 0);
        CasValidationResult check = Cas.ValidateCompressedBlocks(compressed.ToSpan(0, compressed.Size), inUncompressed.Length);
        if (!check.IsValid)
        {
            compressed.Dispose();
            throw new InvalidDataException($"CAS block validation failed for '{inLabel}': {check.FirstError}");
        }
        return compressed;
    }

    private static JsonObject VerifyModPayloads(BlockStream inStream, uint inVersion, string inProfile, long inDataOffset, int inDataCount,
        List<(string Type, string Name, int Index, Sha1 Sha1, long OrigSize)> inPayloads)
    {
        int totalBlocks = 0;
        int uncompressedBlocks = 0;
        int compressedBlocks = 0;
        int badBlocks = 0;
        int sha1Mismatches = 0;
        JsonArray issues = new();

        int maxBlock = ProfilesLibrary.MaxBufferSize;
        if (maxBlock <= 0 && inProfile.Equals("GW2.Main_Win64_Retail", StringComparison.OrdinalIgnoreCase))
        {
            maxBlock = 0x10000;
        }

        int stride = inVersion >= 6 ? 12 : 16;
        long payloadBase = inDataOffset + inDataCount * (long)stride;
        if (inDataCount > 0 && (inDataOffset < 0 || payloadBase > inStream.Length))
        {
            issues.Add($"Data header table out of bounds (dataOffset={inDataOffset}, dataCount={inDataCount}, fileLength={inStream.Length}).");
        }
        else
        {
            foreach ((string type, string name, int rIdx, Sha1 expectedSha, long origSize) in inPayloads)
            {
                if (rIdx < 0 || rIdx >= inDataCount)
                {
                    issues.Add($"{type} '{name}': resourceIndex {rIdx} out of range [0, {inDataCount}).");
                    badBlocks++;
                    continue;
                }
                inStream.Position = inDataOffset + rIdx * (long)stride;
                long relOff = inStream.ReadInt64();
                long len = inVersion >= 6 ? inStream.ReadInt32() : inStream.ReadInt64();
                long absOff = payloadBase + relOff;
                if (relOff < 0 || len < 0 || absOff + len > inStream.Length)
                {
                    issues.Add($"{type} '{name}': payload range [{absOff}, {absOff + len}) exceeds file length {inStream.Length}.");
                    badBlocks++;
                    continue;
                }
                inStream.Position = absOff;
                byte[] comp = inStream.ReadBytes((int)len);
                Sha1 actualSha = Utils.GenerateSha1(comp);
                if (actualSha != expectedSha)
                {
                    sha1Mismatches++;
                    issues.Add($"{type} '{name}': SHA-1 mismatch (expected {expectedSha}, actual {actualSha}).");
                }
                CasValidationResult check = Cas.ValidateCompressedBlocks(comp, origSize <= int.MaxValue ? (int)origSize : -1, maxBlock);
                totalBlocks += check.BlockCount;
                uncompressedBlocks += check.UncompressedCount;
                compressedBlocks += check.CompressedCount;
                if (!check.IsValid)
                {
                    badBlocks += Math.Max(1, check.BadBlockCount);
                    issues.Add($"{type} '{name}': {check.FirstError}");
                }
            }
        }

        return new JsonObject
        {
            ["valid"] = issues.Count == 0 && badBlocks == 0 && sha1Mismatches == 0,
            ["totalCasBlocks"] = totalBlocks,
            ["uncompressedBlocks"] = uncompressedBlocks,
            ["compressedBlocks"] = compressedBlocks,
            ["badCasBlocks"] = badBlocks,
            ["sha1Mismatches"] = sha1Mismatches,
            ["issues"] = issues
        };
    }

    private static string InsertSuffix(string path, string suffix)
    {
        string ext = Path.GetExtension(path);
        return string.IsNullOrEmpty(ext) ? path + suffix : path[..^ext.Length] + suffix + ext;
    }
}
