using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Ebx;
using Frosty.Ai.Core.Project;
using Frosty.Ai.Core.Workspace;
using Frosty.Sdk;
using Frosty.Sdk.IO;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Managers.Infos;
using Frosty.Sdk.Utils;

namespace Frosty.Ai.Core.Gw2;

/// <summary>
/// High-level PvZ: GW2 discovery, asset-graph inspection, dependency bundling,
/// MeshVariationDatabase helpers, and automated GW2 Style & Reuse Rule auditing.
/// </summary>
public sealed class Gw2AssistantService
{
    private readonly ModWorkspace m_ws;
    private readonly EbxEditorService m_ebx;

    public Gw2AssistantService(ModWorkspace inWorkspace, EbxEditorService inEbx)
    {
        m_ws = inWorkspace;
        m_ebx = inEbx;
    }

    public JsonObject FindReusableUi(string? query = null, string? category = null, int limit = 50)
    {
        m_ws.RequireGame();
        string q = (query ?? string.Empty).Trim();
        string cat = (category ?? "all").Trim().ToLowerInvariant();

        IEnumerable<EbxAssetEntry> pool = AssetManager.EnumerateEbxAssetEntries().Where(e =>
            e.Name.StartsWith("ui/", StringComparison.OrdinalIgnoreCase) ||
            e.Name.StartsWith("_pvz/ui/", StringComparison.OrdinalIgnoreCase) ||
            e.Type.StartsWith("UI", StringComparison.OrdinalIgnoreCase));

        pool = cat switch
        {
            "texture" or "textures" or "icon" or "icons" => pool.Where(e => e.Type == "TextureAsset"),
            "mapping" or "mappings" => pool.Where(e => e.Type == "UITextureMappingAsset"),
            "widget" or "widgets" => pool.Where(e => e.Type == "UIWidgetBlueprint"),
            "screen" or "screens" => pool.Where(e => e.Type.Contains("Screen", StringComparison.OrdinalIgnoreCase)),
            "font" or "fonts" => pool.Where(e => e.Type is "UIElementFontStyle" or "UIElementFontEffect" or "UIElementFontLookup" or "UITtfAsset"),
            "style" or "styles" or "fill" => pool.Where(e => e.Type is "UIElementFillData" or "UIElementFontStyle" or "UIElementFontEffect" or "UIElementColor" or "UIWidgetBlueprint"),
            "character_icons" => pool.Where(e => e.Name.Contains("charactericon", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("portrait", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("sticker", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("bossheads", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("/cards/", StringComparison.OrdinalIgnoreCase)),
            "mode_art" => pool.Where(e => e.Name.Contains("modesplaylist", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("modeplaylist", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("playlistselection", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("gamemode", StringComparison.OrdinalIgnoreCase)),
            _ => pool
        };

        if (!string.IsNullOrEmpty(q))
        {
            string[] tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            pool = pool.Where(e => tokens.All(t => e.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || e.Type.Contains(t, StringComparison.OrdinalIgnoreCase)));
        }

        List<EbxAssetEntry> hits = pool.Take(limit).ToList();
        JsonArray items = new();
        foreach (EbxAssetEntry e in hits)
        {
            JsonObject row = new() { ["name"] = e.Name, ["type"] = e.Type, ["guid"] = e.Guid.ToString("D") };
            if (e.Type == "TextureAsset")
            {
                ResAssetEntry? res = AssetManager.GetResAssetEntry(e.Name);
                if (res is not null && res.ResType == ResourceType.Texture)
                {
                    try
                    {
                        using Block<byte> blk = AssetManager.GetAsset(res);
                        FrostbiteTextureHeader th = TextureCodec.ParseHeader(blk.ToSpan(0, blk.Size));
                        row["width"] = th.Width;
                        row["height"] = th.Height;
                        row["format"] = th.PixelFormatName;
                        row["mips"] = th.MipCount;
                    }
                    catch { }
                }
            }
            items.Add(row);
        }

        JsonArray fonts = new();
        if (cat is "all" or "font" or "fonts")
        {
            foreach (ResAssetEntry r in AssetManager.EnumerateResAssetEntries().Where(x => x.ResType == ResourceType.UITtfFontFile))
            {
                fonts.Add(r.Name);
            }
        }

        return new JsonObject
        {
            ["query"] = q,
            ["category"] = cat,
            ["count"] = items.Count,
            ["items"] = items,
            ["ttfFonts"] = fonts
        };
    }

    public JsonObject InspectCharacter(string queryOrName)
    {
        m_ws.RequireGame();
        EbxAssetEntry? target = AssetManager.GetEbxAssetEntry(queryOrName)
            ?? AssetManager.EnumerateEbxAssetEntries().FirstOrDefault(e =>
                (e.Type is "PVZCharacterCustomizationAsset" or "PVZCharacterBlueprint" or "CustomizePVZCharacterData") &&
                e.Name.Contains(queryOrName, StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            throw new FileNotFoundException($"No GW2 character/kit matching '{queryOrName}'. Try searching gameplay/kits/ or gameplay/soldiers/.");
        }

        DynamicEbxDocument doc = m_ws.LoadEbxDocument(target.Name);
        JsonObject summary = new()
        {
            ["name"] = target.Name,
            ["type"] = target.Type,
            ["guid"] = target.Guid.ToString("D"),
            ["bundles"] = new JsonArray(target.Bundles.Take(20).Select(b => (JsonNode?)JsonValue.Create(m_ws.GetBundleName(b))).ToArray()),
            ["instanceCount"] = doc.Instances.Count
        };

        if (doc.Instances.Count > 0)
        {
            JsonObject f = doc.Instances[0].Fields;
            summary["labelSid"] = f["LabelSid"]?.DeepClone();
            summary["descriptionSid"] = f["ClassDescriptionSid"]?.DeepClone();
            summary["uiKitIconName"] = f["UIKitIconName"]?.DeepClone();
            summary["soldier"] = f["Soldier"]?.DeepClone();
        }

        // Summarize direct dependencies grouped by EBX type.
        Dictionary<string, List<string>> grouped = new(StringComparer.Ordinal);
        foreach (Guid dep in doc.GetExternalDependencies())
        {
            EbxAssetEntry? de = AssetManager.GetEbxAssetEntry(dep);
            string dt = de?.Type ?? "Unknown";
            string dn = de?.Name ?? dep.ToString("D");
            if (!grouped.TryGetValue(dt, out List<string>? list))
            {
                list = new List<string>();
                grouped[dt] = list;
            }
            if (list.Count < 25) list.Add(dn);
        }

        JsonObject depObj = new();
        foreach (KeyValuePair<string, List<string>> kv in grouped.OrderBy(k => k.Key))
        {
            depObj[kv.Key] = new JsonArray(kv.Value.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        }
        summary["dependenciesByType"] = depObj;

        // List UnlockTable categories if present.
        JsonArray tables = new();
        foreach (DynamicEbxInstance inst in doc.Instances)
        {
            if (inst.TypeName == "CustomizationUnlockParts")
            {
                tables.Add(new JsonObject
                {
                    ["id"] = inst.Id,
                    ["categorySid"] = inst.Fields["UICategorySid"]?.DeepClone(),
                    ["unlockCount"] = (inst.Fields["SelectableUnlocks"] as JsonArray)?.Count ?? 0
                });
            }
        }
        summary["customizationCategories"] = tables;
        return summary;
    }

    public JsonObject InspectWeapon(string queryOrName)
    {
        m_ws.RequireGame();
        EbxAssetEntry? target = AssetManager.GetEbxAssetEntry(queryOrName)
            ?? AssetManager.EnumerateEbxAssetEntries().FirstOrDefault(e =>
                (e.Type is "PVZCharacterWeaponUnlockAsset" or "PVZCharacterWeaponBlueprint") &&
                e.Name.Contains(queryOrName, StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            throw new FileNotFoundException($"No GW2 weapon matching '{queryOrName}'.");
        }

        DynamicEbxDocument doc = m_ws.LoadEbxDocument(target.Name);
        JsonObject summary = new()
        {
            ["name"] = target.Name,
            ["type"] = target.Type,
            ["guid"] = target.Guid.ToString("D"),
            ["bundles"] = new JsonArray(target.Bundles.Take(20).Select(b => (JsonNode?)JsonValue.Create(m_ws.GetBundleName(b))).ToArray()),
            ["primaryFields"] = doc.Instances.Count > 0 ? doc.Instances[0].Fields.DeepClone() : new JsonObject(),
            ["dependencies"] = new JsonArray(doc.GetExternalDependencies().Select(g =>
            {
                EbxAssetEntry? de = AssetManager.GetEbxAssetEntry(g);
                return (JsonNode?)new JsonObject { ["guid"] = g.ToString("D"), ["type"] = de?.Type, ["name"] = de?.Name };
            }).ToArray())
        };
        return summary;
    }

    public JsonObject InspectMode(string queryOrName)
    {
        m_ws.RequireGame();
        string q = queryOrName.Trim();
        List<EbxAssetEntry> hits = AssetManager.EnumerateEbxAssetEntries()
            .Where(e => (e.Name.StartsWith("gameplay/gamemodes/", StringComparison.OrdinalIgnoreCase) ||
                         e.Name.StartsWith("online/", StringComparison.OrdinalIgnoreCase) ||
                         e.Name.StartsWith("levels/", StringComparison.OrdinalIgnoreCase) ||
                         e.Name.Contains("modeplaylist", StringComparison.OrdinalIgnoreCase)) &&
                        e.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Name)
            .Take(60)
            .ToList();

        return new JsonObject
        {
            ["query"] = q,
            ["count"] = hits.Count,
            ["assets"] = new JsonArray(hits.Select(e => (JsonNode?)new JsonObject
            {
                ["name"] = e.Name,
                ["type"] = e.Type,
                ["guid"] = e.Guid.ToString("D")
            }).ToArray())
        };
    }

    public JsonObject SearchEbxContent(string query, string? pathPrefix = null, string? typeFilter = null,
        bool regex = false, int limit = 40, int maxScan = 5000)
    {
        m_ws.RequireGame();
        IEnumerable<EbxAssetEntry> pool = AssetManager.EnumerateEbxAssetEntries();
        if (!string.IsNullOrEmpty(pathPrefix))
        {
            pool = pool.Where(e => e.Name.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrEmpty(typeFilter))
        {
            pool = pool.Where(e => e.Type.Equals(typeFilter, StringComparison.OrdinalIgnoreCase) ||
                                   m_ws.Schema.IsSubClassOf(e.Type, typeFilter));
        }

        Regex? rx = regex ? new Regex(query, RegexOptions.IgnoreCase | RegexOptions.Compiled) : null;
        Guid? targetGuid = Guid.TryParse(query, out Guid g) ? g : null;
        byte[]? guidBytes = targetGuid?.ToByteArray();

        JsonArray hits = new();
        int scanned = 0;
        foreach (EbxAssetEntry e in pool)
        {
            if (maxScan > 0 && scanned >= maxScan) break;
            if (hits.Count >= limit) break;
            scanned++;
            try
            {
                using Block<byte> blk = AssetManager.GetAsset(e);
                ReadOnlySpan<byte> span = blk.ToSpan(0, blk.Size);
                if (guidBytes is not null)
                {
                    if (span.IndexOf(guidBytes) >= 0)
                    {
                        hits.Add(new JsonObject { ["name"] = e.Name, ["type"] = e.Type, ["match"] = "guid" });
                    }
                    continue;
                }
                if (span.Length < 0x30) continue;
                uint strOff = BitConverter.ToUInt32(span.Slice(0x04, 4));
                uint strLen = BitConverter.ToUInt32(span.Slice(0x1C, 4));
                if (strOff + strLen > (uint)span.Length || strLen == 0) continue;
                string table = Encoding.UTF8.GetString(span.Slice((int)strOff, (int)strLen));
                bool matched = rx is not null ? rx.IsMatch(table) : table.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (matched)
                {
                    // Extract matching NUL-delimited snippet
                    string? snippet = table.Split('\0').FirstOrDefault(s =>
                        rx is not null ? rx.IsMatch(s) : s.Contains(query, StringComparison.OrdinalIgnoreCase));
                    if (snippet is not null && snippet.Length > 160) snippet = snippet[..160] + "...";
                    hits.Add(new JsonObject { ["name"] = e.Name, ["type"] = e.Type, ["snippet"] = snippet });
                }
            }
            catch { }
        }

        return new JsonObject
        {
            ["query"] = query,
            ["scanned"] = scanned,
            ["count"] = hits.Count,
            ["hits"] = hits
        };
    }

    /// <summary>
    /// Walks transitive EBX dependencies of <paramref name="rootEbxName"/> (plus linked RES and Texture/Mesh chunks)
    /// and adds every dependency not already present in <paramref name="targetBundleName"/> (or globally loaded bundles).
    /// </summary>
    public JsonObject BundleAddWithDeps(string rootEbxName, string targetBundleName, int maxAssets = 100, bool dryRun = false)
    {
        m_ws.RequireGame();
        AiProject proj = m_ws.RequireProject();
        if (!dryRun) m_ws.PushUndoCheckpoint();

        int targetBundleId = m_ws.ResolveBundleIds(new[] { targetBundleName }).First();
        HashSet<int> alwaysLoaded = new();
        foreach (BundleInfo b in AssetManager.EnumerateBundleInfos())
        {
            if (b.Parent.Name.Equals("Win32/globals", StringComparison.OrdinalIgnoreCase) ||
                b.Name.Contains("uidefault", StringComparison.OrdinalIgnoreCase))
            {
                alwaysLoaded.Add(b.Id);
            }
        }

        Queue<string> q = new();
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        string rootLower = rootEbxName.Trim().ToLowerInvariant();
        q.Enqueue(rootLower);
        visited.Add(rootLower);

        List<string> addedEbx = new();
        List<string> addedRes = new();
        List<string> addedChunks = new();

        while (q.Count > 0 && addedEbx.Count < maxAssets)
        {
            string cur = q.Dequeue();
            EbxAssetEntry? ve = AssetManager.GetEbxAssetEntry(cur);
            ProjectEbxEntry? pe = proj.FindEbx(cur);
            bool alreadyIn = (ve is not null && (ve.Bundles.Contains(targetBundleId) || ve.Bundles.Any(alwaysLoaded.Contains))) ||
                             (pe is not null && pe.AddedBundles.Contains(targetBundleName, StringComparer.OrdinalIgnoreCase));

            if (!alreadyIn)
            {
                addedEbx.Add(cur);
                if (!dryRun)
                {
                    ProjectEbxEntry target = proj.GetOrCreateEbx(cur, ve is null);
                    if (!target.AddedBundles.Contains(targetBundleName, StringComparer.OrdinalIgnoreCase))
                    {
                        target.AddedBundles.Add(targetBundleName);
                    }
                }
            }

            // Linked RES by same name
            ResAssetEntry? vr = AssetManager.GetResAssetEntry(cur);
            ProjectResEntry? pr = proj.FindRes(cur);
            if (vr is not null || pr is not null)
            {
                bool resIn = (vr is not null && vr.Bundles.Contains(targetBundleId)) ||
                             (pr is not null && pr.AddedBundles.Contains(targetBundleName, StringComparer.OrdinalIgnoreCase));
                if (!resIn)
                {
                    addedRes.Add(cur);
                    if (!dryRun)
                    {
                        ProjectResEntry tr = proj.GetOrCreateRes(cur, vr is null);
                        if (vr is not null && tr.ResType == 0)
                        {
                            tr.ResType = (uint)vr.ResType;
                            tr.ResTypeName = vr.ResType.ToString();
                            tr.ResRid = vr.ResRid;
                            tr.ResMetaHex = Convert.ToHexString(vr.ResMeta);
                        }
                        if (!tr.AddedBundles.Contains(targetBundleName, StringComparer.OrdinalIgnoreCase))
                        {
                            tr.AddedBundles.Add(targetBundleName);
                        }
                    }
                }
                // Check Texture/Mesh chunk
                try
                {
                    (byte[] rData, uint rType, _, _, _) = m_ws.LoadRes(cur);
                    List<Guid> cids = new();
                    if ((ResourceType)rType == ResourceType.Texture && rData.Length >= FrostbiteTextureHeader.ResSize2014)
                    {
                        Guid cid = TextureCodec.ParseHeader(rData).ChunkId;
                        if (cid != Guid.Empty) cids.Add(cid);
                    }
                    else if ((ResourceType)rType == ResourceType.MeshSet || (ResourceType)rType == ResourceType.AtlasTexture)
                    {
                        cids.AddRange(MeshSetCodec.FindReferencedChunkIds(rData, m_ws.ChunkExists));
                    }
                    foreach (Guid cid in cids)
                    {
                        ChunkAssetEntry? vc = AssetManager.GetChunkAssetEntry(cid);
                        ProjectChunkEntry? pc = proj.FindChunk(cid);
                        // Global superbundle-only chunks (e.g. Win32/installedchunks) are not members of individual bundles.
                        bool isSuperBundleOnly = vc is not null && vc.Bundles.Count == 0 && vc.SuperBundleInstallChunks.Count > 0;
                        bool cIn = isSuperBundleOnly ||
                                   (vc is not null && vc.Bundles.Contains(targetBundleId)) ||
                                   (pc is not null && pc.AddedBundles.Contains(targetBundleName, StringComparer.OrdinalIgnoreCase));
                        if (!cIn && (vc is not null || pc is not null))
                        {
                            addedChunks.Add(cid.ToString("D"));
                            if (!dryRun)
                            {
                                ProjectChunkEntry tc = proj.GetOrCreateChunk(cid, vc is null);
                                if (vc is not null && tc.LogicalSize == 0)
                                {
                                    tc.LogicalOffset = vc.LogicalOffset;
                                    tc.LogicalSize = vc.LogicalSize;
                                }
                                if (!tc.AddedBundles.Contains(targetBundleName, StringComparer.OrdinalIgnoreCase))
                                {
                                    tc.AddedBundles.Add(targetBundleName);
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            try
            {
                DynamicEbxDocument doc = m_ws.LoadEbxDocument(cur);
                foreach (Guid depGuid in doc.GetExternalDependencies())
                {
                    string? depName = m_ws.ResolveEbxNameByGuid(depGuid);
                    if (depName is not null && visited.Add(depName))
                    {
                        q.Enqueue(depName);
                    }
                }
            }
            catch { }
        }

        if (!dryRun)
        {
            proj.Save();
            m_ws.NotifyChanged($"bundle_add_deps:{targetBundleName}");
        }

        return new JsonObject
        {
            ["root"] = rootLower,
            ["bundle"] = targetBundleName,
            ["dryRun"] = dryRun,
            ["addedEbxCount"] = addedEbx.Count,
            ["addedResCount"] = addedRes.Count,
            ["addedChunkCount"] = addedChunks.Count,
            ["addedEbx"] = new JsonArray(addedEbx.Take(100).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["addedRes"] = new JsonArray(addedRes.Take(100).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["addedChunks"] = new JsonArray(addedChunks.Take(100).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray())
        };
    }

    /// <summary>
    /// Audits the active AiProject against GW2 Style & Reuse Rules and Frostbite technical safety checks.
    /// </summary>
    public JsonObject AuditMod()
    {
        AiProject proj = m_ws.RequireProject();
        JsonArray errors = new();
        JsonArray warnings = new();
        JsonArray styleNotes = new();

        const string c_csbBundle = "win32/gameplay/kits/bundling/characterssharedbundleasset";
        const string c_csbNrName = "gameplay/kits/bundling/characterssharedbundleasset_networkregistry_win32";
        const string c_uiStaticBundle = "win32/_pvz/ui/flow/bundle/uidefaultstaticbundle";

        if (string.IsNullOrWhiteSpace(proj.Details.Title) || !Regex.IsMatch(proj.Details.Title, "^[A-Za-z0-9._-]+$"))
        {
            warnings.Add($"Mod title '{proj.Details.Title}' contains spaces or special characters; use alphanumeric/underscore/hyphen characters (e.g. 'PlayableGargantuar') for safest Frosty Mod Manager 1.0.6.x compatibility.");
        }

        int csbBundleId = TryResolveBundleId(c_csbBundle);
        int uiStaticBundleId = TryResolveBundleId(c_uiStaticBundle);
        bool needsCsbNrCheck = false;
        List<ProjectEbxEntry> csbNrCandidates = new();

        HashSet<string> seenPartitionGuids = new(StringComparer.OrdinalIgnoreCase);

        foreach (ProjectEbxEntry e in proj.Ebx)
        {
            string lower = e.Name.ToLowerInvariant();
            EbxAssetEntry? vanillaEbx = m_ws.IsGameLoaded ? AssetManager.GetEbxAssetEntry(lower) : null;
            string effectiveType = !string.IsNullOrEmpty(e.Type) ? e.Type : (vanillaEbx?.Type ?? string.Empty);

            // Check EBX/RES pairing whenever a TextureAsset EBX is added to extra bundles (even if unmodified).
            if (m_ws.IsGameLoaded && string.Equals(effectiveType, "TextureAsset", StringComparison.OrdinalIgnoreCase) &&
                (e.AddedBundles.Count > 0 || e.AddedBundleIds.Count > 0))
            {
                ResAssetEntry? vr = AssetManager.GetResAssetEntry(lower);
                ProjectResEntry? pr = proj.FindRes(lower);
                foreach (string bName in e.AddedBundles)
                {
                    int bId = TryResolveBundleId(bName);
                    bool resInBundle = (vr is not null && bId != -1 && vr.IsInBundle(bId)) ||
                                       (pr is not null && (pr.AddedBundles.Contains(bName, StringComparer.OrdinalIgnoreCase) || (bId != -1 && pr.AddedBundleIds.Contains(bId))));
                    if (!resInBundle)
                    {
                        errors.Add($"TextureAsset EBX '{e.Name}' is added to bundle '{bName}', but its matching Texture RES is missing from that bundle (will render blank/black).");
                    }
                }
            }

            if (m_ws.IsGameLoaded && csbBundleId != -1 &&
                (effectiveType is "PVZCharacterCustomizationAsset" or "PVZCharacterBlueprint" or "PVZCharacterWeaponUnlockAsset") &&
                (e.IsAdded || e.AddedBundles.Contains(c_csbBundle, StringComparer.OrdinalIgnoreCase) || e.AddedBundleIds.Contains(csbBundleId)))
            {
                if (IsEbxInBundle(proj, lower, csbBundleId, c_csbBundle))
                {
                    needsCsbNrCheck = true;
                    csbNrCandidates.Add(e);
                }
            }

            if (!e.IsModified) continue;
            JsonObject val = m_ebx.Validate(e.Name, checkRoundTrip: true);
            if (val["errors"] is JsonArray errs)
            {
                foreach (JsonNode? n in errs) errors.Add($"[{e.Name}] {n}");
            }
            if (val["warnings"] is JsonArray warns)
            {
                foreach (JsonNode? n in warns) warnings.Add($"[{e.Name}] {n}");
            }
            if (!string.IsNullOrEmpty(e.PartitionGuid) && !seenPartitionGuids.Add(e.PartitionGuid))
            {
                errors.Add($"Duplicate PartitionGuid {e.PartitionGuid} within project on '{e.Name}'.");
            }
            if (e.IsAdded && string.Equals(e.Type, "TextureAsset", StringComparison.OrdinalIgnoreCase))
            {
                styleNotes.Add($"[REUSE RULE] Added new TextureAsset '{e.Name}'. Verify no existing GW2 UI/icon/texture could be reused via gw2_find_reusable_ui or re-tinted via material/UI fill.");
            }
            if (e.IsAdded && (e.Type == "PVZCharacterCustomizationAsset" || e.Type == "PVZCharacterWeaponUnlockAsset" || e.Type == "PVZCharacterBlueprint"))
            {
                if (proj.Strings.Count == 0)
                {
                    styleNotes.Add($"[LOCALIZATION RULE] Added '{e.Name}' ({e.Type}) with no localized string overrides in project. Add ID_... keys to localization/us_loc (and keep punny GW2 tone).");
                }
            }
            if (e.IsAdded && e.Type == "ObjectVariation")
            {
                bool anyMvd = proj.Ebx.Any(x => string.Equals(x.Type, "MeshVariationDatabase", StringComparison.OrdinalIgnoreCase));
                if (!anyMvd)
                {
                    warnings.Add($"Added ObjectVariation '{e.Name}' without updating any MeshVariationDatabase; variants may fail to apply materials in-game.");
                }
            }
            if (!e.IsAdded && vanillaEbx is not null && string.Equals(effectiveType, "PVZCharacterCustomizationAsset", StringComparison.OrdinalIgnoreCase) && vanillaEbx.Bundles.Count > 1)
            {
                warnings.Add($"Modified multi-bundle vanilla kit '{e.Name}' ({vanillaEbx.Bundles.Count} bundles). Prefer cloning with ebx_duplicate into mods/<mod>/kits/... inside '{c_csbBundle}'.");
            }

            if (m_ws.IsGameLoaded && (effectiveType is "PVZTeamData" or "PVZCharacterCustomizationAsset" or "NetworkRegistryAsset"))
            {
                try
                {
                    DynamicEbxDocument doc = m_ws.LoadEbxDocument(lower);
                    if (effectiveType == "PVZTeamData")
                    {
                        AuditTeamData(proj, lower, doc, csbBundleId, c_csbBundle, errors, warnings);
                    }
                    else if (effectiveType == "PVZCharacterCustomizationAsset")
                    {
                        AuditKitAsset(proj, lower, doc, csbBundleId, c_csbBundle, uiStaticBundleId, c_uiStaticBundle, errors, warnings);
                    }
                    else if (effectiveType == "NetworkRegistryAsset")
                    {
                        AuditNetworkRegistrySpecialMode(lower, doc, warnings);
                    }
                }
                catch { }
            }
        }

        if (m_ws.IsGameLoaded && needsCsbNrCheck && csbNrCandidates.Count > 0)
        {
            AuditCsbNetworkRegistryCoverage(c_csbNrName, csbNrCandidates, errors, warnings);
        }

        foreach (ProjectResEntry r in proj.Res)
        {
            if (r.IsAdded && r.ResType == (uint)ResourceType.UITtfFontFile)
            {
                styleNotes.Add($"[STYLE RULE] Added/replaced font '{r.Name}'. Prefer reusing GW2's native fonts (Cafeteria Bold, BrianneTod, DwarvenTodcraft, House of Terror).");
            }
            if (r.IsAdded && r.ResType == (uint)ResourceType.SwfMovie)
            {
                styleNotes.Add($"[REUSE RULE] Added new SwfMovie '{r.Name}'. Prefer reusing/extending existing GW2 UIWidgetBlueprints and SwfMovies.");
            }
            if (r.IsAdded && r.AddedBundles.Count == 0 && r.AddedBundleIds.Count == 0)
            {
                warnings.Add($"Added RES '{r.Name}' is not assigned to any bundle.");
            }
        }

        foreach (ProjectChunkEntry c in proj.Chunks)
        {
            if (c.IsAdded && c.AddedBundles.Count == 0 && c.AddedBundleIds.Count == 0 && c.AddedSuperBundles.Count == 0)
            {
                warnings.Add($"Added Chunk '{c.Id}' is not assigned to any bundle or superbundle.");
            }
            if (m_ws.IsGameLoaded && !c.IsAdded && (c.AddedBundles.Count > 0 || c.AddedBundleIds.Count > 0) && Guid.TryParse(c.Id, out Guid cid))
            {
                ChunkAssetEntry? vc = AssetManager.GetChunkAssetEntry(cid);
                if (vc is not null && vc.Bundles.Count == 0 && vc.SuperBundleInstallChunks.Count > 0)
                {
                    warnings.Add($"Chunk '{c.Id}' is already a global superbundle-only chunk (bundles=[]); adding it to sub-bundles is unnecessary and can cause streaming issues.");
                }
            }
        }

        // Check for duplicate string ID hashes in overrides
        foreach (KeyValuePair<string, List<ProjectStringOverride>> kv in proj.Strings)
        {
            HashSet<string> hset = new(StringComparer.OrdinalIgnoreCase);
            foreach (ProjectStringOverride ov in kv.Value)
            {
                if (!hset.Add(ov.HashHex))
                {
                    errors.Add($"Duplicate localized string hash {ov.HashHex} in '{kv.Key}'.");
                }
            }
        }

        if (proj.Ebx.Count == 0 && proj.Res.Count == 0 && proj.Chunks.Count == 0 && proj.FsFiles.Count == 0 && proj.Strings.Count == 0)
        {
            warnings.Add("Project currently contains no modifications.");
        }

        return new JsonObject
        {
            ["passed"] = errors.Count == 0,
            ["errorCount"] = errors.Count,
            ["warningCount"] = warnings.Count,
            ["styleNoteCount"] = styleNotes.Count,
            ["errors"] = errors,
            ["warnings"] = warnings,
            ["styleNotes"] = styleNotes,
            ["counts"] = new JsonObject
            {
                ["ebx"] = proj.Ebx.Count,
                ["res"] = proj.Res.Count,
                ["chunks"] = proj.Chunks.Count,
                ["bundles"] = proj.Bundles.Count,
                ["fsFiles"] = proj.FsFiles.Count,
                ["stringDatabases"] = proj.Strings.Count,
                ["stringOverrides"] = proj.Strings.Values.Sum(v => v.Count)
            }
        };
    }

    public JsonObject AddMeshVariationEntry(string meshVariationDbEbx, string meshEbxName, uint variationAssetNameHash,
        IEnumerable<string>? textureNames = null)
    {
        m_ws.RequireProject();
        DynamicEbxDocument doc = m_ws.LoadEbxDocument(meshVariationDbEbx);
        (Guid meshPg, Guid meshIg, string meshResolved) = m_ws.ResolveEbxGuidsByName(meshEbxName)
            ?? throw new FileNotFoundException($"Mesh EBX not found: {meshEbxName}");

        JsonArray entries = EbxEditorService.EnsureArrayAtPath(doc.Instances[0].Fields, "Entries");
        JsonObject newEntry = new()
        {
            ["Mesh"] = DynamicEbxDocument.MakeExternalPointer(meshPg, meshIg, meshResolved),
            ["VariationAssetNameHash"] = variationAssetNameHash,
            ["Materials"] = new JsonArray()
        };
        entries.Add(newEntry);
        _ = doc.ToBytes(m_ws.Schema);
        m_ws.SaveEbxDocument(meshVariationDbEbx, doc);
        return new JsonObject
        {
            ["database"] = meshVariationDbEbx.ToLowerInvariant(),
            ["entryIndex"] = entries.Count - 1,
            ["mesh"] = meshResolved,
            ["variationAssetNameHash"] = variationAssetNameHash,
            ["note"] = textureNames is not null ? "Entry created; copy/patch Materials entries matching the base mesh entry's shader MaterialGuid and SurfaceShaderId via ebx_patch." : "Entry created."
        };
    }

    private int TryResolveBundleId(string bundleName)
    {
        if (!m_ws.IsGameLoaded) return -1;
        try
        {
            return m_ws.ResolveBundleIds(new[] { bundleName }).FirstOrDefault(-1);
        }
        catch
        {
            return -1;
        }
    }

    private static bool IsEbxInBundle(AiProject proj, string lowerName, int bundleId, string bundleName)
    {
        ProjectEbxEntry? pe = proj.FindEbx(lowerName);
        if (pe is not null)
        {
            if (pe.RemovedBundles.Contains(bundleName, StringComparer.OrdinalIgnoreCase) || pe.RemovedBundleIds.Contains(bundleId))
            {
                return false;
            }
            if (pe.AddedBundles.Contains(bundleName, StringComparer.OrdinalIgnoreCase) || pe.AddedBundleIds.Contains(bundleId))
            {
                return true;
            }
        }
        EbxAssetEntry? ve = AssetManager.GetEbxAssetEntry(lowerName);
        return ve is not null && bundleId != -1 && ve.IsInBundle(bundleId);
    }

    private static bool IsResInBundle(AiProject proj, string lowerName, int bundleId, string bundleName)
    {
        ProjectResEntry? pr = proj.FindRes(lowerName);
        if (pr is not null)
        {
            if (pr.RemovedBundles.Contains(bundleName, StringComparer.OrdinalIgnoreCase) || pr.RemovedBundleIds.Contains(bundleId))
            {
                return false;
            }
            if (pr.AddedBundles.Contains(bundleName, StringComparer.OrdinalIgnoreCase) || pr.AddedBundleIds.Contains(bundleId))
            {
                return true;
            }
        }
        ResAssetEntry? vr = AssetManager.GetResAssetEntry(lowerName);
        return vr is not null && bundleId != -1 && vr.IsInBundle(bundleId);
    }

    private void AuditTeamData(AiProject proj, string lower, DynamicEbxDocument doc, int csbBundleId, string csbBundle, JsonArray errors, JsonArray warnings)
    {
        if (doc.Instances.Count == 0 || doc.Instances[0].Fields["SoldierCustomization"] is not JsonArray arr) return;

        if (AssetManager.GetEbxAssetEntry(lower) is not null)
        {
            try
            {
                DynamicEbxDocument vanilla = m_ws.LoadEbxDocument(lower, fromVanillaOnly: true);
                int vanillaCount = (vanilla.Instances[0].Fields["SoldierCustomization"] as JsonArray)?.Count ?? -1;
                if (vanillaCount > 0 && arr.Count != vanillaCount)
                {
                    warnings.Add($"[{lower}] SoldierCustomization length changed ({vanillaCount} -> {arr.Count}); keeping the vanilla slot count ({vanillaCount}) avoids crashing GW2's team table.");
                }
            }
            catch { }
        }

        int firstNonSelectable = -1;
        string? firstNonSelectableName = null;
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject jo ||
                !DynamicEbxDocument.TryReadPointer(jo, out var kind, out Guid pg, out _, out _) ||
                kind != DynamicEbxDocument.PointerKind.External)
            {
                errors.Add($"[{lower}] SoldierCustomization[{i}] is not a valid external kit pointer.");
                continue;
            }
            string? kitName = m_ws.ResolveEbxNameByGuid(pg);
            if (string.IsNullOrEmpty(kitName))
            {
                errors.Add($"[{lower}] SoldierCustomization[{i}] references unresolved kit GUID {pg:D}.");
                continue;
            }
            bool isAddedKit = proj.FindEbx(kitName)?.IsAdded == true;
            try
            {
                DynamicEbxDocument kitDoc = m_ws.LoadEbxDocument(kitName);
                bool isSel = kitDoc.Instances.Count > 0 && kitDoc.Instances[0].Fields["IsSelectable"]?.GetValue<bool>() == true;
                if ((isSel || isAddedKit) && csbBundleId != -1 && !IsEbxInBundle(proj, kitName, csbBundleId, csbBundle))
                {
                    errors.Add($"[{lower}] SoldierCustomization[{i}] ('{kitName}') is not in '{csbBundle}'.");
                }
                if (!isSel && firstNonSelectable == -1)
                {
                    firstNonSelectable = i;
                    firstNonSelectableName = kitName;
                }
                else if (isSel && firstNonSelectable != -1)
                {
                    errors.Add($"[{lower}] Selectable kit '{kitName}' at SoldierCustomization[{i}] comes after non-selectable kit '{firstNonSelectableName}' at [{firstNonSelectable}]. GW2's character booth indexes selectable classes contiguously from 0; swap so all IsSelectable=true kits are [0..N-1] or selecting it will pick '{firstNonSelectableName}' (blank portraits / 'Invalid loadout').");
                }
            }
            catch { }
        }
    }

    private void AuditKitAsset(AiProject proj, string lower, DynamicEbxDocument doc, int csbBundleId, string csbBundle, int uiStaticBundleId, string uiStaticBundle, JsonArray errors, JsonArray warnings)
    {
        if (doc.Instances.Count == 0) return;
        JsonObject root = doc.Instances[0].Fields;
        bool inCsb = csbBundleId != -1 && IsEbxInBundle(proj, lower, csbBundleId, csbBundle);

        if (root["Soldier"] is not JsonObject sObj ||
            !DynamicEbxDocument.TryReadPointer(sObj, out var sKind, out Guid sPg, out _, out _) ||
            sKind != DynamicEbxDocument.PointerKind.External)
        {
            errors.Add($"[{lower}] Soldier pointer is missing or null.");
        }
        else if (m_ws.ResolveEbxNameByGuid(sPg) is string soldierName && inCsb && !IsEbxInBundle(proj, soldierName, csbBundleId, csbBundle))
        {
            errors.Add($"[{lower}] Referenced Soldier '{soldierName}' is not in '{csbBundle}'.");
        }

        if (root["VisualTable"] is not JsonObject)
        {
            errors.Add($"[{lower}] VisualTable is null. All vanilla GW2 PVZCharacterCustomizationAsset kits use a non-null CustomizationTable (use an empty UnlockParts = [] when no shared visual parts exist; null crashes the client with 0xC0000005).");
        }

        if (root["IsSelectable"]?.GetValue<bool>() == true)
        {
            string iconPath = root["UIKitIconName"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(iconPath))
            {
                warnings.Add($"[{lower}] IsSelectable is true but UIKitIconName is empty (class icon will render blank/black).");
            }
            else if (uiStaticBundleId != -1)
            {
                string iconLower = iconPath.Trim().ToLowerInvariant();
                if (AssetManager.GetEbxAssetEntry(iconLower) is not null || proj.FindEbx(iconLower) is not null)
                {
                    if (!IsEbxInBundle(proj, iconLower, uiStaticBundleId, uiStaticBundle) || !IsResInBundle(proj, iconLower, uiStaticBundleId, uiStaticBundle))
                    {
                        warnings.Add($"[{lower}] UIKitIconName '{iconPath}' EBX or RES is not in '{uiStaticBundle}' (icon may render blank/black in the booth).");
                    }
                }
            }
        }

        HashSet<string> seenAddonTables = new(StringComparer.OrdinalIgnoreCase);
        foreach (DynamicEbxInstance inst in doc.Instances)
        {
            if (inst.TypeName is "WeaponCustomizationUnlockParts" or "CustomizationUnlockParts")
            {
                JsonArray? unlocks = inst.Fields["SelectableUnlocks"] as JsonArray;
                int count = unlocks?.Count ?? 0;
                int defIdx = inst.Fields["DefaultSelectionIndex"]?.GetValue<int>() ?? 0;
                if (count > 0 && (defIdx < 0 || defIdx >= count))
                {
                    errors.Add($"[{lower}] {inst.TypeName}({inst.Id}) DefaultSelectionIndex={defIdx} is out of range [0, {count - 1}].");
                }
                if (inCsb && unlocks is not null)
                {
                    foreach (JsonNode? u in unlocks)
                    {
                        if (u is JsonObject uo &&
                            DynamicEbxDocument.TryReadPointer(uo, out var uk, out Guid upg, out _, out _) &&
                            uk == DynamicEbxDocument.PointerKind.External &&
                            m_ws.ResolveEbxNameByGuid(upg) is string unlockName &&
                            !IsEbxInBundle(proj, unlockName, csbBundleId, csbBundle))
                        {
                            errors.Add($"[{lower}] Unlock '{unlockName}' is referenced by a kit in '{csbBundle}' but is not in '{csbBundle}' (add it to AddedBundles and register in its NetworkRegistry).");
                        }
                    }
                }
            }
            else if (inst.TypeName == "WeaponVisualPair")
            {
                if (inst.Fields["AddonVisualTable"] is JsonObject avo &&
                    DynamicEbxDocument.TryReadPointer(avo, out var ak, out _, out _, out string aid) &&
                    ak == DynamicEbxDocument.PointerKind.Internal &&
                    !seenAddonTables.Add(aid))
                {
                    errors.Add($"[{lower}] Multiple WeaponVisualPair entries share the same internal AddonVisualTable instance '{aid}'. Clone a distinct CustomizationTable per pair.");
                }
            }
            else if (inst.TypeName == "GestureTable" && inst.Fields["GestureSlots"] is JsonArray slots && slots.Count > 0)
            {
                List<int> indices = new();
                foreach (JsonNode? s in slots)
                {
                    if (s is JsonObject so && so["slotIndex"] is JsonNode si)
                    {
                        indices.Add(si.GetValue<int>());
                    }
                }
                indices.Sort();
                for (int i = 0; i < indices.Count; i++)
                {
                    if (indices[i] != i)
                    {
                        warnings.Add($"[{lower}] GestureTable.GestureSlots slotIndex values [{string.Join(", ", indices)}] are not contiguous starting at 0.");
                        break;
                    }
                }
            }
        }
    }

    private void AuditNetworkRegistrySpecialMode(string lower, DynamicEbxDocument nrDoc, JsonArray warnings)
    {
        if (nrDoc.Instances.Count == 0 || nrDoc.Instances[0].Fields["Objects"] is not JsonArray objs) return;
        Dictionary<Guid, DynamicEbxDocument> cache = new();
        foreach (JsonNode? o in objs)
        {
            if (o is not JsonObject jo ||
                !DynamicEbxDocument.TryReadPointer(jo, out var kind, out Guid pg, out Guid ig, out _) ||
                kind != DynamicEbxDocument.PointerKind.External)
            {
                continue;
            }
            if (m_ws.Project?.Ebx.FirstOrDefault(e => e.IsAdded && Guid.TryParse(e.PartitionGuid, out Guid epg) && epg == pg) is null)
            {
                continue;
            }
            string? targetName = m_ws.ResolveEbxNameByGuid(pg);
            if (targetName is null) continue;
            if (!cache.TryGetValue(pg, out DynamicEbxDocument? td))
            {
                td = m_ws.LoadEbxDocument(targetName);
                cache[pg] = td;
            }
            DynamicEbxInstance? inst = td.Instances.FirstOrDefault(i => i.ExportedGuid == ig);
            if (inst is not null && string.Equals(inst.TypeName, "SpecialModeComponentData", StringComparison.Ordinal))
            {
                warnings.Add($"[{lower}] Registers SpecialModeComponentData ({targetName}#{ig:D}); vanilla GW2 excludes SpecialModeComponentData from NetworkRegistryAsset.");
            }
        }
    }

    private void AuditCsbNetworkRegistryCoverage(string csbNrName, List<ProjectEbxEntry> candidates, JsonArray errors, JsonArray warnings)
    {
        if (AssetManager.GetEbxAssetEntry(csbNrName) is null) return;
        try
        {
            DynamicEbxDocument nrDoc = m_ws.LoadEbxDocument(csbNrName);
            JsonArray? objs = nrDoc.Instances.Count > 0 ? nrDoc.Instances[0].Fields["Objects"] as JsonArray : null;
            if (objs is null) return;
            HashSet<(Guid, Guid)> registered = new();
            foreach (JsonNode? o in objs)
            {
                if (o is JsonObject jo &&
                    DynamicEbxDocument.TryReadPointer(jo, out var kind, out Guid pg, out Guid ig, out _) &&
                    kind == DynamicEbxDocument.PointerKind.External)
                {
                    registered.Add((pg, ig));
                }
            }
            foreach (ProjectEbxEntry cand in candidates)
            {
                DynamicEbxDocument doc = m_ws.LoadEbxDocument(cand.Name);
                if (doc.Instances.Count == 0) continue;
                string rootType = doc.Instances[0].TypeName;
                if (!registered.Contains((doc.PartitionGuid, doc.PrimaryInstanceGuid)))
                {
                    warnings.Add($"[{cand.Name}] Added/cross-bundled {rootType} in characterssharedbundleasset is not registered in '{csbNrName}' ({doc.PartitionGuid:D}#{doc.PrimaryInstanceGuid:D}); dedicated server/client replication may fail.");
                }
                if (rootType == "PVZCharacterBlueprint")
                {
                    DynamicEbxInstance? ce = doc.Instances.FirstOrDefault(i => i.IsExported && i.TypeName == "PVZCharacterEntityData");
                    if (ce is not null && !registered.Contains((doc.PartitionGuid, ce.ExportedGuid)))
                    {
                        warnings.Add($"[{cand.Name}] PVZCharacterEntityData ({doc.PartitionGuid:D}#{ce.ExportedGuid:D}) is not registered in '{csbNrName}'.");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add($"Failed to inspect '{csbNrName}' for coverage: {ex.Message}");
        }
    }
}
