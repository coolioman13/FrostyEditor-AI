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

        // 5. All 32 soldiers check (Renegade Imp & Renegade Mech removed in v1.0.5)
        var soldierEntries = proj.Ebx.Where(e => e.IsAdded && e.Name.Contains("/soldiers/mp", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.Name).ToList();
        Check(!soldierEntries.Any(e => e.Name.Contains("renegade", StringComparison.OrdinalIgnoreCase)), "Renegade Imp/Mech soldiers must not be present");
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
        Check(soldierEntries.Count == 32 && badAim + badHp + badNr + badCam + badInput + badForb + badPhysMis + badCpm + badPhysTune == 0, "Soldier check failed");

        // 6. All 32 kits & variant costume pairing check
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
        Check(kitEntries.Count == 32 && nullVt + emptyWvt + dupAvt + overlapBody + missingPair + notInCsb == 0, "Kit check failed");
        Check(!kitEntries.Any(e => e.Name.Contains("renegade", StringComparison.OrdinalIgnoreCase)), "Renegade Imp/Mech kits must not be present");

        // 6b. Verify Imitater has zero vanilla Zombie classes/variants in WeaponSlot_0 (and no Z-Mech deploys / Wolf Cluster Missile)
        {
            string[] vanZombieKits =
            {
                "gameplay/kits/zombie_imp", "gameplay/kits/zombie_superhero", "gameplay/kits/zombie_pirate",
                "gameplay/kits/zombie_swat", "gameplay/kits/zombie_engineer", "gameplay/kits/zombie_scientist",
                "gameplay/kits/zombie_allstar", "gameplay/kits/zombie_hovergoat"
            };
            var vanZombiePrimaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var zkn in vanZombieKits)
            {
                var zkd = ws.LoadEbxDocument(zkn, true);
                foreach (var up in zkd.Instances.Where(i => i.TypeName == "WeaponCustomizationUnlockParts" && i.Fields["WeaponSlot"]?.ToString() == "WeaponSlot_0"))
                    foreach (var u in (JsonArray)up.Fields["SelectableUnlocks"]!)
                        vanZombiePrimaries.Add(RefAssetName(u));
            }
            var imitDoc = LoadDoc("mods/playable_ai/kits/plant_imitator");
            int imitS0Count = 0, imitZombiePrimaries = 0, imitForbiddenAbils = 0;
            foreach (var up in imitDoc.Instances.Where(i => i.TypeName == "WeaponCustomizationUnlockParts"))
            {
                string sl = up.Fields["WeaponSlot"]?.ToString() ?? "";
                foreach (var u in (JsonArray)up.Fields["SelectableUnlocks"]!)
                {
                    string rn = RefAssetName(u);
                    if (sl == "WeaponSlot_0")
                    {
                        imitS0Count++;
                        if (vanZombiePrimaries.Contains(rn)) imitZombiePrimaries++;
                    }
                    else
                    {
                        string ufn = Path.GetFileName(rn);
                        if (ufn.EndsWith("deploy", StringComparison.OrdinalIgnoreCase) ||
                            ufn.Contains("ballform", StringComparison.OrdinalIgnoreCase) ||
                            ufn.Contains("wolfcluster", StringComparison.OrdinalIgnoreCase) ||
                            ufn.Equals("u_energyshield", StringComparison.OrdinalIgnoreCase) ||
                            ufn.Equals("u_energyshieldmood", StringComparison.OrdinalIgnoreCase) ||
                            ufn.Equals("u_basicburrow", StringComparison.OrdinalIgnoreCase) ||
                            ufn.Equals("u_sprintburrow", StringComparison.OrdinalIgnoreCase))
                            imitForbiddenAbils++;
                    }
                }
            }
            Console.WriteLine($"IMITATER s0={imitS0Count}, zombiePrimaries={imitZombiePrimaries}, forbiddenAbilities={imitForbiddenAbils}");
            Check(imitS0Count == 62 && imitZombiePrimaries == 0 && imitForbiddenAbils == 0, $"Imitater slot check failed (s0={imitS0Count}, zPrim={imitZombiePrimaries}, forb={imitForbiddenAbils})");
        }

        // 6c. Guard: never add global zero-bundle chunks to sub-bundle AddedBundles
        {
            int badGlobalChunks = 0;
            foreach (var pc in proj.Chunks.Where(c => !c.IsAdded && c.AddedBundles.Count > 0))
            {
                if (!Guid.TryParse(pc.Id, out var cid)) { badGlobalChunks++; continue; }
                var vc = AssetManager.GetChunkAssetEntry(cid);
                if (vc == null || vc.Bundles.Count == 0)
                {
                    badGlobalChunks++;
                    Console.WriteLine($"  BAD_GLOBAL_CHUNK {pc.Id} -> [{string.Join(",", pc.AddedBundles)}]");
                }
            }
            Console.WriteLine($"CHUNKS total={proj.Chunks.Count}, badGlobalSubBundle={badGlobalChunks}");
            Check(badGlobalChunks == 0, $"Global zero-bundle chunk added to sub-bundle ({badGlobalChunks})");
        }

        // Helper: 0/90 vanilla ApplyOnWeaponFire weapons place BuffApplicatorComponentData after any non-ComponentData EntityData/ObjectData
        bool NoBaAfterEntityData(DynamicEbxDocument doc, DynamicEbxInstance wd)
        {
            if (wd.Fields["Components"] is not JsonArray comps) return true;
            var byId = doc.Instances.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
            bool seenEntity = false;
            foreach (var r in comps)
            {
                string? id = r?["id"]?.ToString();
                if (string.IsNullOrEmpty(id) || !byId.TryGetValue(id, out var inst)) continue;
                bool isComp = inst.TypeName.Contains("Component", StringComparison.Ordinal);
                if (!isComp && (inst.TypeName.EndsWith("EntityData", StringComparison.Ordinal) || inst.TypeName.EndsWith("ObjectData", StringComparison.Ordinal)))
                    seenEntity = true;
                else if (seenEntity && inst.TypeName == "BuffApplicatorComponentData")
                    return false;
            }
            return true;
        }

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
            bool orderOk = NoBaAfterEntityData(d, wd);
            bool ok = ba != null && onFire && orderOk && !sd && !sf && !hasSm && Math.Abs(react) < 0.001f && buffOk && !buffHasSm && buffInWsb && buffInNr;
            if (!ok) badJumps++;
            Console.WriteLine($"  {(ok ? "OK  " : "FAIL")} {Path.GetFileName(jp),-30} sm={hasSm} ord={orderOk} sd={sd} sf={sf} dep={dep} react={react} rel={rel} buff={Path.GetFileName(buffName)} launch={buffOk} bSm={buffHasSm} wsb={buffInWsb} nr={buffInNr}");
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
        var localizedSids = proj.Strings.Values.SelectMany(l => l).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var pp in polyBps)
        {
            var d = LoadDoc(pp);
            var wd = d.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
            var activeIds = ((JsonArray)wd.Fields["Components"]!).Select(r => r!["id"]!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ba = d.Instances.FirstOrDefault(i => activeIds.Contains(i.Id) && i.TypeName == "BuffApplicatorComponentData");
            var ws0 = (wd.Fields["WeaponStates"] as JsonArray)?[0] as JsonObject;
            var wf = d.Instances.FirstOrDefault(i => i.TypeName == "PVZWeaponFiringData");
            var ff = d.Instances.FirstOrDefault(i => i.TypeName == "FiringFunctionData");
            float spawnDelay = AsFloat((ff?.Fields["Shot"] as JsonObject)?["SpawnDelay"], 99f);
            bool orderOk = NoBaAfterEntityData(d, wd);
            bool onCol = AsBool(ba?.Fields["ApplyOnCollision"]);
            bool onShk = AsBool(ba?.Fields["ApplyOnShockwave"]);
            string bn = RefAssetName(ba?.Fields["Buff"]);
            bool buffDetailsOk = false;
            if (!string.IsNullOrEmpty(bn))
            {
                var bd = LoadDoc(bn);
                var ctrl = bd.Instances.FirstOrDefault(i => i.TypeName == "PermanentBuffStateControllerData");
                var polyEff = bd.Instances.FirstOrDefault(i => i.TypeName == "PolymorphBuffEffectData");
                bool cancelNull = ctrl != null && ctrl.Fields["CancelInput"] == null;
                bool hasDispell = bd.Instances.Any(i => i.TypeName == "DispellBuffRestrictorData");
                string charName = RefAssetName(polyEff?.Fields["Character"]);
                string tplName = RefAssetName(polyEff?.Fields["Template"]);
                bool charInWsb = !string.IsNullOrEmpty(charName) && IsInBundle(charName, wsbId, WsbBundle);
                bool physInWsb = false;
                if (!string.IsNullOrEmpty(charName))
                {
                    var cd = LoadDoc(charName);
                    var cent = cd.Instances.First(i => i.TypeName == "PVZCharacterEntityData");
                    string physName = RefAssetName(cent.Fields["CharacterPhysics"]);
                    physInWsb = !string.IsNullOrEmpty(physName) && IsInBundle(physName, wsbId, WsbBundle);
                }
                bool tplAndCustOk = false;
                if (!string.IsNullOrEmpty(tplName) && IsInBundle(tplName, wsbId, WsbBundle))
                {
                    var td = LoadDoc(tplName);
                    string disp = td.Instances[0].Fields["DisplayName"]?.ToString() ?? "";
                    string custName = RefAssetName(td.Instances[0].Fields["CustomizeCharacterData"]);
                    bool dispOk = disp.StartsWith("ID_M_MOD_PAI_POLY_", StringComparison.Ordinal) && localizedSids.Contains(disp);
                    bool wepsOk = !string.IsNullOrEmpty(custName) && IsInBundle(custName, wsbId, WsbBundle);
                    if (wepsOk)
                    {
                        var cud = LoadDoc(custName);
                        foreach (var wEntry in (JsonArray)cud.Instances[0].Fields["Weapons"]!)
                        {
                            string wn = RefAssetName(wEntry?["Weapon"]);
                            if (string.IsNullOrEmpty(wn) || !IsInBundle(wn, csbId, CsbBundle) || !IsInBundle(wn, wsbId, WsbBundle))
                            { wepsOk = false; Console.WriteLine($"  POLY_WEP_BUNDLE {pp} -> {wn}"); }
                            var wdoc = LoadDoc(wn);
                            if (!csbNrSet.Contains((wdoc.PartitionGuid, wdoc.PrimaryInstanceGuid)))
                            { wepsOk = false; Console.WriteLine($"  POLY_WEP_CSBNR {pp} -> {wn}"); }
                            if (!wsbNrSet.Contains((wdoc.PartitionGuid, wdoc.PrimaryInstanceGuid)))
                            { wepsOk = false; Console.WriteLine($"  POLY_WEP_WSBNR {pp} -> {wn}"); }
                        }
                    }
                    tplAndCustOk = dispOk && wepsOk;
                    if (!dispOk) Console.WriteLine($"  POLY_DISP_FAIL {pp}: '{disp}'");
                }
                buffDetailsOk = wsbNrSet.Contains((bd.PartitionGuid, bd.PrimaryInstanceGuid))
                    && cancelNull && hasDispell && charInWsb && physInWsb && tplAndCustOk;
                if (!buffDetailsOk)
                    Console.WriteLine($"  POLY_BUFF_FAIL {pp} cancelNull={cancelNull} dispell={hasDispell} charWsb={charInWsb} physWsb={physInWsb} tplCust={tplAndCustOk}");
            }
            bool ok = ba != null && AsBool(ba.Fields["ApplyOnWeaponFire"]) && orderOk && onCol && onShk
                && Math.Abs(spawnDelay) < 0.001f && !AsBool(ws0?["SkipDeployAnimation"], true) && !AsBool(ws0?["SkipFireAnimation"], true)
                && Math.Abs(AsFloat(wf?.Fields["ReactivateCooldownTime"])) < 0.001f && buffDetailsOk;
            if (!ok) { badPolys++; Console.WriteLine($"  POLY_FAIL {pp} ord={orderOk} col={onCol} shk={onShk} sdly={spawnDelay} buffOk={buffDetailsOk}"); }
        }
        // Verify WSB MeshVariationDatabase contains the 8 cross-bundled polymorph MeshAssets
        {
            string[] expectedWsbMeshes =
            {
                "electricpolefrag02_mesh", "electricpolefrag03_mesh", "electricpolefrag04_mesh",
                "electricpolefrag05_mesh", "electricpolefrag06_mesh", "electricpolefrag07_mesh",
                "browncoat_dismemberment_armdefault_mesh", "browncoat_dismemberment_headdefault_mesh"
            };
            var wsbMvd = LoadDoc("gameplay/weapons/bundling/weaponssharedbundleasset/meshvariationdb_win32");
            var mvdMeshNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in (JsonArray)wsbMvd.Instances[0].Fields["Entries"]!)
            {
                string mn = RefAssetName(e?["Mesh"]);
                if (!string.IsNullOrEmpty(mn)) mvdMeshNames.Add(Path.GetFileName(mn));
            }
            foreach (var em in expectedWsbMeshes)
            {
                if (!mvdMeshNames.Contains(em))
                {
                    badPolys++;
                    Console.WriteLine($"  POLY_WSB_MVD_MISSING {em}");
                }
            }
        }
        Console.WriteLine($"POLYMORPHS ({polyBps.Length}) bad={badPolys}");
        Check(badPolys == 0, $"Polymorph check failed ({badPolys})");

        // 7b. v1.0.5 Ability Fixes verification (Super Goatify, Gather Sun, 5 AI warps, Trample, Shields, 3 Whirlwinds, Chili Twirl, 6 Boss Summons, Overcharge, Heal Belch)
        {
            int badFixedAbils = 0;
            // Super Goatify repointed to Rose's Psychedelic Goatify without mutating vanilla goatpsychedelic_weapon
            var sgUnlock = LoadDoc("gameplay/weapons/ai/plant/ai_sunflowerqueen/goattransform/u_hypnosunflowerqueen_supergoatify");
            string sgBpb = sgUnlock.Instances[0].Fields["WeaponBlueprintBundleReference"]?["Name"]?.ToString() ?? "";
            bool vanGoatUntouched = !projByName.TryGetValue("gameplay/weapons/rose/goat/goat_psychedelic/goatpsychedelic_weapon", out var vgp) || !vgp.IsModified;
            if (!sgBpb.Equals("weapons/goatpsychedelic_weapon_bpb", StringComparison.OrdinalIgnoreCase) || !vanGoatUntouched)
            {
                badFixedAbils++;
                Console.WriteLine($"  FIX_FAIL supergoatify bpb={sgBpb} vanUntouched={vanGoatUntouched}");
            }

            // All 14 rebuilt ApplyOnWeaponFire abilities
            var fireBuffChecks = new (string Bp, bool RequireSyncWarp)[]
            {
                ("gameplay/weapons/ai/plant/ai_sunflowerqueen/gathersun/sunflowerqueen_gathersunweapon", false),
                ("gameplay/weapons/ai/gnome/gnomesingularityteleport/singularityteleport_weapon", true),
                ("gameplay/weapons/ai/plant/superbean/teleport/laserbean_teleport_weapon", true),
                ("gameplay/weapons/ai/plant/superbean/warpdodge/superbean_dodgewarp_weapon", true),
                ("gameplay/weapons/ai/zombie/gravedigger/batwarp/ai_batwarp_weapon", true),
                ("gameplay/weapons/ai/zombie/gravedigger/hitwarpdodge/ai_hitwarpdodge", true),
                ("gameplay/weapons/ai/plant/gigatorchwood/gigatorchwoodtrample/gigatorchwoodtrampleweapon", false),
                ("gameplay/weapons/ai/gnome/gnomesingularityshield/singularityshield_weapon", false),
                ("gameplay/weapons/ai/plant/superbean/futureshield/futureshield_weapon", false),
                ("gameplay/weapons/ai/plant/superbean/futureshield/futureshieldchili_weapon", false),
                ("gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/aidiscowhirlwind", false),
                ("gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/aidiscowhirlwindinferno", false),
                ("gameplay/weapons/ai/zombie/karateminion/hurricanekick/hurricanekick_weapon", false),
                ("gameplay/weapons/ai/plant/superbean/capetwirl/capetwirlchili_weapon", false),
                ("gameplay/weapons/lasergoat/healbelch/lasergoat_weapon_healbelch", false),
            };
            foreach (var (bp, reqWarp) in fireBuffChecks)
            {
                var d = LoadDoc(bp);
                var wd = d.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
                var activeIds = ((JsonArray)wd.Fields["Components"]!).Select(r => r!["id"]!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var activeComps = d.Instances.Where(i => activeIds.Contains(i.Id)).ToList();
                bool hasSm = activeComps.Any(i => i.TypeName == "SpecialModeWeaponComponentData");
                var bas = activeComps.Where(i => i.TypeName == "BuffApplicatorComponentData").ToList();
                bool anyFire = bas.Any(b => AsBool(b.Fields["ApplyOnWeaponFire"]));
                bool anyAct = bas.Any(b => AsBool(b.Fields["ApplyOnWeaponActive"]));
                var ff = d.Instances.FirstOrDefault(i => i.TypeName == "FiringFunctionData");
                var wf = d.Instances.FirstOrDefault(i => i.TypeName == "PVZWeaponFiringData");
                int mag = AsInt((ff?.Fields["Ammo"] as JsonObject)?["MagazineCapacity"], -1);
                float rcd = AsFloat(wf?.Fields["ReactivateCooldownTime"], 0f);
                var ws0 = (wd.Fields["WeaponStates"] as JsonArray)?[0] as JsonObject;
                bool sd = AsBool(ws0?["SkipDeployAnimation"]);
                bool sf = AsBool(ws0?["SkipFireAnimation"]);
                bool buffOk = bas.Count > 0;
                foreach (var ba in bas)
                {
                    string bn = RefAssetName(ba.Fields["Buff"]);
                    var bd = LoadDoc(bn);
                    if (!IsInBundle(bn, wsbId, WsbBundle)) buffOk = false;
                    if (projByName.TryGetValue(bn, out var bpe) && bpe.IsAdded && !wsbNrSet.Contains((bd.PartitionGuid, bd.PrimaryInstanceGuid)))
                        buffOk = false;
                    if (reqWarp)
                    {
                        var wEff = bd.Instances.FirstOrDefault(i => i.TypeName == "WarpBuffEffectData");
                        bool hasTimed = bd.Instances.Any(i => i.TypeName == "TimedBuffStateControllerData");
                        if (wEff == null || !AsBool(wEff.Fields["SyncWarp"]) || !hasTimed) buffOk = false;
                    }
                }
                bool orderOk = NoBaAfterEntityData(d, wd);
                float spawnDelay = AsFloat((ff?.Fields["Shot"] as JsonObject)?["SpawnDelay"], 0f);
                bool ok = !hasSm && orderOk && anyFire && !anyAct && mag == 1 && Math.Abs(rcd) < 0.001f && Math.Abs(spawnDelay) < 0.001f && !sd && !sf && buffOk;
                if (!ok)
                {
                    badFixedAbils++;
                    Console.WriteLine($"  FIX_FAIL {Path.GetFileName(bp)} sm={hasSm} ord={orderOk} fire={anyFire} act={anyAct} mag={mag} rcd={rcd} sdly={spawnDelay} sd={sd} sf={sf} buffOk={buffOk}");
                }
            }

            // All 6 Boss Summons unlocked outside Ops waves
            string[] summonProjs =
            {
                "gameplay/weapons/ai/plant/ai_sunflowerqueen/sunfloweraid/sunfloweraid_projectile",
                "gameplay/weapons/ai/plant/ai_sunflowerqueen/sunfloweraid/hypnoshroomaid_projectile",
                "gameplay/weapons/ai/zombie/discozombie/ai_disco_backupdancers/ai_disco_backupdancers_projectile",
                "gameplay/weapons/ai/zombie/gravemancer/gravemancersummon/gravemancersummon_projectile",
                "gameplay/weapons/ai/zombie/pirategargantuar/summonpirates/summonpirates_projectile",
                "gameplay/weapons/ai/zombie/zensensei/decoycopy/decoycopy_projectile"
            };
            foreach (var sp in summonProjs)
            {
                var d = LoadDoc(sp);
                var cp = d.Instances.First(i => i.TypeName == "PVZCharacterProjectileEntityData");
                bool wave = AsBool(cp.Fields["ManagedByWaveSpawner"], true);
                float ttl = AsFloat(cp.Fields["TimeToLive"]);
                int mc = AsInt(cp.Fields["MaxCount"]);
                if (wave || ttl < 30f || mc <= 0)
                {
                    badFixedAbils++;
                    Console.WriteLine($"  SUMMON_FAIL {Path.GetFileName(sp)} wave={wave} ttl={ttl} maxCount={mc}");
                }
            }

            // Overcharge beam magazines & Yeti King Ice Storm cap
            int ocMag = AsInt((LoadDoc("gameplay/weapons/ai/plant/superbean/overcharge/overchargedbeamweapon").Instances.First(i => i.TypeName == "FiringFunctionData").Fields["Ammo"] as JsonObject)?["MagazineCapacity"]);
            int ocChiliMag = AsInt((LoadDoc("gameplay/weapons/ai/plant/superbean/overcharge/superchilibean_overcharge_weapon").Instances.First(i => i.TypeName == "FiringFunctionData").Fields["Ammo"] as JsonObject)?["MagazineCapacity"]);
            int yetiKingMag = AsInt((LoadDoc("gameplay/weapons/ai/zombie/yeti/icestorm/ai_yetikingicestorm_weapon").Instances.First(i => i.TypeName == "FiringFunctionData").Fields["Ammo"] as JsonObject)?["MagazineCapacity"]);
            if (ocMag < 20 || ocChiliMag < 20 || yetiKingMag != 1)
            {
                badFixedAbils++;
                Console.WriteLine($"  MAG_FAIL overcharge={ocMag} chiliOvercharge={ocChiliMag} yetiKingStorm={yetiKingMag}");
            }

            // v1.0.6 extra ability fixes: Chili Twirl team, Spooky Squash Fire Breath trapezoid, 5 AI lasers,
            // Energy Ball StopWhenFiredTime, Hypno Leech/Tether flags & range, short melee reach, stale melee kill flags.
            int extraChecks = 0;
            void ExtraCheck(bool cond, string msg) { extraChecks++; if (!cond) { badFixedAbils++; Console.WriteLine("  FIX_FAIL " + msg); } }
            string? FindWeaponBp(string fileName) => allEbx.FirstOrDefault(e => e.Type == "PVZCharacterWeaponBlueprint" && Path.GetFileName(e.Name).Equals(fileName, StringComparison.OrdinalIgnoreCase))?.Name;

            {
                var cw = LoadDoc("gameplay/weapons/ai/plant/superbean/capetwirl/capetwirlchili_weapon");
                var tcs = cw.Instances.Where(i => i.TypeName == "TeamComponentData").ToList();
                ExtraCheck(tcs.Count > 0 && tcs.All(t => t.Fields["TeamId"]?.ToString() == "Team2"), "capetwirlchili_weapon TeamId != Team2");
            }
            {
                const string psBuff = "mods/playable_ai/buffs/pumpkinsquash_firebreath_trapezoid";
                var psbd = LoadDoc(psBuff);
                var psw = LoadDoc("gameplay/weapons/ai/plant/pumpkinsquash/pumpkinsquash_firebreath");
                var pswd = psw.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
                var psIds = ((JsonArray)pswd.Fields["Components"]!).Select(r => r!["id"]!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                bool psNoSm = !psw.Instances.Any(i => psIds.Contains(i.Id) && i.TypeName == "SpecialModeWeaponComponentData");
                bool psHasBuff = psw.Instances.Any(i => psIds.Contains(i.Id) && i.TypeName == "BuffApplicatorComponentData" && RefAssetName(i.Fields["Buff"]).Equals(psBuff, StringComparison.OrdinalIgnoreCase));
                ExtraCheck(IsInBundle(psBuff, wsbId, WsbBundle) && wsbNrSet.Contains((psbd.PartitionGuid, psbd.PrimaryInstanceGuid)) && psNoSm && psHasBuff && NoBaAfterEntityData(psw, pswd),
                    $"pumpkinsquash_firebreath trapezoid wiring failed (noSm={psNoSm}, hasBuff={psHasBuff}, ord={NoBaAfterEntityData(psw, pswd)})");
            }
            foreach (var laserHint in new[] { "gnomekinginfinitybeam", "gnomemushroombeam", "solarcannon", "hypnosolarcannon", "overchargedbeamweapon" })
            {
                var lMatches = allEbx.Where(e => e.Type == "PVZCharacterWeaponBlueprint" && Path.GetFileName(e.Name).Contains(laserHint, StringComparison.OrdinalIgnoreCase)).ToList();
                bool anyLaser = false;
                foreach (var lm in lMatches)
                {
                    var ld = LoadDoc(lm.Name);
                    var lwd = ld.Instances.FirstOrDefault(i => i.TypeName == "LaserPVZCharacterWeaponData");
                    if (lwd == null) continue;
                    if (!projByName.TryGetValue(lm.Name, out var lpe) || !lpe.IsModified) continue;
                    anyLaser = true;
                    ExtraCheck(!AsBool(lwd.Fields.TryGetPropertyValue("RootedWeapon", out var rw) ? rw : null) &&
                               !AsBool(lwd.Fields.TryGetPropertyValue("GroundWeapon", out var gw) ? gw : null),
                        $"laser {lm.Name} still rooted/grounded");
                }
                ExtraCheck(anyLaser, $"laser weapon hint '{laserHint}' not found/modified");
            }
            {
                string? eb = FindWeaponBp("energyball_weapon");
                if (eb == null) ExtraCheck(false, "energyball_weapon not found");
                else
                {
                    var ewf = LoadDoc(eb).Instances.First(i => i.TypeName == "PVZWeaponFiringData");
                    ExtraCheck(Math.Abs(AsFloat(ewf.Fields.TryGetPropertyValue("StopWhenFiredTime", out var swf) ? swf : null)) < 0.001f, "energyball_weapon StopWhenFiredTime != 0");
                }
            }
            foreach (var tetherFn in new[] { "hypnoleech_weapon", "hypnotether_weapon" })
            {
                string? tb = FindWeaponBp(tetherFn);
                if (tb == null) ExtraCheck(false, $"{tetherFn} not found");
                else
                {
                    var tff = LoadDoc(tb).Instances.First(i => i.TypeName == "FiringFunctionData");
                    ExtraCheck(!AsBool((tff.Fields["FireLogic"] as JsonObject)?["ForceReloadActionOnFireTrigger"], true), $"{tetherFn} ForceReloadActionOnFireTrigger != false");
                }
            }
            foreach (var spr in new[] { "gameplay/weapons/common/buffs/hypnoleechspread", "gameplay/weapons/common/buffs/hypnoteatherspread" })
            {
                var sc = LoadDoc(spr).Instances.First(i => i.TypeName == "TetheredBuffStateControllerData");
                ExtraCheck(AsFloat(sc.Fields["FarDistanceThreshold"]) >= 25f && AsBool(sc.Fields["AllowOccluded"]), $"{Path.GetFileName(spr)} tether range/occlusion failed");
            }
            foreach (var meleeFn in new[] { "coffinheadbutt", "flagmunch", "gravediggermunch" })
            {
                string? mb = FindWeaponBp(meleeFn);
                if (mb == null) ExtraCheck(false, $"{meleeFn} not found");
                else
                {
                    var mff = LoadDoc(mb).Instances.First(i => i.TypeName == "FiringFunctionData");
                    float sz = AsFloat(((mff.Fields["Shot"] as JsonObject)?["InitialSpeed"] as JsonObject)?["z"]);
                    ExtraCheck(sz >= 20f, $"{meleeFn} Shot.InitialSpeed.z={sz} < 20");
                }
            }
            foreach (var singleFn in new[] { "dashpunch_weapon" })
            {
                string? sb = FindWeaponBp(singleFn);
                ExtraCheck(sb != null && (LoadDoc(sb).Instances.First(i => i.TypeName == "FiringFunctionData").Fields["FireLogic"] as JsonObject)?["FireLogicType"]?.ToString() == "fltSingleFire", $"{singleFn} not fltSingleFire");
            }
            foreach (var cleanBaBp in new[]
            {
                "gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/aidiscowhirlwind",
                "gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/aidiscowhirlwindinferno",
                "gameplay/weapons/ai/zombie/karateminion/hurricanekick/hurricanekick_weapon",
                "gameplay/weapons/ai/plant/superbean/capetwirl/capetwirlchili_weapon"
            })
            {
                var cd = LoadDoc(cleanBaBp);
                var cwd = cd.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
                var cids = ((JsonArray)cwd.Fields["Components"]!).Select(r => r!["id"]!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                bool clean = cd.Instances.Where(i => cids.Contains(i.Id) && i.TypeName == "BuffApplicatorComponentData")
                    .All(b => !AsBool(b.Fields["KillOnMeleeRecoveryFinished"]) && !AsBool(b.Fields["KillOnMeleeDefended"]));
                ExtraCheck(clean, $"{Path.GetFileName(cleanBaBp)} has stale KillOnMelee flag");
            }

            Console.WriteLine($"ABILITY_FIXES checked={1 + fireBuffChecks.Length + summonProjs.Length + 3 + extraChecks}, bad={badFixedAbils}");
            Check(badFixedAbils == 0, $"Ability fix verification failed ({badFixedAbils})");
        }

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
        CheckTeam("zombies", "gameplay/teams/zombies", 28, 25);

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
