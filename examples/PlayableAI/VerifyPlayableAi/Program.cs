using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Frosty.Ai.Core.Ebx;
using Frosty.Ai.Core.Gw2;
using Frosty.Ai.Core.Mod;
using Frosty.Ai.Core.Workspace;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Utils;

namespace VerifyPlayableAi;

internal static class Program
{
    private const string CsbBundle = "win32/gameplay/kits/bundling/characterssharedbundleasset";
    private const string WsbBundle = "win32/gameplay/weapons/bundling/weaponssharedbundleasset";
    private const string CsbNr = "gameplay/kits/bundling/characterssharedbundleasset_networkregistry_win32";
    private const string WsbNr = "gameplay/weapons/bundling/weaponssharedbundleasset_networkregistry_win32";

    private static readonly JsonSerializerOptions s_jPretty = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonSerializerOptions s_jCompact = new()
    {
        WriteIndented = false,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static string? GetArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static bool HasFlag(string[] args, string name)
        => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static float AsFloat(JsonNode? n, float fallback = 0f)
    {
        if (n == null) return fallback;
        return float.TryParse(n.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    private static int AsInt(JsonNode? n, int fallback = 0)
    {
        if (n == null) return fallback;
        return int.TryParse(n.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    private static bool AsBool(JsonNode? n, bool fallback = false)
    {
        if (n == null) return fallback;
        return bool.TryParse(n.ToString(), out var v) ? v : fallback;
    }

    public static int Main(string[] args)
    {
        if (HasFlag(args, "--help") || HasFlag(args, "-h"))
        {
            Console.WriteLine("Usage: VerifyPlayableAi --game <GW2Dir> --project <ProjectDir> [--base-dir <CacheDir>] [--out <OutFbmod>] [--format v5|v6|both] [--apply-to <TempModDataDir>] [--audit-json <Path>]");
            return 0;
        }

        string gameDir = GetArg(args, "--game") ?? @"C:\Program Files (x86)\Steam\steamapps\common\PVZGW2";
        string baseDir = GetArg(args, "--base-dir") ?? Environment.CurrentDirectory;
        string projDir = GetArg(args, "--project") ?? Path.GetFullPath("Mods/PlayableAI");
        string? outPath = GetArg(args, "--out");
        string format = GetArg(args, "--format") ?? "both";
        string? applyTo = GetArg(args, "--apply-to");
        string? auditJsonPath = GetArg(args, "--audit-json");

        int failures = 0;
        void Check(bool ok, string msg)
        {
            if (!ok)
            {
                failures++;
                Console.WriteLine("  FAIL: " + msg);
            }
        }

        var ws = new ModWorkspace();
        ws.LoadGame(gameDir, baseDir);
        ws.OpenProject(projDir);
        var proj = ws.RequireProject();
        var ebxSvc = new EbxEditorService(ws);
        var gw2Svc = new Gw2AssistantService(ws, ebxSvc);
        var modSvc = new ModBuilderService(ws);

        Console.WriteLine($"PROJECT {proj.Details.Title} v{proj.Details.Version} | EBX={proj.Ebx.Count} RES={proj.Res.Count} Chunks={proj.Chunks.Count} Strings={proj.Strings.Values.Sum(l => l.Count)}");

        int csbId = ws.ResolveBundleIds(new[] { CsbBundle }).First();
        int wsbId = ws.ResolveBundleIds(new[] { WsbBundle }).First();
        var allEbx = AssetManager.EnumerateEbxAssetEntries().ToList();
        var vanByGuid = new Dictionary<Guid, string>(allEbx.Count);
        var vanByName = new Dictionary<string, (Guid Pg, string Type)>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in allEbx)
        {
            vanByGuid.TryAdd(e.Guid, e.Name);
            vanByName.TryAdd(e.Name, (e.Guid, e.Type ?? ""));
        }
        var projByName = proj.Ebx.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        var allByGuid = new Dictionary<Guid, string>(vanByGuid);
        var loadedDocs = new Dictionary<string, DynamicEbxDocument>(StringComparer.OrdinalIgnoreCase);

        DynamicEbxDocument LoadDoc(string name)
        {
            if (loadedDocs.TryGetValue(name, out var cached)) return cached;
            bool isModOrAdd = projByName.TryGetValue(name, out var pe) && (pe.IsAdded || pe.IsModified);
            var d = ws.LoadEbxDocument(name, fromVanillaOnly: !isModOrAdd);
            loadedDocs[name] = d;
            return d;
        }

        foreach (var pe in proj.Ebx.Where(e => e.IsAdded))
        {
            var d = LoadDoc(pe.Name);
            allByGuid[d.PartitionGuid] = pe.Name;
        }

        bool IsInBundle(string assetName, int bundleId, string bundleName)
        {
            var ve = AssetManager.GetEbxAssetEntry(assetName);
            if (ve != null && ve.IsInBundle(bundleId)) return true;
            if (projByName.TryGetValue(assetName, out var pe) &&
                pe.AddedBundles.Any(b => b.Equals(bundleName, StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        string RefAssetName(JsonNode? r)
        {
            if (r is JsonObject o && o["$ref"]?.ToString() == "external" && Guid.TryParse(o["partitionGuid"]?.ToString(), out var pg))
                return allByGuid.TryGetValue(pg, out var nm) ? nm : pg.ToString();
            return "";
        }

        // 1. Round-trip Validate all added/modified EBX
        int valOk = 0, valFail = 0;
        foreach (var pe in proj.Ebx.Where(e => e.IsAdded || e.IsModified))
        {
            try
            {
                var vr = ebxSvc.Validate(pe.Name, checkRoundTrip: true);
                if (AsBool(vr["valid"])) valOk++;
                else
                {
                    valFail++;
                    Console.WriteLine($"  VAL_FAIL {pe.Name}: {vr.ToJsonString(s_jCompact)}");
                }
            }
            catch (Exception ex)
            {
                valFail++;
                Console.WriteLine($"  VAL_EXC {pe.Name}: {ex.Message}");
            }
        }
        Console.WriteLine($"VALIDATE ok={valOk}, fail={valFail}");
        Check(valFail == 0, $"EBX validation failures: {valFail}");

        // 2. GW2 Audit
        var audit = gw2Svc.AuditMod();
        bool auditPassed = AsBool(audit["passed"]);
        int auditErr = AsInt(audit["errorCount"]);
        int auditWarn = AsInt(audit["warningCount"]);
        int auditStyle = AsInt(audit["styleNoteCount"]);
        Console.WriteLine($"AUDIT passed={auditPassed}, errors={auditErr}, warnings={auditWarn}, styleNotes={auditStyle}");
        if (audit["warnings"] is JsonArray wa)
            foreach (var w in wa) Console.WriteLine("  AUDIT_WARN: " + w);
        if (audit["errors"] is JsonArray ea)
            foreach (var e in ea) Console.WriteLine("  AUDIT_ERR: " + e);
        if (!string.IsNullOrEmpty(auditJsonPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(auditJsonPath))!);
            File.WriteAllText(auditJsonPath, audit.ToJsonString(s_jPretty));
        }
        Check(auditPassed && auditErr == 0 && auditStyle == 0, $"GW2 audit failed (err={auditErr}, style={auditStyle})");

        // 3. Reference audit (DataContainerAsset traps, missing external, dangling internal, Guid.Empty, peashooterinput)
        Guid aimPg = vanByName["gameplay/weapons/common/aim_default_nozoom"].Pg;
        var aimDoc = ws.LoadEbxDocument("gameplay/weapons/common/aim_default_nozoom", true);
        Guid aimBadIg = aimDoc.PrimaryInstanceGuid;
        Guid aimGoodIg = aimDoc.Instances.First(i => i.IsExported && i.TypeName == "SoldierAimingSimulationData").ExportedGuid;

        Guid inpConPg = vanByName["gameplay/input2/venicesoldierinputconcepts"].Pg;
        Guid inpConGoodIg = ws.LoadEbxDocument("gameplay/input2/venicesoldierinputconcepts", true).Instances.First(i => i.IsExported && i.TypeName == "EntryInputActionMapsData").ExportedGuid;

        Guid inpMapPg = vanByName["gameplay/input2/venicesoldierinputmapping"].Pg;
        var inpMapDoc = ws.LoadEbxDocument("gameplay/input2/venicesoldierinputmapping", true);
        Guid inpMapBadIg = inpMapDoc.PrimaryInstanceGuid;
        Guid inpMapGoodIg = inpMapDoc.Instances.First(i => i.IsExported && i.TypeName == "InputActionMappingsData").ExportedGuid;

        var peaInputPgs = allEbx.Where(x => x.Name.Contains("peashooterinput", StringComparison.OrdinalIgnoreCase)).Select(x => x.Guid).ToHashSet();

        int badDca = 0, missingExt = 0, danglingInt = 0, emptyGuid = 0, peaInSoldiers = 0, peaInOther = 0;
        var extInstCache = new Dictionary<Guid, HashSet<Guid>>();
        bool ExtInstanceExists(Guid pg, Guid ig)
        {
            if (!allByGuid.TryGetValue(pg, out var nm)) return false;
            if (!extInstCache.TryGetValue(pg, out var set))
            {
                var td = LoadDoc(nm);
                set = td.Instances.Where(i => i.IsExported && i.ExportedGuid != Guid.Empty).Select(i => i.ExportedGuid).ToHashSet();
                set.Add(td.PrimaryInstanceGuid);
                extInstCache[pg] = set;
            }
            return set.Contains(ig);
        }

        foreach (var pe in proj.Ebx.Where(e => e.IsAdded || e.IsModified))
        {
            var d = LoadDoc(pe.Name);
            bool isSoldier = pe.Name.Contains("/soldiers/", StringComparison.OrdinalIgnoreCase);
            var localIds = d.Instances.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            void Walk(JsonNode? n, string ownerType)
            {
                if (n is JsonObject o)
                {
                    string? rk = o["$ref"]?.ToString();
                    if (rk == "internal")
                    {
                        string? id = o["id"]?.ToString();
                        if (string.IsNullOrEmpty(id) || !localIds.Contains(id))
                        {
                            danglingInt++;
                            Console.WriteLine($"  DANGLING_INT {pe.Name} ({ownerType}) -> {id}");
                        }
                    }
                    else if (rk == "external")
                    {
                        bool okP = Guid.TryParse(o["partitionGuid"]?.ToString(), out var pg);
                        bool okI = Guid.TryParse(o["instanceGuid"]?.ToString(), out var ig);
                        if (!okP || !okI || pg == Guid.Empty || ig == Guid.Empty)
                        {
                            emptyGuid++;
                            Console.WriteLine($"  EMPTY_GUID {pe.Name} ({ownerType})");
                            return;
                        }
                        if ((pg == aimPg && ig == aimBadIg) || (pg == inpMapPg && ig == inpMapBadIg))
                        {
                            if (ownerType != "NetworkRegistryAsset")
                            {
                                badDca++;
                                Console.WriteLine($"  BAD_DCA {pe.Name} ({ownerType}) -> {pg}#{ig}");
                            }
                        }
                        if (peaInputPgs.Contains(pg))
                        {
                            if (isSoldier) peaInSoldiers++;
                            else if (ownerType != "NetworkRegistryAsset") peaInOther++;
                        }
                        if (ownerType != "NetworkRegistryAsset")
                        {
                            if (!allByGuid.ContainsKey(pg))
                            {
                                missingExt++;
                                Console.WriteLine($"  MISSING_EXT {pe.Name} ({ownerType}) -> {pg}#{ig}");
                            }
                            else if (projByName.TryGetValue(allByGuid[pg], out var tpe) && (tpe.IsAdded || tpe.IsModified) && !ExtInstanceExists(pg, ig))
                            {
                                missingExt++;
                                Console.WriteLine($"  MISSING_EXT_INST {pe.Name} ({ownerType}) -> {allByGuid[pg]}#{ig}");
                            }
                        }
                    }
                    foreach (var kv in o) Walk(kv.Value, ownerType);
                }
                else if (n is JsonArray a)
                {
                    foreach (var x in a) Walk(x, ownerType);
                }
            }
            foreach (var inst in d.Instances) Walk(inst.Fields, inst.TypeName);
        }
        bool veniceInputInProj = proj.Ebx.Any(e => e.Name.Contains("venicesoldierinput", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine($"REFS DataContainerAsset={badDca}, MISSING={missingExt}, danglingInternal={danglingInt}, emptyGuid={emptyGuid}, peaInputInSoldiers={peaInSoldiers}, peaInputInOther={peaInOther}, veniceInProj={veniceInputInProj}");
        Check(badDca == 0 && missingExt == 0 && danglingInt == 0 && emptyGuid == 0 && peaInSoldiers == 0 && !veniceInputInProj, "Reference audit failed");

        // 4. NetworkRegistryAsset big-endian sort & duplicate check
        HashSet<(Guid, Guid)> CheckNr(string label, string nrName)
        {
            var d = LoadDoc(nrName);
            var objs = (JsonArray)d.Instances[0].Fields["Objects"]!;
            var set = new HashSet<(Guid, Guid)>();
            int ooo = 0, dups = 0;
            Guid? prevIg = null;
            foreach (var o in objs)
            {
                var jo = (JsonObject)o!;
                Guid pg = Guid.Parse(jo["partitionGuid"]!.ToString());
                Guid ig = Guid.Parse(jo["instanceGuid"]!.ToString());
                if (!set.Add((pg, ig))) dups++;
                if (prevIg.HasValue && prevIg.Value.CompareToBigEndian(ig) > 0) ooo++;
                prevIg = ig;
            }
            Console.WriteLine($"{label} NR total={objs.Count}, ooo={ooo}, dups={dups}");
            Check(ooo == 0 && dups == 0, $"{label} NR sort/dup failure (ooo={ooo}, dups={dups})");
            return set;
        }
        var csbNrSet = CheckNr("CSB", CsbNr);
        var wsbNrSet = CheckNr("WSB", WsbNr);

        // 5. All 34 soldiers check
        var soldierEntries = proj.Ebx.Where(e => e.IsAdded && e.Name.Contains("/soldiers/mp", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.Name).ToList();
        int badAim = 0, badHp = 0, badNr = 0, badCam = 0, badInput = 0, badForb = 0, badPhysMis = 0, badCpm = 0, badPhysTune = 0;
        foreach (var se in soldierEntries)
        {
            var d = LoadDoc(se.Name);
            var ent = d.Instances.First(i => i.TypeName == "PVZCharacterEntityData");
            var weps = d.Instances.FirstOrDefault(i => i.TypeName == "PVZCharacterWeaponsComponentData");
            var hp = d.Instances.FirstOrDefault(i => i.TypeName == "PVZCharacterHealthComponentData");
            var cam = d.Instances.FirstOrDefault(i => i.TypeName == "PVZCharacterCameraComponentData");

            if (weps != null)
            {
                var dac = weps.Fields["DefaultAimingController"] as JsonObject;
                if (dac == null || dac["$ref"]?.ToString() != "external" ||
                    (Guid.Parse(dac["partitionGuid"]!.ToString()) == aimPg && Guid.Parse(dac["instanceGuid"]!.ToString()) != aimGoodIg))
                {
                    badAim++;
                    Console.WriteLine($"  BAD_AIM {se.Name}");
                }
            }
            if (hp != null && Math.Abs(AsFloat(hp.Fields["MaxHealth"]) - AsFloat(ent.Fields["MaxHealth"])) > 0.01f)
            {
                badHp++;
                Console.WriteLine($"  BAD_HP {se.Name}");
            }
            foreach (var inst in d.Instances.Where(i => i.IsExported && i.ExportedGuid != Guid.Empty && i.TypeName != "SpecialModeComponentData"))
            {
                if (!csbNrSet.Contains((d.PartitionGuid, inst.ExportedGuid)))
                {
                    badNr++;
                    Console.WriteLine($"  BAD_NR {se.Name} [{inst.TypeName}] {inst.ExportedGuid}");
                }
            }
            if (cam != null)
            {
                var cams = ((JsonArray)cam.Fields["Cameras"]!).Select(r => d.Instances.First(i => i.Id == r!["id"]!.ToString())).ToList();
                var targets = cams.Where(i => i.TypeName == "PVZTargetCameraData").ToList();
                if (targets.Count < 3 || Math.Abs(AsFloat(targets[0].Fields["TargetRotationOffset"]) - 180f) > 0.1f || !AsBool(targets[0].Fields["KeepTargetPitch"]))
                {
                    badCam++;
                    Console.WriteLine($"  BAD_CAM {se.Name} targets={targets.Count}");
                }
            }
            foreach (var pe in d.Instances.Where(i => i.TypeName == "PlayerEntryComponentData"))
            {
                var ic = pe.Fields["InputConceptDefinition"] as JsonObject;
                var im = pe.Fields["InputMapping"] as JsonObject;
                bool okIc = ic != null && Guid.Parse(ic["partitionGuid"]!.ToString()) == inpConPg && Guid.Parse(ic["instanceGuid"]!.ToString()) == inpConGoodIg;
                bool okIm = im != null && Guid.Parse(im["partitionGuid"]!.ToString()) == inpMapPg && Guid.Parse(im["instanceGuid"]!.ToString()) == inpMapGoodIg;
                if (!okIc || !okIm) { badInput++; Console.WriteLine($"  BAD_INPUT {se.Name}"); }
                if (AsBool(pe.Fields["ForbiddenForHuman"])) { badForb++; Console.WriteLine($"  BAD_FORB {se.Name}"); }
            }
            string entPhys = RefAssetName(ent.Fields["CharacterPhysics"]);
            foreach (var pb in d.Instances.Where(i => i.TypeName == "CharacterPhysicsBodyData" && i.Fields.ContainsKey("CharacterPhysics")))
            {
                string pbPhys = RefAssetName(pb.Fields["CharacterPhysics"]);
                if (!entPhys.Equals(pbPhys, StringComparison.OrdinalIgnoreCase))
                {
                    badPhysMis++;
                    Console.WriteLine($"  BAD_PHYS_MIS {se.Name}: ent={entPhys} body={pbPhys}");
                }
            }
            if (!d.Instances.Any(i => i.TypeName == "PVZCharacterCustomPhysicsMotionComponentData"))
            {
                badCpm++;
                Console.WriteLine($"  BAD_CPM {se.Name}");
            }
            if (!string.IsNullOrEmpty(entPhys))
            {
                var pd = LoadDoc(entPhys);
                float mass = AsFloat(pd.Instances[0].Fields["Mass"]);
                float maxOg = pd.Instances.Where(i => i.TypeName == "OnGroundStateData").Select(i => AsFloat(i.Fields["AllowedDistanceFromGround"], 0.5f)).DefaultIfEmpty(0.5f).Max();
                if (mass > 180.01f || maxOg > 0.51f)
                {
                    badPhysTune++;
                    Console.WriteLine($"  BAD_PHYS_TUNE {se.Name}: mass={mass} ogDist={maxOg} ({entPhys})");
                }
            }
        }
        Console.WriteLine($"SOLDIERS ({soldierEntries.Count}) badAim={badAim}, badHp={badHp}, badNr={badNr}, badCam={badCam}, badInput={badInput}, badForb={badForb}, badPhysMis={badPhysMis}, badCpm={badCpm}, badPhysTune={badPhysTune}");
        Check(soldierEntries.Count == 34 && badAim + badHp + badNr + badCam + badInput + badForb + badPhysMis + badCpm + badPhysTune == 0, "Soldier check failed");

        // 6. All 34 kits & variant costume pairing check
        var bodyPairedKits = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "zombie_gargantuar", "plant_junkasaurus", "zombie_zombosscat",
            "plant_squash", "plant_sunflowerqueen", "plant_superbean",
            "plant_gigatorchwood", "gnome_base", "zombie_browncoat", "zombie_goat"
        };
        var kitEntries = proj.Ebx.Where(e => e.IsAdded && e.Name.Contains("/kits/", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.Name).ToList();
        int emptyWvt = 0, nullVt = 0, dupAvt = 0, overlapBody = 0, missingPair = 0, notInCsb = 0;
        Console.WriteLine($"KITS ({kitEntries.Count}):");
        foreach (var ke in kitEntries)
        {
            var d = LoadDoc(ke.Name);
            if (d.Instances[0].TypeName != "PVZCharacterCustomizationAsset") continue;
            string kitId = Path.GetFileName(ke.Name);
            DynamicEbxInstance? GetInt(JsonNode? r) => r is JsonObject o && o["$ref"]?.ToString() == "internal"
                ? d.Instances.FirstOrDefault(i => i.Id == o["id"]!.ToString()) : null;

            bool hasVtCostume = false;
            var vt = GetInt(d.Instances[0].Fields["VisualTable"]);
            if (vt == null)
            {
                nullVt++;
                Console.WriteLine($"  NULL_VT {kitId}");
            }
            int vtPartsCount = 0;
            if (vt?.Fields["UnlockParts"] is JsonArray vups)
            {
                vtPartsCount = vups.Count;
                foreach (var upRef in vups)
                {
                    var up = GetInt(upRef)!;
                    if (up.Fields["UICategorySid"]?.ToString() == "ID_M_CUST_CATEGORY_COSTUME") hasVtCostume = true;
                    foreach (var u in (JsonArray)up.Fields["SelectableUnlocks"]!)
                    {
                        string rn = RefAssetName(u);
                        if (!string.IsNullOrEmpty(rn) && !IsInBundle(rn, csbId, CsbBundle)) { notInCsb++; Console.WriteLine($"  NOT_IN_CSB {kitId}: {rn}"); }
                    }
                }
            }

            var s0Weapons = new List<string>();
            var wt = GetInt(d.Instances[0].Fields["WeaponTable"]);
            if (wt?.Fields["UnlockParts"] is JsonArray wups)
            {
                foreach (var upRef in wups)
                {
                    var up = GetInt(upRef)!;
                    bool isS0 = up.Fields["WeaponSlot"]?.ToString() == "WeaponSlot_0";
                    foreach (var u in (JsonArray)up.Fields["SelectableUnlocks"]!)
                    {
                        string rn = RefAssetName(u);
                        if (isS0) s0Weapons.Add(rn);
                        if (!string.IsNullOrEmpty(rn) && !IsInBundle(rn, csbId, CsbBundle)) { notInCsb++; Console.WriteLine($"  NOT_IN_CSB {kitId}: {rn}"); }
                    }
                }
            }

            var seenAvt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pairedMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var wvt = GetInt(d.Instances[0].Fields["WeaponVisualTable"]);
            if (wvt != null)
            {
                var vus = (JsonArray)wvt.Fields["VisualUnlocks"]!;
                if (vus.Count == 0) { emptyWvt++; Console.WriteLine($"  EMPTY_WVT {kitId}"); }
                foreach (var pRef in vus)
                {
                    var pair = GetInt(pRef)!;
                    string wn = RefAssetName(pair.Fields["Weapon"]);
                    string avtId = pair.Fields["AddonVisualTable"]!["id"]!.ToString();
                    if (!seenAvt.Add(avtId)) { dupAvt++; Console.WriteLine($"  DUP_AVT {kitId}: {avtId}"); }
                    var avt = GetInt(pair.Fields["AddonVisualTable"])!;
                    var vis = new List<string>();
                    foreach (var upRef in (JsonArray)avt.Fields["UnlockParts"]!)
                    {
                        var up = GetInt(upRef)!;
                        foreach (var u in (JsonArray)up.Fields["SelectableUnlocks"]!)
                        {
                            string rn = RefAssetName(u);
                            vis.Add(rn);
                            if (!string.IsNullOrEmpty(rn) && !IsInBundle(rn, csbId, CsbBundle)) { notInCsb++; Console.WriteLine($"  NOT_IN_CSB {kitId}: {rn}"); }
                        }
                    }
                    pairedMap[wn] = vis;
                }
            }

            if (bodyPairedKits.Contains(kitId))
            {
                if (hasVtCostume) { overlapBody++; Console.WriteLine($"  OVERLAP_BODY {kitId}"); }
                foreach (var w in s0Weapons)
                    if (!pairedMap.TryGetValue(w, out var vl) || vl.Count == 0) { missingPair++; Console.WriteLine($"  MISSING_PAIR {kitId}: {w}"); }
                if (kitId is "plant_junkasaurus" or "zombie_zombosscat" or "zombie_gargantuar")
                    Check(vt != null && vtPartsCount == 0, $"{kitId} should have non-null empty VisualTable (UnlockParts.Count == 0)");
                Console.WriteLine($"  PAIRED {kitId,-22} vtParts={vtPartsCount} s0={s0Weapons.Count} wvt={pairedMap.Count} | " +
                    string.Join(" ; ", s0Weapons.Select(w => $"{Path.GetFileName(w)}=>[{string.Join(",", pairedMap.GetValueOrDefault(w, new()).Select(Path.GetFileName))}]")));
            }
            else if (hasVtCostume && pairedMap.Values.SelectMany(x => x).Any(v => v.Contains("/body/") || v.Contains("/costume/")))
            {
                overlapBody++;
                Console.WriteLine($"  UNEXPECTED_OVERLAP_BODY {kitId}");
            }
        }
        Console.WriteLine($"KITS_SUMMARY nullVt={nullVt}, emptyWvt={emptyWvt}, dupAvt={dupAvt}, overlapBody={overlapBody}, missingPair={missingPair}, notInCsb={notInCsb}");
        Check(kitEntries.Count == 34 && nullVt + emptyWvt + dupAvt + overlapBody + missingPair + notInCsb == 0, "Kit check failed");

        // 7. All 9 jump weapons + 4 Imitater polymorph weapons
        string[] jumpBps =
        {
            "gameplay/weapons/ai/zombie/gargantuar/gargantuarjump",
            "gameplay/weapons/ai/zombie/allstar/ai_allstarjump/ai_allstarjump",
            "gameplay/weapons/ai/zombie/discozombie/ai_discojump/discojump",
            "gameplay/weapons/ai/zombie/futureimp/highjump/futureimphighjump_weapon",
            "gameplay/weapons/ai/zombie/roboassault/jetpackjump/roboassaultjetpackjump_weapon",
            "gameplay/weapons/ai/zombie/karateminion/karatehighjump/karatehighjump_weapon",
            "gameplay/weapons/ai/zombie/zensensei/highjump/zensenseihighjump_weapon",
            "gameplay/weapons/chomper/burrow/deliverychomperjump/deliverychomperjump",
            "gameplay/weapons/racegoatjump"
        };
        int badJumps = 0;
        Console.WriteLine($"JUMPS ({jumpBps.Length}):");
        foreach (var jp in jumpBps)
        {
            var d = LoadDoc(jp);
            var wd = d.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
            var activeCompIds = ((JsonArray)wd.Fields["Components"]!).Select(r => r!["id"]!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var activeComps = d.Instances.Where(i => activeCompIds.Contains(i.Id)).ToList();
            bool hasSm = activeComps.Any(i => i.TypeName == "SpecialModeWeaponComponentData");
            var ba = activeComps.FirstOrDefault(i => i.TypeName == "BuffApplicatorComponentData");
            var ws0 = (wd.Fields["WeaponStates"] as JsonArray)?[0] as JsonObject;
            bool sd = AsBool(ws0?["SkipDeployAnimation"], true);
            bool sf = AsBool(ws0?["SkipFireAnimation"], true);
            var wf = d.Instances.FirstOrDefault(i => i.TypeName == "PVZWeaponFiringData");
            var ff = d.Instances.FirstOrDefault(i => i.TypeName == "FiringFunctionData");
            float dep = AsFloat(wf?.Fields["DeployTime"]);
            float react = AsFloat(wf?.Fields["ReactivateCooldownTime"]);
            float rel = AsFloat((ff?.Fields["FireLogic"] as JsonObject)?["ReloadTime"]);
            string buffName = RefAssetName(ba?.Fields["Buff"]);
            bool onFire = AsBool(ba?.Fields["ApplyOnWeaponFire"]);
            bool buffOk = false;
            bool buffInWsb = false;
            bool buffInNr = true;
            bool buffHasSm = false;
            if (!string.IsNullOrEmpty(buffName))
            {
                var bd = LoadDoc(buffName);
                var activeEffIds = ((JsonArray)bd.Instances[0].Fields["BuffEffects"]!).Select(r => r!["id"]!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                buffOk = bd.Instances.Any(i => activeEffIds.Contains(i.Id) && i.TypeName == "LaunchBuffEffectData");
                buffHasSm = bd.Instances.Any(i => activeEffIds.Contains(i.Id) && i.TypeName == "SpecialModeBuffEffectData");
                buffInWsb = IsInBundle(buffName, wsbId, WsbBundle);
                if (projByName.TryGetValue(buffName, out var bpe) && bpe.IsAdded)
                    buffInNr = wsbNrSet.Contains((bd.PartitionGuid, bd.PrimaryInstanceGuid));
            }
            bool ok = ba != null && onFire && !sd && !sf && !hasSm && Math.Abs(react) < 0.001f && buffOk && !buffHasSm && buffInWsb && buffInNr;
            if (!ok) badJumps++;
            Console.WriteLine($"  {(ok ? "OK  " : "FAIL")} {Path.GetFileName(jp),-30} sm={hasSm} sd={sd} sf={sf} dep={dep} react={react} rel={rel} buff={Path.GetFileName(buffName)} launch={buffOk} bSm={buffHasSm} wsb={buffInWsb} nr={buffInNr}");
        }
        Check(badJumps == 0, $"Jump weapon check failed ({badJumps})");

        string[] polyBps =
        {
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/imitatorspawnweapon_gargantuar_weapon",
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/imitatorspawnweapon_disco_weapon",
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/imitatorspawnweapon_baron_weapon",
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/imitatorspawnweapon_zensensei_weapon",
        };
        int badPolys = 0;
        foreach (var pp in polyBps)
        {
            var d = LoadDoc(pp);
            var wd = d.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
            var activeIds = ((JsonArray)wd.Fields["Components"]!).Select(r => r!["id"]!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ba = d.Instances.FirstOrDefault(i => activeIds.Contains(i.Id) && i.TypeName == "BuffApplicatorComponentData");
            var ws0 = (wd.Fields["WeaponStates"] as JsonArray)?[0] as JsonObject;
            var wf = d.Instances.FirstOrDefault(i => i.TypeName == "PVZWeaponFiringData");
            string bn = RefAssetName(ba?.Fields["Buff"]);
            bool ok = ba != null && AsBool(ba.Fields["ApplyOnWeaponFire"]) && !AsBool(ws0?["SkipDeployAnimation"], true) && !AsBool(ws0?["SkipFireAnimation"], true)
                && Math.Abs(AsFloat(wf?.Fields["ReactivateCooldownTime"])) < 0.001f && !string.IsNullOrEmpty(bn) && wsbNrSet.Contains((LoadDoc(bn).PartitionGuid, LoadDoc(bn).PrimaryInstanceGuid));
            if (!ok) { badPolys++; Console.WriteLine($"  POLY_FAIL {pp}"); }
        }
        Console.WriteLine($"POLYMORPHS ({polyBps.Length}) bad={badPolys}");
        Check(badPolys == 0, $"Polymorph check failed ({badPolys})");

        // 8. Team contiguity
        void CheckTeam(string label, string path, int expectedTotal, int expectedSel)
        {
            var d = LoadDoc(path);
            var arr = (JsonArray)d.Instances[0].Fields["SoldierCustomization"]!;
            int sel = 0;
            bool seenUnsel = false, contiguous = true;
            foreach (var r in arr)
            {
                var kd = LoadDoc(RefAssetName(r));
                bool isSel = AsBool(kd.Instances[0].Fields["IsSelectable"]);
                if (isSel) { sel++; if (seenUnsel) contiguous = false; }
                else seenUnsel = true;
            }
            Console.WriteLine($"TEAM {label} total={arr.Count} sel={sel} contiguous={contiguous}");
            Check(contiguous && arr.Count == expectedTotal && sel == expectedSel, $"Team {label} mismatch");
        }
        CheckTeam("plants", "gameplay/teams/plants", 27, 23);
        CheckTeam("zombies", "gameplay/teams/zombies", 30, 27);

        // 9. spawnclasslist & spawnscreen
        var scl = LoadDoc("ui/widget/list/spawn/spawnclasslist");
        int numDisp = AsInt(scl.Instances.First(i => i.Fields.ContainsKey("NumItemsToDisplay")).Fields["NumItemsToDisplay"]);
        var ss = LoadDoc("ui/screens/spawn/spawnscreen");
        var allLayerElemIds = ss.Instances
            .Where(i => i.TypeName == "UIElementLayerEntityData")
            .SelectMany(l => (JsonArray)l.Fields["Elements"]!)
            .Select(r => r!["id"]!.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clsArrowInsts = ss.Instances.Where(i => i.Fields.TryGetPropertyValue("InstanceName", out var nm) && nm?.ToString()?.Contains("Class", StringComparison.OrdinalIgnoreCase) == true && (nm.ToString().Contains("Arrow", StringComparison.OrdinalIgnoreCase) || nm.ToString().Contains("Hit", StringComparison.OrdinalIgnoreCase) || nm.ToString().Contains("Scroll", StringComparison.OrdinalIgnoreCase))).ToList();
        int inLayer = clsArrowInsts.Count(i => allLayerElemIds.Contains(i.Id));
        Console.WriteLine($"UI spawnclasslist.NumItemsToDisplay={numDisp}, spawnscreen class-scroll elements inLayer={inLayer}/{clsArrowInsts.Count}");
        Check(numDisp == 9 && clsArrowInsts.Count >= 4 && inLayer >= 4, "UI scroll check failed");

        // 10. Optional Build + Inspect + Apply
        if (!string.IsNullOrEmpty(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            var buildRes = modSvc.BuildMod(outPath, format);
            var bWarns = (JsonArray)buildRes["warnings"]!;
            Console.WriteLine($"BUILD format={buildRes["format"]} resourceCount={buildRes["resourceCount"]} dataBlockCount={buildRes["dataBlockCount"]} warnings={bWarns.ToJsonString(s_jCompact)}");
            Check(bWarns.Count == 0, $"Build emitted {bWarns.Count} warning(s)");

            string? v5Out = null;
            foreach (var oNode in (JsonArray)buildRes["outputs"]!)
            {
                string op = oNode!.ToString();
                if (op.EndsWith(".v5.fbmod", StringComparison.OrdinalIgnoreCase)) v5Out = op;
                long len = new FileInfo(op).Length;
                var insp = modSvc.InspectMod(op);
                var ver = (JsonObject)insp["verification"]!;
                bool valid = AsBool(ver["valid"]);
                int badCas = AsInt(ver["badCasBlocks"]);
                int shaBad = AsInt(ver["sha1Mismatches"]);
                int totCas = AsInt(ver["totalCasBlocks"]);
                int uncomp = AsInt(ver["uncompressedBlocks"]);
                Console.WriteLine($"INSPECT {Path.GetFileName(op)} size={len} valid={valid} cas={totCas} (uncomp={uncomp}) badCas={badCas} sha1Bad={shaBad}");
                Check(valid && badCas == 0 && shaBad == 0, $"Inspect failed for {op}");
            }

            if (!string.IsNullOrEmpty(applyTo))
            {
                string targetMod = v5Out ?? ((JsonArray)buildRes["outputs"]!)[0]!.ToString();
                var appRes = modSvc.ApplyMods(new[] { targetMod }, applyTo);
                Console.WriteLine($"APPLY {Path.GetFileName(targetMod)} -> status={appRes["status"]} success={appRes["success"]}");
                Check(AsBool(appRes["success"]), $"ApplyMods failed: {appRes["status"]}");
            }
        }

        Console.WriteLine(failures == 0 ? "VERIFY_PLAYABLE_AI_SUCCESS" : $"VERIFY_PLAYABLE_AI_FAILED ({failures} failures)");
        return failures == 0 ? 0 : 1;
    }
}
