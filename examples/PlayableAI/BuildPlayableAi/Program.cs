using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Ebx;
using Frosty.Ai.Core.Gw2;
using Frosty.Ai.Core.Project;
using Frosty.Ai.Core.Workspace;
using Frosty.Sdk;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Utils;

namespace BuildPlayableAi;

internal sealed record CostumeDef(string UnlockPath, string DisplayName, string? Icon = null);
internal sealed record WeaponPairDef(string WeaponPath, string[] VisualUnlockPaths);

internal sealed record KitSpec(
    string Id,
    bool IsPlantTeam,
    string DisplayName,
    string Description,
    string SourceBlueprint,
    float MaxHp,
    string KitIcon,
    CostumeDef[] Costumes,
    string[] FixedVisuals,
    string[] Slot0,
    string[] Slot1,
    string[] Slot2,
    string[] Slot3,
    WeaponPairDef[]? WeaponVisualPairs = null,
    string? ExistingSoldierPath = null,
    bool ForceCustomPhysics = false,
    float? OverrideEyeY = null,
    float? OverrideHeight = null,
    float? OverrideRadius = null,
    float? OverrideMass = null,
    float? OverrideJumpH = null,
    bool IsImitater = false,
    string[]? Slot0Icons = null,
    bool BodyOwnedByWeaponPairs = false
);

internal static class Program
{
    private const string CsbBundle = "win32/gameplay/kits/bundling/characterssharedbundleasset";
    private const string WsbBundle = "win32/gameplay/weapons/bundling/weaponssharedbundleasset";
    private const string UiDefBundle = "win32/_pvz/ui/flow/bundle/uidefaultstaticbundle";
    private const string CsbNr = "gameplay/kits/bundling/characterssharedbundleasset_networkregistry_win32";
    private const string WsbNr = "gameplay/weapons/bundling/weaponssharedbundleasset_networkregistry_win32";
    private const string UsLoc = "localization/us_loc";

    private static ModWorkspace s_ws = null!;
    private static EbxEditorService s_ebx = null!;
    private static Gw2AssistantService s_gw2 = null!;
    private static int s_csbId;
    private static int s_wsbId;
    private static int s_uiDefId;
    private static List<EbxAssetEntry> s_allEbx = null!;
    private static Dictionary<Guid, EbxAssetEntry> s_ebxByGuid = null!;
    private static Dictionary<string, (Guid Pg, Guid Ig, string Type)> s_createdAssets = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<(Guid Pg, Guid Ig)> s_csbNrAdds = new();
    private static HashSet<(Guid Pg, Guid Ig)> s_wsbNrAdds = new();
    private static HashSet<string> s_uiTexturesEnsured = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> s_vanillaPlayableWeapons = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> s_alreadyTouchedWeapons = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> s_allAiPrimaryWeapons = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> s_allAiAbilityWeapons = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> s_existingAbilityIcons = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, DynamicEbxDocument> s_uiMetaDocs = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> s_dirtyUiMetaDocs = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<uint, List<(string DocName, DynamicEbxInstance Inst)>> s_weaponDescById = new();
    private static Dictionary<uint, (string DocName, DynamicEbxInstance Inst)> s_kitItemDescById = new();
    private static Dictionary<string, string> s_stringOverrides = new(StringComparer.Ordinal);
    private static DynamicEbxDocument s_donorGargSoldier = null!;
    private static DynamicEbxDocument s_donorSwatSoldier = null!;
    private static DynamicEbxDocument s_donorRpz = null!;
    private static DynamicEbxDocument s_donorGargKit = null!;
    private static DynamicEbxDocument s_donorGargUiWep = null!;
    private static DynamicEbxDocument s_donorUiCustZ = null!;
    private static (Guid Pg, Guid Ig) s_aimDefaultNoZoom;
    private static (Guid Pg, Guid Ig) s_soldierInputConcepts;
    private static (Guid Pg, Guid Ig) s_soldierInputMapping;
    private static int s_fixedInputSoldiers;
    private static List<string> s_log = new();

    private static int FbHash(string s)
    {
        int h = 5381;
        foreach (char c in s) h = (h * 33) ^ c;
        return h;
    }

    private static void Log(string msg)
    {
        Console.WriteLine(msg);
        s_log.Add(msg);
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.GetFiles(src))
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".fbmod", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(dst, name), true);
        }
        foreach (string dir in Directory.GetDirectories(src))
        {
            string name = Path.GetFileName(dir);
            if (name.Equals("out", StringComparison.OrdinalIgnoreCase)) continue;
            CopyDirectory(dir, Path.Combine(dst, name));
        }
    }

    private static Guid DGuid(string seed) => EbxEditorService.DeterministicGuid("PlayableAI.v1:" + seed);

    private static JsonObject ExtPtr(Guid pg, Guid ig) => new()
    {
        ["$ref"] = "external",
        ["partitionGuid"] = pg.ToString(),
        ["instanceGuid"] = ig.ToString()
    };

    private static bool IsExtRef(JsonNode? node, Guid pg, Guid ig) =>
        node is JsonObject o
        && Guid.TryParse(o["partitionGuid"]?.GetValue<string>(), out var npg) && npg == pg
        && Guid.TryParse(o["instanceGuid"]?.GetValue<string>(), out var nig) && nig == ig;

    private static JsonObject IntPtr(string id) => new()
    {
        ["$ref"] = "internal",
        ["id"] = id
    };

    private static (Guid Pg, Guid Ig) ResolveAssetGuids(string name)
    {
        string low = name.ToLowerInvariant();
        if (s_createdAssets.TryGetValue(low, out var created))
            return (created.Pg, created.Ig);
        var projEntry = s_ws.RequireProject().Ebx.FirstOrDefault(e => e.Name.Equals(low, StringComparison.OrdinalIgnoreCase));
        if (projEntry != null && Guid.TryParse(projEntry.PartitionGuid, out var ppg) && Guid.TryParse(projEntry.PrimaryInstanceGuid, out var pig) && ppg != Guid.Empty && pig != Guid.Empty)
            return (ppg, pig);
        var ent = AssetManager.GetEbxAssetEntry(low) ?? throw new InvalidOperationException($"Missing EBX asset: {name}");
        var doc = s_ws.LoadEbxDocument(low, fromVanillaOnly: true);
        s_createdAssets[low] = (doc.PartitionGuid, doc.PrimaryInstanceGuid, ent.Type ?? doc.Instances[0].TypeName);
        return (doc.PartitionGuid, doc.PrimaryInstanceGuid);
    }

    private static JsonObject ExtPtr(string name)
    {
        var (pg, ig) = ResolveAssetGuids(name);
        return ExtPtr(pg, ig);
    }

    private static string RefName(JsonNode? ptr)
    {
        if (ptr is not JsonObject o) return string.Empty;
        if (o["asset"] != null) return o["asset"]!.GetValue<string>().ToLowerInvariant();
        if (o["partitionGuid"] != null && Guid.TryParse(o["partitionGuid"]!.GetValue<string>(), out var pg) && s_ebxByGuid.TryGetValue(pg, out var e))
            return e.Name.ToLowerInvariant();
        return string.Empty;
    }

    private static void AddString(string id, string value)
    {
        s_stringOverrides[id] = value;
    }

    private static string NextSeqId(DynamicEbxDocument doc)
    {
        ulong max = 0;
        foreach (var inst in doc.Instances)
        {
            if (inst.Id.StartsWith("00000000-0000-0000-0000-", StringComparison.OrdinalIgnoreCase)
                && ulong.TryParse(inst.Id[24..], System.Globalization.NumberStyles.HexNumber, null, out ulong v))
            {
                if (v > max) max = v;
            }
        }
        return $"00000000-0000-0000-0000-{(max + 1):x12}";
    }

    private static void CopyTypeClosure(DynamicEbxDocument target, DynamicEbxDocument donor, string rootTypeName)
    {
        var existing = new HashSet<string>(target.LocalTypes.Select(t => t.Name), StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(rootTypeName);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            string tn = queue.Dequeue();
            if (string.IsNullOrEmpty(tn) || !visited.Add(tn)) continue;
            var dt = donor.LocalTypes.FirstOrDefault(t => t.Name == tn);
            if (dt == null) continue;
            if (existing.Add(dt.Name))
            {
                target.LocalTypes.Add(new EbxSchemaType
                {
                    Name = dt.Name,
                    BinaryName = dt.BinaryName,
                    NameHash = dt.NameHash,
                    Flags = dt.Flags,
                    Alignment = dt.Alignment,
                    Size = dt.Size,
                    SecondSize = dt.SecondSize,
                    Fields = dt.Fields.Select(f => f.Clone()).ToList(),
                    EnumValues = dt.EnumValues.Select(e => e.Clone()).ToList()
                });
            }
            if (!string.IsNullOrEmpty(dt.BaseTypeName)) queue.Enqueue(dt.BaseTypeName);
            foreach (var f in dt.Fields)
            {
                if (!string.IsNullOrEmpty(f.TypeName)) queue.Enqueue(f.TypeName);
            }
        }
    }

    private static void EnsureEbxInBundle(string assetName, string bundleName)
    {
        string low = assetName.ToLowerInvariant();
        string bLow = bundleName.ToLowerInvariant();
        int bId = bLow == CsbBundle ? s_csbId : bLow == WsbBundle ? s_wsbId : s_uiDefId;
        var van = AssetManager.GetEbxAssetEntry(low);
        if (van != null && van.IsInBundle(bId)) return;
        var proj = s_ws.RequireProject();
        var pe = proj.Ebx.FirstOrDefault(e => e.Name.Equals(low, StringComparison.OrdinalIgnoreCase));
        if (pe == null)
        {
            if (van == null) throw new InvalidOperationException($"Cannot add missing asset {low} to {bLow}");
            pe = new ProjectEbxEntry
            {
                Name = low,
                IsAdded = false,
                IsModified = false,
                PartitionGuid = van.Guid.ToString(),
                Type = van.Type ?? string.Empty
            };
            proj.Ebx.Add(pe);
        }
        if (!pe.AddedBundles.Contains(bLow, StringComparer.OrdinalIgnoreCase))
        {
            pe.AddedBundles.Add(bLow);
            if (bLow == CsbBundle && van != null && (van.Type == "PVZCharacterWeaponUnlockAsset" || van.Type == "PVZVisualUnlockAsset" || van.Type == "PVZCharacterBlueprint" || van.Type == "PVZCharacterCustomizationAsset"))
            {
                var (pg, ig) = ResolveAssetGuids(low);
                s_csbNrAdds.Add((pg, ig));
            }
        }
    }

    private static string VerifyTexture(string path)
    {
        string low = path.ToLowerInvariant();
        var ent = AssetManager.GetEbxAssetEntry(low);
        if (ent == null || ent.Type != "TextureAsset")
            throw new InvalidOperationException($"TextureAsset missing or wrong type: {path}");
        var res = AssetManager.GetResAssetEntry(low);
        if (res == null)
            throw new InvalidOperationException($"Texture RES missing for: {path}");
        if (s_uiTexturesEnsured.Add(low))
        {
            if (!ent.IsInBundle(s_uiDefId) || !res.IsInBundle(s_uiDefId))
            {
                // Pair EBX + RES in uidefaultstaticbundle (never add superbundle-only chunks)
                EnsureEbxInBundle(low, UiDefBundle);
                var proj = s_ws.RequireProject();
                var pr = proj.Res.FirstOrDefault(r => r.Name.Equals(low, StringComparison.OrdinalIgnoreCase));
                if (!res.IsInBundle(s_uiDefId))
                {
                    if (pr == null)
                    {
                        pr = new ProjectResEntry
                        {
                            Name = low,
                            IsAdded = false,
                            IsModified = false,
                            ResType = (uint)res.ResType,
                            ResTypeName = "Texture",
                            ResRid = res.ResRid,
                            ResMetaHex = res.ResMeta != null ? Convert.ToHexString(res.ResMeta) : "00000000000000000000000000000000"
                        };
                        proj.Res.Add(pr);
                    }
                    if (!pr.AddedBundles.Contains(UiDefBundle, StringComparer.OrdinalIgnoreCase))
                        pr.AddedBundles.Add(UiDefBundle);
                }
            }
        }
        return low;
    }

    private static string PickAbilityIcon(string weaponName, bool isPlant)
    {
        string w = weaponName.ToLowerInvariant();
        string Try(params string[] cands)
        {
            foreach (var c in cands)
            {
                string full = "ui/assets/customization/abilities/" + c;
                if (s_existingAbilityIcons.Contains(full)) return VerifyTexture(full);
            }
            return VerifyTexture(isPlant ? "ui/assets/customization/abilities/ability_hyper" : "ui/assets/customization/abilities/ability_puntimp");
        }
        if (w.Contains("jump") || w.Contains("leap") || w.Contains("jetpack")) return Try("ability_rocketjump", "ability_peashooter_super_jump", "ability_corn_leap", "ability_shrimp_bellyflop");
        if (w.Contains("warp") || w.Contains("teleport") || w.Contains("dodge")) return Try("ability_scientist_energy_warp", "ability_chomp_rainbow_warp");
        if (w.Contains("heal") || w.Contains("sun")) return Try(isPlant ? "ability_sunflower_rainbow_heal" : "ability_scientist_heal_beam", "ability_healingfountain", "ability_sunflower_deathstar_beam");
        if (w.Contains("shield") || w.Contains("armor")) return Try(isPlant ? "ability_citron_mobile_shield" : "ability_hovergoat_shield", "ability_torchwood_shield", "ability_blocker");
        if (w.Contains("goat")) return Try("ability_rose_goattransmog", "ability_goat_speed_burst");
        if (w.Contains("laser") || w.Contains("beam") || w.Contains("heatray")) return Try("ability_hovergoat_megalaser", "ability_sunflower_deathstar_beam", "ability_heatray");
        if (w.Contains("gatling") || w.Contains("gun") || w.Contains("blaster") || w.Contains("cannon") || w.Contains("pulse") || w.Contains("spit") || w.Contains("icicle") || w.Contains("shot")) return Try("ability_gatling", "ability_corn_rocket", "ability_impmech_impkata");
        if (w.Contains("bomb") || w.Contains("grenade") || w.Contains("explode") || w.Contains("destruct") || w.Contains("mine")) return Try("ability_chilibomb", "ability_impmech_gigabomb", "ability_impmech_gravity_grenade", "ability_potatomine");
        if (w.Contains("missile") || w.Contains("rocket") || w.Contains("mortar") || w.Contains("motor") || w.Contains("strike") || w.Contains("storm") || w.Contains("dance")) return Try("ability_impmech_cluster_rocket", "ability_corn_multi_rocket", "ability_corn_butterbomb");
        if (w.Contains("fire") || w.Contains("volcano") || w.Contains("flame") || w.Contains("chili") || w.Contains("burn")) return Try("ability_torchwood_flame", "ability_torchwood_enraged", "ability_chilibomb");
        if (w.Contains("charge") || w.Contains("sprint") || w.Contains("tackle") || w.Contains("dash") || w.Contains("trample") || w.Contains("pounce") || w.Contains("headbutt")) return Try("ability_allstar_ultra_tackle", "ability_citron_dash", "ability_torchwood_sprint", "ability_charge");
        if (w.Contains("slam") || w.Contains("smash") || w.Contains("stomp") || w.Contains("punch") || w.Contains("kick") || w.Contains("chop") || w.Contains("whip") || w.Contains("swipe") || w.Contains("bash") || w.Contains("munch") || w.Contains("bite") || w.Contains("mallet") || w.Contains("melee")) return Try("ability_impmech_footstomp", "ability_superhero_kick", "ability_charge");
        if (w.Contains("whirlwind") || w.Contains("twirl") || w.Contains("spin") || w.Contains("cyclone")) return Try("ability_impmech_robokata", "ability_shrimp_cyclone");
        if (w.Contains("imp") || w.Contains("summon") || w.Contains("aid") || w.Contains("backup") || w.Contains("decoy") || w.Contains("copy")) return Try("ability_puntimp", "ability_allstar_cluster_imp", "ability_allstar_shield_decoy");
        if (w.Contains("hypno") || w.Contains("goop") || w.Contains("spore") || w.Contains("leech") || w.Contains("tether")) return Try("ability_goop", "ability_chomper_sticky_goop", "ability_citron_empeach");
        if (w.Contains("deploy") || w.Contains("wolf") || w.Contains("mech")) return Try("ability_imp_callmech", "ability_imp_calldrake");
        if (w.Contains("ball") || w.Contains("rock") || w.Contains("stone") || w.Contains("orb") || w.Contains("bark")) return Try("ability_chomp_cannon", "ability_citron_empeach", "ability_stickygrenade");
        if (w.Contains("buff") || w.Contains("bubble") || w.Contains("enrage") || w.Contains("overcharge") || w.Contains("inhale")) return Try("ability_hovergoat_bubble", "ability_torchwood_enraged");
        if (w.Contains("burrow")) return Try("ability_burrow");
        if (w.Contains("taunt")) return Try("ability_bullhorn");
        return Try(isPlant ? "ability_daisy" : "ability_bullhorn");
    }

    private static DynamicEbxDocument GetUiMetaDoc(string name, bool markDirty = true)
    {
        string low = name.ToLowerInvariant();
        if (!s_uiMetaDocs.TryGetValue(low, out var doc))
        {
            bool isMod = s_ws.RequireProject().Ebx.Any(pe => pe.Name.Equals(low, StringComparison.OrdinalIgnoreCase) && pe.IsModified);
            doc = s_ws.LoadEbxDocument(low, fromVanillaOnly: !isMod);
            s_uiMetaDocs[low] = doc;
        }
        if (markDirty) s_dirtyUiMetaDocs.Add(low);
        return doc;
    }

    private static void IndexExistingUiMetadata()
    {
        foreach (var e in s_allEbx.Where(x => x.Type == "UIItemDescriptionAsset" &&
            (x.Name.StartsWith("_pvz/ui/weapons/") || x.Name.StartsWith("_pvz/ui/uiweaponsmetadata"))))
        {
            var doc = GetUiMetaDoc(e.Name, markDirty: false);
            foreach (var inst in doc.Instances.Where(i => i.TypeName == "UIWeaponDescription"))
            {
                if (inst.Fields["ItemIds"] is JsonArray arr)
                    foreach (var idNode in arr)
                        if (idNode != null && uint.TryParse(idNode.ToJsonString(), out uint id))
                        {
                            if (!s_weaponDescById.TryGetValue(id, out var list))
                            {
                                list = new List<(string, DynamicEbxInstance)>();
                                s_weaponDescById[id] = list;
                            }
                            list.Add((e.Name.ToLowerInvariant(), inst));
                        }
            }
        }
        foreach (var e in s_allEbx.Where(x => x.Type == "UIItemDescriptionAsset" && x.Name.StartsWith("_pvz/ui/customization/uicust_")))
        {
            var doc = GetUiMetaDoc(e.Name, markDirty: false);
            foreach (var inst in doc.Instances.Where(i => i.TypeName == "UIKitItemDescription"))
            {
                if (inst.Fields["ItemIds"] is JsonArray arr)
                    foreach (var idNode in arr)
                        if (idNode != null && uint.TryParse(idNode.ToJsonString(), out uint id))
                            s_kitItemDescById.TryAdd(id, (e.Name.ToLowerInvariant(), inst));
            }
        }
        Log($"Indexed {s_weaponDescById.Count} UIWeaponDescriptions, {s_kitItemDescById.Count} UIKitItemDescriptions.");
    }

    private static int AsInt(JsonNode? n, int def = 0) => n != null && int.TryParse(n.ToJsonString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out int v) ? v : def;
    private static uint AsUInt(JsonNode? n, uint def = 0) => n != null && uint.TryParse(n.ToJsonString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out uint v) ? v : def;
    private static float AsFloat(JsonNode? n, float def = 0f) => n != null && float.TryParse(n.ToJsonString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : def;

    private static uint GetUnlockIdentifier(string unlockPath)
    {
        var doc = s_ws.LoadEbxDocument(unlockPath.ToLowerInvariant(), fromVanillaOnly: false);
        return AsUInt(doc.Instances[0].Fields["Identifier"]);
    }

    private static string PrettyName(string unlockPath)
    {
        string fn = Path.GetFileName(unlockPath).ToLowerInvariant();
        if (fn.StartsWith("u_")) fn = fn[2..];
        if (fn.StartsWith("ai_")) fn = fn[3..];
        if (fn.EndsWith("_weapon")) fn = fn[..^7];
        if (fn.EndsWith("_unlockasset")) fn = fn[..^12];
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["potatomelee"] = "Spud Slam",
            ["imitatorspawnweapon_gargantuar"] = "Imitate: Gargantuar",
            ["imitatorspawnweapon_disco"] = "Imitate: Disco Zombie",
            ["imitatorspawnweapon_baron"] = "Imitate: Baron von Bats",
            ["imitatorspawnweapon_zensensei"] = "Imitate: Zen Sensei",
            ["hypnoshot"] = "Hypno Bolt",
            ["hypnopulse"] = "Hypno Shockwave",
            ["hypnoleech"] = "Hypno Leech",
            ["weedwhip"] = "Weed Whip",
            ["seedspit"] = "Seed Spit",
            ["weedbash"] = "Root Bash",
            ["dandelionexplode"] = "Dandelion Boom",
            ["chestslam"] = "Golden Chest Slam",
            ["squashsmash"] = "Squash Smash",
            ["pumpkinsquashsmash"] = "Spooky Squash Smash",
            ["pumpkinsquash_firespit"] = "Ember Spit",
            ["pumpkinsquash_firebreath"] = "Pumpkin Firebreath",
            ["sunflowerqueen_sunpulseweapon"] = "Sun Pulse",
            ["sunflowerqueen_solarcannonweapon"] = "Solar Cannon",
            ["sunflowerqueen_vinewhipweapon"] = "Royal Vine Whip",
            ["sunflowerqueen_gathersunweapon"] = "Gather Sun",
            ["sunflowerqueen_sunfloweraid"] = "Sunflower Aid",
            ["hypnosunflowerqueen_hypnospores"] = "Hypno Spores",
            ["hypnosunflowerqueen_hypnosolarcannonweapon"] = "Hypno Solar Cannon",
            ["hypnosunflowerqueen_vinewhipweapon"] = "Hypno Vine Whip",
            ["hypnosunflowerqueen_hypnotether"] = "Hypno Tether",
            ["hypnosunflowerqueen_supergoatify"] = "Super Goatify",
            ["hypnosunflowerqueen_hypnoaid"] = "Hypno-Shroom Aid",
            ["superbean_laser"] = "Super Bean Laser",
            ["superbean_capetwirl"] = "Cape Twirl",
            ["superbean_overcharge"] = "Overcharge Beam",
            ["superbean_teleport"] = "Bean Teleport",
            ["superbean_warpdodge"] = "Warp Dodge",
            ["futureshield"] = "Future Bean Shield",
            ["superchilibean_laser"] = "Chili Bean Laser",
            ["superchilibean_capetwirl"] = "Chili Cape Twirl",
            ["superchilibean_overcharge"] = "Spicy Overcharge",
            ["explosiveteleport"] = "Explosive Teleport",
            ["futureshieldchili"] = "Chili Shield",
            ["gigatorchwood_torchgatling"] = "Torch Gatling",
            ["gigatorchwood_torchgatlingbezerk"] = "Berserk Torch Gatling",
            ["gigatorch_volcanobreath"] = "Volcano Breath",
            ["gigatorch_volcanobreathbezerk"] = "Berserk Volcano Breath",
            ["gigatorchwood_bigshot"] = "Blazing Big Shot",
            ["gigatorchwood_firestormstrike"] = "Firestorm Strike",
            ["gigatorchwood_trample"] = "Giga Trample",
            ["gigatorchwood_bashattackweapon"] = "Giga Log Bash",
            ["torchwood_clubslam"] = "Wood Club Slam",
            ["torchwood_barkthrow"] = "Bark Throw",
            ["torchwood_chargeslam"] = "Torch Charge Slam",
            ["torchwood_inhale"] = "Flame Inhale",
            ["hornlaser"] = "Junkasaurus Laser",
            ["hornlaser_blue"] = "Blue Junkasaurus",
            ["hornlaser_red"] = "Red Junkasaurus",
            ["hornlaser_yellow"] = "Yellow Junkasaurus",
            ["horncharge"] = "Horn Charge",
            ["dinotransformation"] = "Dino Fury",
            ["tailspin"] = "Tail Spin",
            ["deliverychomper"] = "Pizza Chomp",
            ["deliverychomperjump"] = "Delivery Hop",
            ["lasergoatgreen_primary"] = "Green Goat Laser",
            ["lasergoatpurple_primary"] = "Purple Goat Laser",
            ["hovergoat_buffbubble"] = "Buff Bubble",
            ["lasergoat_healbelch"] = "Heal Belch",
            ["lasergoat_impulsegrenade"] = "Impulse Grenade",
            ["gnomegun"] = "Gnome Blaster",
            ["gnomemallet"] = "Gnome Mallet",
            ["gnomebomblet"] = "Gnome Bomblet",
            ["gnomebomb"] = "Gnome Bomb",
            ["gnomemushroom"] = "Mushroom Slam",
            ["gnomemushroombeam"] = "Gnome Beam",
            ["gnomemushroomorbs_bosshunt"] = "Infinity Orbs",
            ["gnomekinginfinitybeam"] = "Infinity Beam",
            ["gnomekinginfinityballs"] = "Infinity Barrage",
            ["gnomekinginfinitysyphon"] = "Infinity Syphon",
            ["gnomekingwaterwheel"] = "Time Wheel",
            ["singularityshield"] = "Gnome Shield",
            ["singularityteleport"] = "Time Warp",
            ["zombiemunch"] = "Zombie Munch",
            ["rockthrow"] = "Rock Throw",
            ["coffinlaser"] = "Coffin Laser",
            ["coffinheadbutt"] = "Coffin Headbutt",
            ["flagmunch"] = "Flag Munch",
            ["aihealzombie_heal"] = "Heal Aura",
            ["discomunch2"] = "Disco Bite",
            ["emomunch"] = "Vampire Bite",
            ["karatechop"] = "Karate Chop",
            ["hurricanekick"] = "Hurricane Kick",
            ["karatehighjump"] = "Karate High Jump",
            ["aizombieimpgrenade"] = "Imp Blast",
            ["aiyetiimpgrenade"] = "Frost Imp Blast",
            ["aizombiesasquatchimpgrenade"] = "Flame Imp Blast",
            ["futureimplaser"] = "Future Imp Laser",
            ["futureimphighjump"] = "Future High Jump",
            ["futureimpselfdestruct"] = "Future Nova",
            ["allstarjump"] = "Berserker Leap",
            ["berzerkersprint"] = "Berserker Sprint",
            ["roboassault_heavypunch"] = "Robo Heavy Punch",
            ["roboassault_explosivehandblaster"] = "Explosive Hand Blaster",
            ["roboassaultjetpackjump"] = "Jetpack Jump",
            ["aidiscogun"] = "Disco Blaster",
            ["aidiscoguninferno"] = "Disco Inferno",
            ["aidiscowhirlwind"] = "Disco Whirlwind",
            ["aidiscowhirlwindinferno"] = "Inferno Whirlwind",
            ["discojump"] = "Disco Super Jump",
            ["disco_backupdancers"] = "Backup Dancers",
            ["batbeam"] = "Bat Beam",
            ["batwarp"] = "Bat Warp",
            ["gravediggermunch"] = "Baron Bite",
            ["hitwarpdodge"] = "Shadow Dodge",
            ["gravemancersummon"] = "Summon Vampires",
            ["yetiicicle"] = "Icicle Throw",
            ["yetikingicicle_burst"] = "Yeti King Burst",
            ["yetiiceblast"] = "Ice Blast",
            ["treasureyetiiceblast"] = "Treasure Frost Blast",
            ["yetiicestorm"] = "Blizzard Storm",
            ["yetikingicestorm"] = "King Blizzard",
            ["aiyetimeleeswipe"] = "Yeti Swipe",
            ["aiyetikingmeleeswipe"] = "King Yeti Swipe",
            ["sasquatchfirestonethrow"] = "Firestone Throw",
            ["sasquatchfireblast"] = "Inferno Blast",
            ["sasquatchfiredance"] = "Firestorm Dance",
            ["sasquatchmeleeswipe"] = "Sasquatch Swipe",
            ["sasquatchmini_rockthrow"] = "Magma Pebble",
            ["aizombiesasquatchminigrenade"] = "Ember Grenade",
            ["punch"] = "Zen Palm",
            ["dashpunch"] = "Zen Dash Punch",
            ["energyball"] = "Chi Energy Ball",
            ["zensenseihighjump"] = "Zen High Jump",
            ["decoycopy"] = "Shadow Decoy",
            ["repeatingpulseshots"] = "Repeating Pulse Cannon",
            ["robosmashmeleeattack"] = "Robo Smash",
            ["robosmashmeleeattackcharge"] = "Turbo Robo Charge",
            ["timebomb"] = "Gargantuar Time Bomb",
            ["cannonshoot"] = "Captain Cannon Shot",
            ["cannonslam"] = "Anchor Cannon Slam",
            ["cannontrippleshot"] = "Triple Cannon Volley",
            ["chargeattack"] = "Pirate Charge",
            ["summonpirates"] = "Summon Pirate Crew",
            ["shieldslam"] = "Shield Slam",
            ["shieldgarg_shieldchargeslam"] = "Shield Charge Slam",
            ["aibombgargantuarexplosion"] = "Mega Bomb Detonation",
            ["improbotdeploywolf"] = "Call Wolf Mech",
            ["pupandwolf_teleport"] = "Renegade Warp",
            ["ampedmechcannon"] = "Amped Wolf Cannon",
            ["wolfclustermissile"] = "Wolf Cluster Missiles",
            ["gravitymissile"] = "Gravity Missiles",
            ["smokeymotors"] = "Smokey Mortars",
            ["wolffootstomp"] = "Wolf Foot Stomp",
            ["goatsprint"] = "Goat Ram",
            ["goatsprint_psy"] = "Psychedelic Goat",
            ["deliverygoat"] = "Zomburger Goat",
            ["deliverywarp"] = "Delivery Warp",
            ["racegoatjump"] = "Rocket Goat Jump",
            ["gargoatuarsprint"] = "Gargoatuar Stampede",
            ["goattaunt_1"] = "Goat Bleat",
            ["taillaser"] = "Cat-Mech Laser",
            ["taillaser_blue"] = "Blue Cat-Mech",
            ["taillaser_green"] = "Green Cat-Mech",
            ["taillaser_purple"] = "Purple Cat-Mech",
            ["pounce"] = "Rocket Pounce",
            ["cattransformation"] = "Cat Fury",
            ["tailwhip"] = "Tail Whip",
            ["impgrenade"] = "Imp Grenade",
        };
        if (overrides.TryGetValue(fn, out var ov)) return ov;
        var words = fn.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]);
        return string.Join(' ', words);
    }

    private static string SafeKey(string s)
    {
        var chars = s.ToUpperInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        return new string(chars);
    }

    private static void EnsureWeaponUiMetadata(string unlockPath, string targetMetaDoc, string categorySid, string texPath, bool isPrimary, bool isPlant, bool forceOverwrite = false, string? customName = null, string? customDesc = null)
    {
        string low = unlockPath.ToLowerInvariant();
        if (s_vanillaPlayableWeapons.Contains(low) && !forceOverwrite) return;
        // Skip Gargantuar's already-polished 8 weapons unless forced
        if (low.Contains("gigapowerpole") || low.Contains("u_gargantuarslam") || low.Contains("u_ai_gigaimp") || low.Contains("u_aigargantuarimp") || low.Contains("u_ai_gigalightningstrike") || low.Contains("u_gigagargantuarchargeslam") || low.Contains("u_gigagargantuarslam") || low.Contains("u_gargantuarjump"))
            return;

        uint id = GetUnlockIdentifier(low);
        string key = SafeKey(Path.GetFileName(low));
        string nameSid = $"ID_M_MOD_PAI_W_{key}";
        string descSid = $"ID_M_MOD_PAI_WD_{key}";
        string displayName = customName ?? PrettyName(low);
        string desc = customDesc ?? (isPrimary ? $"Primary weapon: {displayName}." : $"Special ability: {displayName}.");
        AddString(nameSid, displayName);
        AddString(descSid, desc);

        string verifiedTex = VerifyTexture(texPath);
        string iconTex = isPrimary ? string.Empty : verifiedTex;
        string unlockTex = verifiedTex;
        // Check if stickerbook equivalent exists for ability icon
        if (!isPrimary && verifiedTex.StartsWith("ui/assets/customization/abilities/"))
        {
            string sb = verifiedTex.Replace("ui/assets/customization/abilities/", "ui/assets/stickerbook/abilities/");
            if (AssetManager.GetEbxAssetEntry(sb) != null) iconTex = VerifyTexture(sb);
        }

        if (s_weaponDescById.TryGetValue(id, out var existingList) && existingList.Count > 0)
        {
            foreach (var existing in existingList)
            {
                var f = existing.Inst.Fields;
                string curTex = f["TexturePath"]?.GetValue<string>() ?? "";
                string curDesc = f["Description"]?.GetValue<string>() ?? "";
                bool hasGoodPrimary = isPrimary && !string.IsNullOrEmpty(curTex) && curTex.Contains("charactericons", StringComparison.OrdinalIgnoreCase);
                if (forceOverwrite || string.IsNullOrEmpty(curTex) || curTex.Contains("Soldier_Tank", StringComparison.OrdinalIgnoreCase) || curDesc.Contains("M40A5") || string.IsNullOrEmpty(curDesc) || !hasGoodPrimary)
                {
                    s_dirtyUiMetaDocs.Add(existing.DocName);
                    f["Name"] = nameSid;
                    f["Description"] = descSid;
                    f["Category"] = categorySid;
                    f["TexturePath"] = verifiedTex;
                    if (f.ContainsKey("IconTexturePath")) f["IconTexturePath"] = iconTex;
                    if (f.ContainsKey("UnlockTexturePath")) f["UnlockTexturePath"] = unlockTex;
                    if (f.ContainsKey("IconId") && string.IsNullOrEmpty(f["IconId"]?.GetValue<string>())) f["IconId"] = "Dodge";
                }
            }
            return;
        }

        var doc = GetUiMetaDoc(targetMetaDoc);
        var template = s_donorGargUiWep.Instances.First(i => i.TypeName == "UIWeaponDescription");
        CopyTypeClosure(doc, s_donorGargUiWep, "UIWeaponDescription");
        string newId = NextSeqId(doc);
        var fields = template.Fields.DeepClone().AsObject();
        fields["ItemIds"] = new JsonArray { id };
        fields["Name"] = nameSid;
        fields["NamePlural"] = "";
        fields["UnlockName"] = "";
        fields["Description"] = descSid;
        fields["Category"] = categorySid;
        fields["TexturePath"] = verifiedTex;
        fields["IconTexturePath"] = iconTex;
        if (fields.ContainsKey("UnlockTexturePath")) fields["UnlockTexturePath"] = unlockTex;
        if (fields.ContainsKey("IconId")) fields["IconId"] = "Dodge";
        if (fields.ContainsKey("ActiveIconId")) fields["ActiveIconId"] = "";
        if (fields.ContainsKey("IgnoreBuild")) fields["IgnoreBuild"] = false;
        var inst = new DynamicEbxInstance
        {
            Id = newId,
            ExportedGuid = Guid.Parse(newId),
            IsExported = false,
            TypeName = "UIWeaponDescription",
            Fields = fields
        };
        doc.Instances.Add(inst);
        doc.Instances[0].Fields["Items"]!.AsArray().Add(IntPtr(newId));
        s_weaponDescById[id] = new List<(string, DynamicEbxInstance)> { (targetMetaDoc.ToLowerInvariant(), inst) };
    }

    private static void EnsureCostumeUiMetadata(string unlockPath, bool isPlant, string displayName, string texPath)
    {
        string low = unlockPath.ToLowerInvariant();
        if (low.Contains("gargantuar_body_")) return; // already in PlayableGargantuar
        uint id = GetUnlockIdentifier(low);
        if (s_kitItemDescById.ContainsKey(id)) return;
        string key = SafeKey(Path.GetFileName(low));
        string nameSid = $"ID_M_MOD_PAI_C_{key}";
        AddString(nameSid, displayName);
        string verifiedTex = VerifyTexture(texPath);
        string targetDoc = isPlant ? "_pvz/ui/customization/uicust_plants" : "_pvz/ui/customization/uicust_zombies";
        var doc = GetUiMetaDoc(targetDoc);
        var template = s_donorUiCustZ.Instances.Last(i => i.TypeName == "UIKitItemDescription");
        CopyTypeClosure(doc, s_donorUiCustZ, "UIKitItemDescription");
        string newId = NextSeqId(doc);
        var fields = template.Fields.DeepClone().AsObject();
        fields["ItemIds"] = new JsonArray { id };
        fields["Name"] = nameSid;
        fields["UnlockName"] = "";
        fields["Description"] = "ID_M_CARD_DESC_COSTUME";
        fields["Category"] = "ID_M_CUST_CATEGORY_COSTUME";
        fields["TexturePath"] = verifiedTex;
        if (fields.ContainsKey("IconTexturePath")) fields["IconTexturePath"] = verifiedTex;
        if (fields.ContainsKey("UnlockTexturePath")) fields["UnlockTexturePath"] = verifiedTex;
        var inst = new DynamicEbxInstance
        {
            Id = newId,
            ExportedGuid = Guid.Parse(newId),
            IsExported = false,
            TypeName = "UIKitItemDescription",
            Fields = fields
        };
        doc.Instances.Add(inst);
        doc.Instances[0].Fields["Items"]!.AsArray().Add(IntPtr(newId));
        s_kitItemDescById[id] = (targetDoc, inst);
    }

    private static void SaveAddedDoc(string newName, DynamicEbxDocument doc, params string[] bundles)
    {
        string low = newName.ToLowerInvariant();
        var pe = s_ws.SaveEbxDocument(low, doc, isAdded: true, checkpoint: false);
        foreach (var b in bundles)
            if (!pe.AddedBundles.Contains(b, StringComparer.OrdinalIgnoreCase))
                pe.AddedBundles.Add(b);
        s_createdAssets[low] = (doc.PartitionGuid, doc.PrimaryInstanceGuid, doc.Instances[0].TypeName);
    }

    private static DynamicEbxDocument CloneVanillaDoc(string srcName, string newName)
    {
        var doc = s_ws.LoadEbxDocument(srcName.ToLowerInvariant(), fromVanillaOnly: true);
        Guid newPg = DGuid("pg:" + newName);
        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < doc.Instances.Count; i++)
        {
            var inst = doc.Instances[i];
            if (inst.IsExported || i == 0)
            {
                Guid ng = i == 0 ? DGuid("ig:" + newName + ":0") : DGuid($"ig:{newName}:{i}:{inst.TypeName}");
                guidMap[inst.Id] = ng.ToString();
                inst.Id = ng.ToString();
                inst.ExportedGuid = ng;
            }
        }
        void Rewire(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (o["$ref"]?.ToString() == "internal" && o["id"] != null && guidMap.TryGetValue(o["id"]!.GetValue<string>(), out var mapped))
                    o["id"] = mapped;
                foreach (var kv in o) Rewire(kv.Value);
            }
            else if (n is JsonArray a) foreach (var x in a) Rewire(x);
        }
        foreach (var inst in doc.Instances) Rewire(inst.Fields);
        doc.PartitionGuid = newPg;
        doc.PrimaryInstanceGuid = Guid.Parse(doc.Instances[0].Id);
        if (doc.Instances[0].Fields.ContainsKey("Name"))
            doc.Instances[0].Fields["Name"] = newName;
        return doc;
    }

    private static void InjectJumpOrPolyBuff(string weaponBpName, string buffAssetName, float reloadTime, bool stripProjectiles, bool forceFromVanilla = false)
    {
        string low = weaponBpName.ToLowerInvariant();
        bool alreadyMod = !forceFromVanilla && s_ws.RequireProject().Ebx.Any(e => e.Name.Equals(low, StringComparison.OrdinalIgnoreCase) && e.IsModified);
        var doc = s_ws.LoadEbxDocument(low, fromVanillaOnly: !alreadyMod);
        var root = doc.Instances[0];
        var wd = doc.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
        var comps = wd.Fields["Components"]!.AsArray();

        // Remove SpecialModeWeaponComponentData so ANT state cannot block firing/launch/polymorph
        var smInsts = doc.Instances.Where(i => i.TypeName == "SpecialModeWeaponComponentData").Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int removedSm = 0;
        for (int i = comps.Count - 1; i >= 0; i--)
        {
            if (comps[i] is JsonObject o && o["id"] != null && smInsts.Contains(o["id"]!.GetValue<string>()))
            {
                comps.RemoveAt(i);
                removedSm++;
            }
        }
        foreach (var connKey in new[] { "EventConnections", "PropertyConnections", "LinkConnections" })
        {
            if (root.Fields[connKey] is JsonArray ecs)
            {
                for (int i = ecs.Count - 1; i >= 0; i--)
                {
                    var ec = ecs[i]?.AsObject();
                    string? sId = ec?["Source"]?["id"]?.GetValue<string>();
                    string? tId = ec?["Target"]?["id"]?.GetValue<string>();
                    if ((sId != null && smInsts.Contains(sId)) || (tId != null && smInsts.Contains(tId)))
                        ecs.RemoveAt(i);
                }
            }
        }

        // Add BuffApplicatorComponentData cloned from rpz
        var donorBuffApp = s_donorRpz.Instances.First(i => i.TypeName == "BuffApplicatorComponentData");
        CopyTypeClosure(doc, s_donorRpz, "BuffApplicatorComponentData");
        string newId = NextSeqId(doc);
        var bf = donorBuffApp.Fields.DeepClone().AsObject();
        bf["Buff"] = ExtPtr(buffAssetName);
        bf["ApplyOnWeaponFire"] = true;
        // All vanilla ApplyOnWeaponFire weapons (rpz, deliverychomperjump, racegoatjump, karatehighjump, warp, etc.)
        // leave ApplyOnCollision/ApplyOnShockwave = true and place BuffApplicatorComponentData BEFORE any EntityData.
        bf["ApplyOnCollision"] = true;
        bf["ApplyOnShockwave"] = true;
        var baInst = new DynamicEbxInstance
        {
            Id = newId,
            ExportedGuid = Guid.Parse(newId),
            IsExported = false,
            TypeName = "BuffApplicatorComponentData",
            Fields = bf
        };
        doc.Instances.Add(baInst);
        // 0/90 vanilla ApplyOnWeaponFire weapons place BuffApplicatorComponentData after a non-ComponentData EntityData.
        // Insert at index 0 so Frostbite always instantiates it within the component prefix (fixes polymorphs, discojump, etc.).
        comps.Insert(0, IntPtr(newId));

        // Update runtime component counts (SpecialMode = client+server, BuffApplicator = server-only matching rpz & karatehighjump)
        int cCnt = AsInt(wd.Fields["ClientRuntimeComponentCount"]) - removedSm;
        int sCnt = AsInt(wd.Fields["ServerRuntimeComponentCount"]) - removedSm + 1;
        wd.Fields["ClientRuntimeComponentCount"] = Math.Max(0, cCnt);
        wd.Fields["ServerRuntimeComponentCount"] = Math.Max(1, sCnt);

        if (wd.Fields["WeaponStates"] is JsonArray wsArr && wsArr.Count > 0 && wsArr[0] is JsonObject ws0)
        {
            if (ws0["Weapon"] is JsonObject wAnt) wAnt["AssetGuid"] = "00000000-0000-0000-0000-000000000000";
            // 0/90 vanilla ApplyOnWeaponFire weapons set SkipDeployAnimation or SkipFireAnimation = true;
            // setting them true suppresses the fire/buff-apply lifecycle on human-triggered abilities.
            ws0["SkipDeployAnimation"] = false;
            ws0["SkipFireAnimation"] = false;
        }
        wd.Fields["SwitchToPrimaryWhenOutOfAmmo"] = true;
        wd.Fields["WaitForFireBeforeSwitchToPrimaryWhenOutOfAmmo"] = true;
        wd.Fields["FireAndSwitchBackToPrevSupported"] = true;
        wd.Fields["AllowSwitchingToWeaponOutOfAmmo"] = false;
        wd.Fields["AllowSwitchingToWeaponReloading"] = false;
        wd.Fields["IsManualSelectionAllowed"] = true;
        wd.Fields["WeaponFiringEnabled"] = true;
        if (wd.Fields.ContainsKey("GroundWeapon")) wd.Fields["GroundWeapon"] = false;
        if (wd.Fields.ContainsKey("RootedWeapon")) wd.Fields["RootedWeapon"] = false;

        var wf = doc.Instances.FirstOrDefault(i => i.TypeName == "PVZWeaponFiringData");
        if (wf != null)
        {
            wf.Fields["DeployTime"] = stripProjectiles ? 0.05f : 0.1f;
            wf.Fields["ReactivateCooldownTime"] = 0.0f;
            if (wf.Fields.ContainsKey("StopWhenFiredTime")) wf.Fields["StopWhenFiredTime"] = 0.0f;
        }

        var ff = doc.Instances.FirstOrDefault(i => i.TypeName == "FiringFunctionData");
        if (ff != null)
        {
            if (stripProjectiles && ff.Fields["Projectiles"] is JsonArray pa)
                pa.Clear();
            // All working vanilla pCnt=0 ApplyOnWeaponFire weapons use SpawnDelay = 0.
            if (ff.Fields["Shot"] is JsonObject sh)
                sh["SpawnDelay"] = 0.0f;
            var fl = ff.Fields["FireLogic"]!.AsObject();
            fl["ReloadTime"] = reloadTime;
            fl["ReloadThreshold"] = 1.0f;
            fl["ReloadType"] = "rtSingleBullet";
            fl["FireLogicType"] = "fltSingleFire";
            fl["PreFireDelay"] = 0.0f;
            fl["ForceReloadActionOnFireTrigger"] = true;
            fl["AlwaysAutoReload"] = true;
            var am = ff.Fields["Ammo"]!.AsObject();
            am["MagazineCapacity"] = 1;
            am["InitialNumberOfMagazines"] = -1;
            am["NumberOfMagazines"] = -1;
            am["AutoReplenishMagazine"] = false;
        }

        s_ws.SaveEbxDocument(low, doc, isAdded: false, checkpoint: false);
        s_alreadyTouchedWeapons.Add(low);
    }

    private static string? FindPrimaryWeaponBpInBpb(string unlockPath)
    {
        var ud = s_ws.LoadEbxDocument(unlockPath.ToLowerInvariant(), fromVanillaOnly: false);
        string? bpb = ud.Instances[0].Fields["WeaponBlueprintBundleReference"]?["Name"]?.GetValue<string>();
        if (string.IsNullOrEmpty(bpb)) return null;
        string fullBpb = "win32/" + bpb.ToLowerInvariant();
        var ids = s_ws.ResolveBundleIds(new[] { fullBpb });
        if (ids.Count == 0) return null;
        var cands = s_allEbx.Where(x => x.IsInBundle(ids[0]) && x.Type == "PVZCharacterWeaponBlueprint").ToList();
        if (cands.Count == 0) return null;
        if (cands.Count == 1) return cands[0].Name;
        string stem = Path.GetFileName(bpb).ToLowerInvariant().Replace("_bpb", "");
        var exact = cands.FirstOrDefault(c => Path.GetFileName(c.Name).Equals(stem, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact.Name;
        var best = cands.FirstOrDefault(c => Path.GetFileName(c.Name).Contains(stem, StringComparison.OrdinalIgnoreCase) || stem.Contains(Path.GetFileName(c.Name), StringComparison.OrdinalIgnoreCase));
        return (best ?? cands[0]).Name;
    }

    private static string CreateOrClonePhysics(KitSpec spec, string vanillaPhysPath)
    {
        var vd = s_ws.LoadEbxDocument(vanillaPhysPath.ToLowerInvariant(), fromVanillaOnly: true);
        var r = vd.Instances[0].Fields;
        float mass = AsFloat(r["Mass"], 100f);
        float rad = AsFloat(r["PhysicalRadius"], 0.7f);
        bool hasHighGroundDist = vd.Instances.Any(i => i.TypeName == "OnGroundStateData" && AsFloat(i.Fields["AllowedDistanceFromGround"], 0.5f) > 0.5f);
        bool needsClone = spec.ForceCustomPhysics || mass > 500f || rad > 1.1f || hasHighGroundDist || spec.OverrideJumpH.HasValue || spec.OverrideEyeY.HasValue || spec.OverrideHeight.HasValue || spec.OverrideRadius.HasValue || spec.OverrideMass.HasValue;
        if (!needsClone) return vanillaPhysPath.ToLowerInvariant();

        string newName = $"mods/playable_ai/physics/mp{spec.Id}_physics";
        var doc = CloneVanillaDoc(vanillaPhysPath, newName);
        var rf = doc.Instances[0].Fields;
        float targetMass = spec.OverrideMass ?? Math.Min(mass, 150f);
        float targetRad = spec.OverrideRadius ?? Math.Min(rad, 1.0f);
        rf["Mass"] = targetMass;
        if (rf.ContainsKey("PushableObjectWeight")) rf["PushableObjectWeight"] = Math.Min(AsFloat(rf["PushableObjectWeight"], 150f), 150f);
        rf["PhysicalRadius"] = targetRad;
        if (rf.ContainsKey("JumpPenaltyTime")) rf["JumpPenaltyTime"] = 0f;
        if (rf.ContainsKey("JumpPenaltyFactor")) rf["JumpPenaltyFactor"] = 0f;
        foreach (var og in doc.Instances.Where(i => i.TypeName == "OnGroundStateData"))
        {
            if (AsFloat(og.Fields["AllowedDistanceFromGround"], 0.5f) > 0.5f)
                og.Fields["AllowedDistanceFromGround"] = 0.5f;
        }
        if (spec.OverrideJumpH.HasValue)
        {
            foreach (var jmp in doc.Instances.Where(i => i.TypeName == "JumpStateData"))
                jmp.Fields["JumpHeight"] = spec.OverrideJumpH.Value;
        }
        foreach (var pose in doc.Instances.Where(i => i.TypeName == "CharacterPoseData"))
        {
            if (pose.Fields.ContainsKey("StepHeight"))
            {
                float sh = AsFloat(pose.Fields["StepHeight"], 0.3f);
                pose.Fields["StepHeight"] = Math.Max(sh, 0.45f);
            }
            if (pose.Fields.ContainsKey("PhysicalRadiusOverride"))
                pose.Fields["PhysicalRadiusOverride"] = targetRad;
            if (pose.Fields["CollisionBoxMinExpand"] is JsonObject cmin)
            { cmin["x"] = 0f; cmin["y"] = 0f; cmin["z"] = 0f; }
            if (pose.Fields["CollisionBoxMaxExpand"] is JsonObject cmax)
            { cmax["x"] = 0f; cmax["y"] = 0f; cmax["z"] = 0f; }
            float h = AsFloat(pose.Fields["Height"], 1.8f);
            if (spec.OverrideHeight.HasValue && h > 1.0f)
                pose.Fields["Height"] = spec.OverrideHeight.Value;
            else if (h > 3.2f && !spec.OverrideHeight.HasValue)
                pose.Fields["Height"] = 3.2f;
            if (spec.OverrideEyeY.HasValue && pose.Fields["EyePosition"] is JsonObject eye && h > 1.0f)
                eye["y"] = spec.OverrideEyeY.Value;
        }
        SaveAddedDoc(newName, doc, CsbBundle);
        // NOTE: CharacterPhysicsData is intentionally NOT registered in NetworkRegistryAsset!
        return newName;
    }

    private static string PlayerifySoldier(KitSpec spec)
    {
        if (!string.IsNullOrEmpty(spec.ExistingSoldierPath))
            return spec.ExistingSoldierPath.ToLowerInvariant();

        string newName = $"mods/playable_ai/soldiers/mp{spec.Id}";
        var doc = CloneVanillaDoc(spec.SourceBlueprint, newName);
        var ent = doc.Instances.First(i => i.TypeName == "PVZCharacterEntityData");
        var body = doc.Instances.FirstOrDefault(i => i.TypeName == "PVZCharacterBodyComponentData");
        var camComp = doc.Instances.FirstOrDefault(i => i.TypeName == "PVZCharacterCameraComponentData");
        var health = doc.Instances.FirstOrDefault(i => i.TypeName == "PVZCharacterHealthComponentData");
        var weps = doc.Instances.FirstOrDefault(i => i.TypeName == "PVZCharacterWeaponsComponentData");

        int addedComps = 0;

        // 1. BeamAnchorComponentData -> PVZCharacterEntityData.Components
        if (!doc.Instances.Any(i => i.TypeName == "BeamAnchorComponentData"))
        {
            var dBeam = s_donorGargSoldier.Instances.First(i => i.TypeName == "BeamAnchorComponentData");
            CopyTypeClosure(doc, s_donorGargSoldier, "BeamAnchorComponentData");
            string id = NextSeqId(doc);
            doc.Instances.Add(new DynamicEbxInstance
            {
                Id = id, ExportedGuid = Guid.Parse(id), IsExported = false,
                TypeName = "BeamAnchorComponentData", Fields = dBeam.Fields.DeepClone().AsObject()
            });
            ent.Fields["Components"]!.AsArray().Add(IntPtr(id));
            addedComps++;
        }

        // 2. PVZEntityInteractionComponentData -> PVZCharacterBodyComponentData.Components
        if (body != null && !doc.Instances.Any(i => i.TypeName == "PVZEntityInteractionComponentData"))
        {
            string[] subTypes = { "PVZEnterVehicleInteractionData", "PVZInteractionEntityData", "PVZSoldierManDownInteractionData" };
            var subIds = new JsonArray();
            foreach (var st in subTypes)
            {
                var ds = s_donorGargSoldier.Instances.First(i => i.TypeName == st);
                CopyTypeClosure(doc, s_donorGargSoldier, st);
                string sid = NextSeqId(doc);
                doc.Instances.Add(new DynamicEbxInstance
                {
                    Id = sid, ExportedGuid = Guid.Parse(sid), IsExported = false,
                    TypeName = st, Fields = ds.Fields.DeepClone().AsObject()
                });
                subIds.Add(IntPtr(sid));
            }
            var dInt = s_donorGargSoldier.Instances.First(i => i.TypeName == "PVZEntityInteractionComponentData");
            CopyTypeClosure(doc, s_donorGargSoldier, "PVZEntityInteractionComponentData");
            string iid = NextSeqId(doc);
            var iFields = dInt.Fields.DeepClone().AsObject();
            iFields["Interactions"] = subIds;
            doc.Instances.Add(new DynamicEbxInstance
            {
                Id = iid, ExportedGuid = Guid.Parse(iid), IsExported = false,
                TypeName = "PVZEntityInteractionComponentData", Fields = iFields
            });
            body.Fields["Components"]!.AsArray().Add(IntPtr(iid));
            addedComps++;
        }

        if (addedComps > 0)
        {
            ent.Fields["ClientRuntimeComponentCount"] = AsInt(ent.Fields["ClientRuntimeComponentCount"]) + addedComps;
            ent.Fields["ServerRuntimeComponentCount"] = AsInt(ent.Fields["ServerRuntimeComponentCount"]) + addedComps;
            ent.Fields["ClientRuntimeTransformationCount"] = AsInt(ent.Fields["ClientRuntimeTransformationCount"]) + addedComps;
            ent.Fields["ServerRuntimeTransformationCount"] = AsInt(ent.Fields["ServerRuntimeTransformationCount"]) + addedComps;
        }

        // 2b. PVZCharacterCustomPhysicsMotionComponentData -> PVZCharacterBodyComponentData.Components
        // Present on 19/19 vanilla human soldiers (missing on 18/34 AI soldiers); drives LaunchBuffEffectData
        // custom physics motion. Verified against aizombie_browncoat_base vs aizombie_disco: +1 cC, +1 sC, +0 cX/sX.
        if (body != null && EnsureCustomPhysicsMotionComponent(doc, ent, body))
            Log($"    Added PVZCharacterCustomPhysicsMotionComponentData on {newName}");

        // 3. Ensure at least 3 PVZTargetCameraData slots + ManDown [3] & Spectate [4] cameras, and fix backwards Cameras[0]
        if (camComp != null)
        {
            var cams = camComp.Fields["Cameras"]!.AsArray();
            var existingTargets = cams
                .Select(c => doc.Instances.FirstOrDefault(i => i.Id == c?["id"]?.GetValue<string>()))
                .Where(i => i != null && i.TypeName == "PVZTargetCameraData")
                .ToList();
            if (existingTargets.Count > 0 && AsFloat(existingTargets[0]!.Fields["TargetRotationOffset"], 180f) == 0f)
            {
                var c0 = existingTargets[0]!.Fields;
                c0["TargetRotationOffset"] = 180f;
                c0["KeepTargetPitch"] = true;
                c0["TargetVerticalOffset"] = 0.8f;
                c0["CameraCollisionRayLength"] = 3.8f;
                if (c0["TargetOffset"] is JsonObject toff) { toff["x"] = 1.2f; toff["y"] = 0.5f; }
                Log($"    Fixed backwards Cameras[0] on {newName}");
            }
            if (existingTargets.Count > 0 && existingTargets.Count < 3)
            {
                var donorCamComp = s_donorGargSoldier.Instances.First(i => i.TypeName == "PVZCharacterCameraComponentData");
                var donorTargets = donorCamComp.Fields["Cameras"]!.AsArray()
                    .Select(c => s_donorGargSoldier.Instances.First(i => i.Id == c!["id"]!.GetValue<string>()))
                    .Where(i => i.TypeName == "PVZTargetCameraData")
                    .ToList();
                CopyTypeClosure(doc, s_donorGargSoldier, "PVZTargetCameraData");
                int insertAt = existingTargets.Count;
                for (int ti = existingTargets.Count; ti < 3 && ti < donorTargets.Count; ti++)
                {
                    string cid = NextSeqId(doc);
                    doc.Instances.Add(new DynamicEbxInstance
                    {
                        Id = cid, ExportedGuid = Guid.Parse(cid), IsExported = false,
                        TypeName = "PVZTargetCameraData", Fields = donorTargets[ti].Fields.DeepClone().AsObject()
                    });
                    cams.Insert(insertAt++, IntPtr(cid));
                }
                Log($"    Padded PVZTargetCameraData from {existingTargets.Count} -> 3 on {newName}");
            }
            if (!doc.Instances.Any(i => i.TypeName == "PVZManDownCameraData"))
            {
                var dMd = s_donorGargSoldier.Instances.First(i => i.TypeName == "PVZManDownCameraData");
                CopyTypeClosure(doc, s_donorGargSoldier, "PVZManDownCameraData");
                string cid = NextSeqId(doc);
                doc.Instances.Add(new DynamicEbxInstance
                {
                    Id = cid, ExportedGuid = Guid.Parse(cid), IsExported = false,
                    TypeName = "PVZManDownCameraData", Fields = dMd.Fields.DeepClone().AsObject()
                });
                cams.Add(IntPtr(cid));
            }
            if (!doc.Instances.Any(i => i.TypeName == "PVZSpectateCameraData"))
            {
                var dSp = s_donorGargSoldier.Instances.First(i => i.TypeName == "PVZSpectateCameraData");
                CopyTypeClosure(doc, s_donorGargSoldier, "PVZSpectateCameraData");
                string cid = NextSeqId(doc);
                doc.Instances.Add(new DynamicEbxInstance
                {
                    Id = cid, ExportedGuid = Guid.Parse(cid), IsExported = false,
                    TypeName = "PVZSpectateCameraData", Fields = dSp.Fields.DeepClone().AsObject()
                });
                cams.Add(IntPtr(cid));
            }
        }

        // 4. Entity fields (matching proven mpzombie_gargantuar)
        ent.Fields["DefaultTeam"] = "TeamNeutral";
        ent.Fields["MaxHealth"] = spec.MaxHp;
        ent.Fields["PlayerSpawnType"] = "PlayerSpawnType_HumanPlayer";
        string curIdent = ent.Fields["Identifier"]?.GetValue<string>() ?? "";
        if (!curIdent.StartsWith("class_", StringComparison.OrdinalIgnoreCase))
            ent.Fields["Identifier"] = spec.IsPlantTeam ? "class_plant_peashooter" : "class_zombie_soldier";
        ent.Fields["DeserterBuff"] = ExtPtr("gameplay/weapons/common/buffs/desertermode");
        ent.Fields["ProjectileSpawnArray"] = new JsonArray();
        if (ent.Fields.ContainsKey("UseLargeAABBWhenNotAlive"))
            ent.Fields["UseLargeAABBWhenNotAlive"] = false;

        string vanillaPhys = RefName(ent.Fields["CharacterPhysics"]);
        if (!string.IsNullOrEmpty(vanillaPhys))
        {
            string physPath = CreateOrClonePhysics(spec, vanillaPhys);
            if (!physPath.Equals(vanillaPhys, StringComparison.OrdinalIgnoreCase))
            {
                ent.Fields["CharacterPhysics"] = ExtPtr(physPath);
                // Keep CharacterPhysicsBodyData.CharacterPhysics in sync so Havok uses the cloned mass/states!
                foreach (var pb in doc.Instances.Where(i => i.TypeName == "CharacterPhysicsBodyData" && i.Fields.ContainsKey("CharacterPhysics")))
                    pb.Fields["CharacterPhysics"] = ExtPtr(physPath);
            }
        }

        if (health != null)
        {
            health.Fields["MaxHealth"] = spec.MaxHp;
            health.Fields["SpawnRestrictedInput"] = ExtPtr("gameplay/soldiers/spawninputrestriction");
            if (health.Fields["ReviveHealthMultipliers"] is not JsonArray rhm || rhm.Count == 0)
                health.Fields["ReviveHealthMultipliers"] = new JsonArray { 0.5f };
        }
        if (weps != null)
        {
            if (weps.Fields["DefaultAimingController"] == null || weps.Fields["DefaultAimingController"]!.ToJsonString() == "null")
                weps.Fields["DefaultAimingController"] = ExtPtr(s_aimDefaultNoZoom.Pg, s_aimDefaultNoZoom.Ig);
            if (weps.Fields.ContainsKey("AmmoClipIncreaseMultiplier"))
                weps.Fields["AmmoClipIncreaseMultiplier"] = 1.0f;
        }

        // 5. Ensure PlayerEntryComponentData uses GW2's user-rebindable soldier input assets
        // (17 legacy AI soldiers ship with peashooterinputconcepts/peashooterinputmapping, which are absent
        // from InputConfigurationAsset.UserConfigurableActionMaps and leave Interact locked to E and
        // Ability 2/3 keyboard concepts unbound).
        foreach (var entryComp in doc.Instances.Where(i => i.TypeName == "PlayerEntryComponentData"))
        {
            bool changedInput = false;
            if (!IsExtRef(entryComp.Fields["InputConceptDefinition"], s_soldierInputConcepts.Pg, s_soldierInputConcepts.Ig))
            {
                entryComp.Fields["InputConceptDefinition"] = ExtPtr(s_soldierInputConcepts.Pg, s_soldierInputConcepts.Ig);
                changedInput = true;
            }
            if (!IsExtRef(entryComp.Fields["InputMapping"], s_soldierInputMapping.Pg, s_soldierInputMapping.Ig))
            {
                entryComp.Fields["InputMapping"] = ExtPtr(s_soldierInputMapping.Pg, s_soldierInputMapping.Ig);
                changedInput = true;
            }
            if (entryComp.Fields.TryGetPropertyValue("ForbiddenForHuman", out var ffh) && ffh?.GetValue<bool>() == true)
            {
                entryComp.Fields["ForbiddenForHuman"] = false;
                changedInput = true;
            }
            if (changedInput)
            {
                s_fixedInputSoldiers++;
                Log($"    Fixed PlayerEntryComponentData input refs -> venicesoldierinput* on {newName}");
            }
        }

        SaveAddedDoc(newName, doc, CsbBundle);
        // Register blueprint + ALL exported instances except SpecialModeComponentData
        // (matches 100% of vanilla human & AI soldiers in CSB NR: PVZCharacterBlueprint, PVZCharacterEntityData,
        // SyncedBoolEntityData, LogicPrefabReferenceObjectData, LogicReferenceObjectData; never SpecialModeComponentData or CharacterPhysicsData).
        s_csbNrAdds.Add((doc.PartitionGuid, doc.PrimaryInstanceGuid));
        foreach (var inst in doc.Instances)
        {
            if (inst.IsExported && inst.ExportedGuid != Guid.Empty && inst.TypeName != "SpecialModeComponentData")
                s_csbNrAdds.Add((doc.PartitionGuid, inst.ExportedGuid));
        }

        return newName;
    }

    private static bool EnsureCustomPhysicsMotionComponent(DynamicEbxDocument doc, DynamicEbxInstance ent, DynamicEbxInstance body)
    {
        if (doc.Instances.Any(i => i.TypeName == "PVZCharacterCustomPhysicsMotionComponentData"))
            return false;
        var dCpm = s_donorSwatSoldier.Instances.First(i => i.TypeName == "PVZCharacterCustomPhysicsMotionComponentData");
        CopyTypeClosure(doc, s_donorSwatSoldier, "PVZCharacterCustomPhysicsMotionComponentData");
        string cid = NextSeqId(doc);
        doc.Instances.Add(new DynamicEbxInstance
        {
            Id = cid, ExportedGuid = Guid.Parse(cid), IsExported = false,
            TypeName = "PVZCharacterCustomPhysicsMotionComponentData",
            Fields = dCpm.Fields.DeepClone().AsObject()
        });
        body.Fields["Components"]!.AsArray().Add(IntPtr(cid));
        ent.Fields["ClientRuntimeComponentCount"] = AsInt(ent.Fields["ClientRuntimeComponentCount"]) + 1;
        ent.Fields["ServerRuntimeComponentCount"] = AsInt(ent.Fields["ServerRuntimeComponentCount"]) + 1;
        return true;
    }

    private static void PatchGargantuarBaselineSoldier()
    {
        const string gargSoldier = "mods/playable_gargantuar/soldiers/mpzombie_gargantuar";
        const string gargPhys = "mods/playable_gargantuar/physics/mpzombie_gargantuar_physics";

        var sDoc = s_ws.LoadEbxDocument(gargSoldier, fromVanillaOnly: false);
        var ent = sDoc.Instances.First(i => i.TypeName == "PVZCharacterEntityData");
        var body = sDoc.Instances.First(i => i.TypeName == "PVZCharacterBodyComponentData");
        bool sChanged = EnsureCustomPhysicsMotionComponent(sDoc, ent, body);
        var (pPg, pIg) = ResolveAssetGuids(gargPhys);
        foreach (var pb in sDoc.Instances.Where(i => i.TypeName == "CharacterPhysicsBodyData" && i.Fields.ContainsKey("CharacterPhysics")))
        {
            if (!IsExtRef(pb.Fields["CharacterPhysics"], pPg, pIg))
            {
                pb.Fields["CharacterPhysics"] = ExtPtr(gargPhys);
                sChanged = true;
            }
        }
        if (sChanged)
        {
            s_ws.SaveEbxDocument(gargSoldier, sDoc, isAdded: true, checkpoint: false);
            EnsureEbxInBundle(gargSoldier, CsbBundle);
            Log("Patched baseline mpzombie_gargantuar: added PVZCharacterCustomPhysicsMotionComponentData & synced CharacterPhysicsBodyData.");
        }

        var pDoc = s_ws.LoadEbxDocument(gargPhys, fromVanillaOnly: false);
        var pf = pDoc.Instances[0].Fields;
        pf["Mass"] = 150f;
        if (pf.ContainsKey("PushableObjectWeight")) pf["PushableObjectWeight"] = 150f;
        if (pf.ContainsKey("JumpPenaltyTime")) pf["JumpPenaltyTime"] = 0f;
        if (pf.ContainsKey("JumpPenaltyFactor")) pf["JumpPenaltyFactor"] = 0f;
        foreach (var og in pDoc.Instances.Where(i => i.TypeName == "OnGroundStateData"))
            og.Fields["AllowedDistanceFromGround"] = 0.5f;
        s_ws.SaveEbxDocument(gargPhys, pDoc, isAdded: true, checkpoint: false);
        EnsureEbxInBundle(gargPhys, CsbBundle);
        Log("Patched baseline mpzombie_gargantuar_physics: Mass=150, AllowedDistanceFromGround=0.5.");
    }

    private static void PatchVanillaAiJumpWeapons()
    {
        // Strip Foot Soldier RPZ SpecialModeWeaponComponentData + SpecialModeBuffEffectData from
        // futureimphighjump and roboassaultjetpackjump so rigs without SpecialModeComponentData (e.g. Exploding Imp)
        // or without the RPZ ANT enum cannot stall, and normalize cooldowns/deploy flags across all 4 AI jump weapons.
        void StripSpecialModeFromBuff(string buffPath)
        {
            string low = buffPath.ToLowerInvariant();
            var bDoc = s_ws.LoadEbxDocument(low, fromVanillaOnly: true);
            var smIds = bDoc.Instances.Where(i => i.TypeName == "SpecialModeBuffEffectData").Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (smIds.Count == 0) return;
            var effects = bDoc.Instances[0].Fields["BuffEffects"]!.AsArray();
            for (int i = effects.Count - 1; i >= 0; i--)
                if (effects[i] is JsonObject o && o["id"] != null && smIds.Contains(o["id"]!.GetValue<string>()))
                    effects.RemoveAt(i);
            s_ws.SaveEbxDocument(low, bDoc, isAdded: false, checkpoint: false);
        }

        StripSpecialModeFromBuff("gameplay/weapons/ai/zombie/futureimp/highjump/futureimphighjumpbuff");
        StripSpecialModeFromBuff("gameplay/weapons/ai/zombie/roboassault/jetpackjump/jetpackjumpbuff");

        var specs = new[]
        {
            (Bp: "gameplay/weapons/ai/zombie/futureimp/highjump/futureimphighjump_weapon", StripSm: true, Reload: 4.0f),
            (Bp: "gameplay/weapons/ai/zombie/roboassault/jetpackjump/roboassaultjetpackjump_weapon", StripSm: true, Reload: 4.0f),
            (Bp: "gameplay/weapons/ai/zombie/karateminion/karatehighjump/karatehighjump_weapon", StripSm: false, Reload: 3.5f),
            (Bp: "gameplay/weapons/ai/zombie/zensensei/highjump/zensenseihighjump_weapon", StripSm: false, Reload: 3.5f),
        };
        foreach (var (bp, stripSm, reload) in specs)
        {
            string low = bp.ToLowerInvariant();
            var doc = s_ws.LoadEbxDocument(low, fromVanillaOnly: true);
            var root = doc.Instances[0];
            var wd = doc.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
            if (stripSm)
            {
                var smInsts = doc.Instances.Where(i => i.TypeName == "SpecialModeWeaponComponentData").Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var comps = wd.Fields["Components"]!.AsArray();
                int removed = 0;
                for (int i = comps.Count - 1; i >= 0; i--)
                {
                    if (comps[i] is JsonObject o && o["id"] != null && smInsts.Contains(o["id"]!.GetValue<string>()))
                    {
                        comps.RemoveAt(i);
                        removed++;
                    }
                }
                foreach (var connKey in new[] { "EventConnections", "PropertyConnections", "LinkConnections" })
                {
                    if (root.Fields[connKey] is JsonArray ecs)
                    {
                        for (int i = ecs.Count - 1; i >= 0; i--)
                        {
                            var ec = ecs[i]?.AsObject();
                            string? sId = ec?["Source"]?["id"]?.GetValue<string>();
                            string? tId = ec?["Target"]?["id"]?.GetValue<string>();
                            if ((sId != null && smInsts.Contains(sId)) || (tId != null && smInsts.Contains(tId)))
                                ecs.RemoveAt(i);
                        }
                    }
                }
                if (removed > 0)
                {
                    wd.Fields["ClientRuntimeComponentCount"] = Math.Max(0, AsInt(wd.Fields["ClientRuntimeComponentCount"]) - removed);
                    wd.Fields["ServerRuntimeComponentCount"] = Math.Max(1, AsInt(wd.Fields["ServerRuntimeComponentCount"]) - removed);
                }
            }
            if (wd.Fields["WeaponStates"] is JsonArray wsArr && wsArr.Count > 0 && wsArr[0] is JsonObject ws0)
            {
                ws0["SkipDeployAnimation"] = false;
                ws0["SkipFireAnimation"] = false;
            }
            wd.Fields["WeaponFiringEnabled"] = true;
            wd.Fields["IsManualSelectionAllowed"] = true;
            wd.Fields["SwitchToPrimaryWhenOutOfAmmo"] = true;
            wd.Fields["WaitForFireBeforeSwitchToPrimaryWhenOutOfAmmo"] = true;
            wd.Fields["FireAndSwitchBackToPrevSupported"] = true;
            wd.Fields["AllowSwitchingToWeaponOutOfAmmo"] = false;
            wd.Fields["AllowSwitchingToWeaponReloading"] = false;
            var wf = doc.Instances.FirstOrDefault(i => i.TypeName == "PVZWeaponFiringData");
            if (wf != null)
            {
                wf.Fields["DeployTime"] = 0.0f;
                wf.Fields["ReactivateCooldownTime"] = 0.0f;
            }
            var ff = doc.Instances.FirstOrDefault(i => i.TypeName == "FiringFunctionData");
            if (ff?.Fields["FireLogic"] is JsonObject fl)
            {
                fl["ReloadTime"] = reload;
                fl["ReloadThreshold"] = 1.0f;
                fl["AlwaysAutoReload"] = true;
                fl["ForceReloadActionOnFireTrigger"] = true;
            }
            s_ws.SaveEbxDocument(low, doc, isAdded: false, checkpoint: false);
            s_alreadyTouchedWeapons.Add(low);
        }
        Log("Normalized futureimphighjump, roboassaultjetpackjump, karatehighjump, and zensenseihighjump (stripped RPZ SpecialMode, SkipDeploy/SkipFire=false, cooldowns=3.5-4s).");
    }

    private static bool StripSpecialModeComponents(DynamicEbxDocument doc, DynamicEbxInstance wd, bool onlyEmptyId = false)
    {
        var root = doc.Instances[0];
        var smInsts = doc.Instances
            .Where(i => i.TypeName == "SpecialModeWeaponComponentData" &&
                (!onlyEmptyId || string.IsNullOrEmpty(i.Fields["ID"]?.GetValue<string>())))
            .Select(i => i.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (smInsts.Count == 0) return false;
        var comps = wd.Fields["Components"]!.AsArray();
        int removed = 0;
        for (int i = comps.Count - 1; i >= 0; i--)
        {
            if (comps[i] is JsonObject o && o["id"] != null && smInsts.Contains(o["id"]!.GetValue<string>()))
            {
                comps.RemoveAt(i);
                removed++;
            }
        }
        foreach (var connKey in new[] { "EventConnections", "PropertyConnections", "LinkConnections" })
        {
            if (root.Fields[connKey] is JsonArray ecs)
            {
                for (int i = ecs.Count - 1; i >= 0; i--)
                {
                    var ec = ecs[i]?.AsObject();
                    string? sId = ec?["Source"]?["id"]?.GetValue<string>();
                    string? tId = ec?["Target"]?["id"]?.GetValue<string>();
                    if ((sId != null && smInsts.Contains(sId)) || (tId != null && smInsts.Contains(tId)))
                        ecs.RemoveAt(i);
                }
            }
        }
        if (removed > 0)
        {
            wd.Fields["ClientRuntimeComponentCount"] = Math.Max(0, AsInt(wd.Fields["ClientRuntimeComponentCount"]) - removed);
            wd.Fields["ServerRuntimeComponentCount"] = Math.Max(0, AsInt(wd.Fields["ServerRuntimeComponentCount"]) - removed);
            return true;
        }
        return false;
    }

    private static void SaveWsbBuff(string buffName, DynamicEbxDocument doc)
    {
        SaveAddedDoc(buffName, doc, WsbBundle);
        s_wsbNrAdds.Add((doc.PartitionGuid, doc.PrimaryInstanceGuid));
    }

    private static void RemoveBuffEffectsByType(DynamicEbxDocument bDoc, params string[] dropTypes)
    {
        var dropSet = new HashSet<string>(dropTypes, StringComparer.OrdinalIgnoreCase);
        var dropIds = bDoc.Instances.Where(i => dropSet.Contains(i.TypeName)).Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (dropIds.Count == 0) return;
        if (bDoc.Instances[0].Fields["BuffEffects"] is JsonArray arr)
        {
            for (int i = arr.Count - 1; i >= 0; i--)
                if (arr[i] is JsonObject o && o["id"] != null && dropIds.Contains(o["id"]!.GetValue<string>()))
                    arr.RemoveAt(i);
        }
    }

    private static void SetUnlockConfig(string unlockPath, int? magCap = null, int? magCount = null, bool? switchToPrimary = null, string? bpbOverride = null)
    {
        string low = unlockPath.ToLowerInvariant();
        EnsureEbxInBundle(low, CsbBundle);
        var ud = s_ws.LoadEbxDocument(low, fromVanillaOnly: false);
        var uf = ud.Instances[0].Fields;
        uf["AutoAvailable"] = true;
        uf["AvailableForPlayer"] = "UnlockAvailability_All";
        if (!string.IsNullOrEmpty(bpbOverride) && uf["WeaponBlueprintBundleReference"] is JsonObject bpbRef)
            bpbRef["Name"] = bpbOverride;
        if (uf["WeaponData"] is JsonObject uwd)
        {
            if (magCap.HasValue) uwd["MagCapacity"] = magCap.Value;
            if (magCount.HasValue) uwd["MagCount"] = magCount.Value;
            if (switchToPrimary.HasValue) uwd["SwitchToPrimaryWhenOutOfAmmo"] = switchToPrimary.Value;
        }
        s_ws.SaveEbxDocument(low, ud, isAdded: false, checkpoint: false);
    }

    private static void ConfigureFireBuffWeapon(string weaponBp, string unlockPath, string buffPath, float reloadTime, bool stripSm = true, bool addSecondBa = false, bool keepExistingBa = false)
    {
        string low = weaponBp.ToLowerInvariant();
        var doc = s_ws.LoadEbxDocument(low, fromVanillaOnly: true);
        var wd = doc.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
        if (stripSm) StripSpecialModeComponents(doc, wd);

        var comps = wd.Fields["Components"]!.AsArray();
        var activeIds = comps.Select(c => c?["id"]?.GetValue<string>() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingBa = doc.Instances.FirstOrDefault(i => activeIds.Contains(i.Id) && i.TypeName == "BuffApplicatorComponentData");

        if (existingBa != null && !addSecondBa)
        {
            existingBa.Fields["Buff"] = ExtPtr(buffPath);
            existingBa.Fields["ApplyOnWeaponFire"] = true;
            existingBa.Fields["ApplyOnWeaponFireOnlyWhileBuffActive"] = false;
            existingBa.Fields["ApplyOnWeaponFireAutomatic"] = false;
            existingBa.Fields["ApplyOnWeaponActive"] = false;
            existingBa.Fields["ApplyOnWeaponCharging"] = false;
            existingBa.Fields["ApplyOnWeaponPriming"] = false;
            existingBa.Fields["RefreshOnWeaponActive"] = false;
            existingBa.Fields["KillOnOutOfAmmo"] = false;
            existingBa.Fields["KillOnMeleeAttackerDiedToVictim"] = false;
            existingBa.Fields["KillOnMeleeAttackerDied"] = false;
            existingBa.Fields["KillOnMeleeVictimDefended"] = false;
            existingBa.Fields["KillOnMeleeDefended"] = false;
            existingBa.Fields["KillOnMeleeAttackEndedToVictim"] = false;
            existingBa.Fields["KillOnMeleeRecoveryStarted"] = false;
            existingBa.Fields["KillOnMeleeRecoveryFinished"] = false;
            existingBa.Fields["ApplyOnCollision"] = true;
            existingBa.Fields["ApplyOnShockwave"] = true;
        }
        else
        {
            var donorBa = s_donorRpz.Instances.First(i => i.TypeName == "BuffApplicatorComponentData");
            CopyTypeClosure(doc, s_donorRpz, "BuffApplicatorComponentData");
            string newId = NextSeqId(doc);
            var bf = donorBa.Fields.DeepClone().AsObject();
            bf["Buff"] = ExtPtr(buffPath);
            bf["ApplyOnWeaponFire"] = true;
            bf["ApplyOnWeaponActive"] = false;
            bf["ApplyOnCollision"] = true;
            bf["ApplyOnShockwave"] = true;
            doc.Instances.Add(new DynamicEbxInstance
            {
                Id = newId, ExportedGuid = Guid.Parse(newId), IsExported = false,
                TypeName = "BuffApplicatorComponentData", Fields = bf
            });
            // Insert before any non-ComponentData EntityData (matches 90/90 vanilla ApplyOnWeaponFire weapons;
            // fixes singularityteleport_weapon where PlayVFXEntityData/SoundEntityData preceded appended components).
            comps.Insert(0, IntPtr(newId));
            wd.Fields["ServerRuntimeComponentCount"] = AsInt(wd.Fields["ServerRuntimeComponentCount"]) + 1;
            if (existingBa != null && keepExistingBa)
            {
                existingBa.Fields["ApplyOnWeaponFire"] = true;
                existingBa.Fields["ApplyOnWeaponActive"] = false;
            }
        }

        if (wd.Fields["WeaponStates"] is JsonArray wsArr && wsArr.Count > 0 && wsArr[0] is JsonObject ws0)
        {
            ws0["SkipDeployAnimation"] = false;
            ws0["SkipFireAnimation"] = false;
        }
        wd.Fields["WeaponFiringEnabled"] = true;
        wd.Fields["IsManualSelectionAllowed"] = true;
        wd.Fields["SwitchToPrimaryWhenOutOfAmmo"] = true;
        wd.Fields["WaitForFireBeforeSwitchToPrimaryWhenOutOfAmmo"] = true;
        wd.Fields["FireAndSwitchBackToPrevSupported"] = true;
        wd.Fields["AllowSwitchingToWeaponOutOfAmmo"] = false;
        wd.Fields["AllowSwitchingToWeaponReloading"] = false;
        if (wd.Fields.ContainsKey("GroundWeapon")) wd.Fields["GroundWeapon"] = false;
        if (wd.Fields.ContainsKey("RootedWeapon")) wd.Fields["RootedWeapon"] = false;

        var wf = doc.Instances.FirstOrDefault(i => i.TypeName == "PVZWeaponFiringData");
        if (wf != null)
        {
            wf.Fields["DeployTime"] = 0.05f;
            wf.Fields["ReactivateCooldownTime"] = 0.0f;
            if (wf.Fields.ContainsKey("StopWhenFiredTime")) wf.Fields["StopWhenFiredTime"] = 0.0f;
        }
        var ff = doc.Instances.FirstOrDefault(i => i.TypeName == "FiringFunctionData");
        if (ff != null)
        {
            if (ff.Fields["Shot"] is JsonObject sh)
                sh["SpawnDelay"] = 0.0f;
            var fl = ff.Fields["FireLogic"]!.AsObject();
            fl["FireLogicType"] = "fltSingleFire";
            fl["ReloadType"] = "rtSingleBullet";
            fl["ReloadTime"] = reloadTime;
            fl["ReloadThreshold"] = 1.0f;
            fl["PreFireDelay"] = 0.0f;
            fl["RateOfFire"] = Math.Max(AsFloat(fl["RateOfFire"], 300f), 300f);
            fl["AlwaysAutoReload"] = true;
            fl["ForceReloadActionOnFireTrigger"] = true;
            var am = ff.Fields["Ammo"]!.AsObject();
            am["MagazineCapacity"] = 1;
            am["InitialNumberOfMagazines"] = -1;
            am["NumberOfMagazines"] = -1;
            am["AutoReplenishMagazine"] = false;
        }

        s_ws.SaveEbxDocument(low, doc, isAdded: false, checkpoint: false);
        s_alreadyTouchedWeapons.Add(low);
        SetUnlockConfig(unlockPath, magCap: 1, magCount: -1, switchToPrimary: true);
    }

    private static void PatchBrokenAiAbilities()
    {
        // 1. Super Goatify -> repoint unlock from hollow gathersun dummy weapon to Rose's Psychedelic Goatify!
        // Protect vanilla goatpsychedelic_weapon from ever being mutated by PatchAiWeapon.
        s_alreadyTouchedWeapons.Add("gameplay/weapons/rose/goat/goat_psychedelic/goatpsychedelic_weapon");
        SetUnlockConfig(
            "gameplay/weapons/ai/plant/ai_sunflowerqueen/goattransform/u_hypnosunflowerqueen_supergoatify",
            magCap: 1, magCount: -1, switchToPrimary: true,
            bpbOverride: "weapons/goatpsychedelic_weapon_bpb");

        // 2. Gather Sun (now exclusive owner of sunflowerqueen_gathersunweapon_bpb) -> real AoE Sun-Heal Burst!
        {
            const string healBuff = "mods/playable_ai/buffs/gathersun_heal";
            var bDoc = CloneVanillaDoc("gameplay/weapons/common/buffs/healbelchself_lasergoat", healBuff);
            bDoc.Instances[0].Fields["BuffRestrictors"] = new JsonArray();
            var ctrl = bDoc.Instances.First(i => i.TypeName == "TimedBuffStateControllerData");
            ctrl.Fields["IntroTime"] = 0.0f;
            ctrl.Fields["Duration"] = 3.0f;
            ctrl.Fields["MinPowerThreshold"] = 0.0f;
            ctrl.Fields["MaxPowerThreshold"] = 1.0f;
            var dot = bDoc.Instances.First(i => i.TypeName == "DamageOverTimeBuffEffectData");
            dot.Fields["Damage"] = -25.0f; // +300 HP self-heal over 3s (12 ticks)
            dot.Fields["Period"] = 0.25f;
            dot.Fields["DamageType"] = "DamageType_Heal";
            var spr = bDoc.Instances.First(i => i.TypeName == "BuffSpreaderBuffEffectData");
            spr.Fields["Radius"] = 10.0f;
            spr.Fields["Period"] = 0.5f;
            spr.Fields["MinPowerThreshold"] = 0.0f;
            spr.Fields["MaxPowerThreshold"] = 1.0f;
            spr.Fields["ApplicationLimit"] = -1;
            spr.Fields["SpreadOnTrigger"] = false;
            SaveWsbBuff(healBuff, bDoc);
            ConfigureFireBuffWeapon(
                "gameplay/weapons/ai/plant/ai_sunflowerqueen/gathersun/sunflowerqueen_gathersunweapon",
                "gameplay/weapons/ai/plant/ai_sunflowerqueen/gathersun/u_sunflowerqueen_gathersunweapon",
                healBuff, reloadTime: 12.0f);
        }

        // 3. All 5 AI Teleport / Warp abilities (Gnome Time Warp, Super Bean Teleport/Warp Dodge, Baron Bat Warp/Shadow Dodge)
        // Vanilla AI warps either had 0 BuffApplicators (singularityteleport) or Permanent + SyncWarp=false (superbean/baron).
        // Clone Scientist's proven player-synced warpmode (Timed + SyncWarp=true) without slot-locking UIContinuousAbility/InputRestrictor.
        void CreatePlayerWarpBuff(string buffName, float intro, float dur, float distZ, float offY)
        {
            var bDoc = CloneVanillaDoc("gameplay/weapons/common/buffs/warpmode", buffName);
            RemoveBuffEffectsByType(bDoc, "UIContinuousAbilityBuffEffectData", "InputRestrictorBuffEffectData", "InteractionRestrictorBuffEffectData");
            var ctrl = bDoc.Instances.First(i => i.TypeName == "TimedBuffStateControllerData");
            ctrl.Fields["IntroTime"] = intro;
            ctrl.Fields["Duration"] = dur;
            var warp = bDoc.Instances.First(i => i.TypeName == "WarpBuffEffectData");
            warp.Fields["SyncWarp"] = true;
            warp.Fields["DirectionRelativeToSource"] = false;
            warp.Fields["Distance"] = new JsonObject { ["x"] = 0f, ["y"] = 0f, ["z"] = distZ };
            warp.Fields["Offset"] = new JsonObject { ["x"] = 0f, ["y"] = offY, ["z"] = 0f };
            SaveWsbBuff(buffName, bDoc);
        }
        const string warpLongBuff = "mods/playable_ai/buffs/ai_warp_long";
        const string warpDodgeBuff = "mods/playable_ai/buffs/ai_warp_dodge";
        CreatePlayerWarpBuff(warpLongBuff, intro: 0.2f, dur: 0.2f, distZ: 22.0f, offY: 1.0f);
        CreatePlayerWarpBuff(warpDodgeBuff, intro: 0.08f, dur: 0.15f, distZ: 14.0f, offY: 0.5f);

        ConfigureFireBuffWeapon("gameplay/weapons/ai/gnome/gnomesingularityteleport/singularityteleport_weapon", "gameplay/weapons/ai/gnome/gnomesingularityteleport/u_singularityteleport", warpLongBuff, reloadTime: 7.0f);
        ConfigureFireBuffWeapon("gameplay/weapons/ai/plant/superbean/teleport/laserbean_teleport_weapon", "gameplay/weapons/ai/plant/superbean/teleport/u_superbean_teleport", warpLongBuff, reloadTime: 7.0f);
        ConfigureFireBuffWeapon("gameplay/weapons/ai/zombie/gravedigger/batwarp/ai_batwarp_weapon", "gameplay/weapons/ai/zombie/gravedigger/batwarp/u_ai_batwarp", warpLongBuff, reloadTime: 7.0f);
        ConfigureFireBuffWeapon("gameplay/weapons/ai/plant/superbean/warpdodge/superbean_dodgewarp_weapon", "gameplay/weapons/ai/plant/superbean/warpdodge/u_superbean_warpdodge", warpDodgeBuff, reloadTime: 5.0f);
        ConfigureFireBuffWeapon("gameplay/weapons/ai/zombie/gravedigger/hitwarpdodge/ai_hitwarpdodge", "gameplay/weapons/ai/zombie/gravedigger/hitwarpdodge/u_ai_hitwarpdodge", warpDodgeBuff, reloadTime: 5.0f);

        // 4. Hollow Giga-Torchwood Trample -> real Sprint + Knockback + 100-damage Trample charge (works on Giga-Torchwood & Imitater)
        {
            const string trampleBuff = "mods/playable_ai/buffs/gigatorchwood_trample";
            var bDoc = CloneVanillaDoc("gameplay/weapons/common/buffs/berzerkersprinttacklemode", trampleBuff);
            RemoveBuffEffectsByType(bDoc, "SpecialModeBuffEffectData", "UIContinuousAbilityBuffEffectData", "InputRestrictorBuffEffectData", "InteractionRestrictorBuffEffectData");
            var ctrl = bDoc.Instances.First(i => i.TypeName == "TimedBuffStateControllerData");
            ctrl.Fields["IntroTime"] = 0.15f;
            ctrl.Fields["Duration"] = 0.65f;
            var spr = bDoc.Instances.First(i => i.TypeName == "SprintBuffEffectData");
            spr.Fields["SprintSpeed"] = 45.0f;
            spr.Fields["TimeAtMaxSpeed"] = 0.55f;
            spr.Fields["TimeInBleedOff"] = 0.25f;
            spr.Fields["PrimingTime"] = 0.05f;
            var bld = bDoc.Instances.First(i => i.TypeName == "BulldozerTrapezoidAuraBuffEffectData");
            bld.Fields["Damage"] = 100.0f;
            bld.Fields["Length"] = 4.0f;
            bld.Fields["NearWidth"] = 3.5f;
            bld.Fields["FarWidth"] = 3.5f;
            bld.Fields["MinPowerThreshold"] = 0.0f;
            bld.Fields["MaxPowerThreshold"] = 1.0f;
            var bst = bDoc.Instances.First(i => i.TypeName == "BuffSpreaderTrapezoidBuffEffectData");
            bst.Fields["Length"] = 4.0f;
            bst.Fields["NearWidth"] = 3.5f;
            bst.Fields["FarWidth"] = 3.5f;
            bst.Fields["MinPowerThreshold"] = 0.0f;
            bst.Fields["MaxPowerThreshold"] = 1.0f;
            foreach (var i in bDoc.Instances.Where(x => x.TypeName is "IgnoreCharacterCollisionBuffEffectData" or "VFXBuffEffectData"))
                i.Fields["MinPowerThreshold"] = 0.0f;
            SaveWsbBuff(trampleBuff, bDoc);
            ConfigureFireBuffWeapon(
                "gameplay/weapons/ai/plant/gigatorchwood/gigatorchwoodtrample/gigatorchwoodtrampleweapon",
                "gameplay/weapons/ai/plant/gigatorchwood/gigatorchwoodtrample/u_gigatorchwood_trample",
                trampleBuff, reloadTime: 10.0f);
        }

        // 5. Gnome Shield (Giga Gnome & Gnome King) + Future Bean Shield secondary armor (for Imitater + Super Bean)
        // Vanilla shieldmodesuperbean has empty BuffEffects and only activates a shield on aiplant_superbean.
        {
            const string gnomeShieldBuff = "mods/playable_ai/buffs/gnome_singularity_armor";
            var bDoc = CloneVanillaDoc("gameplay/weapons/common/buffs/torchwood_barkamor_mode", gnomeShieldBuff);
            bDoc.Instances[0].Fields["BuffRestrictors"] = new JsonArray();
            RemoveBuffEffectsByType(bDoc, "ResetAbilityBuffEffectData", "UIContinuousAbilityBuffEffectData");
            var ctrl = bDoc.Instances.First(i => i.TypeName == "TimedBuffStateControllerData");
            ctrl.Fields["IntroTime"] = 0.15f;
            ctrl.Fields["Duration"] = 10.0f;
            var arm = bDoc.Instances.First(i => i.TypeName == "ArmorBuffEffectData");
            arm.Fields["MinPowerMultiplier"] = 0.35f;
            arm.Fields["MaxPowerMultiplier"] = 0.35f; // 65% damage reduction
            var spd = bDoc.Instances.First(i => i.TypeName == "MovementSpeedBuffEffectData");
            spd.Fields["MinPowerMultiplier"] = 1.15f;
            spd.Fields["MaxPowerMultiplier"] = 1.15f;
            // Add Singularity AoE damage spreader + violet/gold shader glow
            var donorSing = s_ws.LoadEbxDocument("gameplay/weapons/ai/gnome/singularitybase", fromVanillaOnly: true);
            var dSpr = donorSing.Instances.First(i => i.TypeName == "BuffSpreaderBuffEffectData");
            CopyTypeClosure(bDoc, donorSing, "BuffSpreaderBuffEffectData");
            Guid sprGuid = DGuid("ig:" + gnomeShieldBuff + ":spreader");
            var sprFields = dSpr.Fields.DeepClone().AsObject();
            sprFields["Buff"] = ExtPtr("gameplay/weapons/ai/gnome/singularitydamage");
            sprFields["Radius"] = 5.5f;
            sprFields["Period"] = 0.4f;
            sprFields["MinPowerThreshold"] = 0.0f;
            sprFields["MaxPowerThreshold"] = 1.0f;
            bDoc.Instances.Add(new DynamicEbxInstance { Id = sprGuid.ToString(), ExportedGuid = sprGuid, IsExported = true, TypeName = "BuffSpreaderBuffEffectData", Fields = sprFields });
            var donorTint = s_ws.LoadEbxDocument("gameplay/weapons/common/buffs/supergoatify_colortint", fromVanillaOnly: true);
            CopyTypeClosure(bDoc, donorTint, "ShaderBuffEffectData");
            CopyTypeClosure(bDoc, donorTint, "BuffPowerShaderBuffEffectData");
            Guid shGuid = DGuid("ig:" + gnomeShieldBuff + ":shader");
            var shFields = donorTint.Instances.First(i => i.TypeName == "ShaderBuffEffectData").Fields.DeepClone().AsObject();
            shFields["Value"] = new JsonObject { ["x"] = 1.6f, ["y"] = 0.7f, ["z"] = 2.0f, ["w"] = 0f };
            bDoc.Instances.Add(new DynamicEbxInstance { Id = shGuid.ToString(), ExportedGuid = shGuid, IsExported = true, TypeName = "ShaderBuffEffectData", Fields = shFields });
            Guid bpGuid = DGuid("ig:" + gnomeShieldBuff + ":bpshader");
            var bpFields = donorTint.Instances.First(i => i.TypeName == "BuffPowerShaderBuffEffectData").Fields.DeepClone().AsObject();
            bDoc.Instances.Add(new DynamicEbxInstance { Id = bpGuid.ToString(), ExportedGuid = bpGuid, IsExported = true, TypeName = "BuffPowerShaderBuffEffectData", Fields = bpFields });
            var effArr = bDoc.Instances[0].Fields["BuffEffects"]!.AsArray();
            effArr.Add(IntPtr(sprGuid.ToString()));
            effArr.Add(IntPtr(shGuid.ToString()));
            effArr.Add(IntPtr(bpGuid.ToString()));
            SaveWsbBuff(gnomeShieldBuff, bDoc);
            ConfigureFireBuffWeapon(
                "gameplay/weapons/ai/gnome/gnomesingularityshield/singularityshield_weapon",
                "gameplay/weapons/ai/gnome/gnomesingularityshield/u_singularityshield",
                gnomeShieldBuff, reloadTime: 16.0f);

            // Secondary 50% armor buff on Future Bean Shield & Chili Shield so Imitater (without Super Bean's shield component) also gets 10s of 50% armor
            const string shieldArmorBuff = "mods/playable_ai/buffs/ai_shield_armor";
            var aDoc = CloneVanillaDoc("gameplay/weapons/common/buffs/torchwood_barkamor_mode", shieldArmorBuff);
            aDoc.Instances[0].Fields["BuffRestrictors"] = new JsonArray();
            RemoveBuffEffectsByType(aDoc, "ResetAbilityBuffEffectData", "UIContinuousAbilityBuffEffectData");
            var aCtrl = aDoc.Instances.First(i => i.TypeName == "TimedBuffStateControllerData");
            aCtrl.Fields["IntroTime"] = 0.1f;
            aCtrl.Fields["Duration"] = 10.0f;
            var aArm = aDoc.Instances.First(i => i.TypeName == "ArmorBuffEffectData");
            aArm.Fields["MinPowerMultiplier"] = 0.5f;
            aArm.Fields["MaxPowerMultiplier"] = 0.5f;
            var aSpd = aDoc.Instances.First(i => i.TypeName == "MovementSpeedBuffEffectData");
            aSpd.Fields["MinPowerMultiplier"] = 1.0f;
            aSpd.Fields["MaxPowerMultiplier"] = 1.0f;
            SaveWsbBuff(shieldArmorBuff, aDoc);
            ConfigureFireBuffWeapon("gameplay/weapons/ai/plant/superbean/futureshield/futureshield_weapon", "gameplay/weapons/ai/plant/superbean/futureshield/u_futureshield", shieldArmorBuff, reloadTime: 14.0f, addSecondBa: true, keepExistingBa: true);
            ConfigureFireBuffWeapon("gameplay/weapons/ai/plant/superbean/futureshield/futureshieldchili_weapon", "gameplay/weapons/ai/plant/superbean/futureshield/u_futureshieldchili", shieldArmorBuff, reloadTime: 14.0f, addSecondBa: true, keepExistingBa: true);
        }

        // 6. All 3 Spinning Whirlwind abilities (Disco Whirlwind, Inferno Whirlwind, Karate Hurricane Kick)
        // Vanilla AI whirlwinds used ApplyOnWeaponActive + mag=1 + Permanent(Intro=1.5s) + RCD=45s -> self-canceled immediately!
        // Rebuild on Super Brainz's proven ApplyOnWeaponFire Timed whirlwind pattern.
        void CreateTimedWhirlwindBuff(string buffName, string knockbackBuff, float auraDmg, bool addFireBurn)
        {
            var bDoc = CloneVanillaDoc("gameplay/weapons/common/buffs/superwhirlwindmode", buffName);
            bDoc.Instances[0].Fields["BuffRestrictors"] = new JsonArray();
            RemoveBuffEffectsByType(bDoc, "UIContinuousAbilityBuffEffectData", "ResetAbilityBuffEffectData", "InputRestrictorBuffEffectData", "InteractionRestrictorBuffEffectData", "SpecialModeBuffEffectData");
            var ctrl = bDoc.Instances.First(i => i.TypeName == "TimedBuffStateControllerData");
            ctrl.Fields["IntroTime"] = 0.2f;
            ctrl.Fields["Duration"] = 3.5f;
            ctrl.Fields["OutroTime"] = 0.2f;
            ctrl.Fields["MinPowerThreshold"] = 0.0f;
            ctrl.Fields["MaxPowerThreshold"] = 1.0f;
            var arm = bDoc.Instances.First(i => i.TypeName == "ArmorBuffEffectData");
            arm.Fields["MinPowerMultiplier"] = 0.5f;
            arm.Fields["MaxPowerMultiplier"] = 0.5f;
            var spd = bDoc.Instances.First(i => i.TypeName == "MovementSpeedBuffEffectData");
            spd.Fields["MinPowerMultiplier"] = 1.0f;
            spd.Fields["MaxPowerMultiplier"] = 1.35f;
            var bld = bDoc.Instances.First(i => i.TypeName == "BulldozerAuraBuffEffectData");
            bld.Fields["Damage"] = auraDmg;
            bld.Fields["Period"] = 0.2f;
            bld.Fields["Radius"] = 2.8f;
            bld.Fields["FieldOfView"] = 360.0f;
            bld.Fields["MinPowerThreshold"] = 0.0f;
            bld.Fields["MaxPowerThreshold"] = 1.0f;
            bld.Fields["WeaponUnlock"] = null;
            var spr = bDoc.Instances.First(i => i.TypeName == "BuffSpreaderBuffEffectData");
            spr.Fields["Buff"] = ExtPtr(knockbackBuff);
            spr.Fields["Radius"] = 2.8f;
            spr.Fields["Period"] = 0.25f;
            spr.Fields["MinPowerThreshold"] = 0.0f;
            spr.Fields["MaxPowerThreshold"] = 1.0f;
            if (addFireBurn)
            {
                Guid fireGuid = DGuid("ig:" + buffName + ":fire");
                var fFields = spr.Fields.DeepClone().AsObject();
                fFields["Buff"] = ExtPtr("gameplay/weapons/common/buffs/firepeashooter");
                bDoc.Instances.Add(new DynamicEbxInstance { Id = fireGuid.ToString(), ExportedGuid = fireGuid, IsExported = true, TypeName = "BuffSpreaderBuffEffectData", Fields = fFields });
                bDoc.Instances[0].Fields["BuffEffects"]!.AsArray().Add(IntPtr(fireGuid.ToString()));
            }
            SaveWsbBuff(buffName, bDoc);
        }
        const string discoWwBuff = "mods/playable_ai/buffs/disco_whirlwind_timed";
        const string discoInfWwBuff = "mods/playable_ai/buffs/disco_whirlwind_inferno_timed";
        const string karateKickBuff = "mods/playable_ai/buffs/karate_hurricanekick_timed";
        CreateTimedWhirlwindBuff(discoWwBuff, "gameplay/weapons/common/buffs/discowhirlwindknockback", 12f, addFireBurn: false);
        CreateTimedWhirlwindBuff(discoInfWwBuff, "gameplay/weapons/common/buffs/discowhirlwindknockback", 14f, addFireBurn: true);
        CreateTimedWhirlwindBuff(karateKickBuff, "gameplay/weapons/common/buffs/karateknockback", 10f, addFireBurn: false);

        ConfigureFireBuffWeapon("gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/aidiscowhirlwind", "gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/u_aidiscowhirlwind", discoWwBuff, reloadTime: 14.0f);
        ConfigureFireBuffWeapon("gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/aidiscowhirlwindinferno", "gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/u_aidiscowhirlwindinferno", discoInfWwBuff, reloadTime: 14.0f);
        ConfigureFireBuffWeapon("gameplay/weapons/ai/zombie/karateminion/hurricanekick/hurricanekick_weapon", "gameplay/weapons/ai/zombie/karateminion/hurricanekick/u_hurricanekick", karateKickBuff, reloadTime: 12.0f);

        // 7. Super Chili Bean Cape Twirl -> vanilla applied hostile-only superbeancapetwirl directly to owner with no projectile!
        // Rebuild on potatomelee's proven Timed BuffSpreader AoE pattern + fire burn.
        {
            const string chiliTwirlBuff = "mods/playable_ai/buffs/chilibean_capetwirl_aoe";
            var bDoc = CloneVanillaDoc("gameplay/weapons/common/buffs/potatomelee", chiliTwirlBuff);
            var ctrl = bDoc.Instances.First(i => i.TypeName == "TimedBuffStateControllerData");
            ctrl.Fields["IntroTime"] = 0.1f;
            ctrl.Fields["Duration"] = 0.6f;
            var spr = bDoc.Instances.First(i => i.TypeName == "BuffSpreaderBuffEffectData");
            spr.Fields["Buff"] = ExtPtr("gameplay/weapons/common/buffs/superbeancapetwirl");
            spr.Fields["Radius"] = 6.5f;
            spr.Fields["Period"] = 0.25f;
            Guid fireGuid = DGuid("ig:" + chiliTwirlBuff + ":fire");
            var fFields = spr.Fields.DeepClone().AsObject();
            fFields["Buff"] = ExtPtr("gameplay/weapons/common/buffs/firepeashooter");
            bDoc.Instances.Add(new DynamicEbxInstance { Id = fireGuid.ToString(), ExportedGuid = fireGuid, IsExported = true, TypeName = "BuffSpreaderBuffEffectData", Fields = fFields });
            // Keep general twirl VFX, remove RightHand-bone VFX
            var dropVfx = bDoc.Instances.Where(i => i.TypeName == "VFXBuffEffectData" && i.Fields["Bone"]?.ToString() == "GameplayBones_RightHand").Select(i => i.Id).ToHashSet();
            var effArr = bDoc.Instances[0].Fields["BuffEffects"]!.AsArray();
            for (int i = effArr.Count - 1; i >= 0; i--)
                if (effArr[i] is JsonObject o && o["id"] != null && dropVfx.Contains(o["id"]!.GetValue<string>()))
                    effArr.RemoveAt(i);
            effArr.Add(IntPtr(fireGuid.ToString()));
            SaveWsbBuff(chiliTwirlBuff, bDoc);
            ConfigureFireBuffWeapon("gameplay/weapons/ai/plant/superbean/capetwirl/capetwirlchili_weapon", "gameplay/weapons/ai/plant/superbean/capetwirl/u_superchilibean_capetwirl", chiliTwirlBuff, reloadTime: 5.0f);
            // Fix vanilla Plant team bug on capetwirlchili_weapon (Team1 = Zombie -> Team2 = Plant)
            var cwDoc = s_ws.LoadEbxDocument("gameplay/weapons/ai/plant/superbean/capetwirl/capetwirlchili_weapon", fromVanillaOnly: false);
            bool cwChanged = false;
            foreach (var tc in cwDoc.Instances.Where(i => i.TypeName == "TeamComponentData"))
            {
                tc.Fields["TeamId"] = "Team2";
                cwChanged = true;
            }
            if (cwChanged) s_ws.SaveEbxDocument("gameplay/weapons/ai/plant/superbean/capetwirl/capetwirlchili_weapon", cwDoc, isAdded: false, checkpoint: false);
        }

        // 8. All 6 Boss Summons (Sunflower Aid, Hypno-Shroom Aid, Backup Dancers, Summon Vampires, Summon Pirates, Zen Decoy)
        // All 6 ALREADY have valid PVZCharacterProjectileEntityData with Soldier + Template + SoldierCount=3,
        // but failed outside Ops waves because ManagedByWaveSpawner=true and TimeToLive=0!
        var summonProjs = new[]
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
            var pDoc = s_ws.LoadEbxDocument(sp, fromVanillaOnly: true);
            foreach (var cp in pDoc.Instances.Where(i => i.TypeName == "PVZCharacterProjectileEntityData"))
            {
                cp.Fields["ManagedByWaveSpawner"] = false;
                cp.Fields["TimeToLive"] = 45.0f;
                cp.Fields["MaxCount"] = 3;
                cp.Fields["MaxCountCoolDownTime"] = 20.0f;
            }
            s_ws.SaveEbxDocument(sp, pDoc, isAdded: false, checkpoint: false);
        }

        // 9. Laser Goat Heal Belch (strip RPZ SpecialMode, cap mag=1, remove 25s RCD, make heal buff immediate)
        {
            const string hbBuff = "gameplay/weapons/common/buffs/healbelchself_lasergoat";
            var hbDoc = s_ws.LoadEbxDocument(hbBuff, fromVanillaOnly: true);
            var hCtrl = hbDoc.Instances.First(i => i.TypeName == "TimedBuffStateControllerData");
            hCtrl.Fields["IntroTime"] = 0.0f;
            hCtrl.Fields["Duration"] = 2.0f;
            s_ws.SaveEbxDocument(hbBuff, hbDoc, isAdded: false, checkpoint: false);
            ConfigureFireBuffWeapon("gameplay/weapons/lasergoat/healbelch/lasergoat_weapon_healbelch", "gameplay/weapons/lasergoat/healbelch/u_lasergoat_healbelch", hbBuff, reloadTime: 14.0f);
        }

        // 10. Spooky Squash Fire Breath -> vanilla applied hostile-only firebreathpumpkinsquash directly to the caster
        // (rejected by TeamBuffRestrictorData), leaving only tiny 2-damage bullets. Clone volcanobreathtrapezoid so it
        // scorches enemies in a real fire cone while spreading firebreathpumpkinsquash burn, and lower MinPowerThreshold=0.
        {
            const string volBuff = "gameplay/weapons/common/buffs/volcanobreathtrapezoid";
            var vDoc = s_ws.LoadEbxDocument(volBuff, fromVanillaOnly: true);
            foreach (var eff in vDoc.Instances.Where(i => i.TypeName is "BulldozerTrapezoidAuraBuffEffectData" or "BuffSpreaderTrapezoidBuffEffectData"))
            {
                eff.Fields["MinPowerThreshold"] = 0.0f;
                eff.Fields["MaxPowerThreshold"] = 1.0f;
            }
            s_ws.SaveEbxDocument(volBuff, vDoc, isAdded: false, checkpoint: false);

            const string psBreathBuff = "mods/playable_ai/buffs/pumpkinsquash_firebreath_trapezoid";
            var pbDoc = CloneVanillaDoc(volBuff, psBreathBuff);
            foreach (var eff in pbDoc.Instances.Where(i => i.TypeName is "BulldozerTrapezoidAuraBuffEffectData" or "BuffSpreaderTrapezoidBuffEffectData"))
            {
                eff.Fields["MinPowerThreshold"] = 0.0f;
                eff.Fields["MaxPowerThreshold"] = 1.0f;
            }
            var pbAura = pbDoc.Instances.First(i => i.TypeName == "BulldozerTrapezoidAuraBuffEffectData");
            pbAura.Fields["Damage"] = 12.0f;
            pbAura.Fields["Length"] = 10.0f;
            pbAura.Fields["WeaponUnlock"] = null;
            var pbSpr = pbDoc.Instances.First(i => i.TypeName == "BuffSpreaderTrapezoidBuffEffectData");
            pbSpr.Fields["Buff"] = ExtPtr("gameplay/weapons/common/buffs/firebreathpumpkinsquash");
            pbSpr.Fields["Length"] = 12.0f;
            SaveWsbBuff(psBreathBuff, pbDoc);

            const string psWep = "gameplay/weapons/ai/plant/pumpkinsquash/pumpkinsquash_firebreath";
            var psDoc = s_ws.LoadEbxDocument(psWep, fromVanillaOnly: true);
            var psWd = psDoc.Instances.First(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("Components"));
            StripSpecialModeComponents(psDoc, psWd);
            foreach (var ba in psDoc.Instances.Where(i => i.TypeName == "BuffApplicatorComponentData"))
            {
                ba.Fields["Buff"] = ExtPtr(psBreathBuff);
                ba.Fields["ApplyOnWeaponFireAutomatic"] = true;
                ba.Fields["ApplyOnWeaponFire"] = true;
                ba.Fields["KillOnMeleeAttackerDied"] = false;
            }
            s_ws.SaveEbxDocument(psWep, psDoc, isAdded: false, checkpoint: false);
        }

        // 11. Hypno Leech & Hypno Tether -> match TetheredBuffStateControllerData break distance to BuffWeaponData.MaxDistance=25
        // (vanilla hypnoleechspread snapped at 12m, hypnotether at 20m & AllowOccluded=false) and boost tether damage/duration.
        {
            var hlMode = s_ws.LoadEbxDocument("gameplay/weapons/common/buffs/hypnoleechmode", fromVanillaOnly: true);
            hlMode.Instances.First(i => i.TypeName == "TimedBuffStateControllerData").Fields["Duration"] = 8.0f;
            s_ws.SaveEbxDocument("gameplay/weapons/common/buffs/hypnoleechmode", hlMode, isAdded: false, checkpoint: false);

            var hlSpr = s_ws.LoadEbxDocument("gameplay/weapons/common/buffs/hypnoleechspread", fromVanillaOnly: true);
            var hlCtrl = hlSpr.Instances.First(i => i.TypeName == "TetheredBuffStateControllerData");
            hlCtrl.Fields["FarDistanceThreshold"] = 26.0f;
            hlCtrl.Fields["CloseDistanceThreshold"] = 26.0f;
            hlCtrl.Fields["AllowOccluded"] = true;
            hlSpr.Instances.First(i => i.TypeName == "DamageOverTimeBuffEffectData").Fields["Damage"] = 8.0f;
            s_ws.SaveEbxDocument("gameplay/weapons/common/buffs/hypnoleechspread", hlSpr, isAdded: false, checkpoint: false);

            var htMode = s_ws.LoadEbxDocument("gameplay/weapons/common/buffs/hypnotethermode", fromVanillaOnly: true);
            htMode.Instances.First(i => i.TypeName == "TimedBuffStateControllerData").Fields["Duration"] = 10.0f;
            s_ws.SaveEbxDocument("gameplay/weapons/common/buffs/hypnotethermode", htMode, isAdded: false, checkpoint: false);

            var htSpr = s_ws.LoadEbxDocument("gameplay/weapons/common/buffs/hypnoteatherspread", fromVanillaOnly: true);
            var htCtrl = htSpr.Instances.First(i => i.TypeName == "TetheredBuffStateControllerData");
            htCtrl.Fields["FarDistanceThreshold"] = 26.0f;
            htCtrl.Fields["CloseDistanceThreshold"] = 26.0f;
            htCtrl.Fields["AllowOccluded"] = true;
            htSpr.Instances.First(i => i.TypeName == "DamageOverTimeBuffEffectData").Fields["Damage"] = 10.0f;
            s_ws.SaveEbxDocument("gameplay/weapons/common/buffs/hypnoteatherspread", htSpr, isAdded: false, checkpoint: false);
        }

        Log("Fixed Super Goatify, Gather Sun, all 5 AI warp/dodge abilities, Giga-Torchwood Trample, Gnome/Future shields, all 3 whirlwinds, Chili Cape Twirl (Team2), all 6 boss summons, Laser Goat Heal Belch, Spooky Squash Fire Breath, and Hypno Leech/Tether!");
    }

    private static void PatchAiWeapon(string unlockPath, bool isPrimary, bool isPlant)
    {
        string low = unlockPath.ToLowerInvariant();
        if (s_vanillaPlayableWeapons.Contains(low)) return;
        // Skip Gargantuar's baseline 8 weapons (except jump which is already handled)
        if (low.EndsWith("/u_gigapowerpole") || low.EndsWith("/u_gargantuarslam") || low.EndsWith("/u_ai_gigaimp") ||
            low.EndsWith("/u_aigargantuarimp") || low.EndsWith("/u_ai_gigalightningstrike") ||
            low.EndsWith("/u_gigagargantuarchargeslam") || low.EndsWith("/u_gigagargantuarslam") ||
            low.EndsWith("/u_gargantuarjump") || low.EndsWith("/u_ai_allstarjump") || low.EndsWith("/u_discojump") ||
            low.EndsWith("/u_hypnosunflowerqueen_supergoatify") ||
            low.Contains("u_imitatorspawnweapon_"))
            return;

        EnsureEbxInBundle(low, CsbBundle);
        var ud = s_ws.LoadEbxDocument(low, fromVanillaOnly: false);
        var uf = ud.Instances[0].Fields;
        bool uChanged = false;
        if (uf["AutoAvailable"]?.GetValue<bool>() != true) { uf["AutoAvailable"] = true; uChanged = true; }
        if (uf["AvailableForPlayer"]?.GetValue<string>() != "UnlockAvailability_All") { uf["AvailableForPlayer"] = "UnlockAvailability_All"; uChanged = true; }
        var uwd = uf["WeaponData"]?.AsObject();
        bool isBuffTether = low.EndsWith("/u_hypnoleech") || low.EndsWith("/u_hypnosunflowerqueen_hypnotether");
        if (uwd != null)
        {
            if (isPrimary || isBuffTether)
            {
                if (uwd["SwitchToPrimaryWhenOutOfAmmo"]?.GetValue<bool>() != false) { uwd["SwitchToPrimaryWhenOutOfAmmo"] = false; uChanged = true; }
            }
            else if (!s_allAiPrimaryWeapons.Contains(low))
            {
                if (uwd["SwitchToPrimaryWhenOutOfAmmo"]?.GetValue<bool>() != true) { uwd["SwitchToPrimaryWhenOutOfAmmo"] = true; uChanged = true; }
            }
        }
        if (uChanged) s_ws.SaveEbxDocument(low, ud, isAdded: false, checkpoint: false);

        // Keep already-human unselectable special-mode/delivery/dino/cat/lasergoat primary weapon blueprints untouched
        string ufn = Path.GetFileName(low);
        if (ufn.StartsWith("u_horn") || ufn.StartsWith("u_dino") || ufn.StartsWith("u_tail") ||
            ufn == "u_pounce" || ufn == "u_cattransformation" || ufn.StartsWith("u_delivery") ||
            ufn.StartsWith("u_hovergoat_") || ufn == "u_lasergoatgreen_primary" || ufn == "u_lasergoatpurple_primary" ||
            ufn == "u_racegoatjump")
            return;

        string? bpName = FindPrimaryWeaponBpInBpb(low);
        if (bpName == null) return;
        string bpLow = bpName.ToLowerInvariant();
        if (!s_alreadyTouchedWeapons.Add(bpLow)) return;

        var doc = s_ws.LoadEbxDocument(bpLow, fromVanillaOnly: false);
        bool bpChanged = false;
        var wd = doc.Instances.FirstOrDefault(i => i.TypeName.EndsWith("WeaponData") && i.Fields.ContainsKey("SwitchToPrimaryWhenOutOfAmmo"));
        var ff = doc.Instances.FirstOrDefault(i => i.TypeName == "FiringFunctionData");
        var wf = doc.Instances.FirstOrDefault(i => i.TypeName == "PVZWeaponFiringData");

        bool primaryOnly = s_allAiPrimaryWeapons.Contains(low);
        bool abilityOnly = !primaryOnly;

        if (wd != null)
        {
            if (wd.Fields["WeaponFiringEnabled"]?.GetValue<bool>() != true) { wd.Fields["WeaponFiringEnabled"] = true; bpChanged = true; }
            if (wd.Fields["IsManualSelectionAllowed"]?.GetValue<bool>() != true) { wd.Fields["IsManualSelectionAllowed"] = true; bpChanged = true; }
            if (wd.Fields.TryGetPropertyValue("RootedWeapon", out var rw) && rw?.GetValue<bool>() == true) { wd.Fields["RootedWeapon"] = false; bpChanged = true; }
            if (wd.TypeName == "LaserPVZCharacterWeaponData" && wd.Fields.TryGetPropertyValue("GroundWeapon", out var gw) && gw?.GetValue<bool>() == true) { wd.Fields["GroundWeapon"] = false; bpChanged = true; }
            // Strip empty-ID SpecialModeWeaponComponentData (never referenced by a named state) so ANT cannot stall
            if (wd.Fields.ContainsKey("Components") && StripSpecialModeComponents(doc, wd, onlyEmptyId: true))
                bpChanged = true;
            // Never suppress deploy/fire animation on human-controlled AI weapons
            if (wd.Fields["WeaponStates"] is JsonArray wsArr && wsArr.Count > 0 && wsArr[0] is JsonObject ws0)
            {
                if (ws0["SkipDeployAnimation"]?.GetValue<bool>() == true) { ws0["SkipDeployAnimation"] = false; bpChanged = true; }
                if (ws0["SkipFireAnimation"]?.GetValue<bool>() == true) { ws0["SkipFireAnimation"] = false; bpChanged = true; }
            }
            if (primaryOnly || isBuffTether)
            {
                // BuffWeaponData (hypnoleech / hypnotether) uses ForceQuickSwitch=true and SwitchToPrimaryWhenOutOfAmmo=false (matching vanilla healbeam)
                if (wd.Fields["SwitchToPrimaryWhenOutOfAmmo"]?.GetValue<bool>() != false) { wd.Fields["SwitchToPrimaryWhenOutOfAmmo"] = false; bpChanged = true; }
            }
            else if (abilityOnly)
            {
                if (wd.Fields["SwitchToPrimaryWhenOutOfAmmo"]?.GetValue<bool>() != true) { wd.Fields["SwitchToPrimaryWhenOutOfAmmo"] = true; bpChanged = true; }
                if (wd.Fields["FireAndSwitchBackToPrevSupported"]?.GetValue<bool>() != true) { wd.Fields["FireAndSwitchBackToPrevSupported"] = true; bpChanged = true; }
                if (wd.Fields["AllowSwitchingToWeaponOutOfAmmo"]?.GetValue<bool>() != false) { wd.Fields["AllowSwitchingToWeaponOutOfAmmo"] = false; bpChanged = true; }
                if (wd.Fields["AllowSwitchingToWeaponReloading"]?.GetValue<bool>() != false) { wd.Fields["AllowSwitchingToWeaponReloading"] = false; bpChanged = true; }
            }
        }
        if (wf != null)
        {
            float dep = AsFloat(wf.Fields["DeployTime"], 0f);
            if (dep > 0.35f) { wf.Fields["DeployTime"] = 0.25f; bpChanged = true; }
            if (AsFloat(wf.Fields["ReactivateCooldownTime"], 0f) > 0f) { wf.Fields["ReactivateCooldownTime"] = 0.0f; bpChanged = true; }
            if (wf.Fields.ContainsKey("StopWhenFiredTime") && AsFloat(wf.Fields["StopWhenFiredTime"], 0f) > 0f) { wf.Fields["StopWhenFiredTime"] = 0.0f; bpChanged = true; }
        }
        if (ff != null)
        {
            if (ff.Fields["Shot"] is JsonObject sh)
            {
                float maxDelay = primaryOnly ? 0.2f : 0.25f;
                if (AsFloat(sh["SpawnDelay"], 0f) > maxDelay) { sh["SpawnDelay"] = maxDelay; bpChanged = true; }
            }
            var fl = ff.Fields["FireLogic"]?.AsObject();
            var am = ff.Fields["Ammo"]?.AsObject();
            if (fl != null)
            {
                fl["AlwaysAutoReload"] = true;
                float rel = AsFloat(fl["ReloadTime"], 0f);
                if (primaryOnly)
                {
                    if (rel > 2.2f) { fl["ReloadTime"] = 1.6f; bpChanged = true; }
                }
                else
                {
                    if (rel <= 0.1f) { fl["ReloadTime"] = 6.0f; bpChanged = true; }
                    else if (rel > 28f) { fl["ReloadTime"] = 20.0f; bpChanged = true; }
                    fl["ReloadThreshold"] = 1.0f;
                    // BuffWeaponData tethers (hypnoleech / hypnotether) keep ForceReloadActionOnFireTrigger = false matching vanilla healbeam
                    fl["ForceReloadActionOnFireTrigger"] = !isBuffTether;
                    bpChanged = true;
                }
                if (AsFloat(fl["PreFireDelay"], 0f) > 0.5f) { fl["PreFireDelay"] = 0.25f; bpChanged = true; }
            }
            if (am != null && abilityOnly)
            {
                if (am["AutoReplenishMagazine"]?.GetValue<bool>() == true) { am["AutoReplenishMagazine"] = false; bpChanged = true; }
                void SetAbilMag(int newMag, string? newFireLogic = null)
                {
                    am["MagazineCapacity"] = newMag;
                    if (!string.IsNullOrEmpty(newFireLogic) && fl != null) fl["FireLogicType"] = newFireLogic;
                    if (uwd != null) { uwd["MagCapacity"] = newMag; s_ws.SaveEbxDocument(low, ud, isAdded: false, checkpoint: false); }
                    bpChanged = true;
                }
                int mag = AsInt(am["MagazineCapacity"], -1);
                if (low.EndsWith("/u_superbean_overcharge")) SetAbilMag(40);
                else if (low.EndsWith("/u_superchilibean_overcharge")) SetAbilMag(45);
                else if (low.EndsWith("/u_gigatorch_volcanobreath") || low.EndsWith("/u_pumpkinsquash_firebreath")) SetAbilMag(25);
                else if (low.EndsWith("/u_torchwood_inhale")) SetAbilMag(6);
                else if (low.EndsWith("/u_gnomemushroomorbs_bosshunt")) SetAbilMag(4);
                else if (low.EndsWith("/u_cannontrippleshot")) SetAbilMag(3);
                else if (low.EndsWith("/u_hypnosunflowerqueen_vinewhipweapon")) SetAbilMag(2);
                else if (mag == -1 && !isBuffTether)
                {
                    // Cap ALL remaining unlimited-mag abilities (yetikingicestorm, yetiicestorm, sasquatchfiredance,
                    // sasquatchfireblast, treasureyetiiceblast, vinewhip, weedbash, yetimeleeswipe, goattaunt_1, etc.)
                    // so they actually fire, switch back to primary, and enter cooldown cleanly!
                    string? forceSingle = low.EndsWith("/u_sunflowerqueen_vinewhipweapon") || low.EndsWith("/u_ai_sasquatchfireblast") || low.EndsWith("/u_ai_treasureyetiiceblast")
                        ? "fltSingleFire" : null;
                    SetAbilMag(1, forceSingle);
                }
            }
        }

        // Fix UseAITarget on all artillery strikes & strip Giga-Torchwood Firestorm SpecialMode so it works on Imitater too!
        foreach (var art in doc.Instances.Where(i => i.TypeName == "PvZArtilleryStrikeWeaponData"))
        {
            art.Fields["UseAITarget"] = false;
            art.Fields["MaxStrikeDistance"] = 65.0f;
            bpChanged = true;
        }
        if ((bpLow.Contains("firestormstrike") || bpLow.Contains("volcanobreath") || bpLow.Contains("torchwood_inhale") || bpLow.Contains("ai_disco_backupdancers") || bpLow.Contains("gravemancersummon")) && wd != null && StripSpecialModeComponents(doc, wd))
        {
            bpChanged = true;
        }

        // Ensure ai_healzombie_weapon never blocks on empty ObjectDeployWeaponData placement checks
        if (bpLow.Contains("ai_healzombie_weapon"))
        {
            foreach (var od in doc.Instances.Where(i => i.TypeName == "ObjectDeployWeaponData"))
            {
                od.Fields["IgnoreDeployCheck"] = true;
                bpChanged = true;
            }
        }

        // Convert hold-and-release AI throwables & single-shot automatic abilities to instant single-fire
        if (bpLow.Contains("gnomebomblet_weapon") || bpLow.Contains("impulsegrenade_weapon") || bpLow.Contains("ai_yetiiceblast") || bpLow.Contains("yetiiceblast_weapon") || bpLow.Contains("dashpunch_weapon"))
        {
            if (ff?.Fields["FireLogic"] is JsonObject fl2 && fl2["FireLogicType"]?.ToString() != "fltSingleFire")
            {
                fl2["FireLogicType"] = "fltSingleFire";
                bpChanged = true;
            }
        }

        // Fix vanilla Plant team bug on Super Chili Bean cape twirl
        if (bpLow.Contains("capetwirlchili"))
        {
            foreach (var tc in doc.Instances.Where(i => i.TypeName == "TeamComponentData"))
            { tc.Fields["TeamId"] = "Team2"; bpChanged = true; }
        }

        // Targeted buffs for Hypno-Shroom & weak characters!
        string fn = Path.GetFileName(bpLow);
        void SetTrapDmg(float dmg)
        {
            foreach (var t in doc.Instances.Where(i => i.TypeName == "TrapezoidDamageComponentData"))
            {
                if (t.Fields["DamageTrapezoid"] is JsonObject dt) { dt["Damage"] = dmg; bpChanged = true; }
            }
        }
        void SetRelRof(float? rel = null, float? rof = null)
        {
            if (ff?.Fields["FireLogic"] is JsonObject fl)
            {
                if (rel.HasValue) { fl["ReloadTime"] = rel.Value; bpChanged = true; }
                if (rof.HasValue) { fl["RateOfFire"] = rof.Value; bpChanged = true; }
            }
        }

        if (fn == "hypnoshot_weapon")
        {
            SetRelRof(1.3f, 190f);
            foreach (var b in doc.Instances.Where(i => i.TypeName == "BulletEntityData"))
            {
                b.Fields["StartDamage"] = 24f;
                b.Fields["EndDamage"] = 18f;
                b.Fields["DamageFalloffStartDistance"] = 25f;
                b.Fields["DamageFalloffEndDistance"] = 50f;
                bpChanged = true;
            }
        }
        else if (fn == "hypnopulse_weapon") SetRelRof(4.0f, 1000f);
        else if (fn == "hypnoleech_weapon" || fn == "hypnotether_weapon")
        {
            SetRelRof(10.0f);
            foreach (var bw in doc.Instances.Where(i => i.TypeName == "BuffWeaponData"))
            { bw.Fields["MaxDistance"] = 25f; bpChanged = true; }
        }
        else if (fn == "weedwhip_weapon") { SetTrapDmg(45f); SetRelRof(0.8f, 120f); }
        else if (fn == "weedbash_weapon") { SetTrapDmg(65f); SetRelRof(3.5f); }
        else if (fn == "seedspit_weapon") { SetRelRof(1.2f, 220f); }
        else if (fn == "dandelionexplode_weapon") { SetRelRof(4.5f, 60f); }
        else if (fn == "ai_chestslam_weapon") { SetRelRof(1.6f); }
        else if (fn == "potatomelee_weapon") { SetRelRof(0.95f); }
        else if (fn == "zombiemunch") { SetTrapDmg(45f); SetRelRof(0.85f); }
        void SetSphereMelee(float dmg, float? speedZ = null, float? posY = null)
        {
            foreach (var sb in doc.Instances.Where(i => i.TypeName == "SphereBulletEntityData"))
            {
                sb.Fields["StartDamage"] = dmg;
                sb.Fields["EndDamage"] = dmg;
                bpChanged = true;
            }
            if (ff?.Fields["Shot"] is JsonObject sh2)
            {
                if (speedZ.HasValue && sh2["InitialSpeed"] is JsonObject spd) { spd["z"] = speedZ.Value; bpChanged = true; }
                if (posY.HasValue && sh2["InitialPosition"] is JsonObject pos) { pos["y"] = posY.Value; bpChanged = true; }
            }
        }
        if (fn == "flagmunch") { SetRelRof(2.5f); SetSphereMelee(35f, speedZ: 25f, posY: 0.5f); }
        else if (fn == "coffinheadbutt") { SetRelRof(2.5f); SetSphereMelee(35f, speedZ: 25f, posY: 0.5f); }
        else if (fn == "gravediggermunch") { SetSphereMelee(45f, speedZ: 25f, posY: 0.5f); }
        else if (fn == "emomunch_weapon") { SetSphereMelee(35f); }
        else if (fn == "karatechop_weapon") { SetRelRof(0.75f); SetSphereMelee(35f); }
        else if (fn == "sasquatchmeleeswipe_weapon") { SetSphereMelee(55f); }
        else if (fn == "ai_rockthrow") { SetRelRof(1.25f, 180f); }
        else if (fn == "aizombieimpgrenade" || fn == "aizombie_yetiimpgrenade_weapon" || fn == "aizombie_sasquatchimpgrenade_weapon") { SetRelRof(3.2f, 60f); }
        else if (fn == "futureimpselfdestruct_weapon") { SetRelRof(6.0f, 60f); }
        else if (fn == "aizombiebombgargantuarexplosion") { SetRelRof(18.0f, 60f); }
        else if (fn == "gnomebomb_weapon") { SetRelRof(4.5f, 60f); }
        else if (fn == "heavypunch_weapon") { SetTrapDmg(65f); SetRelRof(1.0f); }
        else if (fn == "ai_sasquatchmini_rockthrow_weapon") { SetRelRof(1.3f, 180f); }
        else if (fn == "aizombiesasquatchminigrenade") { SetRelRof(4.0f); }
        else if (fn == "gnomegun") { SetRelRof(1.4f); }
        else if (fn == "gnomemallet") { SetRelRof(0.9f); }
        else if (fn == "gnomebomblet_weapon") { SetRelRof(5.0f); }
        else if (fn == "impulsegrenade_weapon") { SetRelRof(12.0f); }
        else if (fn == "gnomekingwaterwheel_weapon") { SetRelRof(6.0f); }
        else if (fn == "gnomemushroomorbsnew_weapon_bosshunt") { SetRelRof(8.0f); }
        else if (fn == "overchargedbeamweapon" || fn == "superchilibean_overcharge_weapon") { SetRelRof(12.0f); }
        else if (fn == "gigatorchwood_volcanobreath" || fn == "pumpkinsquash_firebreath" || fn == "torchwood_inhale") { SetRelRof(10.0f); }
        else if (fn == "ai_firestormstrike_weapon" || fn == "ai_firestormstrike_weaponbezerk") { SetRelRof(10.0f); }
        else if (fn == "torchwood_chargeslam") { SetRelRof(6.0f, 300f); }
        else if (fn == "bashattack_weapon") { SetTrapDmg(70f); SetRelRof(4.0f); }
        else if (fn == "vinewhip_weapon" || fn == "hypnoqueen_vinewhip_weapon") { SetTrapDmg(38f); SetRelRof(4.0f); }
        else if (fn == "punch_weapon") { SetTrapDmg(60f); SetRelRof(1.0f); }
        else if (fn == "dashpunch_weapon") { SetTrapDmg(85f); SetRelRof(5.0f); }
        else if (fn == "explosiveteleport_weapon") { SetRelRof(16f); }
        else if (fn == "sunfloweraid_weapon" || fn == "hypnoshroomaid_weapon" || fn == "summonpirates_weapon" || fn == "ai_disco_backupdancers_weapon" || fn == "gravemancersummon_weapon" || fn == "decoycopy_weapon") { SetRelRof(20f); }
        else if (fn == "ai_cannontrippleshot_weapon") { SetRelRof(8.0f); }
        else if (fn == "cannonslam_weapon") { SetRelRof(6.0f); }
        else if (fn == "ai_sasquatchfireblast_weapon") { SetRelRof(7.0f); }
        else if (fn == "ai_treasureyetiiceblast_weapon") { SetRelRof(6.0f); }
        else if (fn == "ai_yetikingicestorm_weapon") { SetRelRof(16.0f); }
        else if (fn == "yetimeleeswipe_weapon") { SetRelRof(3.0f); SetSphereMelee(35f); }
        else if (fn == "yetikingmeleeswipe_weapon") { SetRelRof(3.0f); SetSphereMelee(50f); }
        else if (fn == "ai_healzombie_weapon") { SetRelRof(12.0f); }
        else if (fn == "goattaunt_1_weapon") { SetRelRof(4.0f); }
        else if (fn == "goatsprint_weapon" || fn == "goatsprint_psy_weapon") { SetRelRof(1.1f); }
        else if (fn == "gargoataursprint_weapon") { SetRelRof(1.4f); }

        // Ensure BulletEntityData inside weapon has OnSpawnSelfDamage = 0
        foreach (var b in doc.Instances.Where(i => i.TypeName == "BulletEntityData"))
            if (AsFloat(b.Fields["OnSpawnSelfDamage"], 0f) > 0f) { b.Fields["OnSpawnSelfDamage"] = 0f; bpChanged = true; }

        if (bpChanged) s_ws.SaveEbxDocument(bpLow, doc, isAdded: false, checkpoint: false);

        // Patch projectiles in the same _bpb for weak-character buffs & zero self-damage
        if (fn is "hypnopulse_weapon" or "seedspit_weapon" or "dandelionexplode_weapon" or "aizombieimpgrenade" or "aizombie_yetiimpgrenade_weapon" or "aizombie_sasquatchimpgrenade_weapon" or "futureimpselfdestruct_weapon" or "ai_chestslam_weapon" or "ai_rockthrow" or "aizombiebombgargantuarexplosion" or "impulsegrenade_weapon")
        {
            string bpb = "win32/" + uf["WeaponBlueprintBundleReference"]!["Name"]!.GetValue<string>().ToLowerInvariant();
            var ids = s_ws.ResolveBundleIds(new[] { bpb });
            if (ids.Count > 0)
            {
                foreach (var pe in s_allEbx.Where(x => x.IsInBundle(ids[0]) && x.Type == "ProjectileBlueprint"))
                {
                    var pd = s_ws.LoadEbxDocument(pe.Name, fromVanillaOnly: false);
                    bool pc = false;
                    foreach (var exp in pd.Instances.Where(i => i.TypeName == "ExplosionEntityData"))
                    {
                        if (fn == "hypnopulse_weapon") { exp.Fields["BlastDamage"] = 75f; exp.Fields["InnerBlastRadius"] = 6f; exp.Fields["BlastRadius"] = 9.5f; pc = true; }
                        else if (fn == "dandelionexplode_weapon") { exp.Fields["BlastDamage"] = 120f; exp.Fields["InnerBlastRadius"] = 4f; exp.Fields["BlastRadius"] = 7.5f; pc = true; }
                        else if (fn is "aizombieimpgrenade" or "aizombie_yetiimpgrenade_weapon" or "aizombie_sasquatchimpgrenade_weapon") { exp.Fields["BlastDamage"] = 120f; exp.Fields["InnerBlastRadius"] = 4f; exp.Fields["BlastRadius"] = 7.5f; pc = true; }
                        else if (fn == "futureimpselfdestruct_weapon") { exp.Fields["BlastDamage"] = 140f; exp.Fields["InnerBlastRadius"] = 6f; exp.Fields["BlastRadius"] = 11f; pc = true; }
                        else if (fn == "ai_chestslam_weapon") { exp.Fields["BlastDamage"] = 90f; exp.Fields["InnerBlastRadius"] = 7f; exp.Fields["BlastRadius"] = 10f; pc = true; }
                        else if (fn == "ai_rockthrow") { exp.Fields["BlastDamage"] = 40f; exp.Fields["InnerBlastRadius"] = 2.5f; exp.Fields["BlastRadius"] = 4f; pc = true; }
                        else if (fn == "impulsegrenade_weapon") { exp.Fields["BlastDamage"] = 25f; pc = true; }
                    }
                    foreach (var b in pd.Instances.Where(i => i.TypeName == "BulletEntityData"))
                    {
                        if (fn == "seedspit_weapon") { b.Fields["StartDamage"] = 30f; b.Fields["EndDamage"] = 22f; b.Fields["DamageFalloffStartDistance"] = 25f; b.Fields["DamageFalloffEndDistance"] = 50f; pc = true; }
                        if (AsFloat(b.Fields["OnSpawnSelfDamage"], 0f) > 0f) { b.Fields["OnSpawnSelfDamage"] = 0f; pc = true; }
                    }
                    if (pc) s_ws.SaveEbxDocument(pe.Name, pd, isAdded: false, checkpoint: false);
                }
            }
        }
    }

    private static string BuildKit(KitSpec spec, string soldierPath, string[] imitPrimaries, string[] imitS1, string[] imitS2, string[] imitS3)
    {
        string kitName = $"mods/playable_ai/kits/{spec.Id}";
        string key = SafeKey(spec.Id);
        string titleSid = $"ID_M_MOD_PAI_KIT_{key}";
        string descSid = $"ID_M_MOD_PAI_KITD_{key}";
        string tutSid = $"ID_M_MOD_PAI_KITT_{key}";
        AddString(titleSid, spec.DisplayName);
        AddString(descSid, spec.Description);
        AddString(tutSid, spec.Description);

        string verifiedKitIcon = VerifyTexture(spec.KitIcon);
        string metaDoc = spec.Id.StartsWith("gnome_") ? "_pvz/ui/uiweaponsmetadata_gnomes"
            : spec.IsPlantTeam ? "_pvz/ui/weapons/uiweaponsmetadata_plantai"
            : "_pvz/ui/weapons/uiweaponsmetadata_zombieai";

        // Resolve final deduplicated slots
        var usedWeapons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> Dedup(IEnumerable<string> src)
        {
            var res = new List<string>();
            foreach (var raw in src)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string low = raw.ToLowerInvariant();
                if (AssetManager.GetEbxAssetEntry(low) == null)
                {
                    Log($"  WARN missing weapon unlock skipped on {spec.Id}: {raw}");
                    continue;
                }
                if (usedWeapons.Add(low)) res.Add(low);
            }
            return res;
        }

        var s0 = Dedup(spec.IsImitater ? spec.Slot0.Concat(imitPrimaries) : spec.Slot0);
        var s1 = Dedup(spec.IsImitater ? spec.Slot1.Concat(imitS1) : spec.Slot1);
        var s2 = Dedup(spec.IsImitater ? spec.Slot2.Concat(imitS2) : spec.Slot2);
        var s3 = Dedup(spec.IsImitater ? spec.Slot3.Concat(imitS3) : spec.Slot3);

        // Record & patch weapons + UI metadata
        for (int i = 0; i < s0.Count; i++)
        {
            s_allAiPrimaryWeapons.Add(s0[i]);
            EnsureEbxInBundle(s0[i], CsbBundle);
            string pIcon = (spec.Slot0Icons != null && i < spec.Slot0Icons.Length) ? spec.Slot0Icons[i] : verifiedKitIcon;
            string? pName = (i == 0 && s0.Count == 1) ? spec.DisplayName : null;
            EnsureWeaponUiMetadata(s0[i], metaDoc, titleSid, pIcon, isPrimary: true, isPlant: spec.IsPlantTeam, customName: pName, customDesc: spec.Description);
        }
        foreach (var ab in s1.Concat(s2).Concat(s3))
        {
            s_allAiAbilityWeapons.Add(ab);
            EnsureEbxInBundle(ab, CsbBundle);
            string aIcon = PickAbilityIcon(ab, spec.IsPlantTeam);
            string? aDesc = null;
            if (ab.Contains("u_imitatorspawnweapon_gargantuar")) { aIcon = "ui/assets/bossheads/boss_zombie_gargantuar"; aDesc = "Transform into Imitater Gargantuar (3400 HP, Giga Power Pole, Charge Slam, Lightning Strike & Super Jump) for 35s!"; }
            else if (ab.Contains("u_imitatorspawnweapon_disco")) { aIcon = "ui/assets/bossheads/boss_zombie_disco"; aDesc = "Transform into Imitater Disco Zombie (1600 HP, Disco Blaster, Whirlwind, Disco Super Jump & Backup Dancers) for 35s!"; }
            else if (ab.Contains("u_imitatorspawnweapon_baron")) { aIcon = "ui/assets/bossheads/boss_zombie_baronvonbats"; aDesc = "Transform into Imitater Baron von Bats (1500 HP, Bat Beam, Shadow Dodge, Bat Warp & Grave Summon) for 35s!"; }
            else if (ab.Contains("u_imitatorspawnweapon_zensensei")) { aIcon = "ui/assets/bossheads/boss_zombie_zensensei"; aDesc = "Transform into Imitater Zen Sensei (1800 HP, Chi Energy Ball, Dash Punch, Zen High Jump & Decoy Copy) for 35s!"; }
            EnsureWeaponUiMetadata(ab, metaDoc, titleSid, aIcon, isPrimary: false, isPlant: spec.IsPlantTeam, forceOverwrite: ab.Contains("u_imitatorspawnweapon_"), customDesc: aDesc);
        }

        // Build fresh kit doc sharing zombie_gargantuar's exact LocalTypes
        var doc = new DynamicEbxDocument
        {
            Version = s_donorGargKit.Version,
            PartitionGuid = DGuid("pg:" + kitName),
            PrimaryInstanceGuid = DGuid("ig:" + kitName + ":root"),
            LocalTypes = s_donorGargKit.LocalTypes.Select(t => new EbxSchemaType
            {
                Name = t.Name, BinaryName = t.BinaryName, NameHash = t.NameHash, Flags = t.Flags,
                Alignment = t.Alignment, Size = t.Size, SecondSize = t.SecondSize,
                Fields = t.Fields.Select(f => f.Clone()).ToList(),
                EnumValues = t.EnumValues.Select(e => e.Clone()).ToList()
            }).ToList()
        };

        int instCounter = 0;
        DynamicEbxInstance NewExported(string typeName, JsonObject fields)
        {
            Guid g = instCounter == 0 ? doc.PrimaryInstanceGuid : DGuid($"ig:{kitName}:{instCounter}:{typeName}");
            instCounter++;
            var inst = new DynamicEbxInstance
            {
                Id = g.ToString(),
                ExportedGuid = g,
                IsExported = true,
                TypeName = typeName,
                Fields = fields
            };
            doc.Instances.Add(inst);
            return inst;
        }

        // Root placeholder
        var rootFields = s_donorGargKit.Instances[0].Fields.DeepClone().AsObject();
        rootFields["Name"] = kitName;
        rootFields["UIKitIconName"] = verifiedKitIcon;
        rootFields["LabelSid"] = titleSid;
        rootFields["ClassDescriptionSid"] = descSid;
        rootFields["ClassTutorialSid"] = tutSid;
        rootFields["ClassTutorialVideo"] = null;
        rootFields["Soldier"] = ExtPtr(soldierPath);
        rootFields["IsSelectable"] = true;
        rootFields["IsRandomlySelectable"] = false;
        var rootInst = NewExported("PVZCharacterCustomizationAsset", rootFields);

        // VisualTable (omit COSTUME when WeaponVisualPairs own the per-variant body, matching zombie_swat/plant_peashooter/junkasaurus)
        var visUnlockParts = new JsonArray();
        if (!spec.BodyOwnedByWeaponPairs)
        {
            var validCostumes = spec.Costumes.Where(c =>
            {
                var e = AssetManager.GetEbxAssetEntry(c.UnlockPath.ToLowerInvariant());
                return e != null && e.Type == "PVZVisualUnlockAsset";
            }).ToList();
            if (validCostumes.Count == 0)
                throw new InvalidOperationException($"Kit {spec.Id} has zero valid PVZVisualUnlockAsset costumes!");

            var costumeArr = new JsonArray();
            foreach (var c in validCostumes)
            {
                string cl = c.UnlockPath.ToLowerInvariant();
                EnsureEbxInBundle(cl, CsbBundle);
                costumeArr.Add(ExtPtr(cl));
                EnsureCostumeUiMetadata(cl, spec.IsPlantTeam, c.DisplayName, c.Icon ?? verifiedKitIcon);
            }
            var costumePart = NewExported("CustomizationUnlockParts", new JsonObject
            {
                ["UICategorySid"] = "ID_M_CUST_CATEGORY_COSTUME",
                ["DefaultSelectionIndex"] = 0,
                ["SelectableUnlocks"] = costumeArr,
                ["UILockLayer"] = "CL_Undefined",
                ["Selectable"] = true
            });
            visUnlockParts.Add(IntPtr(costumePart.Id));
        }

        foreach (var fv in spec.FixedVisuals)
        {
            string fl = fv.ToLowerInvariant();
            var fe = AssetManager.GetEbxAssetEntry(fl);
            if (fe == null || fe.Type != "PVZVisualUnlockAsset") continue;
            EnsureEbxInBundle(fl, CsbBundle);
            var fp = NewExported("CustomizationUnlockParts", new JsonObject
            {
                ["UICategorySid"] = "ID_M_CUST_CATEGORY_DEFAULT",
                ["DefaultSelectionIndex"] = 0,
                ["SelectableUnlocks"] = new JsonArray { ExtPtr(fl) },
                ["UILockLayer"] = "CL_Undefined",
                ["Selectable"] = false
            });
            visUnlockParts.Add(IntPtr(fp.Id));
        }

        // Always emit a non-null VisualTable (0/24 vanilla kits have VisualTable == null;
        // plant_junkasaurus & zombie_zombosscat use a non-null empty CustomizationTable with UnlockParts = []).
        // Setting VisualTable = null causes a client 0xC0000005 null-dereference when loading kits.
        var visTable = NewExported("CustomizationTable", new JsonObject
        {
            ["UnlockParts"] = visUnlockParts
        });

        // WeaponTable (WeaponSlot_0..3)
        var wepTableParts = new JsonArray();
        void AddSlot(string slotName, string catSid, List<string> unlocks)
        {
            if (unlocks.Count == 0) return;
            var arr = new JsonArray();
            foreach (var u in unlocks) arr.Add(ExtPtr(u));
            var wp = NewExported("WeaponCustomizationUnlockParts", new JsonObject
            {
                ["UICategorySid"] = catSid,
                ["DefaultSelectionIndex"] = 0,
                ["SelectableUnlocks"] = arr,
                ["UILockLayer"] = "CL_Undefined",
                ["Selectable"] = true,
                ["WeaponSlot"] = slotName,
                ["SelectablesPairWithSlot"] = "WeaponSlot_NotDefined",
                ["SelectablesAvailableWithPairedSlotsIndex"] = 0
            });
            wepTableParts.Add(IntPtr(wp.Id));
        }
        AddSlot("WeaponSlot_0", "ID_M_SOLDIER_PRIMARY", s0);
        AddSlot("WeaponSlot_1", "ID_M_CUST_ABILITY1", s1);
        AddSlot("WeaponSlot_2", "ID_M_CUST_ABILITY2", s2);
        AddSlot("WeaponSlot_3", "ID_M_CUST_ABILITY3", s3);
        var wepTable = NewExported("CustomizationTable", new JsonObject
        {
            ["UnlockParts"] = wepTableParts
        });

        // WeaponVisualTable (strictly unique AddonVisualTable per WeaponVisualPair; single DEFAULT part matching zombie_swat!)
        var wvtArr = new JsonArray();
        var pairedWeapons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (spec.WeaponVisualPairs != null)
        {
            foreach (var wvp in spec.WeaponVisualPairs)
            {
                string wl = wvp.WeaponPath.ToLowerInvariant();
                if (AssetManager.GetEbxAssetEntry(wl) == null) continue;
                var unlocksArr = new JsonArray();
                foreach (var vp in wvp.VisualUnlockPaths)
                {
                    string vl = vp.ToLowerInvariant();
                    var ve = AssetManager.GetEbxAssetEntry(vl);
                    if (ve == null || ve.Type != "PVZVisualUnlockAsset")
                    {
                        Log($"  WARN missing visual unlock in WVT on {spec.Id}: {vp}");
                        continue;
                    }
                    EnsureEbxInBundle(vl, CsbBundle);
                    unlocksArr.Add(ExtPtr(vl));
                }
                if (unlocksArr.Count == 0) continue;
                var cup = NewExported("CustomizationUnlockParts", new JsonObject
                {
                    ["UICategorySid"] = "ID_M_CUST_CATEGORY_DEFAULT",
                    ["DefaultSelectionIndex"] = 0,
                    ["SelectableUnlocks"] = unlocksArr,
                    ["UILockLayer"] = "CL_Undefined",
                    ["Selectable"] = false
                });
                var addonTable = NewExported("CustomizationTable", new JsonObject
                {
                    ["UnlockParts"] = new JsonArray { IntPtr(cup.Id) }
                });
                var pair = NewExported("WeaponVisualPair", new JsonObject
                {
                    ["Weapon"] = ExtPtr(wl),
                    ["AddonVisualTable"] = IntPtr(addonTable.Id)
                });
                wvtArr.Add(IntPtr(pair.Id));
                pairedWeapons.Add(wl);
            }
        }
        if (spec.BodyOwnedByWeaponPairs)
        {
            foreach (var p0 in s0)
                if (!pairedWeapons.Contains(p0))
                    throw new InvalidOperationException($"Kit {spec.Id} has BodyOwnedByWeaponPairs=true but Slot0 weapon '{p0}' has no WeaponVisualPair!");
        }
        DynamicEbxInstance? wepVisTable = null;
        if (wvtArr.Count > 0)
        {
            wepVisTable = NewExported("WeaponVisualTable", new JsonObject
            {
                ["VisualUnlocks"] = wvtArr
            });
        }

        // GestureTable (0-based contiguous slotIndex!)
        var gestTable = NewExported("GestureTable", new JsonObject
        {
            ["GestureSlots"] = new JsonArray
            {
                new JsonObject { ["UISlotSid"] = "ID_M_GESTURE_SLOT3", ["slotIndex"] = 0 },
                new JsonObject { ["UISlotSid"] = "ID_M_GESTURE_SLOT4", ["slotIndex"] = 1 }
            },
            ["SelectableUnlocks"] = new JsonArray()
        });

        rootInst.Fields["VisualTable"] = IntPtr(visTable.Id);
        rootInst.Fields["WeaponTable"] = IntPtr(wepTable.Id);
        rootInst.Fields["WeaponVisualTable"] = wepVisTable != null ? IntPtr(wepVisTable.Id) : null;
        rootInst.Fields["GestureTable"] = IntPtr(gestTable.Id);

        SaveAddedDoc(kitName, doc, CsbBundle);
        s_csbNrAdds.Add((doc.PartitionGuid, doc.PrimaryInstanceGuid));
        return kitName;
    }

    private static void AddSuperJumpBuff(string name, float fy, float fz, float by, float bz, float dur)
    {
        var doc = CloneVanillaDoc("gameplay/weapons/common/buffs/deliverychomperjump", name);
        var launch = doc.Instances.First(i => i.TypeName == "LaunchBuffEffectData");
        launch.Fields["Force"] = new JsonObject { ["x"] = 0f, ["y"] = fy, ["z"] = fz };
        launch.Fields["Blending"] = new JsonObject { ["x"] = 0f, ["y"] = by, ["z"] = bz };
        launch.Fields["UseAIExtraForces"] = true;
        launch.Fields["SyncLaunch"] = true;
        var ctrl = doc.Instances.First(i => i.TypeName == "CharacterStateBuffStateControllerData");
        ctrl.Fields["InitialDuration"] = dur;
        ctrl.Fields["CharacterState"] = "CharacterStateType_InAir";
        ctrl.Fields["LaunchedOnly"] = true;
        // Match vanilla jump buffs (deliverychomperjump, racegoatjump, karatehighjumpmode): WsbBundle only + WSB NR.
        SaveAddedDoc(name, doc, WsbBundle);
        s_wsbNrAdds.Add((doc.PartitionGuid, doc.PrimaryInstanceGuid));
    }

    private static void CreateImitaterPolymorph(string formKey, string soldierPath, float formHp, string[] visuals, string[] weapons4, string spawnWeaponBp, string spawnUnlock)
    {
        // 1. CustomizePVZCharacterData cloned from zombie__goat
        string custName = $"mods/playable_ai/customizations/cust_imitator_{formKey}";
        var cDoc = CloneVanillaDoc("gameplay/kits/zombie__goat", custName);
        var cf = cDoc.Instances[0].Fields;
        var vg = new JsonArray();
        foreach (var v in visuals)
        {
            vg.Add(new JsonObject { ["Visual"] = new JsonArray { ExtPtr(v) } });
        }
        cf["VisualGroups"] = vg;
        cf["OverrideMaxHealth"] = -1f;
        cf["OverrideSpawnTime"] = -1f;
        cf["ClearVisualState"] = true;
        cf["ActiveSlot"] = "WeaponSlot_0";
        var wArr = new JsonArray();
        for (int i = 0; i < weapons4.Length; i++)
        {
            EnsureEbxInBundle(weapons4[i], CsbBundle);
            EnsureEbxInBundle(weapons4[i], WsbBundle);
            var (wPg, wIg) = ResolveAssetGuids(weapons4[i]);
            s_csbNrAdds.Add((wPg, wIg));
            wArr.Add(new JsonObject
            {
                ["Weapon"] = ExtPtr(weapons4[i]),
                ["Slot"] = $"WeaponSlot_{i}",
                ["CustomizationUnlockAssets"] = new JsonArray(),
                ["UnlockAssets"] = new JsonArray()
            });
        }
        cf["Weapons"] = wArr;
        SaveAddedDoc(custName, cDoc, CsbBundle, WsbBundle);

        // 2. PVZCharacterSpawnTemplateData cloned from template_zombie_goat
        string tplName = $"mods/playable_ai/templates/tpl_imitator_{formKey}";
        string dispSid = $"ID_M_MOD_PAI_POLY_{SafeKey(formKey)}";
        string dispName = formKey switch
        {
            "gargantuar" => "Imitater Gargantuar",
            "disco" => "Imitater Disco Zombie",
            "baron" => "Imitater Baron von Bats",
            "zensensei" => "Imitater Zen Sensei",
            _ => "Imitater"
        };
        AddString(dispSid, dispName);
        var tDoc = CloneVanillaDoc("gameplay/kits/template_zombie_goat", tplName);
        tDoc.Instances[0].Fields["CustomizeCharacterData"] = ExtPtr(custName);
        tDoc.Instances[0].Fields["DisplayName"] = dispSid;
        SaveAddedDoc(tplName, tDoc, CsbBundle, WsbBundle);

        // 3. BuffData cloned from supergoatify (strip purple tint shaders, keep poof VFX & DispellBuffRestrictorData).
        // Match 8/8 vanilla PolymorphBuffEffectData buffs: CancelInput = null, KillOnPolymorphEnded = true.
        string buffName = $"mods/playable_ai/buffs/poly_imitator_{formKey}";
        var bDoc = CloneVanillaDoc("gameplay/weapons/ai/plant/ai_sunflowerqueen/goattransform/supergoatify", buffName);
        var bRoot = bDoc.Instances[0].Fields;
        var poly = bDoc.Instances.First(i => i.TypeName == "PolymorphBuffEffectData");
        poly.Fields["Character"] = ExtPtr(soldierPath);
        poly.Fields["Template"] = ExtPtr(tplName);
        poly.Fields["TimeAsPolymorph"] = 35f;
        poly.Fields["DamageTakenAsPolymorph"] = Math.Max(200f, formHp - 25f);
        poly.Fields["OnPolymorphMaxHealthOption"] = "OnPolymorphMaxHealthOptions_MaxHealthOfPolymorph";
        poly.Fields["OnPolymorphHealthOption"] = "OnPolymorphHealthOptions_MaxHealthOfPolymorphCharacter";
        poly.Fields["OnUnPolymorphHealthOption"] = "OnUnPolymorphHealthOptions_HealthBeforePolymorph";
        var vfx = bDoc.Instances.FirstOrDefault(i => i.TypeName == "VFXBuffEffectData");
        if (vfx != null) vfx.Fields["Effect"] = null; // keep ApplicationEffect transformation poof only
        var keepEffects = new JsonArray { IntPtr(poly.Id) };
        if (vfx != null) keepEffects.Add(IntPtr(vfx.Id));
        bRoot["BuffEffects"] = keepEffects;
        var ctrl = bDoc.Instances.First(i => i.TypeName == "PermanentBuffStateControllerData");
        ctrl.Fields["CancelInput"] = null;
        ctrl.Fields["KillOnPolymorphStarted"] = false;
        ctrl.Fields["KillOnPolymorphEnded"] = true;
        SaveAddedDoc(buffName, bDoc, CsbBundle, WsbBundle);
        s_wsbNrAdds.Add((bDoc.PartitionGuid, bDoc.PrimaryInstanceGuid));

        // 4. Patch imitatorspawnweapon_<form> unlock + blueprint to self-polymorph!
        EnsureEbxInBundle(spawnUnlock, CsbBundle);
        EnsureEbxInBundle(spawnUnlock, WsbBundle);
        var ud = s_ws.LoadEbxDocument(spawnUnlock, fromVanillaOnly: false);
        ud.Instances[0].Fields["AutoAvailable"] = true;
        ud.Instances[0].Fields["AvailableForPlayer"] = "UnlockAvailability_All";
        var uwd = ud.Instances[0].Fields["WeaponData"]?.AsObject();
        if (uwd != null) { uwd["MagCount"] = -1; uwd["MagCapacity"] = 1; uwd["SwitchToPrimaryWhenOutOfAmmo"] = true; }
        s_ws.SaveEbxDocument(spawnUnlock, ud, isAdded: false, checkpoint: false);

        InjectJumpOrPolyBuff(spawnWeaponBp, buffName, reloadTime: 22f, stripProjectiles: true, forceFromVanilla: true);
        Log($"  Imitater polymorph ready: {formKey} -> {soldierPath} (HP={formHp}, buff={buffName})");
    }

    private static void CrossBundlePolymorphClosureToWsb(IEnumerable<string> rootAssets)
    {
        // All 5 vanilla PolymorphBuffEffectData target soldiers (mpzombie_goat, mpzombie_goatdelivery,
        // mpplant_chomperdelivery, mpplant_cactus, mpzombie_pirate) — and zero other soldiers — live in
        // weaponssharedbundleasset (WSB) along with their full transitive EBX/RES/MVD/bundled-CSB-chunk closure
        // (excluding global startup assets & global zero-bundle chunks). Without them in WSB, BuffData loaded in
        // WSB cannot resolve PolymorphBuffEffectData.Character / visuals when WSB mounts.
        var proj = s_ws.RequireProject();
        var createdByPg = new Dictionary<Guid, string>();
        foreach (var kv in s_createdAssets) createdByPg[kv.Value.Pg] = kv.Key;
        var projEbxByName = proj.Ebx.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        var projResByName = proj.Res.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        var allRes = AssetManager.EnumerateResAssetEntries().GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var resByRid = new Dictionary<ulong, ResAssetEntry>();
        foreach (var r in AssetManager.EnumerateResAssetEntries())
            if (r.ResRid != 0) resByRid.TryAdd(r.ResRid, r);
        var csbChunks = new HashSet<Guid>(AssetManager.EnumerateChunkAssetEntries().Where(c => c.IsInBundle(s_csbId) && !c.IsInBundle(s_wsbId)).Select(c => c.Id));

        bool IsGlobalStartup(EbxAssetEntry ve)
        {
            if (ve.Bundles.Count == 0) return true;
            foreach (int bid in ve.EnumerateBundles())
            {
                string bn = s_ws.GetBundleName(bid);
                if (bn.Contains("default_settings_win32", StringComparison.OrdinalIgnoreCase) ||
                    bn.Contains("gameconfigurations/pvz_game", StringComparison.OrdinalIgnoreCase) ||
                    bn.Contains("uidefaultstaticbundle", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        string ResolveRefName(JsonObject o)
        {
            if (o["$ref"]?.ToString() != "external") return "";
            if (!Guid.TryParse(o["partitionGuid"]?.ToString(), out var pg)) return "";
            if (s_ebxByGuid.TryGetValue(pg, out var ve)) return ve.Name;
            if (createdByPg.TryGetValue(pg, out var cn)) return cn;
            return "";
        }

        int addedEbx = 0, addedRes = 0, addedChunks = 0, addedMvd = 0;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addedMeshGuids = new HashSet<Guid>();
        var q = new Queue<string>();
        foreach (var r in rootAssets)
        {
            string low = r.ToLowerInvariant();
            if (visited.Add(low)) q.Enqueue(low);
        }

        void EnsureResInWsb(ResAssetEntry re)
        {
            if (re.IsInBundle(s_wsbId) || re.Bundles.Count == 0) return;
            string rLow = re.Name.ToLowerInvariant();
            if (!projResByName.TryGetValue(rLow, out var pr))
            {
                pr = new ProjectResEntry
                {
                    Name = rLow,
                    IsAdded = false,
                    IsModified = false,
                    ResType = (uint)re.ResType,
                    ResTypeName = re.ResType.ToString(),
                    ResRid = re.ResRid,
                    ResMetaHex = re.ResMeta != null ? Convert.ToHexString(re.ResMeta) : "00000000000000000000000000000000"
                };
                proj.Res.Add(pr);
                projResByName[rLow] = pr;
            }
            if (!pr.AddedBundles.Contains(WsbBundle, StringComparer.OrdinalIgnoreCase))
            {
                pr.AddedBundles.Add(WsbBundle);
                addedRes++;
            }
            // Scan RES binary for any CSB-bundled chunks (e.g. MeshSet geometry chunks); never add global zero-bundle chunks.
            if (re.ResType is ResourceType.MeshSet or ResourceType.AtlasTexture or ResourceType.Texture)
            {
                var (data, _, _, _, _) = s_ws.LoadRes(rLow);
                foreach (Guid cid in MeshSetCodec.FindReferencedChunkIds(data, csbChunks.Contains))
                    EnsureCsbChunkInWsb(cid);
            }
        }

        void EnsureCsbChunkInWsb(Guid cid)
        {
            if (!csbChunks.Contains(cid)) return;
            var vc = AssetManager.GetChunkAssetEntry(cid);
            if (vc == null || vc.IsInBundle(s_wsbId) || !vc.IsInBundle(s_csbId)) return;
            var pc = proj.FindChunk(cid);
            if (pc == null)
            {
                pc = new ProjectChunkEntry
                {
                    Id = cid.ToString("D").ToLowerInvariant(),
                    IsAdded = false,
                    IsModified = false,
                    LogicalOffset = vc.LogicalOffset,
                    LogicalSize = vc.LogicalSize,
                    FirstMip = -1
                };
                proj.Chunks.Add(pc);
            }
            if (!pc.AddedBundles.Contains(WsbBundle, StringComparer.OrdinalIgnoreCase))
            {
                pc.AddedBundles.Add(WsbBundle);
                addedChunks++;
            }
        }

        void WalkNode(JsonNode? node)
        {
            if (node is JsonObject o)
            {
                if (o["$ref"]?.ToString() == "external")
                {
                    string nm = ResolveRefName(o);
                    if (!string.IsNullOrEmpty(nm) && visited.Add(nm)) q.Enqueue(nm);
                    return;
                }
                if (o.TryGetPropertyValue("ChunkId", out var cidNode) && cidNode != null && Guid.TryParse(cidNode.ToString(), out var cid) && cid != Guid.Empty)
                    EnsureCsbChunkInWsb(cid);
                if (o.TryGetPropertyValue("Resource", out var resNode) && resNode is JsonObject ro && ro.TryGetPropertyValue("ResourceId", out var ridNode))
                {
                    string rs = ridNode?.ToString() ?? "";
                    if (ulong.TryParse(rs, out ulong rid) && resByRid.TryGetValue(rid, out var reByRid))
                        EnsureResInWsb(reByRid);
                }
                foreach (var kv in o) WalkNode(kv.Value);
            }
            else if (node is JsonArray a)
            {
                foreach (var item in a) WalkNode(item);
            }
        }

        void DrainQueue()
        {
            while (q.Count > 0)
            {
                string cur = q.Dequeue();
                var ve = AssetManager.GetEbxAssetEntry(cur);
                if (ve != null)
                {
                    if (ve.IsInBundle(s_wsbId) || IsGlobalStartup(ve)) continue;
                    if (!projEbxByName.TryGetValue(cur, out var pe))
                    {
                        pe = new ProjectEbxEntry
                        {
                            Name = cur,
                            IsAdded = false,
                            IsModified = false,
                            PartitionGuid = ve.Guid.ToString(),
                            Type = ve.Type ?? string.Empty
                        };
                        proj.Ebx.Add(pe);
                        projEbxByName[cur] = pe;
                    }
                    if (!pe.AddedBundles.Contains(WsbBundle, StringComparer.OrdinalIgnoreCase))
                    {
                        pe.AddedBundles.Add(WsbBundle);
                        addedEbx++;
                    }
                    if ((ve.Type ?? "").Contains("MeshAsset", StringComparison.OrdinalIgnoreCase))
                        addedMeshGuids.Add(ve.Guid);
                    if (allRes.TryGetValue(cur, out var re))
                        EnsureResInWsb(re);
                    bool isMod = pe.IsModified;
                    var doc = s_ws.LoadEbxDocument(cur, fromVanillaOnly: !isMod);
                    foreach (var inst in doc.Instances) WalkNode(inst.Fields);
                }
                else if (projEbxByName.TryGetValue(cur, out var pe) && pe.IsAdded)
                {
                    if (!pe.AddedBundles.Contains(WsbBundle, StringComparer.OrdinalIgnoreCase))
                    {
                        pe.AddedBundles.Add(WsbBundle);
                        addedEbx++;
                    }
                    var doc = s_ws.LoadEbxDocument(cur, fromVanillaOnly: false);
                    foreach (var inst in doc.Instances) WalkNode(inst.Fields);
                }
            }
        }

        DrainQueue();

        // Copy matching MeshVariationDatabase entries from CSB MVD -> WSB MVD for cross-bundled MeshAssets
        // (and enqueue any TextureParameters referenced by those MVD entries).
        if (addedMeshGuids.Count > 0)
        {
            const string csbMvdPath = "gameplay/kits/bundling/characterssharedbundleasset/meshvariationdb_win32";
            const string wsbMvdPath = "gameplay/weapons/bundling/weaponssharedbundleasset/meshvariationdb_win32";
            var csbMvd = s_ws.LoadEbxDocument(csbMvdPath, fromVanillaOnly: true);
            var wsbMvd = s_ws.LoadEbxDocument(wsbMvdPath, fromVanillaOnly: true);
            var wsbEntries = wsbMvd.Instances[0].Fields["Entries"]!.AsArray();
            var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in wsbEntries)
            {
                if (e is JsonObject eo && eo["Mesh"] is JsonObject mo)
                    existingKeys.Add($"{mo["partitionGuid"]}#{eo["VariationAssetNameHash"]}");
            }
            foreach (var e in csbMvd.Instances[0].Fields["Entries"]!.AsArray())
            {
                if (e is not JsonObject eo || eo["Mesh"] is not JsonObject mo) continue;
                if (!Guid.TryParse(mo["partitionGuid"]?.ToString(), out var mg) || !addedMeshGuids.Contains(mg)) continue;
                string key = $"{mo["partitionGuid"]}#{eo["VariationAssetNameHash"]}";
                if (!existingKeys.Add(key)) continue;
                var clone = eo.DeepClone();
                wsbEntries.Add(clone);
                WalkNode(clone);
                addedMvd++;
            }
            if (addedMvd > 0)
            {
                s_ws.SaveEbxDocument(wsbMvdPath, wsbMvd, isAdded: false, checkpoint: false);
                DrainQueue();
            }
        }

        Log($"Cross-bundled Imitater polymorph closure to WSB: +{addedEbx} EBX, +{addedRes} RES, +{addedChunks} bundled CSB chunks, +{addedMvd} WSB MVD entries.");
    }

    private static void UpdateNetworkRegistry(string nrName, HashSet<(Guid Pg, Guid Ig)> toAdd)
    {
        if (toAdd.Count == 0) return;
        bool isMod = s_ws.RequireProject().Ebx.Any(e => e.Name.Equals(nrName, StringComparison.OrdinalIgnoreCase) && e.IsModified);
        var doc = s_ws.LoadEbxDocument(nrName, fromVanillaOnly: !isMod);
        var objs = doc.Instances[0].Fields["Objects"]!.AsArray();
        var seen = new HashSet<(Guid, Guid)>();
        foreach (var o in objs)
        {
            if (o is JsonObject jo && Guid.TryParse(jo["partitionGuid"]?.GetValue<string>(), out var pg) && Guid.TryParse(jo["instanceGuid"]?.GetValue<string>(), out var ig))
                seen.Add((pg, ig));
        }
        int added = 0;
        foreach (var pair in toAdd)
        {
            if (pair.Pg == Guid.Empty || pair.Ig == Guid.Empty) throw new InvalidOperationException($"Empty GUID for NR {nrName}");
            if (seen.Add(pair))
            {
                objs.Add(ExtPtr(pair.Pg, pair.Ig));
                added++;
            }
        }
        EbxEditorService.EnsureNetworkRegistrySorted(doc);
        s_ws.SaveEbxDocument(nrName, doc, isAdded: false, checkpoint: false);
        Log($"Updated {nrName}: +{added} entries (total={objs.Count}, sorted big-endian).");
    }

    private static void ExpandGargantuarBaselineKit()
    {
        string kitName = "mods/playable_gargantuar/kits/zombie_gargantuar";
        var doc = s_ws.LoadEbxDocument(kitName, fromVanillaOnly: false);
        var s0 = doc.Instances.First(i => i.TypeName == "WeaponCustomizationUnlockParts" && i.Fields["WeaponSlot"]?.ToString() == "WeaponSlot_0").Fields["SelectableUnlocks"]!.AsArray();
        var s1 = doc.Instances.First(i => i.TypeName == "WeaponCustomizationUnlockParts" && i.Fields["WeaponSlot"]?.ToString() == "WeaponSlot_1").Fields["SelectableUnlocks"]!.AsArray();
        var s2 = doc.Instances.First(i => i.TypeName == "WeaponCustomizationUnlockParts" && i.Fields["WeaponSlot"]?.ToString() == "WeaponSlot_2").Fields["SelectableUnlocks"]!.AsArray();
        var s3 = doc.Instances.First(i => i.TypeName == "WeaponCustomizationUnlockParts" && i.Fields["WeaponSlot"]?.ToString() == "WeaponSlot_3").Fields["SelectableUnlocks"]!.AsArray();

        void AppendUnique(JsonArray arr, string wep, bool isPrim, string? icon = null)
        {
            string low = wep.ToLowerInvariant();
            if (AssetManager.GetEbxAssetEntry(low) == null) return;
            var (pg, _) = ResolveAssetGuids(low);
            if (arr.Any(x => x?["partitionGuid"]?.GetValue<string>()?.Equals(pg.ToString(), StringComparison.OrdinalIgnoreCase) == true)) return;
            EnsureEbxInBundle(low, CsbBundle);
            arr.Add(ExtPtr(low));
            if (isPrim) s_allAiPrimaryWeapons.Add(low); else s_allAiAbilityWeapons.Add(low);
            string tex = icon ?? PickAbilityIcon(low, false);
            EnsureWeaponUiMetadata(low, "_pvz/ui/weapons/uiweaponsmetadata_zombiegargantuar", "ID_M_CHAR_NAME_GARGANTURAR", tex, isPrim, false);
        }

        AppendUnique(s0, "gameplay/weapons/ai/zombie/pirategargantuar/cannonshot/u_cannonshoot", true, "ui/assets/bossheads/boss_zombie_pirategargantuar");
        AppendUnique(s0, "gameplay/weapons/ai/zombie/shieldgargantuar/shieldslam/u_shieldslam", true, "ui/assets/bossheads/boss_zombie_shieldgargantuar");
        AppendUnique(s1, "gameplay/weapons/ai/zombie/pirategargantuar/cannontrippleshot/u_cannontrippleshot", false);
        AppendUnique(s1, "gameplay/weapons/ai/zombie/pirategargantuar/summonpirates/u_summonpirates", false);
        AppendUnique(s2, "gameplay/weapons/ai/zombie/pirategargantuar/cannonslam/u_cannonslam", false);
        AppendUnique(s2, "gameplay/weapons/ai/zombie/shieldgargantuar/shieldchargeslam/u_shieldgarg_shieldchargeslam", false);
        AppendUnique(s3, "gameplay/weapons/ai/zombie/pirategargantuar/chargeattack/u_chargeattack", false);
        AppendUnique(s3, "gameplay/weapons/ai/zombie/gargantuar/u_aibombgargantuarexplosion", false);

        // Auto-pair each Gargantuar variant's body + weapon prop in WeaponVisualTable (matching zombie_swat/junkasaurus)
        // and clear VisualTable's global COSTUME list so variants never spawn overlapping double meshes.
        const string bodyGiga = "characters/zombie/boss/gargantuar/body/gargantuar_body_gigagargantuan_unlockasset";
        const string bodyClassic = "characters/zombie/boss/gargantuar/body/gargantuar_body_default_unlockasset";
        const string bodyPirate = "characters/zombie/boss/gargantuar/body/gargantuar_body_pirate_unlockasset";
        const string propPole = "characters/zombie/boss/gargantuar/prop/gargantuar_prop_pole_unlockasset";
        const string propCannon = "characters/zombie/boss/gargantuar/prop/gargantuar_prop_piratecannon_unlockasset";
        foreach (var v in new[] { bodyGiga, bodyClassic, bodyPirate, propPole, propCannon })
            EnsureEbxInBundle(v, CsbBundle);

        // Keep the VisualTable CustomizationTable instance non-null with UnlockParts = []
        // (0/24 vanilla kits have VisualTable == null; null crashes the GW2 client with 0xC0000005).
        var rootInst = doc.Instances[0];
        if (rootInst.Fields["VisualTable"] is JsonObject vtRef && vtRef["id"] != null)
        {
            string vtId = vtRef["id"]!.GetValue<string>();
            var vtInst = doc.Instances.FirstOrDefault(i => i.Id == vtId);
            var dropIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (vtInst?.Fields["UnlockParts"] is JsonArray ups)
            {
                foreach (var up in ups)
                    if (up?["id"] != null) dropIds.Add(up["id"]!.GetValue<string>());
                ups.Clear();
            }
            if (dropIds.Count > 0)
                doc.Instances.RemoveAll(i => dropIds.Contains(i.Id));
        }

        // Update baseline WeaponVisualPairs for u_gigapowerpole & u_gargantuarslam (each keeps its unique AddonVisualTable)
        var wvt = doc.Instances.First(i => i.TypeName == "WeaponVisualTable").Fields["VisualUnlocks"]!.AsArray();
        void UpdateExistingPair(string wepPath, params string[] visuals)
        {
            var (pg, _) = ResolveAssetGuids(wepPath);
            var pair = doc.Instances.First(i => i.TypeName == "WeaponVisualPair" && i.Fields["Weapon"]?["partitionGuid"]?.GetValue<string>()?.Equals(pg.ToString(), StringComparison.OrdinalIgnoreCase) == true);
            var avt = doc.Instances.First(i => i.Id == pair.Fields["AddonVisualTable"]!["id"]!.GetValue<string>());
            var cup = doc.Instances.First(i => i.Id == avt.Fields["UnlockParts"]![0]!["id"]!.GetValue<string>());
            var arr = new JsonArray();
            foreach (var v in visuals) arr.Add(ExtPtr(v));
            cup.Fields["SelectableUnlocks"] = arr;
        }
        UpdateExistingPair("gameplay/weapons/_playablebosses/gigagargantuar/gigapowerpole/u_gigapowerpole", bodyGiga, propPole);
        UpdateExistingPair("gameplay/weapons/ai/zombie/gargantuar/telephonepoleslam/u_gargantuarslam", bodyClassic, propPole);

        void AddPair(string wep, string seed, params string[] visuals)
        {
            Guid gCup = DGuid($"garg:cup:{seed}");
            Guid gTab = DGuid($"garg:tab:{seed}");
            Guid gPair = DGuid($"garg:pair:{seed}");
            var arr = new JsonArray();
            foreach (var v in visuals) arr.Add(ExtPtr(v));
            doc.Instances.Add(new DynamicEbxInstance
            {
                Id = gCup.ToString(), ExportedGuid = gCup, IsExported = true, TypeName = "CustomizationUnlockParts",
                Fields = new JsonObject
                {
                    ["UICategorySid"] = "ID_M_CUST_CATEGORY_DEFAULT", ["DefaultSelectionIndex"] = 0,
                    ["SelectableUnlocks"] = arr, ["UILockLayer"] = "CL_Undefined", ["Selectable"] = false
                }
            });
            doc.Instances.Add(new DynamicEbxInstance
            {
                Id = gTab.ToString(), ExportedGuid = gTab, IsExported = true, TypeName = "CustomizationTable",
                Fields = new JsonObject { ["UnlockParts"] = new JsonArray { IntPtr(gCup.ToString()) } }
            });
            doc.Instances.Add(new DynamicEbxInstance
            {
                Id = gPair.ToString(), ExportedGuid = gPair, IsExported = true, TypeName = "WeaponVisualPair",
                Fields = new JsonObject { ["Weapon"] = ExtPtr(wep), ["AddonVisualTable"] = IntPtr(gTab.ToString()) }
            });
            wvt.Add(IntPtr(gPair.ToString()));
        }
        AddPair("gameplay/weapons/ai/zombie/pirategargantuar/cannonshot/u_cannonshoot", "pirate", bodyPirate, propCannon);
        // Vanilla zombie_aishieldgargantuar uses gargantuar_body_default + gargantuar_prop_pole (PVZShieldUnlockAsset is never used in kits).
        AddPair("gameplay/weapons/ai/zombie/shieldgargantuar/shieldslam/u_shieldslam", "shield", bodyClassic, propPole);

        s_ws.SaveEbxDocument(kitName, doc, isAdded: true, checkpoint: false);
        EnsureEbxInBundle(kitName, CsbBundle);

        // Also fill any empty duplicate UIWeaponDescription on u_gargantuarslam (e.g. in uiweaponsmetadata_zombieai)
        uint slamId = GetUnlockIdentifier("gameplay/weapons/ai/zombie/gargantuar/telephonepoleslam/u_gargantuarslam");
        if (s_weaponDescById.TryGetValue(slamId, out var slamList))
        {
            foreach (var ex in slamList)
            {
                if (string.IsNullOrEmpty(ex.Inst.Fields["TexturePath"]?.GetValue<string>()))
                {
                    s_dirtyUiMetaDocs.Add(ex.DocName);
                    ex.Inst.Fields["Name"] = "ID_M_MOD_GARG_WEP_CLASSICSLAM";
                    ex.Inst.Fields["Description"] = "ID_M_MOD_GARG_DESC_CLASSICSLAM";
                    ex.Inst.Fields["TexturePath"] = VerifyTexture("ui/assets/bossheads/boss_zombie_gargantuar");
                }
            }
        }
        Log("Expanded Gargantuar kit with Captain Smasher, Shield Gargantuar & Bomb Gargantuar weapons.");
    }

    private static void PatchBoothCameraSwitch()
    {
        // customizationsetup_plantscamerasetup & zombiescamerasetup call ReleaseControl on ALL 16 booth cameras
        // on every booth entry / character change, then invoke customizationcharacterswitch. Without entries for
        // ClassIndex >= 8, re-entering the booth as a custom class leaves zero booth cameras active.
        const string ccwPath = "gameplay/gamemodes/customizationsetups/customizationcharacterswitch";
        var doc = s_ws.LoadEbxDocument(ccwPath, fromVanillaOnly: true);
        var iface = doc.Instances.First(i => i.TypeName == "InterfaceDescriptorData");
        var ecs = doc.Instances[0].Fields["EventConnections"]!.AsArray();

        var zSel = doc.Instances.First(i => i.TypeName == "SelectEventEntityData" && (i.Fields["Events"] as JsonArray)?.Count == 8 && i.Fields["Events"]![0]?.ToString() == "Imp");
        var pSel = doc.Instances.First(i => i.TypeName == "SelectEventEntityData" && (i.Fields["Events"] as JsonArray)?.Count == 8 && i.Fields["Events"]![0]?.ToString() == "Citron");

        // Index 8..22 selectable Plants + 23..29 fallback slots -> existing vanilla booth camera framing
        string[] plantTargets =
        {
            /* 8  Imitater        */ "Peashooter",
            /* 9  Hypno-Shroom    */ "Sunflower",
            /* 10 Weed            */ "Peashooter",
            /* 11 Dandelion       */ "Peashooter",
            /* 12 Marigold        */ "Sunflower",
            /* 13 Big Squash      */ "Torchwood",
            /* 14 Sunflower Queen */ "Torchwood",
            /* 15 Super Bean      */ "Torchwood",
            /* 16 Giga-Torchwood  */ "Torchwood",
            /* 17 Junkasaurus     */ "Torchwood",
            /* 18 Pizza Chomper   */ "Chomper",
            /* 19 Green LaserGoat */ "Torchwood",
            /* 20 Gnome           */ "Peashooter",
            /* 21 Giga Gnome      */ "Torchwood",
            /* 22 Gnome King      */ "Torchwood",
            /* 23..29 fallback    */ "Torchwood", "Torchwood", "Torchwood", "Torchwood", "Torchwood", "Torchwood", "Torchwood"
        };
        // Index 8..24 selectable Zombies + 25..29 fallback slots -> existing vanilla booth camera framing
        string[] zombieTargets =
        {
            /* 8  Gargantuar       */ "SuperHero",
            /* 9  Browncoat        */ "Soldier",
            /* 10 Exploding Imp    */ "Imp",
            /* 11 Future Imp       */ "Imp",
            /* 12 Berserker        */ "AllStar",
            /* 13 Robo-Zombie      */ "SuperHero",
            /* 14 Disco Zombie     */ "Soldier",
            /* 15 Baron von Bats   */ "Soldier",
            /* 16 Yeti             */ "SuperHero",
            /* 17 Spooky Sasquatch */ "SuperHero",
            /* 18 Mini Sasquatch   */ "Imp",
            /* 19 Zen Sensei       */ "Soldier",
            /* 20 Mech Gargantuar  */ "SuperHero",
            /* 21 Goat             */ "Goat",
            /* 22 Gargoatuar       */ "SuperHero",
            /* 23 Zomboss Cat-Mech */ "SuperHero",
            /* 24 Purple LaserGoat */ "Goat",
            /* 25..29 fallback     */ "SuperHero", "SuperHero", "SuperHero", "SuperHero", "SuperHero"
        };

        void Extend(DynamicEbxInstance sel, string prefix, string[] targets)
        {
            var evs = sel.Fields["Events"]!.AsArray();
            for (int i = 0; i < targets.Length; i++)
            {
                string evName = $"{prefix}_{8 + i}";
                evs.Add(evName);
                ecs.Add(new JsonObject
                {
                    ["Source"] = IntPtr(sel.Id),
                    ["Target"] = IntPtr(iface.Id),
                    ["SourceEvent"] = new JsonObject { ["Id"] = FbHash(evName) },
                    ["TargetEvent"] = new JsonObject { ["Id"] = FbHash(targets[i]) },
                    ["TargetType"] = "EventConnectionTargetType_Client"
                });
            }
        }

        Extend(pSel, "PaiPlant", plantTargets);
        Extend(zSel, "PaiZombie", zombieTargets);
        s_ws.SaveEbxDocument(ccwPath, doc, isAdded: false, checkpoint: false);
        Log($"Patched {ccwPath}: Plants events=8->{8 + plantTargets.Length}, Zombies events=8->{8 + zombieTargets.Length}.");
    }

    private static void PatchSpawnClassListScrolling()
    {
        // 1. Enable sliding viewport & native mouse-wheel scrolling on spawnclasslist (matches spawnvariantlist / customization lists).
        // spawnclassrow already binds Y = PositionIndex * 85 and data = Index.
        const string sclPath = "ui/widget/list/spawn/spawnclasslist";
        var sclDoc = s_ws.LoadEbxDocument(sclPath, fromVanillaOnly: true);
        var listData = sclDoc.Instances.First(i => i.TypeName == "UIListWidgetData");
        listData.Fields["NumItemsToDisplay"] = 9;
        s_ws.SaveEbxDocument(sclPath, sclDoc, isAdded: false, checkpoint: false);
        Log($"Patched {sclPath}: NumItemsToDisplay 0 -> 9 (keeps Size=256x256, ShouldWrap=true).");

        // 2. Add native GW2 bouncing Arrow Up / Arrow Down + clickable hitboxes above & below the class column in spawnscreen.
        // AnchorOffset formula verified on vanilla spawnscreen: topLeft = parentSize * Anchor + Offset - elementSize * Anchor.
        // Spawn Selection List (0015): Offset=(104,-82.32), Anchor=(0,0.3), Size=(256,256) -> topLeft=(104, 164.88).
        // spawnclassrow icons: Offset=(40,10), Size=(80,80), step=85 -> X=144..224 (center 184), 9 rows Y=174.88..934.88.
        const string spPath = "ui/screens/spawn/spawnscreen";
        var spDoc = s_ws.LoadEbxDocument(spPath, fromVanillaOnly: true);
        var spRoot = spDoc.Instances[0];
        var pcs = spRoot.Fields["PropertyConnections"]!.AsArray();
        var ecs = spRoot.Fields["EventConnections"]!.AsArray();

        var arrowUpTpl = spDoc.Instances.First(i => i.TypeName == "PVZUIElementBitmapEntityData" && i.Fields["InstanceName"]?.ToString() == "Arrow Up");
        var arrowDnTpl = spDoc.Instances.First(i => i.TypeName == "PVZUIElementBitmapEntityData" && i.Fields["InstanceName"]?.ToString() == "Arrow Down");
        var hitUpTpl = spDoc.Instances.First(i => i.TypeName == "UIElementButtonEntityData" && i.Fields["InstanceName"]?.ToString() == "Arrow Up Hitbox");
        var hitDnTpl = spDoc.Instances.First(i => i.TypeName == "UIElementButtonEntityData" && i.Fields["InstanceName"]?.ToString() == "Arrow Down Hitbox");
        var alphaTpl = spDoc.Instances.First(i => i.Id.EndsWith("0050", StringComparison.OrdinalIgnoreCase) && i.TypeName == "ConditionalFloatEntityData");
        var classListRef = spDoc.Instances.First(i => i.TypeName == "UIElementWidgetReferenceEntityData" && i.Fields["InstanceName"]?.ToString() == "Spawn Selection List");
        var isClassFocusedBool = spDoc.Instances.First(i => i.Id.EndsWith("003e", StringComparison.OrdinalIgnoreCase) && i.TypeName == "BoolEntityData");
        var upBounceTxf = spDoc.Instances.First(i => i.Id.EndsWith("000e", StringComparison.OrdinalIgnoreCase) && i.TypeName == "TransformBuilderEntityData");
        var dnBounceTxf = spDoc.Instances.First(i => i.Id.EndsWith("000f", StringComparison.OrdinalIgnoreCase) && i.TypeName == "TransformBuilderEntityData");
        var mainLayer = spDoc.Instances.First(i => i.Id.EndsWith("00b6", StringComparison.OrdinalIgnoreCase) && i.TypeName == "UIElementLayerEntityData");
        var rootWidget = spDoc.Instances.First(i => i.Id.EndsWith("0099", StringComparison.OrdinalIgnoreCase) && i.TypeName == "PVZUIWidgetEntityData");

        var usedFlags = spDoc.Instances
            .Select(i => i.Fields.ContainsKey("Flags") ? AsUInt(i.Fields["Flags"]) : 0u)
            .ToHashSet();

        uint UniqueLogicFlags(uint tplFlags, string seed)
        {
            uint hi = tplFlags & 0xFF000000u;
            uint lo = (uint)(DGuid(seed).GetHashCode() & 0x00FFFFFF);
            while (lo == 0 || usedFlags.Contains(hi | lo)) lo = (lo + 1u) & 0x00FFFFFFu;
            usedFlags.Add(hi | lo);
            return hi | lo;
        }

        uint NameHash(string s)
        {
            uint h = 2166136261u;
            foreach (char c in s) { h ^= c; h *= 16777619u; }
            return h;
        }

        DynamicEbxInstance CloneUi(DynamicEbxInstance tpl, string name, float w, float h, float ox, float oy)
        {
            string id = NextSeqId(spDoc);
            var f = tpl.Fields.DeepClone().AsObject();
            f["InstanceName"] = name;
            f["InstanceNameHash"] = NameHash(name);
            f["Size"] = new JsonObject { ["X"] = w, ["Y"] = h };
            f["Offset"] = new JsonObject { ["X"] = ox, ["Y"] = oy };
            f["Anchor"] = new JsonObject { ["X"] = 0f, ["Y"] = 0.3f };
            f["Visible"] = false;
            var inst = new DynamicEbxInstance
            {
                Id = id, ExportedGuid = Guid.Parse(id), IsExported = false,
                TypeName = tpl.TypeName, Fields = f
            };
            spDoc.Instances.Add(inst);
            return inst;
        }

        var clsArrowUp = CloneUi(arrowUpTpl, "Class Arrow Up", 72f, 24f, 148f, -175f);
        var clsArrowDn = CloneUi(arrowDnTpl, "Class Arrow Down", 72f, 24f, 148f, 636f);
        var clsHitUp = CloneUi(hitUpTpl, "Class Arrow Up Hitbox", 80f, 48f, 144f, -184f);
        var clsHitDn = CloneUi(hitDnTpl, "Class Arrow Down Hitbox", 80f, 48f, 144f, 633f);

        var layerEls = mainLayer.Fields["Elements"]!.AsArray();
        layerEls.Add(IntPtr(clsArrowUp.Id));
        layerEls.Add(IntPtr(clsArrowDn.Id));
        layerEls.Add(IntPtr(clsHitUp.Id));
        layerEls.Add(IntPtr(clsHitDn.Id));

        string alphaId = NextSeqId(spDoc);
        var alphaF = alphaTpl.Fields.DeepClone().AsObject();
        alphaF["Flags"] = UniqueLogicFlags(AsUInt(alphaTpl.Fields["Flags"]), "spawnscreen:clsArrowAlpha");
        alphaF["Condition"] = true;
        alphaF["ValueIfTrue"] = 1f;
        alphaF["ValueIfFalse"] = 0.5f;
        var clsAlpha = new DynamicEbxInstance
        {
            Id = alphaId, ExportedGuid = Guid.Parse(alphaId), IsExported = false,
            TypeName = "ConditionalFloatEntityData", Fields = alphaF
        };
        spDoc.Instances.Add(clsAlpha);
        rootWidget.Fields["Components"]!.AsArray().Add(IntPtr(clsAlpha.Id));

        void AddPc(string srcId, int srcField, string dstId, int dstField)
        {
            pcs.Add(new JsonObject
            {
                ["Source"] = IntPtr(srcId),
                ["Target"] = IntPtr(dstId),
                ["SourceFieldId"] = srcField,
                ["TargetFieldId"] = dstField,
                ["Flags"] = 2
            });
        }
        void AddEc(string srcId, int srcEv, string dstId, int dstEv)
        {
            ecs.Add(new JsonObject
            {
                ["Source"] = IntPtr(srcId),
                ["Target"] = IntPtr(dstId),
                ["SourceEvent"] = new JsonObject { ["Id"] = srcEv },
                ["TargetEvent"] = new JsonObject { ["Id"] = dstEv },
                ["TargetType"] = "EventConnectionTargetType_Client"
            });
        }

        int hCanScrollUp = FbHash("CanScrollUp");     // 1721942081
        int hCanScrollDn = FbHash("CanScrollDown");   // -1706290346
        int hVisible = FbHash("Visible");             // 901540267
        int hTransform = FbHash("Transform");         // -2024647575
        int hValue = FbHash("Value");                 // 225375086
        int hCondition = FbHash("Condition");         // 1800624758
        int hOutput = FbHash("Output");               // -1399230854
        int hAlpha = FbHash("Alpha");                 // 205677681
        int hOnAction = FbHash("OnAction");           // 1786243514
        int hNavUp = FbHash("NavigateUp");            // -288907193
        int hNavDn = FbHash("NavigateDown");          // -1087837232
        int hSetTrue = FbHash("SetTrue");             // -1541066415

        // Visibility (mirrors customizationappearance Arrow L Up/Down)
        AddPc(classListRef.Id, hCanScrollUp, clsArrowUp.Id, hVisible);
        AddPc(classListRef.Id, hCanScrollUp, clsHitUp.Id, hVisible);
        AddPc(classListRef.Id, hCanScrollDn, clsArrowDn.Id, hVisible);
        AddPc(classListRef.Id, hCanScrollDn, clsHitDn.Id, hVisible);
        // Reuse existing bouncing transforms
        AddPc(upBounceTxf.Id, hTransform, clsArrowUp.Id, hTransform);
        AddPc(dnBounceTxf.Id, hTransform, clsArrowDn.Id, hTransform);
        // Dim to 0.5 when variant list has focus (mirrors 0050 for variant arrows)
        AddPc(isClassFocusedBool.Id, hValue, clsAlpha.Id, hCondition);
        AddPc(clsAlpha.Id, hOutput, clsArrowUp.Id, hAlpha);
        AddPc(clsAlpha.Id, hOutput, clsArrowDn.Id, hAlpha);
        // Click arrows -> focus class list & scroll
        AddEc(clsHitUp.Id, hOnAction, isClassFocusedBool.Id, hSetTrue);
        AddEc(clsHitUp.Id, hOnAction, classListRef.Id, hNavUp);
        AddEc(clsHitDn.Id, hOnAction, isClassFocusedBool.Id, hSetTrue);
        AddEc(clsHitDn.Id, hOnAction, classListRef.Id, hNavDn);

        s_ws.SaveEbxDocument(spPath, spDoc, isAdded: false, checkpoint: false);
        Log($"Patched {spPath}: added bouncing Class Arrow Up/Down + clickable hitboxes (X=144..224, Y=142 & 953).");
    }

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

    public static int Main(string[] args)
    {
        if (HasFlag(args, "--help") || HasFlag(args, "-h"))
        {
            Console.WriteLine("Usage: BuildPlayableAi --game <GW2Dir> [--base-dir <CacheDir>] [--baseline <PlayableGargantuarDir>] [--out <PlayableAiProjectDir>] [--report <ReportTxt>]");
            return 0;
        }

        string gameDir = GetArg(args, "--game") ?? @"C:\Program Files (x86)\Steam\steamapps\common\PVZGW2";
        string baseDir = Path.GetFullPath(GetArg(args, "--base-dir") ?? Environment.CurrentDirectory);
        string srcProj = Path.GetFullPath(GetArg(args, "--baseline") ?? Path.Combine("Mods", "PlayableGargantuar"));
        string dstProj = Path.GetFullPath(GetArg(args, "--out") ?? Path.Combine("Mods", "PlayableAI"));
        string? reportPath = GetArg(args, "--report");

        if (!Directory.Exists(srcProj))
        {
            Console.Error.WriteLine($"Baseline project directory not found: {srcProj}");
            Console.Error.WriteLine("Pass --baseline <path> pointing to the PlayableGargantuar project (see examples/PlayableAI/README.md).");
            return 2;
        }
        if (srcProj.Equals(dstProj, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("--baseline and --out must be different directories so the baseline project stays untouched.");
            return 2;
        }

        if (Directory.Exists(dstProj)) Directory.Delete(dstProj, true);
        CopyDirectory(srcProj, dstProj);
        Log($"Cloned baseline project {srcProj} -> {dstProj}");

        s_ws = new ModWorkspace();
        s_ws.LoadGame(gameDir, baseDir);
        s_ws.OpenProject(dstProj);
        s_ebx = new EbxEditorService(s_ws);
        s_gw2 = new Gw2AssistantService(s_ws, s_ebx);

        s_csbId = s_ws.ResolveBundleIds(new[] { CsbBundle }).First();
        s_wsbId = s_ws.ResolveBundleIds(new[] { WsbBundle }).First();
        s_uiDefId = s_ws.ResolveBundleIds(new[] { UiDefBundle }).First();
        s_allEbx = AssetManager.EnumerateEbxAssetEntries().ToList();
        s_ebxByGuid = new Dictionary<Guid, EbxAssetEntry>(s_allEbx.Count);
        foreach (var e in s_allEbx) s_ebxByGuid.TryAdd(e.Guid, e);
        foreach (var e in s_allEbx.Where(x => x.Type == "TextureAsset" && x.Name.StartsWith("ui/assets/customization/abilities/")))
            s_existingAbilityIcons.Add(e.Name.ToLowerInvariant());

        // Update project metadata
        var proj = s_ws.RequireProject();
        proj.Details.Title = "PlayableAI";
        proj.Details.Version = "1.0.6";
        proj.Details.Author = "Antigravity AI (Frosty AI-Friendly)";
        proj.Details.Category = "Gameplay";
        proj.Details.Description = "Full Playable AI expansion for PvZ GW2 (Solo Play / Cypress private server). Adds 32 playable non-turret AI, bosses, Gnomes & special characters (15 Plants/Gnomes + 17 Zombies; excludes broken Renegade Imp/Mech), fixes Imitater's 4 boss self-polymorph transformations (Gargantuar, Disco Zombie, Baron von Bats, Zen Sensei) and equips all 61 Plant primary weapons (no Zombie classes), fixes Super Goatify, Gather Sun, Gnome Time Warp & all 5 AI warp/dodge abilities, Giga-Torchwood Trample, Spooky Squash Fire Breath, Gnome/Future shields, spinning whirlwinds, all 6 boss summons, Hypno Leech/Tether, Gargantuar Super Jump & all AI jump abilities, auto-pairs variant models/costumes with their primary weapons, heavily buffs Hypno-Shroom and weak horde AI, enables scrollable character select, fixes booth-switch black screens and custom/ability keybinds, and includes temporary Unlock All (while active).";
        proj.Metadata.Notes = "v1.0.6: Fixed Imitater's 4 self-polymorph transformations (cross-bundled the 4 polymorph target soldiers, their cloned physics, imitator visual unlocks, full transitive CSB->WSB closure, bundled CSB chunks, and 8 WSB MeshVariationDatabase entries matching 5/5 vanilla polymorph targets; inserted BuffApplicatorComponentData at index 0 before EntityData matching 90/90 vanilla ApplyOnWeaponFire weapons; set SpawnDelay=0, ApplyOnCollision/ApplyOnShockwave=true, CancelInput=null matching 8/8 vanilla polymorphs, kept DispellBuffRestrictorData, localized template DisplayNames, and swapped Slot 3 primary placeholders to real summon abilities). Also fixed remaining broken/weak abilities: inserted BuffApplicatorComponentData before EntityData on discojump & singularityteleport_weapon, cleared stale melee-cancel flags & GroundWeapon/RootedWeapon on ConfigureFireBuffWeapon, fixed capetwirlchili_weapon TeamComponentData (Team1->Team2), rebuilt Spooky Squash Fire Breath on a real fire trapezoid aura (replacing self-applied hostile burn), cleared RootedWeapon on 5 AI laser weapons & StopWhenFiredTime on Zen Sensei Energy Ball, matched Hypno Leech/Tether break distance to 26m & fixed ForceReloadActionOnFireTrigger=false, fixed 0.1m reach on coffinheadbutt/flagmunch/gravediggermunch & buffed weak AI melee, converted yetiiceblast/dashpunch to fltSingleFire, stripped empty/blocking SpecialModeWeaponComponentData on firebreath/volcanobreath/inhale/summons, added 25 blast damage to Laser Goat Impulse Grenade, and removed Citron Energy Shield & Chomper Burrow (broken without home-soldier shield/render components) from Imitater's swappable pools.";

        // Load donors
        s_donorGargSoldier = s_ws.LoadEbxDocument("mods/playable_gargantuar/soldiers/mpzombie_gargantuar", fromVanillaOnly: false);
        s_donorSwatSoldier = s_ws.LoadEbxDocument("gameplay/soldiers/human/mpzombie_swat", fromVanillaOnly: true);
        s_donorRpz = s_ws.LoadEbxDocument("gameplay/weapons/soldier/rpz/rpz", fromVanillaOnly: true);
        s_donorGargKit = s_ws.LoadEbxDocument("mods/playable_gargantuar/kits/zombie_gargantuar", fromVanillaOnly: false);
        s_donorGargUiWep = s_ws.LoadEbxDocument("_pvz/ui/weapons/uiweaponsmetadata_zombiegargantuar", fromVanillaOnly: false);
        s_donorUiCustZ = s_ws.LoadEbxDocument("_pvz/ui/customization/uicust_zombies", fromVanillaOnly: false);
        var aimDoc = s_ws.LoadEbxDocument("gameplay/weapons/common/aim_default_nozoom", fromVanillaOnly: true);
        var aimSim = aimDoc.Instances.First(i => i.IsExported && i.TypeName == "SoldierAimingSimulationData");
        s_aimDefaultNoZoom = (aimDoc.PartitionGuid, aimSim.ExportedGuid);
        Log($"Resolved aim_default_nozoom SoldierAimingSimulationData: {s_aimDefaultNoZoom.Pg}#{s_aimDefaultNoZoom.Ig}");
        var inpConceptDoc = s_ws.LoadEbxDocument("gameplay/input2/venicesoldierinputconcepts", fromVanillaOnly: true);
        var inpConceptInst = inpConceptDoc.Instances.First(i => i.IsExported && i.TypeName == "EntryInputActionMapsData");
        s_soldierInputConcepts = (inpConceptDoc.PartitionGuid, inpConceptInst.ExportedGuid);
        var inpMapDoc = s_ws.LoadEbxDocument("gameplay/input2/venicesoldierinputmapping", fromVanillaOnly: true);
        var inpMapInst = inpMapDoc.Instances.First(i => i.IsExported && i.TypeName == "InputActionMappingsData");
        s_soldierInputMapping = (inpMapDoc.PartitionGuid, inpMapInst.ExportedGuid);
        Log($"Resolved venicesoldierinputconcepts: {s_soldierInputConcepts.Pg}#{s_soldierInputConcepts.Ig}");
        Log($"Resolved venicesoldierinputmapping InputActionMappingsData: {s_soldierInputMapping.Pg}#{s_soldierInputMapping.Ig}");

        // Pre-seed s_createdAssets with baseline added assets
        foreach (var pe in proj.Ebx.Where(e => e.IsAdded))
            if (Guid.TryParse(pe.PartitionGuid, out var pg) && Guid.TryParse(pe.PrimaryInstanceGuid, out var ig))
                s_createdAssets[pe.Name.ToLowerInvariant()] = (pg, ig, pe.Type ?? "");

        // Gather all vanilla selectable playable class primaries & abilities for Imitater!
        var excludedImitAbilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "gameplay/weapons/imp/impkata/u_impkata",
            "gameplay/weapons/assaultcorn/cornleap/u_cornleap",
            "gameplay/weapons/pirate/barrelblast/defaultbarrel/u_defaultbarrel",
            "gameplay/weapons/pirate/barrelblast/blingbarrel/u_blingbarrel",
            "gameplay/weapons/superhero/whirlwind/u_whirlwind",
            "gameplay/weapons/engineer/jackhammer/u_jackhammer",
            "gameplay/weapons/engineer/jackhammer/turbo/u_turbojackhammer"
        };
        var imitPrimaries = new List<string>();
        var imitS1 = new List<string>();
        var imitS2 = new List<string>();
        var imitS3 = new List<string>();
        var seenPrim = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string[] orderedVanillaKits =
        {
            "gameplay/kits/plant_citron", "gameplay/kits/plant_rose", "gameplay/kits/plant_assaultcorn",
            "gameplay/kits/plant_peashooter", "gameplay/kits/plant_chomper", "gameplay/kits/plant_sunflower",
            "gameplay/kits/plant_cactus", "gameplay/kits/plant_torchwood",
            "gameplay/kits/zombie_imp", "gameplay/kits/zombie_superhero", "gameplay/kits/zombie_pirate",
            "gameplay/kits/zombie_swat", "gameplay/kits/zombie_engineer", "gameplay/kits/zombie_scientist",
            "gameplay/kits/zombie_allstar", "gameplay/kits/zombie_hovergoat"
        };
        foreach (var kn in orderedVanillaKits)
        {
            bool isPlantKit = kn.Contains("/plant_", StringComparison.OrdinalIgnoreCase);
            var kd = s_ws.LoadEbxDocument(kn, fromVanillaOnly: true);
            foreach (var pt in kd.Instances.Where(i => i.TypeName == "WeaponCustomizationUnlockParts"))
            {
                string slot = pt.Fields["WeaponSlot"]?.ToString() ?? "";
                foreach (var u in pt.Fields["SelectableUnlocks"]!.AsArray())
                {
                    string un = RefName(u);
                    if (string.IsNullOrEmpty(un)) continue;
                    s_vanillaPlayableWeapons.Add(un);
                    string ufn = Path.GetFileName(un);
                    if (ufn is "u_impkata" or "u_cornleap" or "u_defaultbarrel" or "u_blingbarrel" or "u_whirlwind" or "u_jackhammer" or "u_turbojackhammer"
                        or "u_energyshield" or "u_energyshieldmood" or "u_basicburrow" or "u_sprintburrow"
                        || ufn.EndsWith("deploy", StringComparison.OrdinalIgnoreCase)
                        || ufn.Contains("ballform", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (slot == "WeaponSlot_0")
                    {
                        // Keep Imitater primaries Plants-only: equipping a vanilla Zombie class primary on Plants team
                        // causes the server to treat the player as a Zombie on Plants and kick them back to the booth.
                        if (isPlantKit && seenPrim.Add(un)) imitPrimaries.Add(un);
                    }
                    else if (slot is "WeaponSlot_1" or "WeaponSlot_2" or "WeaponSlot_3")
                    {
                        if (seenAb.Add(un))
                        {
                            if (slot == "WeaponSlot_1") imitS1.Add(un);
                            else if (slot == "WeaponSlot_2") imitS2.Add(un);
                            else imitS3.Add(un);
                        }
                    }
                }
            }
        }
        // Add bonus fun boss/AI abilities to Imitater's swappable pools
        imitS1.AddRange(new[]
        {
            "gameplay/weapons/ai/plant/ai_sunflowerqueen/goattransform/u_hypnosunflowerqueen_supergoatify",
            "gameplay/weapons/ai/plant/hypnoshroom/u_hypnopulse",
            "gameplay/weapons/ai/zombie/gargantuar/telephonepoleslam/u_gigagargantuarchargeslam",
            "gameplay/weapons/ai/zombie/zensensei/dashpunch/u_ai_dashpunch",
            "gameplay/weapons/ai/zombie/yeti/iceblast/u_ai_yetiiceblast",
            "gameplay/weapons/ai/plant/superbean/futureshield/u_futureshield",
            "gameplay/weapons/ai/plant/gigatorchwood/gigatorchwoodtrample/u_gigatorchwood_trample"
        });
        imitS2.AddRange(new[]
        {
            "gameplay/weapons/ai/zombie/gargantuar/u_gargantuarjump",
            "gameplay/weapons/ai/zombie/gravedigger/batwarp/u_ai_batwarp",
            "gameplay/weapons/ai/plant/superbean/teleport/u_superbean_teleport",
            "gameplay/weapons/ai/zombie/zensensei/highjump/u_zensenseihighjump",
            "gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/u_aidiscowhirlwind",
            "gameplay/weapons/ai/plant/hypnoshroom/hypnoleech/u_hypnoleech",
            "gameplay/weapons/ai/gnome/singularityteleport/u_singularityteleport"
        });
        imitS3.AddRange(new[]
        {
            "gameplay/weapons/ai/zombie/gigagargantuar/gigalightningstrike/u_ai_gigalightningstrike",
            "gameplay/weapons/ai/plant/gigatorchwood/firestormstrike/u_gigatorchwood_firestormstrike",
            "gameplay/weapons/ai/zombie/yeti/icestorm/u_ai_yetikingicestorm",
            "gameplay/weapons/ai/zombie/sasquatch/firedance/u_ai_sasquatchfiredance",
            "gameplay/weapons/ai/zombie/robogargantuar/timebomb/u_timebomb",
            "gameplay/weapons/ai/plant/dandelion/u_dandelionexplode"
        });
        Log($"Collected {imitPrimaries.Count} vanilla Plant primaries, abilities S1={imitS1.Count}, S2={imitS2.Count}, S3={imitS3.Count} for Imitater.");

        IndexExistingUiMetadata();

        // 1. Fix Gargantuar / Berserker / Disco Super Jump & normalize all other AI jump abilities!
        AddSuperJumpBuff("mods/playable_ai/buffs/superjump_gargantuar", fy: 12.5f, fz: 9.5f, by: 1f, bz: 0.25f, dur: 1.2f);
        AddSuperJumpBuff("mods/playable_ai/buffs/superjump_boss", fy: 10.5f, fz: 8.0f, by: 1f, bz: 0.25f, dur: 1.1f);
        InjectJumpOrPolyBuff("gameplay/weapons/ai/zombie/gargantuar/gargantuarjump", "mods/playable_ai/buffs/superjump_gargantuar", 7f, stripProjectiles: false, forceFromVanilla: true);
        InjectJumpOrPolyBuff("gameplay/weapons/ai/zombie/allstar/ai_allstarjump/ai_allstarjump", "mods/playable_ai/buffs/superjump_boss", 6f, stripProjectiles: false, forceFromVanilla: true);
        InjectJumpOrPolyBuff("gameplay/weapons/ai/zombie/discozombie/ai_discojump/discojump", "mods/playable_ai/buffs/superjump_boss", 6f, stripProjectiles: false, forceFromVanilla: true);
        foreach (var ju in new[] { "gameplay/weapons/ai/zombie/gargantuar/u_gargantuarjump", "gameplay/weapons/ai/zombie/allstar/ai_allstarjump/u_ai_allstarjump", "gameplay/weapons/ai/zombie/discozombie/ai_discojump/u_discojump" })
        {
            var ud = s_ws.LoadEbxDocument(ju, fromVanillaOnly: false);
            ud.Instances[0].Fields["AutoAvailable"] = true;
            ud.Instances[0].Fields["AvailableForPlayer"] = "UnlockAvailability_All";
            var uwd = ud.Instances[0].Fields["WeaponData"]?.AsObject();
            if (uwd != null) { uwd["MagCount"] = -1; uwd["MagCapacity"] = 1; uwd["SwitchToPrimaryWhenOutOfAmmo"] = true; }
            s_ws.SaveEbxDocument(ju, ud, isAdded: false, checkpoint: false);
        }
        PatchVanillaAiJumpWeapons();
        PatchBrokenAiAbilities();
        Log("Fixed gargantuarjump, ai_allstarjump, discojump, all vanilla AI jump weapons & all broken AI abilities!");

        // 2. Define the full roster (15 Plant/Gnome + 16 new Zombie + 1 expanded Gargantuar = 32 playable AI!)
        var plantSpecs = new[]
        {
            new KitSpec(
                Id: "plant_imitator", IsPlantTeam: true,
                DisplayName: "Imitater",
                Description: "Master of disguise! Equip any of 61 Plant primary weapons in the customization booth, then transform into Imitater Gargantuar, Disco Zombie, Baron von Bats, or Zen Sensei - or swap in compatible abilities!",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_imitator", MaxHp: 450f,
                KitIcon: "ui/assets/bossheads/boss_plants_imitator",
                Costumes: new[] { new CostumeDef("characters/plants/boss/imitator/body/imitator_body_imitator_unlockasset", "Classic Imitater") },
                FixedVisuals: new[] { "characters/plants/boss/imitator/headprop/imitator_headprop_imitator_unlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/plant/imitator/potatomelee/u_potatomelee" },
                Slot1: new[] { "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/u_imitatorspawnweapon_gargantuar", "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/u_imitatorspawnweapon_zensensei" },
                Slot2: new[] { "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/u_imitatorspawnweapon_disco" },
                Slot3: new[] { "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/u_imitatorspawnweapon_baron" },
                ForceCustomPhysics: true, OverrideEyeY: 1.6f, OverrideHeight: 2.0f, OverrideRadius: 0.7f, OverrideMass: 120f,
                IsImitater: true
            ),
            new KitSpec(
                Id: "plant_hypnoshroom", IsPlantTeam: true,
                DisplayName: "Hypno-Shroom",
                Description: "Heavily buffed! Blast zombies with rapid Hypno Bolts, stun crowds with Hypno Shockwave, drain life from afar with Hypno Leech, and unleash Hypno Spores or Super Goatify.",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_hypnoshroom", MaxHp: 300f,
                KitIcon: "ui/assets/hud/consumables/card_images/cardconsumable_p_hypnoshroom",
                Costumes: new[] { new CostumeDef("characters/plants/horde/hypnoshroom/body/hypnoshroom_body_default_unlockasset", "Hypno-Shroom") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/plant/hypnoshroom/hypnoshot/u_hypnoshot" },
                Slot1: new[] { "gameplay/weapons/ai/plant/hypnoshroom/u_hypnopulse" },
                Slot2: new[] { "gameplay/weapons/ai/plant/hypnoshroom/hypnoleech/u_hypnoleech" },
                Slot3: new[] { "gameplay/weapons/ai/plant/ai_sunflowerqueen/goattransform/u_hypnosunflowerqueen_supergoatify", "gameplay/weapons/ai/plant/ai_sunflowerqueen/hypnotether/u_hypnosunflowerqueen_hypnotether" }
            ),
            new KitSpec(
                Id: "plant_weed", IsPlantTeam: true,
                DisplayName: "Weed",
                Description: "Buffed front-line fighter! Swap between Seed Spit and Weed Whip, smash with Root Bash, leap with Delivery Hop, and dress as Default or Heal Weed.",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_weed", MaxHp: 250f,
                KitIcon: "ui/assets/hud/consumables/card_images/cardconsumable_p_weed",
                Costumes: new[]
                {
                    new CostumeDef("characters/plants/horde/weedplant/body/weedplant_body_weedplant_unlockasset", "Classic Weed", "ui/assets/hud/consumables/card_images/cardconsumable_p_weed"),
                    new CostumeDef("characters/plants/horde/weedplant/body/weedplant_body_healweed_unlockasset", "Heal Weed", "ui/assets/hud/consumables/card_images/cardconsumable_p_weed_heal"),
                },
                FixedVisuals: new[] { "characters/plants/horde/weedplant/headprop/weedplant_headprop_weedplant_unlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/plant/ai_weed/seedspit/u_seedspit", "gameplay/weapons/ai/plant/ai_weed/weedwhip/u_weedwhip" },
                Slot1: new[] { "gameplay/weapons/ai/plant/ai_weed/weedwhip/u_weedbash" },
                Slot2: new[] { "gameplay/weapons/chomper/burrow/deliverychomperjump/u_deliverychomperjump" },
                Slot3: new[] { "gameplay/weapons/ai/plant/ai_sunflowerqueen/gathersun/u_sunflowerqueen_gathersunweapon" }
            ),
            new KitSpec(
                Id: "plant_dandelion", IsPlantTeam: true,
                DisplayName: "Dandelion",
                Description: "Buffed explosive skirmisher! Upgraded to 200 HP with a boosted jump, Seed Spit primary, and reusable Dandelion Boom blasts.",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_dandelion", MaxHp: 200f,
                KitIcon: "ui/assets/hud/consumables/card_images/cardconsumable_p_dandelion",
                Costumes: new[] { new CostumeDef("characters/plants/horde/dandelion/body/dandelion_body_dandelion_unlockasset", "Dandelion") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/plant/ai_weed/seedspit/u_seedspit" },
                Slot1: new[] { "gameplay/weapons/ai/plant/dandelion/u_dandelionexplode" },
                Slot2: new[] { "gameplay/weapons/chomper/burrow/deliverychomperjump/u_deliverychomperjump" },
                Slot3: new[] { "gameplay/weapons/ai/plant/pumpkinsquash/firespit/u_pumpkinsquash_firespit" },
                OverrideJumpH: 1.9f
            ),
            new KitSpec(
                Id: "plant_marigold", IsPlantTeam: true,
                DisplayName: "Marigold",
                Description: "Buffed treasure-hunting flower! Slam zombies with Golden Chest Slam, rain down Gather Sun, and hop away with treasure in tow.",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_marigold", MaxHp: 350f,
                KitIcon: "ui/assets/customization/abilities/ability_daisy",
                Costumes: new[] { new CostumeDef("characters/plants/horde/marygold/body/marigold_body_default_unlockasset", "Marigold") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/plant/marygold/chestslam/u_ai_chestslam" },
                Slot1: new[] { "gameplay/weapons/ai/plant/hypnoshroom/u_hypnopulse" },
                Slot2: new[] { "gameplay/weapons/ai/plant/ai_sunflowerqueen/gathersun/u_sunflowerqueen_gathersunweapon" },
                Slot3: new[] { "gameplay/weapons/chomper/burrow/deliverychomperjump/u_deliverychomperjump" }
            ),
            new KitSpec(
                Id: "plant_squash", IsPlantTeam: true,
                DisplayName: "Big Squash",
                Description: "Colossal plant bruiser! Includes both Big Squash and Spooky Squash costumes plus crushing smashes, Ember Spit, and Pumpkin Firebreath.",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_squash", MaxHp: 2600f,
                KitIcon: "ui/assets/bossheads/boss_plants_spookysquash",
                Costumes: new[]
                {
                    new CostumeDef("characters/plants/boss/gigasquash/body/gigasquash_body_spookysquash_unlockasset", "Spooky Squash"),
                    new CostumeDef("characters/plants/boss/gigasquash/body/gigasquash_body_default_unlockasset", "Big Squash"),
                },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/plant/squash/u_pumpkinsquashsmash", "gameplay/weapons/ai/plant/squash/u_squashsmash" },
                Slot1: new[] { "gameplay/weapons/ai/plant/pumpkinsquash/firespit/u_pumpkinsquash_firespit" },
                Slot2: new[] { "gameplay/weapons/ai/plant/pumpkinsquash/u_pumpkinsquash_firebreath" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/gargantuar/u_gargantuarjump" },
                WeaponVisualPairs: new[]
                {
                    new WeaponPairDef("gameplay/weapons/ai/plant/squash/u_pumpkinsquashsmash", new[] { "characters/plants/boss/gigasquash/body/gigasquash_body_spookysquash_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/plant/squash/u_squashsmash", new[] { "characters/plants/boss/gigasquash/body/gigasquash_body_default_unlockasset" }),
                },
                BodyOwnedByWeaponPairs: true
            ),
            new KitSpec(
                Id: "plant_sunflowerqueen", IsPlantTeam: true,
                DisplayName: "Sunflower Queen",
                Description: "Radiant plant boss! Switch between Sunflower Queen and Royal Hypno-Flower costumes, Solar Cannon, Hypno Spores, Super Goatify, Vine Whip, and minions.",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_sunflowerqueen", MaxHp: 2200f,
                KitIcon: "ui/assets/bossheads/boss_plants_sunflowerqueen",
                Costumes: new[]
                {
                    new CostumeDef("characters/plants/boss/sunflowerqueen/body/sunflowerqueen_body_unlockasset", "Sunflower Queen", "ui/assets/bossheads/boss_plants_sunflowerqueen"),
                    new CostumeDef("characters/plants/boss/sunflowerqueen/body/sunflowerqueen_body_hypno_unlockasset", "Royal Hypno-Flower", "ui/assets/bossheads/boss_plants_sunflowerhypnoqueen"),
                },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[]
                {
                    "gameplay/weapons/ai/plant/ai_sunflowerqueen/u_sunflowerqueen_sunpulseweapon",
                    "gameplay/weapons/ai/plant/ai_sunflowerqueen/solarcannon/u_sunflowerqueen_solarcannonweapon",
                    "gameplay/weapons/ai/plant/ai_sunflowerqueen/u_hypnosunflowerqueen_hypnospores",
                    "gameplay/weapons/ai/plant/ai_sunflowerqueen/solarcannon/u_hypnosunflowerqueen_hypnosolarcannonweapon"
                },
                Slot1: new[] { "gameplay/weapons/ai/plant/ai_sunflowerqueen/vinewhip/u_sunflowerqueen_vinewhipweapon", "gameplay/weapons/ai/plant/ai_sunflowerqueen/vinewhip/u_hypnosunflowerqueen_vinewhipweapon" },
                Slot2: new[] { "gameplay/weapons/ai/plant/ai_sunflowerqueen/goattransform/u_hypnosunflowerqueen_supergoatify", "gameplay/weapons/ai/plant/ai_sunflowerqueen/gathersun/u_sunflowerqueen_gathersunweapon", "gameplay/weapons/ai/plant/ai_sunflowerqueen/hypnotether/u_hypnosunflowerqueen_hypnotether" },
                Slot3: new[] { "gameplay/weapons/ai/plant/ai_sunflowerqueen/sunfloweraid/u_sunflowerqueen_sunfloweraid", "gameplay/weapons/ai/plant/ai_sunflowerqueen/sunfloweraid/u_hypnosunflowerqueen_hypnoaid" },
                WeaponVisualPairs: new[]
                {
                    new WeaponPairDef("gameplay/weapons/ai/plant/ai_sunflowerqueen/u_sunflowerqueen_sunpulseweapon", new[] { "characters/plants/boss/sunflowerqueen/body/sunflowerqueen_body_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/plant/ai_sunflowerqueen/solarcannon/u_sunflowerqueen_solarcannonweapon", new[] { "characters/plants/boss/sunflowerqueen/body/sunflowerqueen_body_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/plant/ai_sunflowerqueen/u_hypnosunflowerqueen_hypnospores", new[] { "characters/plants/boss/sunflowerqueen/body/sunflowerqueen_body_hypno_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/plant/ai_sunflowerqueen/solarcannon/u_hypnosunflowerqueen_hypnosolarcannonweapon", new[] { "characters/plants/boss/sunflowerqueen/body/sunflowerqueen_body_hypno_unlockasset" }),
                },
                Slot0Icons: new[] { "ui/assets/bossheads/boss_plants_sunflowerqueen", "ui/assets/bossheads/boss_plants_sunflowerqueen", "ui/assets/bossheads/boss_plants_sunflowerhypnoqueen", "ui/assets/bossheads/boss_plants_sunflowerhypnoqueen" },
                BodyOwnedByWeaponPairs: true
            ),
            new KitSpec(
                Id: "plant_superbean", IsPlantTeam: true,
                DisplayName: "Super Bean",
                Description: "Caped legume crusader! Play as Super Bean or Super Chili Bean with laser beams, Overcharge, Future Shield, Cape Twirl, and teleport warps.",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_superbean", MaxHp: 1800f,
                KitIcon: "ui/assets/bossheads/boss_plants_superbean",
                Costumes: new[]
                {
                    new CostumeDef("characters/plants/boss/superbean/body/superbean_body_superbean_unlockasset", "Super Bean", "ui/assets/bossheads/boss_plants_superbean"),
                    new CostumeDef("characters/plants/boss/superbean/body/superbean_body_superchilibean_unlockasset", "Super Chili Bean", "ui/assets/bossheads/boss_plants_superchilibean"),
                },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/plant/superbean/laser/u_superbean_laser", "gameplay/weapons/ai/plant/superbean/laser/u_superchilibean_laser" },
                Slot1: new[] { "gameplay/weapons/ai/plant/superbean/overcharge/u_superbean_overcharge", "gameplay/weapons/ai/plant/superbean/overcharge/u_superchilibean_overcharge", "gameplay/weapons/ai/plant/superbean/capetwirl/u_superbean_capetwirl", "gameplay/weapons/ai/plant/superbean/capetwirl/u_superchilibean_capetwirl" },
                Slot2: new[] { "gameplay/weapons/ai/plant/superbean/teleport/u_superbean_teleport", "gameplay/weapons/ai/plant/superbean/explosiveteleport/u_explosiveteleport", "gameplay/weapons/ai/plant/superbean/warpdodge/u_superbean_warpdodge" },
                Slot3: new[] { "gameplay/weapons/ai/plant/superbean/futureshield/u_futureshield", "gameplay/weapons/ai/plant/superbean/futureshield/u_futureshieldchili" },
                WeaponVisualPairs: new[]
                {
                    new WeaponPairDef("gameplay/weapons/ai/plant/superbean/laser/u_superbean_laser", new[] { "characters/plants/boss/superbean/body/superbean_body_superbean_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/plant/superbean/laser/u_superchilibean_laser", new[] { "characters/plants/boss/superbean/body/superbean_body_superchilibean_unlockasset" }),
                },
                Slot0Icons: new[] { "ui/assets/bossheads/boss_plants_superbean", "ui/assets/bossheads/boss_plants_superchilibean" },
                BodyOwnedByWeaponPairs: true
            ),
            new KitSpec(
                Id: "plant_gigatorchwood", IsPlantTeam: true,
                DisplayName: "Giga-Torchwood",
                Description: "Towering fiery tree boss! Includes Giga-Torchwood and classic Boss Torchwood costumes with Torch Gatling, Volcano Breath, Firestorm Strike, Trample, and Club Slam.",
                SourceBlueprint: "gameplay/soldiers/ai/aiplant_gigatorchwood", MaxHp: 3200f,
                KitIcon: "ui/assets/bossheads/boss_plants_gigatorchwood",
                Costumes: new[]
                {
                    new CostumeDef("characters/plants/boss/torchwood/body/torchwood_body_gigatorchwood_unlockasset", "Giga-Torchwood", "ui/assets/bossheads/boss_plants_gigatorchwood"),
                    new CostumeDef("characters/plants/boss/torchwood/body/torchwood_body_torchwood_unlockasset", "Boss Torchwood", "ui/assets/bossheads/boss_plants_torchwood"),
                },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[]
                {
                    "gameplay/weapons/ai/plant/gigatorchwood/torchgatling/u_gigatorchwood_torchgatling",
                    "gameplay/weapons/ai/plant/gigatorchwood/torchgatling/u_gigatorchwood_torchgatlingbezerk",
                    "gameplay/weapons/ai/plant/torchwood/clubslam/u_torchwood_clubslam"
                },
                Slot1: new[] { "gameplay/weapons/ai/plant/gigatorchwood/volcanobreath/u_gigatorch_volcanobreath", "gameplay/weapons/ai/plant/gigatorchwood/bigshot/u_gigatorchwood_bigshot", "gameplay/weapons/ai/plant/torchwood/barkthrow/u_torchwood_barkthrow" },
                Slot2: new[] { "gameplay/weapons/ai/plant/gigatorchwood/gigatorchwoodtrample/u_gigatorchwood_trample", "gameplay/weapons/ai/plant/torchwood/chargeslam/u_torchwood_chargeslam", "gameplay/weapons/ai/plant/gigatorchwood/bashattack/u_gigatorchwood_bashattackweapon" },
                Slot3: new[] { "gameplay/weapons/ai/plant/gigatorchwood/firestormstrike/u_gigatorchwood_firestormstrike", "gameplay/weapons/ai/plant/gigatorchwood/firestormstrike/u_gigatorchwood_firestormstrikebezerk", "gameplay/weapons/ai/plant/torchwood/inhale/u_torchwood_inhale" },
                WeaponVisualPairs: new[]
                {
                    new WeaponPairDef("gameplay/weapons/ai/plant/gigatorchwood/torchgatling/u_gigatorchwood_torchgatling", new[] { "characters/plants/boss/torchwood/body/torchwood_body_gigatorchwood_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/plant/gigatorchwood/torchgatling/u_gigatorchwood_torchgatlingbezerk", new[] { "characters/plants/boss/torchwood/body/torchwood_body_gigatorchwood_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/plant/torchwood/clubslam/u_torchwood_clubslam", new[] { "characters/plants/boss/torchwood/body/torchwood_body_torchwood_unlockasset" }),
                },
                Slot0Icons: new[] { "ui/assets/bossheads/boss_plants_gigatorchwood", "ui/assets/bossheads/boss_plants_gigatorchwood", "ui/assets/bossheads/boss_plants_torchwood" },
                BodyOwnedByWeaponPairs: true
            ),
            new KitSpec(
                Id: "plant_junkasaurus", IsPlantTeam: true,
                DisplayName: "Junkasaurus",
                Description: "Infinity Time dino-mech! Roar into battle with 2000 HP, 4 color lasers, Horn Charge, Dino Fury, and Tail Spin.",
                SourceBlueprint: "gameplay/soldiers/human/mpplant_junkasaurus", MaxHp: 2000f,
                KitIcon: "ui/assets/hud/playerpartyhud/character_class_images/class_plant_junk1",
                Costumes: new[] { new CostumeDef("characters/plants/vehicle/junkasaurus/body/junkasaurus_body_default_unlockasset", "Junkasaurus") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[]
                {
                    "gameplay/weapons/junkasaurus/hornlaser/u_hornlaser",
                    "gameplay/weapons/junkasaurus/hornlaser/u_hornlaser_blue",
                    "gameplay/weapons/junkasaurus/hornlaser/u_hornlaser_red",
                    "gameplay/weapons/junkasaurus/hornlaser/u_hornlaser_yellow"
                },
                Slot1: new[] { "gameplay/weapons/junkasaurus/horncharge/u_horncharge" },
                Slot2: new[] { "gameplay/weapons/junkasaurus/dinotransformation/u_dinotransformation" },
                Slot3: new[] { "gameplay/weapons/junkasaurus/tailspin/u_tailspin" },
                Slot0Icons: new[]
                {
                    "ui/assets/hud/playerpartyhud/character_class_images/class_plant_junk1",
                    "ui/assets/hud/playerpartyhud/character_class_images/class_plant_junk2",
                    "ui/assets/hud/playerpartyhud/character_class_images/class_plant_junk3",
                    "ui/assets/hud/playerpartyhud/character_class_images/class_plant_junk4"
                }
            ),
            new KitSpec(
                Id: "plant_chomperdelivery", IsPlantTeam: true,
                DisplayName: "Pizza Chomper",
                Description: "Zomburbia's fastest pizza courier! Buffed to 250 HP with speedy chomps, Delivery Hop, and Goop.",
                SourceBlueprint: "gameplay/soldiers/human/mpplant_chomperdelivery", MaxHp: 250f,
                KitIcon: "ui/assets/charactericons/chomper_hotrod",
                Costumes: new[] { new CostumeDef("characters/plants/playable/chomper/body/chomper_body_chomper_unlockasset", "Pizza Chomper") },
                FixedVisuals: new[]
                {
                    "characters/plants/playable/chomper/head/chomper_head_chomper_unlockasset",
                    "characters/plants/playable/chomper/headprop/chomper_headprop_pizzadelivery_unlockasset",
                    "characters/plants/playable/chomper/arms/chomper_arms_pizzadelivery_unlockasset",
                    "characters/plants/playable/chomper/faceprop/chomper_faceprop_chomper_unlockasset"
                },
                Slot0: new[] { "gameplay/weapons/chomper/primary/deliverychomper/u_deliverychomper" },
                Slot1: new[] { "gameplay/weapons/ai/plant/hypnoshroom/u_hypnopulse" },
                Slot2: new[] { "gameplay/weapons/chomper/burrow/deliverychomperjump/u_deliverychomperjump" },
                Slot3: new[] { "gameplay/weapons/chomper/chompergoopnew/u_chompergoopnew" }
            ),
            new KitSpec(
                Id: "plant_lasergoat_green", IsPlantTeam: true,
                DisplayName: "Green Laser Goat",
                Description: "Prototype Plants-side Hover-Goat! Fires rapid Green Goat Lasers with Buff Bubble, Heal Belch, and Impulse Grenade.",
                SourceBlueprint: "gameplay/soldiers/human/mpplant_lasergoat_green", MaxHp: 200f,
                KitIcon: "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_goat_surfer",
                Costumes: new[] { new CostumeDef("characters/zombie/playable/lasergoat/body/lasergoat_body_green_unlockasset", "Green Laser Goat") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/lasergoat/primary/u_lasergoatgreen_primary" },
                Slot1: new[] { "gameplay/weapons/hovergoat/buffbubble/u_hovergoat_buffbubble" },
                Slot2: new[] { "gameplay/weapons/lasergoat/healbelch/u_lasergoat_healbelch" },
                Slot3: new[] { "gameplay/weapons/lasergoat/impulsegrenade/u_lasergoat_impulsegrenade" }
            ),
            new KitSpec(
                Id: "gnome_base", IsPlantTeam: true,
                DisplayName: "Gnome",
                Description: "Buffed guardian of Infinity! Swap between Gun, Mallet, Bomb, and Shield Gnome variants with Gnome Blaster, Mallet, Bomblet, Bomb, and Time Warp.",
                SourceBlueprint: "gameplay/soldiers/ai/gnomes/aignome_base", MaxHp: 250f,
                KitIcon: "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_blue",
                Costumes: new[]
                {
                    new CostumeDef("characters/gnome/gnomegun/costume/gnomegun_costume_default_unlockasset", "Shooter Gnome"),
                    new CostumeDef("characters/gnome/gnomemallet/costume/gnomemallet_costume_default_unlockasset", "Mallet Gnome"),
                    new CostumeDef("characters/gnome/gnomebomb/costume/gnomebomb_costume_default_unlockasset", "Bomb Gnome"),
                    new CostumeDef("characters/gnome/gnomeshield/costume/gnomeshield_costume_default_unlockasset", "Shield Gnome"),
                },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/gnome/gnomegun/u_gnomegun", "gameplay/weapons/ai/gnome/gnomemallet/u_gnomemallet" },
                Slot1: new[] { "gameplay/weapons/ai/gnome/gnomebomblet/u_gnomebomblet" },
                Slot2: new[] { "gameplay/weapons/ai/gnome/gnomebomb/u_gnomebomb" },
                Slot3: new[] { "gameplay/weapons/ai/gnome/singularityteleport/u_singularityteleport" },
                WeaponVisualPairs: new[]
                {
                    new WeaponPairDef("gameplay/weapons/ai/gnome/gnomegun/u_gnomegun", new[] { "characters/gnome/gnomegun/costume/gnomegun_costume_default_unlockasset", "characters/gnome/gnomegun/weapon/gnome_weapon_gnomegun_visunlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/gnome/gnomemallet/u_gnomemallet", new[] { "characters/gnome/gnomemallet/costume/gnomemallet_costume_default_unlockasset", "characters/gnome/gnomemallet/weapon/gnome_weapon_gnomemallet_visunlockasset" })
                },
                BodyOwnedByWeaponPairs: true
            ),
            new KitSpec(
                Id: "gnome_giga", IsPlantTeam: true,
                DisplayName: "Giga Gnome",
                Description: "Giant reality-warping Gnome in 5 colors! Wields Mushroom Slam, Gnome Beam, Boss Hunt Infinity Orbs, and Gnome Shield.",
                SourceBlueprint: "gameplay/soldiers/ai/gnomes/aignome_giga", MaxHp: 1800f,
                KitIcon: "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_red",
                Costumes: new[]
                {
                    new CostumeDef("characters/gnome/gigagnome/costume/gnomegiga_costume_default_unlockasset", "Classic Giga Gnome"),
                    new CostumeDef("characters/gnome/gigagnome/costume/gnomegiga_costume_blue_unlockasset", "Blue Giga Gnome", "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_blue"),
                    new CostumeDef("characters/gnome/gigagnome/costume/gnomegiga_costume_green_unlockasset", "Green Giga Gnome", "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_green"),
                    new CostumeDef("characters/gnome/gigagnome/costume/gnomegiga_costume_red_unlockasset", "Red Giga Gnome", "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_red"),
                    new CostumeDef("characters/gnome/gigagnome/costume/gnomegiga_costume_yellow_unlockasset", "Yellow Giga Gnome", "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_yellow"),
                },
                FixedVisuals: new[] { "characters/gnome/gigagnome/weapon/gnome_weapon_gnomemushroom_visunlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/gnome/gnomemushroom/u_gnomemushroom", "gameplay/weapons/ai/gnome/gnomemushroombeam/u_gnomemushroombeam" },
                Slot1: new[] { "gameplay/weapons/ai/gnome/gnomemushroombeam/u_gnomemushroomorbs_bosshunt" },
                Slot2: new[] { "gameplay/weapons/ai/gnome/singularityteleport/u_singularityteleport" },
                Slot3: new[] { "gameplay/weapons/ai/gnome/singularityshield/u_singularityshield" }
            ),
            new KitSpec(
                Id: "gnome_king", IsPlantTeam: true,
                DisplayName: "Gnome King",
                Description: "Ruler of the Gnomeverse! 3500 HP sovereign in 5 elemental hues armed with Infinity Beam, Infinity Barrage, Infinity Syphon, and Time Wheel.",
                SourceBlueprint: "gameplay/soldiers/ai/gnomes/aignome_king", MaxHp: 3500f,
                KitIcon: "ui/assets/cards/hubcustomization/hub_customization_epic_gnomeking",
                Costumes: new[]
                {
                    new CostumeDef("characters/plants/horde/gnomeking/body/gnomeking_body_default_unlockasset", "Gnome King"),
                    new CostumeDef("characters/plants/horde/gnomeking/body/gnomeking_body_default_blue_unlockasset", "Blue Gnome King", "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_blue"),
                    new CostumeDef("characters/plants/horde/gnomeking/body/gnomeking_body_default_green_unlockasset", "Green Gnome King", "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_green"),
                    new CostumeDef("characters/plants/horde/gnomeking/body/gnomeking_body_default_red_unlockasset", "Red Gnome King", "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_red"),
                    new CostumeDef("characters/plants/horde/gnomeking/body/gnomeking_body_default_yellow_unlockasset", "Yellow Gnome King", "ui/assets/hud/consumables/card_images/cardconsumable_gnomekey_yellow"),
                },
                FixedVisuals: new[] { "characters/plants/horde/gnomeking/body/gnomeking_body_vehicle_unlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/gnome/gnomekinginfinitybeam/u_gnomekinginfinitybeam", "gameplay/weapons/ai/gnome/gnomekinginfinityballs/u_gnomekinginfinityballs" },
                Slot1: new[] { "gameplay/weapons/ai/gnome/gnomekinginfinitysyphon/u_gnomekinginfinitysyphon" },
                Slot2: new[] { "gameplay/weapons/ai/gnome/gnomekingwaterwheel/u_gnomekingwaterwheel" },
                Slot3: new[] { "gameplay/weapons/ai/gnome/singularityshield/u_singularityshield" }
            ),
        };

        var zombieSpecs = new[]
        {
            new KitSpec(
                Id: "zombie_browncoat", IsPlantTeam: false,
                DisplayName: "Browncoat",
                Description: "Buffed zombie classic! Includes Pirate, Newspaper, Backup Dancer, Karate, and Vampire costumes plus Coffin Laser, Rock Throw, Hurricane Kick, Karate High Jump, and Heal Aura.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_browncoat_base", MaxHp: 250f,
                KitIcon: "ui/assets/hud/consumables/card_images/cardconsumable_z_browncoat",
                Costumes: new[]
                {
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_default_unlockasset", "Classic Browncoat", "ui/assets/hud/consumables/card_images/cardconsumable_z_browncoat"),
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_pirate_unlockasset", "Pirate Zombie", "ui/assets/hud/consumables/card_images/cardconsumable_z_browncoat_pylon"),
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_newspaper_unlockasset", "Newspaper Zombie", "ui/assets/hud/consumables/card_images/cardconsumable_z_browncoat_newspaper"),
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_backupdancers_unlockasset", "Backup Dancer", "ui/assets/bossheads/boss_zombie_disco"),
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_karate_unlockasset", "Karate Zombie", "ui/assets/hud/consumables/card_images/cardconsumable_z_karatebrowncoat"),
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_vampireminion_unlockasset", "Vampire Minion", "ui/assets/bossheads/boss_zombie_baronvonbats"),
                },
                FixedVisuals: new[] { "characters/zombie/horde/browncoat/head/browncoat_head_default_unlockasset" },
                Slot0: new[]
                {
                    "gameplay/weapons/ai/zombie/ai_rockthrow/u_rockthrow",
                    "gameplay/weapons/ai/zombie/zombiemunch/u_zombiemunch",
                    "gameplay/weapons/ai/zombie/ai_coffinlaser/u_ai_coffinlaser",
                    "gameplay/weapons/ai/zombie/karateminion/karatechop/u_karatechop"
                },
                Slot1: new[] { "gameplay/weapons/ai/zombie/coffinheadbutt/u_coffinheadbutt", "gameplay/weapons/ai/zombie/flagmunch/u_flagmunch", "gameplay/weapons/ai/zombie/emominion/u_emomunch" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/karateminion/hurricanekick/u_hurricanekick", "gameplay/weapons/ai/zombie/karateminion/karatehighjump/u_karatehighjump" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/healzombie/heal_weapon/u_aihealzombie_heal" },
                WeaponVisualPairs: new[]
                {
                    new WeaponPairDef("gameplay/weapons/ai/zombie/ai_rockthrow/u_rockthrow", new[] { "characters/zombie/horde/browncoat/costume/browncoat_costume_default_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/zombie/zombiemunch/u_zombiemunch", new[] { "characters/zombie/horde/browncoat/costume/browncoat_costume_default_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/zombie/ai_coffinlaser/u_ai_coffinlaser", new[] { "characters/zombie/horde/browncoat/costume/browncoat_costume_default_unlockasset", "characters/zombie/horde/browncoat/hands/browncoat_hands_pistol_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/ai/zombie/karateminion/karatechop/u_karatechop", new[] { "characters/zombie/horde/browncoat/costume/browncoat_costume_karate_unlockasset", "characters/zombie/horde/browncoat/headprop/browncoat_headprop_karate_unlockasset" }),
                },
                BodyOwnedByWeaponPairs: true
            ),
            new KitSpec(
                Id: "zombie_explodingimp", IsPlantTeam: false,
                DisplayName: "Exploding Imp",
                Description: "Buffed pint-sized demolitionist! 200 HP, 5 Imp costumes (All-Star, Gargantuar, Pirate, Yeti, Sasquatch), and reusable explosive Imp Blasts.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_explodingimp_base", MaxHp: 200f,
                KitIcon: "ui/assets/hud/consumables/card_images/cardconsumable_z_explodyimp",
                Costumes: new[]
                {
                    new CostumeDef("characters/zombie/horde/simpleimp/body/simpleimp_body_allstarimp1_unlockasset", "All-Star Imp"),
                    new CostumeDef("characters/zombie/horde/simpleimp/body/simpleimp_body_gargantuanimp1_unlockasset", "Gargantuar Imp"),
                    new CostumeDef("characters/zombie/horde/simpleimp/body/simpleimp_body_pirateimp1_unlockasset", "Pirate Imp"),
                    new CostumeDef("characters/zombie/horde/simpleimp/body/simpleimp_body_yetiimp1_unlockasset", "Yeti Imp"),
                    new CostumeDef("characters/zombie/horde/simpleimp/body/simpleimp_body_sasquatchimp_unlockasset", "Sasquatch Imp"),
                },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/zombie/ai_rockthrow/u_rockthrow", "gameplay/weapons/ai/zombie/aizombieimpgrenade/u_aizombieimpgrenade" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/aizombieimpgrenade/u_aiyetiimpgrenade", "gameplay/weapons/ai/zombie/aizombieimpgrenade/u_aizombiesasquatchimpgrenade" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/futureimp/highjump/u_futureimphighjump" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/shieldgargantuar/impgrenade/u_impgrenade" }
            ),
            new KitSpec(
                Id: "zombie_futureimp", IsPlantTeam: false,
                DisplayName: "Future Imp",
                Description: "Buffed saucer-riding Future Imp! Fires rapid Future Imp Lasers, launches with Future High Jump, and unleashes Future Nova.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_futureimp", MaxHp: 250f,
                KitIcon: "ui/assets/charactericons/imp_z7",
                Costumes: new[] { new CostumeDef("characters/zombie/horde/futureimp/futureimp_body_futureimp_unlockasset", "Future Imp") },
                FixedVisuals: new[] { "characters/zombie/horde/futureimp/futureimp_spaceship_futureimp_unlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/zombie/futureimp/futureimplaser/u_futureimplaser" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/futureimp/selfdestruct/u_futureimpselfdestruct" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/futureimp/highjump/u_futureimphighjump" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/shieldgargantuar/impgrenade/u_impgrenade" }
            ),
            new KitSpec(
                Id: "zombie_bezerker", IsPlantTeam: false,
                DisplayName: "Berserker",
                Description: "Buffed raging All-Star bruiser! 350 HP, Berserker Sprint, heavy Zombie Munch, and a newly fixed Berserker Leap.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_bezerker", MaxHp: 350f,
                KitIcon: "ui/assets/charactericons/allstar_wrestler",
                Costumes: new[] { new CostumeDef("characters/zombie/playable/allstar/costume/allstar_costume_berzerker_unlockasset", "Berserker") },
                FixedVisuals: new[] { "characters/zombie/playable/allstar/head/allstar_head_default_unlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/zombie/zombiemunch/u_zombiemunch" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/berzerker/u_berzerkersprint" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/allstar/ai_allstarjump/u_ai_allstarjump" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/shieldgargantuar/impgrenade/u_impgrenade" }
            ),
            new KitSpec(
                Id: "zombie_roboassault", IsPlantTeam: false,
                DisplayName: "Robo-Zombie",
                Description: "Buffed Z-Tech enforcer! 450 HP armed with Explosive Hand Blaster, Robo Heavy Punch, and Jetpack Jump.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_roboassault", MaxHp: 450f,
                KitIcon: "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_robot",
                Costumes: new[] { new CostumeDef("characters/zombie/boss/roboassault/body/roboassault_body_default_unlockasset", "Robo-Zombie") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/zombie/roboassault/explosivehandblaster/u_roboassault_explosivehandblaster", "gameplay/weapons/ai/zombie/roboassault/heavypunch/u_roboassault_heavypunch" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/robogargantuar/timebomb/u_timebomb" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/roboassault/jetpackjump/u_roboassaultjetpackjump" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/futureimp/selfdestruct/u_futureimpselfdestruct" }
            ),
            new KitSpec(
                Id: "zombie_disco", IsPlantTeam: false,
                DisplayName: "Disco Zombie",
                Description: "Grooviest zombie boss! Includes Classic and Imitater costumes, Disco Blaster, Inferno variants, Disco Whirlwind, fixed Disco Super Jump, and Backup Dancers.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_disco", MaxHp: 1600f,
                KitIcon: "ui/assets/bossheads/boss_zombie_disco",
                Costumes: new[]
                {
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_disco_unlockasset", "Disco Zombie"),
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_discoimitator_unlockasset", "Imitater Disco", "ui/assets/bossheads/boss_plants_imitator"),
                },
                FixedVisuals: new[] { "characters/zombie/horde/browncoat/head/browncoat_head_default_unlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/zombie/discozombie/aidiscogun/u_aidiscogun", "gameplay/weapons/ai/zombie/discozombie/aidiscogun/u_aidiscoguninferno" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/u_aidiscowhirlwind", "gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/u_aidiscowhirlwindinferno" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/discozombie/ai_discojump/u_discojump" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/discozombie/ai_disco_backupdancers/u_ai_disco_backupdancers" }
            ),
            new KitSpec(
                Id: "zombie_baronvonbats", IsPlantTeam: false,
                DisplayName: "Baron von Bats",
                Description: "Vampiric zombie boss! Classic and Imitater costumes with Bat Beam, Bat Warp, Baron Bite, Shadow Dodge, and Summon Vampires.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_baronvonbats", MaxHp: 1500f,
                KitIcon: "ui/assets/bossheads/boss_zombie_baronvonbats",
                Costumes: new[]
                {
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_vampire_unlockasset", "Baron von Bats"),
                    new CostumeDef("characters/zombie/horde/browncoat/costume/browncoat_costume_vampireimitator_unlockasset", "Imitater Baron", "ui/assets/bossheads/boss_plants_imitator"),
                },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/zombie/gravedigger/batbeam/u_ai_batbeam", "gameplay/weapons/ai/zombie/gravedigger/gravediggermunch/u_gravediggermunch" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/gravedigger/hitwarpdodge/u_ai_hitwarpdodge" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/gravedigger/batwarp/u_ai_batwarp" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/gravemancer/gravemancersummon/u_gravemancersummon" }
            ),
            new KitSpec(
                Id: "zombie_yeti", IsPlantTeam: false,
                DisplayName: "Yeti",
                Description: "Chilling zombie boss! Play as Yeti, Treasure Yeti, or Yeti King (with crown!) armed with Icicle Throw, Yeti King Burst, Ice Blast, Blizzard Storm, and Yeti Swipe.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_yeti", MaxHp: 2200f,
                KitIcon: "ui/assets/bossheads/boss_zombie_yeti",
                Costumes: new[]
                {
                    new CostumeDef("characters/zombie/boss/yeti/body/yeti_body_yeti_unlockasset", "Yeti", "ui/assets/bossheads/boss_zombie_yeti"),
                    new CostumeDef("characters/zombie/boss/yeti/body/yeti_body_treasure_unlockasset", "Treasure Yeti", "ui/assets/bossheads/boss_zombie_yetiking"),
                },
                FixedVisuals: new[]
                {
                    "characters/zombie/boss/yeti/weapon/yeti_weapon_yeti_unlockasset",
                    "characters/zombie/boss/yeti/prop/yeti_prop_zlurpee_unlockasset"
                },
                Slot0: new[]
                {
                    "gameplay/weapons/ai/zombie/yeti/icicle/u_ai_yetiicicle",
                    "gameplay/weapons/ai/zombie/yeti/icicle/u_ai_yetikingicicle_burst"
                },
                Slot1: new[] { "gameplay/weapons/ai/zombie/yeti/iceblast/u_ai_yetiiceblast", "gameplay/weapons/ai/zombie/yeti/iceblast/u_ai_treasureyetiiceblast" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/yeti/icestorm/u_ai_yetiicestorm", "gameplay/weapons/ai/zombie/yeti/icestorm/u_ai_yetikingicestorm" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/yeti/meleeswipe/u_aiyetimeleeswipe", "gameplay/weapons/ai/zombie/yeti/meleeswipe/u_aiyetikingmeleeswipe" },
                WeaponVisualPairs: new[]
                {
                    new WeaponPairDef("gameplay/weapons/ai/zombie/yeti/icicle/u_ai_yetikingicicle_burst", new[] { "characters/zombie/boss/yeti/headprop/yeti_headprop_treasurecrown_unlockasset" })
                },
                Slot0Icons: new[] { "ui/assets/bossheads/boss_zombie_yeti", "ui/assets/bossheads/boss_zombie_yetiking" }
            ),
            new KitSpec(
                Id: "zombie_sasquatch", IsPlantTeam: false,
                DisplayName: "Spooky Sasquatch",
                Description: "Fiery Boss Hunt legend! 2400 HP with Firestone Throw, Inferno Blast, Firestorm Dance, and Sasquatch Swipe.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_sasquatch", MaxHp: 2400f,
                KitIcon: "ui/assets/bossheads/boss_zombie_sasquatch",
                Costumes: new[] { new CostumeDef("characters/zombie/boss/yeti/body/yeti_body_sasquatch_unlockasset", "Spooky Sasquatch") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/zombie/sasquatch/flamingstonethrow/u_ai_sasquatchfirestonethrow" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/sasquatch/burnblast/u_ai_sasquatchfireblast" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/sasquatch/firedance/u_ai_sasquatchfiredance" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/sasquatch/meleeswipe/u_sasquatchmeleeswipe" }
            ),
            new KitSpec(
                Id: "zombie_sasquatchmini", IsPlantTeam: false,
                DisplayName: "Mini Sasquatch",
                Description: "Buffed fiery sidekick! 300 HP throwing fast Magma Pebbles and Ember Grenades with Karate High Jump.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_sasquatch_mini", MaxHp: 300f,
                KitIcon: "ui/assets/hud/consumables/aispawner_thumbnails/bossbait_p_sasquatchtaco",
                Costumes: new[] { new CostumeDef("characters/zombie/boss/yeti/body/yeti_body_sasquatch_unlockasset", "Mini Sasquatch") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/ai/zombie/sasquatch/rockthrow/u_sasquatchmini_rockthrow" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/sasquatchmini/minigrenade/u_aizombiesasquatchminigrenade" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/karateminion/karatehighjump/u_karatehighjump" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/sasquatch/burnblast/u_ai_sasquatchfireblast" }
            ),
            new KitSpec(
                Id: "zombie_zensensei", IsPlantTeam: false,
                DisplayName: "Zen Sensei",
                Description: "Martial arts boss! Classic and Imitater costumes with Chi Energy Ball, Zen Palm, Zen Dash Punch, Zen High Jump, and Shadow Decoy.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_zensensei", MaxHp: 1800f,
                KitIcon: "ui/assets/bossheads/boss_zombie_zensensei",
                Costumes: new[]
                {
                    new CostumeDef("characters/zombie/boss/zensensei/body/zensensei_body_default_unlockasset", "Zen Sensei"),
                    new CostumeDef("characters/zombie/boss/zensensei/body/zensensei_body_imitator_unlockasset", "Imitater Zen Sensei", "ui/assets/bossheads/boss_plants_imitator"),
                },
                FixedVisuals: new[] { "characters/zombie/boss/zensensei/faceprop/zensensei_faceprop_default_unlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/zombie/zensensei/energyball/u_energyball", "gameplay/weapons/ai/zombie/zensensei/dashpunch/u_ai_punch" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/zensensei/dashpunch/u_ai_dashpunch" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/zensensei/highjump/u_zensenseihighjump" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/zensensei/decoycopy/u_decoycopy" }
            ),
            new KitSpec(
                Id: "zombie_mechgargantuar", IsPlantTeam: false,
                DisplayName: "Mech Gargantuar",
                Description: "Heavy armored Z-Tech titan! 3000 HP with Repeating Pulse Cannon, Robo Smash, Turbo Robo Charge, and Time Bomb.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_mechgargantuar", MaxHp: 3000f,
                KitIcon: "ui/assets/bossheads/boss_zombie_robogargantuar",
                Costumes: new[] { new CostumeDef("characters/zombie/boss/mechzombie/body/mechzombie_body_mechzombie_unlockasset", "Mech Gargantuar") },
                FixedVisuals: new[] { "characters/zombie/boss/mechzombie/vehicule/mechzombie_vehicule_mechzombie_unlockasset" },
                Slot0: new[] { "gameplay/weapons/ai/zombie/robogargantuar/repeatingpulseshots/u_repeatingpulseshots", "gameplay/weapons/ai/zombie/robogargantuar/robosmashmeleattack/u_robosmashmeleeattack" },
                Slot1: new[] { "gameplay/weapons/ai/zombie/robogargantuar/robosmashmeleattack/u_robosmashmeleeattackcharge" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/robogargantuar/timebomb/u_timebomb" },
                Slot3: new[] { "gameplay/weapons/ai/zombie/gargantuar/u_gargantuarjump" }
            ),
            new KitSpec(
                Id: "zombie_goat", IsPlantTeam: false,
                DisplayName: "Goat",
                Description: "Buffed chaotic Goat! Includes Classic, Psychedelic, and Zomburger Delivery Goat costumes with Goat Ram, Delivery Warp, Rocket Goat Jump, and Goat Bleat.",
                SourceBlueprint: "gameplay/soldiers/human/mpzombie_goat", MaxHp: 275f,
                KitIcon: "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_goat",
                Costumes: new[]
                {
                    new CostumeDef("characters/zombie/playable/goat/body/goat_body_default_unlockasset", "Classic Goat"),
                    new CostumeDef("characters/zombie/playable/goat/body/goat_body_psychedelic_unlockasset", "Psychedelic Goat"),
                    new CostumeDef("characters/zombie/playable/goat/body/goat_body_zomburgergoat_unlockasset", "Zomburger Goat"),
                },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/goat/primary/u_goatsprint", "gameplay/weapons/goat/primary/u_goatsprint_psy", "gameplay/weapons/goat/primary/deliveryprimary/u_deliverygoat" },
                Slot1: new[] { "gameplay/weapons/goat/deliverywarp/u_deliverywarp" },
                Slot2: new[] { "gameplay/weapons/u_racegoatjump" },
                Slot3: new[] { "gameplay/weapons/goat/taunts/u_goattaunt_1" },
                WeaponVisualPairs: new[]
                {
                    new WeaponPairDef("gameplay/weapons/goat/primary/u_goatsprint", new[] { "characters/zombie/playable/goat/body/goat_body_default_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/goat/primary/u_goatsprint_psy", new[] { "characters/zombie/playable/goat/body/goat_body_psychedelic_unlockasset" }),
                    new WeaponPairDef("gameplay/weapons/goat/primary/deliveryprimary/u_deliverygoat", new[] { "characters/zombie/playable/goat/body/goat_body_zomburgergoat_unlockasset" }),
                },
                BodyOwnedByWeaponPairs: true
            ),
            new KitSpec(
                Id: "zombie_gargoatuar", IsPlantTeam: false,
                DisplayName: "Gargoatuar",
                Description: "Giant towering boss Goat! 1600 HP stampeding through plants with Gargoatuar Stampede, Rocket Goat Jump, and Delivery Warp.",
                SourceBlueprint: "gameplay/soldiers/ai/aizombie_giantgoat", MaxHp: 1600f,
                KitIcon: "ui/assets/cards/hubcustomization/hub_customization_zombies_statuegoata",
                Costumes: new[] { new CostumeDef("characters/zombie/playable/goat/body/goat_body_default_unlockasset", "Gargoatuar") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/goat/primary/u_gargoatuarsprint" },
                Slot1: new[] { "gameplay/weapons/goat/deliverywarp/u_deliverywarp" },
                Slot2: new[] { "gameplay/weapons/ai/zombie/gargantuar/u_gargantuarjump" },
                Slot3: new[] { "gameplay/weapons/goat/taunts/u_goattaunt_1" }
            ),
            new KitSpec(
                Id: "zombie_zombosscat", IsPlantTeam: false,
                DisplayName: "Zomboss Cat-Mech",
                Description: "Infinity Time cat-mech! 2000 HP with 4 color lasers, Rocket Pounce, Cat Fury, and Tail Whip.",
                SourceBlueprint: "gameplay/soldiers/human/mpzombie_zombosscat", MaxHp: 2000f,
                KitIcon: "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_cat1",
                Costumes: new[] { new CostumeDef("characters/zombie/vehicle/zombosscat/body/zombosscat_body_default_unlockasset", "Zomboss Cat-Mech") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[]
                {
                    "gameplay/weapons/zombosscat/taillaser/u_taillaser",
                    "gameplay/weapons/zombosscat/taillaser/u_taillaser_blue",
                    "gameplay/weapons/zombosscat/taillaser/u_taillaser_green",
                    "gameplay/weapons/zombosscat/taillaser/u_taillaser_purple"
                },
                Slot1: new[] { "gameplay/weapons/zombosscat/pounce/u_pounce" },
                Slot2: new[] { "gameplay/weapons/zombosscat/cattransformation/u_cattransformation" },
                Slot3: new[] { "gameplay/weapons/zombosscat/tailwhip/u_tailwhip" },
                Slot0Icons: new[]
                {
                    "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_cat1",
                    "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_cat2",
                    "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_cat3",
                    "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_cat4"
                }
            ),
            new KitSpec(
                Id: "zombie_lasergoat_purple", IsPlantTeam: false,
                DisplayName: "Purple Laser Goat",
                Description: "Prototype Zombies-side Hover-Goat! Fires rapid Purple Goat Lasers with Buff Bubble, Heal Belch, and Impulse Grenade.",
                SourceBlueprint: "gameplay/soldiers/human/mpzombie_lasergoat_purple", MaxHp: 200f,
                KitIcon: "ui/assets/hud/playerpartyhud/character_class_images/class_zombie_goat_genie",
                Costumes: new[] { new CostumeDef("characters/zombie/playable/lasergoat/body/lasergoat_body_purple_unlockasset", "Purple Laser Goat") },
                FixedVisuals: Array.Empty<string>(),
                Slot0: new[] { "gameplay/weapons/lasergoat/primary/u_lasergoatpurple_primary" },
                Slot1: new[] { "gameplay/weapons/hovergoat/buffbubble/u_hovergoat_buffbubble" },
                Slot2: new[] { "gameplay/weapons/lasergoat/healbelch/u_lasergoat_healbelch" },
                Slot3: new[] { "gameplay/weapons/lasergoat/impulsegrenade/u_lasergoat_impulsegrenade" }
            ),
        };

        // Resolve actual body unlock assets for junkasaurus, zombosscat, lasergoat_green/purple from their vanilla kits, plus check exact weapon paths via AssetManager!
        string? FindUnlockByName(string suffix)
            => s_allEbx.FirstOrDefault(x => x.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && x.Type == "PVZCharacterWeaponUnlockAsset")?.Name;

        string[] ExtractKitDefaultVisuals(string vanillaKitName)
        {
            var kd = s_ws.LoadEbxDocument(vanillaKitName, fromVanillaOnly: true);
            var list = new List<string>();
            foreach (var p in kd.Instances.Where(i => i.TypeName == "CustomizationUnlockParts"))
            {
                if (p.Fields["SelectableUnlocks"] is JsonArray a && a.Count > 0)
                {
                    string rn = RefName(a[0]);
                    var re = AssetManager.GetEbxAssetEntry(rn);
                    if (re != null && re.Type == "PVZVisualUnlockAsset" && !list.Contains(rn))
                        list.Add(rn);
                }
            }
            return list.ToArray();
        }

        WeaponPairDef[] ExtractKitWeaponVisualPairs(string vanillaKitName)
        {
            var kd = s_ws.LoadEbxDocument(vanillaKitName, fromVanillaOnly: true);
            DynamicEbxInstance? GetInt(JsonNode? r) => r is JsonObject o && o["$ref"]?.ToString() == "internal"
                ? kd.Instances.FirstOrDefault(i => i.Id == o["id"]!.GetValue<string>()) : null;
            var wvt = GetInt(kd.Instances[0].Fields["WeaponVisualTable"]);
            var pairs = new List<WeaponPairDef>();
            if (wvt?.Fields["VisualUnlocks"] is JsonArray vu)
            {
                foreach (var pRef in vu)
                {
                    var pair = GetInt(pRef);
                    if (pair == null) continue;
                    string wep = RefName(pair.Fields["Weapon"]);
                    var avt = GetInt(pair.Fields["AddonVisualTable"]);
                    var visuals = new List<string>();
                    if (avt?.Fields["UnlockParts"] is JsonArray ups)
                    {
                        foreach (var upRef in ups)
                        {
                            var up = GetInt(upRef);
                            if (up?.Fields["SelectableUnlocks"] is JsonArray su)
                                foreach (var u in su)
                                {
                                    string rn = RefName(u);
                                    var re = AssetManager.GetEbxAssetEntry(rn);
                                    if (re != null && re.Type == "PVZVisualUnlockAsset" && !visuals.Contains(rn))
                                        visuals.Add(rn);
                                }
                        }
                    }
                    if (!string.IsNullOrEmpty(wep) && visuals.Count > 0)
                        pairs.Add(new WeaponPairDef(wep, visuals.ToArray()));
                }
            }
            return pairs.ToArray();
        }

        string[] FixPaths(string[] arr) => arr.Select(p =>
        {
            if (AssetManager.GetEbxAssetEntry(p.ToLowerInvariant()) != null) return p;
            string fn = "/" + Path.GetFileName(p);
            return FindUnlockByName(fn) ?? p;
        }).ToArray();

        KitSpec PatchSpecFromVanilla(KitSpec sp, string? vanillaKit = null, bool useVanillaWvt = false)
        {
            var costumes = sp.Costumes;
            var fixedV = sp.FixedVisuals;
            var wvp = sp.WeaponVisualPairs;
            bool bodyByWvp = sp.BodyOwnedByWeaponPairs;
            if (vanillaKit != null)
            {
                if (useVanillaWvt)
                {
                    var extracted = ExtractKitWeaponVisualPairs(vanillaKit);
                    if (extracted.Length > 0)
                    {
                        wvp = extracted;
                        fixedV = Array.Empty<string>();
                        bodyByWvp = true;
                    }
                }
                else
                {
                    var vs = ExtractKitDefaultVisuals(vanillaKit);
                    if (vs.Length > 0)
                    {
                        costumes = new[] { new CostumeDef(vs[0], sp.DisplayName) };
                        fixedV = vs.Skip(1).ToArray();
                    }
                }
            }
            return sp with
            {
                Costumes = costumes,
                FixedVisuals = fixedV,
                Slot0 = FixPaths(sp.Slot0),
                Slot1 = FixPaths(sp.Slot1),
                Slot2 = FixPaths(sp.Slot2),
                Slot3 = FixPaths(sp.Slot3),
                WeaponVisualPairs = wvp?.Select(p => p with { WeaponPath = FixPaths(new[] { p.WeaponPath })[0] }).ToArray(),
                BodyOwnedByWeaponPairs = bodyByWvp
            };
        }

        var finalPlants = plantSpecs.Select(sp => sp.Id switch
        {
            "plant_junkasaurus" => PatchSpecFromVanilla(sp, "gameplay/kits/plant_junkasaurus", useVanillaWvt: true),
            "plant_lasergoat_green" => PatchSpecFromVanilla(sp, "gameplay/kits/plant_lasergoat_green"),
            _ => PatchSpecFromVanilla(sp)
        }).ToArray();

        var finalZombies = zombieSpecs.Select(sp => sp.Id switch
        {
            "zombie_zombosscat" => PatchSpecFromVanilla(sp, "gameplay/kits/zombie_zombosscat", useVanillaWvt: true),
            "zombie_lasergoat_purple" => PatchSpecFromVanilla(sp, "gameplay/kits/zombie_lasergoat_purple"),
            _ => PatchSpecFromVanilla(sp)
        }).ToArray();

        // 3. Playerify all soldiers first (so Imitater's polymorph buffs can reference mpzombie_disco/baronvonbats/zensensei!)
        PatchGargantuarBaselineSoldier();
        var soldierById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        soldierById["zombie_gargantuar"] = "mods/playable_gargantuar/soldiers/mpzombie_gargantuar";
        foreach (var sp in finalPlants.Concat(finalZombies))
        {
            soldierById[sp.Id] = PlayerifySoldier(sp);
            Log($"  Soldier ready: {sp.Id} -> {soldierById[sp.Id]} (HP={sp.MaxHp})");
        }
        Log($"Updated PlayerEntryComponentData input refs on {s_fixedInputSoldiers} soldiers.");

        // 4. Create Imitater's 4 self-polymorph abilities!
        CreateImitaterPolymorph(
            "gargantuar", soldierById["zombie_gargantuar"], 3400f,
            new[] { "characters/zombie/boss/gargantuar/body/gargantuar_body_imitator_unlockasset", "characters/zombie/boss/gargantuar/prop/gargantuar_prop_pole_unlockasset" },
            new[]
            {
                "gameplay/weapons/_playablebosses/gigagargantuar/gigapowerpole/u_gigapowerpole",
                "gameplay/weapons/ai/zombie/gargantuar/telephonepoleslam/u_gigagargantuarchargeslam",
                "gameplay/weapons/ai/zombie/gigagargantuar/gigalightningstrike/u_ai_gigalightningstrike",
                "gameplay/weapons/ai/zombie/gargantuar/u_gargantuarjump"
            },
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/imitatorspawnweapon_gargantuar_weapon",
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/u_imitatorspawnweapon_gargantuar");

        CreateImitaterPolymorph(
            "disco", soldierById["zombie_disco"], 1600f,
            new[] { "characters/zombie/horde/browncoat/costume/browncoat_costume_discoimitator_unlockasset", "characters/zombie/horde/browncoat/head/browncoat_head_default_unlockasset" },
            new[]
            {
                "gameplay/weapons/ai/zombie/discozombie/aidiscogun/u_aidiscogun",
                "gameplay/weapons/ai/zombie/discozombie/aidiscowhirlwind/u_aidiscowhirlwind",
                "gameplay/weapons/ai/zombie/discozombie/ai_discojump/u_discojump",
                "gameplay/weapons/ai/zombie/discozombie/ai_disco_backupdancers/u_ai_disco_backupdancers"
            },
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/imitatorspawnweapon_disco_weapon",
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/u_imitatorspawnweapon_disco");

        CreateImitaterPolymorph(
            "baron", soldierById["zombie_baronvonbats"], 1500f,
            new[] { "characters/zombie/horde/browncoat/costume/browncoat_costume_vampireimitator_unlockasset" },
            new[]
            {
                "gameplay/weapons/ai/zombie/gravedigger/batbeam/u_ai_batbeam",
                "gameplay/weapons/ai/zombie/gravedigger/hitwarpdodge/u_ai_hitwarpdodge",
                "gameplay/weapons/ai/zombie/gravedigger/batwarp/u_ai_batwarp",
                "gameplay/weapons/ai/zombie/gravemancer/gravemancersummon/u_gravemancersummon"
            },
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/imitatorspawnweapon_baron_weapon",
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/u_imitatorspawnweapon_baron");

        CreateImitaterPolymorph(
            "zensensei", soldierById["zombie_zensensei"], 1800f,
            new[] { "characters/zombie/boss/zensensei/body/zensensei_body_imitator_unlockasset", "characters/zombie/boss/zensensei/faceprop/zensensei_faceprop_default_unlockasset" },
            new[]
            {
                "gameplay/weapons/ai/zombie/zensensei/energyball/u_energyball",
                "gameplay/weapons/ai/zombie/zensensei/dashpunch/u_ai_dashpunch",
                "gameplay/weapons/ai/zombie/zensensei/highjump/u_zensenseihighjump",
                "gameplay/weapons/ai/zombie/zensensei/decoycopy/u_decoycopy"
            },
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/imitatorspawnweapon_zensensei_weapon",
            "gameplay/weapons/ai/plant/imitator/imitatorspawnweapon/u_imitatorspawnweapon_zensensei");

        // 4b. Cross-bundle the 4 polymorph target soldiers, their cloned physics, imitator visuals,
        // and full transitive CSB->WSB closure (EBX + RES + bundled CSB chunks + WSB MVD) into WSB.
        CrossBundlePolymorphClosureToWsb(new[]
        {
            soldierById["zombie_gargantuar"],
            soldierById["zombie_disco"],
            soldierById["zombie_baronvonbats"],
            soldierById["zombie_zensensei"],
            "characters/zombie/boss/gargantuar/body/gargantuar_body_imitator_unlockasset",
            "characters/zombie/boss/gargantuar/prop/gargantuar_prop_pole_unlockasset",
            "characters/zombie/horde/browncoat/costume/browncoat_costume_discoimitator_unlockasset",
            "characters/zombie/horde/browncoat/head/browncoat_head_default_unlockasset",
            "characters/zombie/horde/browncoat/costume/browncoat_costume_vampireimitator_unlockasset",
            "characters/zombie/boss/zensensei/body/zensensei_body_imitator_unlockasset",
            "characters/zombie/boss/zensensei/faceprop/zensensei_faceprop_default_unlockasset"
        });

        // 5. Expand baseline Gargantuar kit & build all 31 new kits!
        ExpandGargantuarBaselineKit();
        string[] pImit = imitPrimaries.ToArray();
        string[] s1Imit = FixPaths(imitS1.ToArray());
        string[] s2Imit = FixPaths(imitS2.ToArray());
        string[] s3Imit = FixPaths(imitS3.ToArray());

        var newPlantKits = new List<string>();
        foreach (var sp in finalPlants)
        {
            string kn = BuildKit(sp, soldierById[sp.Id], pImit, s1Imit, s2Imit, s3Imit);
            newPlantKits.Add(kn);
            Log($"  Kit ready: {kn} ({sp.DisplayName})");
        }
        var newZombieKits = new List<string> { "mods/playable_gargantuar/kits/zombie_gargantuar" };
        foreach (var sp in finalZombies)
        {
            string kn = BuildKit(sp, soldierById[sp.Id], pImit, s1Imit, s2Imit, s3Imit);
            newZombieKits.Add(kn);
            Log($"  Kit ready: {kn} ({sp.DisplayName})");
        }

        // 6. Patch all referenced AI weapons (after both primary & ability sets are complete!)
        // Also ensure Imitater's 4 polymorph combat weapons are in primary/ability sets
        s_allAiPrimaryWeapons.Add("gameplay/weapons/ai/zombie/discozombie/aidiscogun/u_aidiscogun");
        s_allAiPrimaryWeapons.Add("gameplay/weapons/ai/zombie/gravedigger/batbeam/u_ai_batbeam");
        s_allAiPrimaryWeapons.Add("gameplay/weapons/ai/zombie/zensensei/energyball/u_energyball");
        foreach (var w in s_allAiPrimaryWeapons) PatchAiWeapon(w, isPrimary: true, isPlant: w.Contains("/plant/"));
        foreach (var w in s_allAiAbilityWeapons) PatchAiWeapon(w, isPrimary: false, isPlant: w.Contains("/plant/"));
        Log($"Patched {s_alreadyTouchedWeapons.Count} AI weapon blueprints for human playability & buffs.");

        // 7. Save all modified UI metadata docs
        foreach (var dirty in s_dirtyUiMetaDocs)
            s_ws.SaveEbxDocument(dirty, s_uiMetaDocs[dirty], isAdded: false, checkpoint: false);
        Log($"Saved {s_dirtyUiMetaDocs.Count} dirty UIItemDescriptionAsset metadata files.");

        // 8. Update gameplay/teams/plants & gameplay/teams/zombies (ALL selectable contiguous at [0..N-1], unselectable at end!)
        void UpdateTeam(string teamPath, List<string> addedKits)
        {
            var td = s_ws.LoadEbxDocument(teamPath, fromVanillaOnly: true);
            var orig = td.Instances[0].Fields["SoldierCustomization"]!.AsArray();
            var vanSel = new List<JsonNode>();
            var vanUnsel = new List<JsonNode>();
            var seenUnsel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in orig)
            {
                string rn = RefName(node);
                var kd = s_ws.LoadEbxDocument(rn, fromVanillaOnly: true);
                if (kd.Instances[0].Fields["IsSelectable"]?.GetValue<bool>() == true)
                    vanSel.Add(node!.DeepClone());
                else if (seenUnsel.Add(rn))
                    vanUnsel.Add(node!.DeepClone());
            }
            var finalArr = new JsonArray();
            foreach (var n in vanSel) finalArr.Add(n);
            foreach (var k in addedKits) finalArr.Add(ExtPtr(k));
            foreach (var n in vanUnsel) finalArr.Add(n);
            td.Instances[0].Fields["SoldierCustomization"] = finalArr;
            s_ws.SaveEbxDocument(teamPath, td, isAdded: false, checkpoint: false);
            Log($"Updated {teamPath}: selectable={vanSel.Count + addedKits.Count} ([0..{vanSel.Count + addedKits.Count - 1}]), unselectable={vanUnsel.Count} (total={finalArr.Count})");
        }
        UpdateTeam("gameplay/teams/plants", newPlantKits);
        UpdateTeam("gameplay/teams/zombies", newZombieKits);

        // 8b. Patch booth camera switcher (ClassIndex >= 8) & character-select scrolling (NumItemsToDisplay=9 + arrows)
        PatchBoothCameraSwitch();
        PatchSpawnClassListScrolling();

        // 9. Update NetworkRegistryAssets (strictly big-endian sorted, deduplicated!)
        // Also ensure baseline gargantuar's cross-bundled unlocks stay registered
        UpdateNetworkRegistry(CsbNr, s_csbNrAdds);
        UpdateNetworkRegistry(WsbNr, s_wsbNrAdds);

        // 10. Merge localized strings into localization/us_loc
        if (!proj.Strings.TryGetValue(UsLoc, out var strList))
        {
            strList = new List<ProjectStringOverride>();
            proj.Strings[UsLoc] = strList;
        }
        var byId = strList.Where(s => !string.IsNullOrEmpty(s.Id)).ToDictionary(s => s.Id!, StringComparer.Ordinal);
        foreach (var kv in s_stringOverrides)
        {
            uint h = LocalizedStringCodec.HashStringId(kv.Key);
            if (byId.TryGetValue(kv.Key, out var ex))
            {
                ex.Value = kv.Value;
                ex.HashHex = h.ToString("X8");
                ex.Removed = false;
            }
            else
            {
                var ov = new ProjectStringOverride { Id = kv.Key, HashHex = h.ToString("X8"), Value = kv.Value, Removed = false };
                strList.Add(ov);
                byId[kv.Key] = ov;
            }
        }
        // Update Gargantuar Super Jump description string to confirm it launches!
        if (byId.TryGetValue("ID_M_MOD_GARG_DESC_SUPERJUMP", out var sjDesc))
            sjDesc.Value = "Launch high over walls and rooftops with a colossal boss super-leap!";

        s_ws.SaveProject();
        Log($"Saved project {dstProj} with {proj.Ebx.Count} EBX entries, {proj.Res.Count} RES entries, {proj.Chunks.Count} chunk entries, {strList.Count} us_loc overrides.");
        if (!string.IsNullOrEmpty(reportPath))
        {
            string fullReport = Path.GetFullPath(reportPath);
            string? dir = Path.GetDirectoryName(fullReport);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllLines(fullReport, s_log);
        }
        Console.WriteLine("BUILD_PLAYABLE_AI_SUCCESS");
        return 0;
    }
}
