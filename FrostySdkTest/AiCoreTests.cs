using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Ebx;
using Frosty.Ai.Core.Mod;
using Frosty.Ai.Core.Project;
using Frosty.Ai.Core.Rpc;
using Frosty.Ai.Core.Workspace;
using Frosty.ModSupport.Mod;
using Frosty.ModSupport.Mod.Resources;
using Frosty.Sdk;
using Frosty.Sdk.IO;
using Frosty.Sdk.IO.Compression;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Profiles;
using Frosty.Sdk.Utils;
using NUnit.Framework;

namespace FrostySdkTest;

[TestFixture]
public class AiCoreTests
{
    [Test]
    public void LocalizedStringHash_MatchesVerifiedGw2Ids()
    {
        Assert.That(LocalizedStringCodec.HashStringId("ID_M_SPAWN_PEA_TITL"), Is.EqualTo(0x0E1CC6D1u));
        Assert.That(LocalizedStringCodec.HashStringId("ID_M_SPAWN_PEA_DESC"), Is.EqualTo(0x0E13EF93u));
        Assert.That(LocalizedStringCodec.HashStringId("ID_H_1ST_SPAWN_PEASHOOTER"), Is.EqualTo(0x3285F60Bu));
        Assert.That(LocalizedStringCodec.HashStringId("ID_M_CUST_CATEGORY_HEADPROPS"), Is.EqualTo(0xB281B918u));
        Assert.That(LocalizedStringCodec.HashStringId("id_m_spawn_pea_titl"), Is.Not.EqualTo(0x0E1CC6D1u));
    }

    [Test]
    public void LocalizedStringCodec_RoundTripsTable()
    {
        LocalizedStringTable table = new();
        uint h1 = LocalizedStringCodec.HashStringId("ID_M_SPAWN_PEA_TITL");
        uint h2 = LocalizedStringCodec.HashStringId("ID_M_MOD_TEST_CAFE");
        table.Entries[h1] = new LocalizedStringEntry { Hash = h1, Text = "Peashooter", RawBytes = LocalizedStringCodec.EncodeString("Peashooter", false) };
        table.Entries[h2] = new LocalizedStringEntry { Hash = h2, Text = "Café Pea", RawBytes = LocalizedStringCodec.EncodeString("Café Pea", false) };

        byte[] raw = LocalizedStringCodec.Serialize(table);
        LocalizedStringTable parsed = LocalizedStringCodec.Parse(raw, false);

        Assert.That(parsed.Entries.Count, Is.EqualTo(2));
        Assert.That(parsed.Entries[h1].Text, Is.EqualTo("Peashooter"));
        Assert.That(parsed.Entries[h2].Text, Is.EqualTo("Café Pea"));
    }

    [Test]
    public void TextureCodec_Header132ByteRoundTrip()
    {
        FrostbiteTextureHeader h = new()
        {
            TextureType = 0,
            PixelFormat = 60, // BC3_UNORM
            Flags = 0x0001,
            Width = 256,
            Height = 128,
            Depth = 1,
            SliceCount = 1,
            MipCount = 3,
            FirstMip = 0,
            ChunkId = Guid.NewGuid(),
            ChunkSize = 43690,
            AssetNameHash = unchecked((uint)Frosty.Sdk.Utils.Utils.HashString("ui/assets/test_icon", true)),
            TextureGroup = "TextureGroup/UI"
        };
        h.MipSizes[0] = 32768;
        h.MipSizes[1] = 8192;
        h.MipSizes[2] = 2048;

        byte[] bytes = TextureCodec.SerializeHeader(h);
        Assert.That(bytes.Length, Is.EqualTo(132));

        FrostbiteTextureHeader back = TextureCodec.ParseHeader(bytes);
        Assert.That(back.Width, Is.EqualTo(256));
        Assert.That(back.Height, Is.EqualTo(128));
        Assert.That(back.PixelFormat, Is.EqualTo(60u));
        Assert.That(back.MipCount, Is.EqualTo(3));
        Assert.That(back.ChunkId, Is.EqualTo(h.ChunkId));
        Assert.That(back.ChunkSize, Is.EqualTo(43690u));
        Assert.That(back.AssetNameHash, Is.EqualTo(h.AssetNameHash));
        Assert.That(back.MipSizes[0], Is.EqualTo(32768u));
        Assert.That(back.TextureGroup, Is.EqualTo("TextureGroup/UI"));
    }

    [Test]
    public void AiProject_CreateLoadAndUndoRedo()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"frosty_ai_test_{Guid.NewGuid():N}");
        try
        {
            ModWorkspace ws = new();
            AiToolDispatcher disp = new(ws);

            JsonObject created = disp.CallTool("project_new", new JsonObject { ["dir"] = tmp, ["title"] = "UnitTestMod", ["author"] = "Tester" });
            Assert.That(created["ok"]?.GetValue<bool>(), Is.True);

            JsonObject updated = disp.CallTool("project_set_details", new JsonObject { ["version"] = "1.2.3", ["notes"] = "test" });
            Assert.That(updated["ok"]?.GetValue<bool>(), Is.True);
            Assert.That(updated.ToJsonString(AiToolDispatcher.PrettyJson), Does.Contain("1.2.3"));
            Assert.That(new McpStdioServer(disp).HandleMessage("""{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"project_status","arguments":{}}}""")?.ToJsonString(AiToolDispatcher.CompactJson), Does.Contain("UnitTestMod"));

            JsonObject setStr = disp.CallTool("strings_set", new JsonObject { ["id"] = "ID_M_MOD_UNIT", ["value"] = "Hello" });
            Assert.That(setStr["ok"]?.GetValue<bool>(), Is.True);
            Assert.That(ws.Project!.Strings["localization/us_loc"].Count, Is.EqualTo(1));

            AiProject reloaded = AiProject.Load(tmp);
            Assert.That(reloaded.Details.Title, Is.EqualTo("UnitTestMod"));
            Assert.That(reloaded.Strings["localization/us_loc"][0].Value, Is.EqualTo("Hello"));

            JsonObject undo = disp.CallTool("project_undo");
            Assert.That(undo["data"]?["undone"]?.GetValue<bool>(), Is.True);
            Assert.That(ws.Project!.Strings.ContainsKey("localization/us_loc"), Is.False);

            JsonObject redo = disp.CallTool("project_redo");
            Assert.That(redo["data"]?["redone"]?.GetValue<bool>(), Is.True);
            Assert.That(ws.Project!.Strings["localization/us_loc"][0].Value, Is.EqualTo("Hello"));
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Test]
    public void McpStdioServer_HandlesInitializeToolsResourcesAndCalls()
    {
        ModWorkspace ws = new();
        AiToolDispatcher disp = new(ws);
        McpStdioServer mcp = new(disp);

        JsonObject? init = mcp.HandleMessage("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        Assert.That(init?["result"]?["serverInfo"]?["name"]?.GetValue<string>(), Is.EqualTo("frosty-ai-editor"));

        JsonObject? tools = mcp.HandleMessage("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        Assert.That(tools?["result"]?["tools"]?.AsArray().Count, Is.GreaterThanOrEqualTo(70));

        JsonObject? resList = mcp.HandleMessage("""{"jsonrpc":"2.0","id":3,"method":"resources/list","params":{}}""");
        Assert.That(resList?["result"]?["resources"]?.AsArray().Count, Is.EqualTo(3));

        JsonObject? rules = mcp.HandleMessage("""{"jsonrpc":"2.0","id":4,"method":"resources/read","params":{"uri":"frosty://rules/gw2"}}""");
        string rulesText = rules?["result"]?["contents"]?[0]?["text"]?.GetValue<string>() ?? string.Empty;
        Assert.That(rulesText, Does.Contain("The Golden Rule"));

        JsonObject? hashCall = mcp.HandleMessage("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"hash_string","arguments":{"text":"ID_M_SPAWN_PEA_TITL"}}}""");
        Assert.That(hashCall?["result"]?["isError"]?.GetValue<bool>(), Is.False);
        Assert.That(hashCall?["result"]?["content"]?[0]?["text"]?.GetValue<string>(), Does.Contain("0E1CC6D1"));

        JsonObject? g1 = disp.CallTool("guid_new", new JsonObject { ["seed"] = "frosty-seed" });
        JsonObject? g2 = disp.CallTool("guid_new", new JsonObject { ["seed"] = "frosty-seed" });
        Assert.That(g1["data"]?["guid"]?.GetValue<string>(), Is.EqualTo(g2["data"]?["guid"]?.GetValue<string>()));
    }

    [Test]
    public async Task LocalAiBridgeServer_EnforcesTokenAndServesCalls()
    {
        ModWorkspace ws = new();
        AiToolDispatcher disp = new(ws);
        using LocalAiBridgeServer bridge = new(disp);
        int port = 17943;
        bridge.Start(port);

        using HttpClient http = new();
        HttpResponseMessage health = await http.GetAsync($"http://127.0.0.1:{port}/health");
        Assert.That(health.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        HttpResponseMessage unauth = await http.GetAsync($"http://127.0.0.1:{port}/tools");
        Assert.That(unauth.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using HttpRequestMessage badReq = new(HttpMethod.Get, $"http://127.0.0.1:{port}/tools");
        badReq.Headers.Add("X-Frosty-Token", "wrong-token");
        HttpResponseMessage badResp = await http.SendAsync(badReq);
        Assert.That(badResp.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using HttpRequestMessage callReq = new(HttpMethod.Post, $"http://127.0.0.1:{port}/call");
        callReq.Headers.Add("X-Frosty-Token", bridge.Token);
        callReq.Content = new StringContent("""{"tool":"hash_string","args":{"text":"ID_M_SPAWN_PEA_TITL"}}""", Encoding.UTF8, "application/json");
        HttpResponseMessage callResp = await http.SendAsync(callReq);
        Assert.That(callResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        string body = await callResp.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("0E1CC6D1"));
    }

    [Test]
    public void CasCompressData_FallsBackToNoneForIncompressibleBlocks()
    {
        FieldInfo? field = typeof(ProfilesLibrary).GetField("s_effectiveProfile", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null);
        object? previous = field!.GetValue(null);
        try
        {
            field.SetValue(null, new Profile { MaxBufferSize = 0x10000 });

            byte[] input = new byte[0x10000 + 0x10000 + 31920];
            Random rng = new(42);
            rng.NextBytes(input.AsSpan(0, 0x10000));                 // incompressible full 64 KB block
            Array.Fill<byte>(input, 0x5A, 0x10000, 0x10000);         // highly compressible 64 KB block
            rng.NextBytes(input.AsSpan(0x20000, 31920));             // incompressible partial block

            using Block<byte> raw = new(input);
            using Block<byte> compressed = Cas.CompressData(raw, CompressionType.LZ4, CompressionFlags.None);

            int[] expectedSizes = [0x10000, 0x10000, 31920];
            CompressionType[] expectedTypes = [CompressionType.None, CompressionType.LZ4, CompressionType.None];
            using (BlockStream stream = new(compressed, true))
            {
                for (int i = 0; i < 3; i++)
                {
                    ulong packed = stream.ReadUInt64(Endian.Big);
                    int dsz = (int)((packed >> 32) & 0x00FFFFFF);
                    CompressionType ct = (CompressionType)((packed >> 24) & 0xFF);
                    Assert.That((packed >> 20) & 0xF, Is.EqualTo(7UL));
                    int rawBsz = (int)(packed & 0x000FFFFF);
                    Assert.That(dsz, Is.EqualTo(expectedSizes[i]));
                    Assert.That(ct, Is.EqualTo(expectedTypes[i]));
                    if (ct == CompressionType.None)
                    {
                        Assert.That(rawBsz, Is.EqualTo(dsz));
                    }
                    else
                    {
                        Assert.That(rawBsz, Is.LessThan(dsz));
                    }
                    stream.Position += rawBsz;
                }
                Assert.That(stream.Position, Is.EqualTo(compressed.Size));
            }

            using BlockStream readBack = new(compressed, true);
            using Block<byte> decompressed = Cas.DecompressData(readBack, input.Length);
            Assert.That(decompressed.ToSpan(0, decompressed.Size).SequenceEqual(input), Is.True);
        }
        finally
        {
            field.SetValue(null, previous);
        }
    }

    [Test]
    public void CasValidateCompressedBlocks_RejectsOversizedAndMalformedBlocks()
    {
        // Valid 1-block None header matching vanilla GW2 en.sb (00 01 00 00 00 71 00 00)
        byte[] validNone = new byte[8 + 0x10000];
        BinaryPrimitives.WriteUInt64BigEndian(validNone, 0x0001000000710000UL);
        CasValidationResult ok = Cas.ValidateCompressedBlocks(validNone, 0x10000, 0x10000);
        Assert.That(ok.IsValid, Is.True);
        Assert.That(ok.UncompressedCount, Is.EqualTo(1));
        Assert.That(ok.CompressedCount, Is.EqualTo(0));

        // Oversized LZ4 64 KB block (like old us_loc blk[0]: dsz=65536, bsz=65556)
        byte[] badUsLoc = new byte[8 + 65556];
        ulong packedUsLoc = (0x10000UL << 32) | (0x09UL << 24) | (0x7UL << 20) | 65556UL;
        BinaryPrimitives.WriteUInt64BigEndian(badUsLoc, packedUsLoc);
        CasValidationResult failUsLoc = Cas.ValidateCompressedBlocks(badUsLoc, 0x10000, 0x10000);
        Assert.That(failUsLoc.IsValid, Is.False);
        Assert.That(failUsLoc.FirstError, Does.Contain("did not shrink"));

        // Oversized partial LZ4 block (like old NetworkRegistry blk[9]: dsz=31920, bsz=32045)
        byte[] badNr = new byte[8 + 32045];
        ulong packedNr = (31920UL << 32) | (0x09UL << 24) | (0x7UL << 20) | 32045UL;
        BinaryPrimitives.WriteUInt64BigEndian(badNr, packedNr);
        Assert.That(Cas.ValidateCompressedBlocks(badNr, 31920, 0x10000).IsValid, Is.False);

        // Wrong magic nibble
        byte[] badMagic = new byte[8 + 16];
        BinaryPrimitives.WriteUInt64BigEndian(badMagic, (16UL << 32) | (0x6UL << 20) | 16UL);
        Assert.That(Cas.ValidateCompressedBlocks(badMagic, 16, 0x10000).IsValid, Is.False);

        // Mismatched expected original size
        Assert.That(Cas.ValidateCompressedBlocks(validNone, 0x0FFFC, 0x10000).IsValid, Is.False);
    }

    [Test]
    public void LocalizedStringCodec_SerializeIs4ByteAlignedAndUnsignedSorted()
    {
        LocalizedStringTable table = new();
        // Mix hashes below and above 0x80000000 (signed-negative vs unsigned-greater)
        uint[] hashes = [0xF30C8D53u, 0x0E1CC6D1u, 0x80000001u, 0x7FFFFFFFu];
        foreach (uint h in hashes)
        {
            table.Entries[h] = new LocalizedStringEntry { Hash = h, Text = "x", RawBytes = LocalizedStringCodec.EncodeString($"s{h:X}", false) };
        }

        byte[] raw = LocalizedStringCodec.Serialize(table);
        Assert.That(raw.Length % 4, Is.EqualTo(0));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4)), Is.EqualTo((uint)(raw.Length - 8)));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8, 4)), Is.EqualTo(4u));

        uint[] expectedOrder = [0x0E1CC6D1u, 0x7FFFFFFFu, 0x80000001u, 0xF30C8D53u];
        for (int i = 0; i < expectedOrder.Length; i++)
        {
            uint actualHash = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(36 + i * 8, 4));
            Assert.That(actualHash, Is.EqualTo(expectedOrder[i]));
        }
    }

    [Test]
    public void NetworkRegistry_EnsureSortedUsesBigEndianInstanceGuidOrder()
    {
        // Note: Guid.CompareToBigEndian compares raw big-endian byte layout; verify sort is idempotent and monotonic.
        Guid g1 = Guid.Parse("ee8a0300-cbaa-58ca-3438-d1f16d3981cd");
        Guid g2 = Guid.Parse("11682cfc-9439-7241-b42c-725b24aa4cd6");
        Guid g3 = Guid.Parse("d2935f98-2ff1-1ce6-aab5-c5ea668a480a");
        Guid pg = Guid.NewGuid();

        DynamicEbxDocument doc = new()
        {
            PartitionGuid = Guid.NewGuid(),
            PrimaryInstanceGuid = Guid.NewGuid()
        };
        doc.Instances.Add(new DynamicEbxInstance
        {
            Id = doc.PrimaryInstanceGuid.ToString("D"),
            ExportedGuid = doc.PrimaryInstanceGuid,
            IsExported = true,
            TypeName = "NetworkRegistryAsset",
            Fields = new JsonObject
            {
                ["Objects"] = new JsonArray
                {
                    DynamicEbxDocument.MakeExternalPointer(pg, g1),
                    DynamicEbxDocument.MakeExternalPointer(pg, g2),
                    DynamicEbxDocument.MakeExternalPointer(pg, g3)
                }
            }
        });

        Assert.That(EbxEditorService.EnsureNetworkRegistrySorted(doc), Is.True);
        Assert.That(EbxEditorService.EnsureNetworkRegistrySorted(doc), Is.False);

        JsonArray arr = doc.Instances[0].Fields["Objects"]!.AsArray();
        Guid prev = Guid.Empty;
        for (int i = 0; i < arr.Count; i++)
        {
            Guid cur = Guid.Parse(arr[i]!["instanceGuid"]!.GetValue<string>());
            if (i > 0)
            {
                Assert.That(prev.CompareToBigEndian(cur), Is.LessThanOrEqualTo(0));
            }
            prev = cur;
        }
    }

    [Test]
    public void FrostyModSaveV5_WritesUnsuffixedProfileNameAndInspectVerifiesCas()
    {
        FieldInfo? field = typeof(ProfilesLibrary).GetField("s_effectiveProfile", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null);
        object? previous = field!.GetValue(null);
        string tmp = Path.Combine(Path.GetTempPath(), $"frosty_v5_test_{Guid.NewGuid():N}.fbmod");
        try
        {
            field.SetValue(null, new Profile { Name = "GW2.Main_Win64_Retail", MaxBufferSize = 0x10000 });
            byte[] payload = new byte[128];
            using Block<byte> raw = new(payload);
            using Block<byte> comp = Cas.CompressData(raw, CompressionType.None, CompressionFlags.None);
            Sha1 sha = Frosty.Sdk.Utils.Utils.GenerateSha1(comp.ToSpan(0, comp.Size));
            BaseModResource[] resources = [new EbxModResource(0, "mods/test/sample", sha, payload.Length, 0, 0, string.Empty, Array.Empty<int>(), Array.Empty<int>())];
            FrostyMod.SaveV5(tmp, resources, [comp], new FrostyModDetails("TestMod", "Tester", "Gameplay", "1.0.0", "desc", string.Empty), 407422);

            byte[] bytes = File.ReadAllBytes(tmp);
            // Header layout: magic(8) + version(4) + dataOffset(8) + dataCount(4) = 24, then 7-bit length (21) + ASCII without trailing NUL
            Assert.That(bytes[24], Is.EqualTo((byte)21));
            Assert.That(Encoding.UTF8.GetString(bytes, 25, 21), Is.EqualTo("GW2.Main_Win64_Retail"));
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(46, 4)), Is.EqualTo(407422u));

            ModWorkspace ws = new();
            JsonObject info = new ModBuilderService(ws).InspectMod(tmp);
            Assert.That(info["profile"]?.GetValue<string>(), Is.EqualTo("GW2.Main_Win64_Retail"));
            Assert.That(info["verification"]?["valid"]?.GetValue<bool>(), Is.True);
            Assert.That(info["verification"]?["badCasBlocks"]?.GetValue<int>(), Is.EqualTo(0));
            Assert.That(info["verification"]?["sha1Mismatches"]?.GetValue<int>(), Is.EqualTo(0));

            // Flip the stored CAS block's compression type to LZ4 with compressedSize == decompressedSize (128 >= 128)
            long dataOffset = info["dataOffset"]!.GetValue<long>();
            long payloadStart = dataOffset + 16; // 1 data entry, 16-byte v5 stride
            bytes[payloadStart + 4] = 0x09; // LZ4
            File.WriteAllBytes(tmp, bytes);
            JsonObject badInfo = new ModBuilderService(ws).InspectMod(tmp);
            Assert.That(badInfo["verification"]?["valid"]?.GetValue<bool>(), Is.False);
            Assert.That(badInfo["verification"]?["badCasBlocks"]?.GetValue<int>(), Is.GreaterThan(0));
            Assert.That(badInfo["verification"]?["sha1Mismatches"]?.GetValue<int>(), Is.EqualTo(1));
        }
        finally
        {
            field.SetValue(null, previous);
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
