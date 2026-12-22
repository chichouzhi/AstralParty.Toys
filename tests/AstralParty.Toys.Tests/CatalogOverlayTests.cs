using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AstralParty.Toys.AssetEngine.Layout;
using AstralParty.Toys.Services.Skins.CatalogOverlay;

namespace AstralParty.Toys.Tests;

/// <summary>
/// 「全量覆盖（catalog）」计划层与字节补丁的合成测试：不依赖真实游戏资源。
/// </summary>
public sealed class CatalogOverlayTests
{
    // ---------------- Skin 表 ----------------
    [Fact]
    public void SkinTableRoundTripIsByteExactAndReplaceKeepsItemId()
    {
        byte[] raw = BuildSkinTable();
        var table = OverlaySkinTable.Parse(raw);
        Assert.Equal(raw, table.ToBytes());

        var report = table.ReplaceSkin(101, 0, 2, [3]);
        Assert.NotEmpty(report.Changed);
        var reparsed = OverlaySkinTable.Parse(table.ToBytes());
        var (heroRow, _) = reparsed.FindHero(101);
        var skins = reparsed.Skins(heroRow);
        var names = skins[0].AssetNames();
        Assert.Equal("Hero101_01", names[13]);
        Assert.Equal("UT_Hero_Card_101_01", names[7]);
        Assert.Equal(100101001, Numeric(skins[0], 3));
        // 除字段 3（ItemID）外整条记录来自来源皮肤
        Assert.Equal(100101003, Numeric(skins[0], 12));
        Assert.Equal("UT_Hero_Card_101_Max", skins[1].AssetNames()[7]);
        Assert.Equal("Hero101_Max", skins[1].AssetNames()[13]);
    }

    [Fact]
    public void SkinTableReplaceRejectsOutOfRangeAndSameSkin()
    {
        var table = OverlaySkinTable.Parse(BuildSkinTable());
        Assert.Throws<InvalidOperationException>(() => table.ReplaceSkin(101, 0, 9, [3]));
        Assert.Throws<InvalidOperationException>(() => table.ReplaceSkin(999, 0, 1, [3]));
    }

    // ---------------- catalog ----------------
    [Fact]
    public void CatalogRedirectBundleRewritesInternalIdAndOptions()
    {
        string dir = NewTempDir();
        try
        {
            string catalogPath = Path.Combine(dir, "catalog_3.3.0.json");
            byte[] raw = BuildOverlayCatalog([("GameData_CN", "GameData_CN")]);
            File.WriteAllBytes(catalogPath, raw);
            var catalog = OverlayCatalog.Parse(catalogPath, raw);
            Assert.Equal(0, catalog.AssetEntry("GameData_CN", "GameData_CN"));
            int bundleEntry = catalog.BundleEntryOf(0);
            Assert.Equal(1, bundleEntry);
            string bundlePath = Path.Combine(dir, "patched.bundle");
            File.WriteAllBytes(bundlePath, [1, 2, 3, 4]);

            var redirect = catalog.RedirectBundle(bundleEntry, bundlePath);
            Assert.True(redirect.Changed);
            Assert.Equal("GameData_CN.bundle", redirect.Before);
            byte[] dumped = catalog.Dump();
            var verify = OverlayCatalog.Parse(catalogPath, dumped);
            verify.VerifyBundle(bundleEntry, bundlePath);
            var options = verify.Options(bundleEntry).Value;
            Assert.Equal("", options["m_Hash"]!.GetValue<string>());
            Assert.Equal(0, options["m_Crc"]!.GetValue<int>());
            Assert.Equal("patched.bundle", options["m_BundleName"]!.GetValue<string>());
            Assert.Equal(4, options["m_BundleSize"]!.GetValue<long>());
            Assert.Equal(new[] { 0 }, verify.EntriesOf("GameData_CN"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CatalogRedirectAssetCopiesLocationAndDependency()
    {
        string dir = NewTempDir();
        try
        {
            string catalogPath = Path.Combine(dir, "catalog_3.3.0.json");
            byte[] raw = BuildOverlayCatalog([("UT_Hero_Card_101", "UT_Hero_Card_101"),
                ("UT_Hero_Card_101_01", "UT_Hero_Card_101_01")]);
            var catalog = OverlayCatalog.Parse(catalogPath, raw);
            int target = catalog.AssetEntry("UT_Hero_Card_101");
            int source = catalog.AssetEntry("UT_Hero_Card_101_01");
            catalog.RedirectAsset(target, source);
            byte[] dumped = catalog.Dump();
            var verify = OverlayCatalog.Parse(catalogPath, dumped);
            verify.VerifyAsset(target, "UT_Hero_Card_101_01");
            Assert.Equal(verify.Entries[source][2], verify.Entries[target][2]);
            Assert.Equal(new[] { target }, verify.EntriesOf("UT_Hero_Card_101"));
            Assert.Equal(verify.Entries.Count, catalog.Entries.Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------- 计划 ----------------
    [Fact]
    public void PlanPairsBaseAddressesAndSummary()
    {
        var context = new PlanContext();
        try
        {
            var plan = context.Service.BuildPlan(context.Sources,
                [new CatalogOverlayRow(101, 0, 2, [7, 14, 17, 23], true)]);
            Assert.Empty(plan.Errors);
            Assert.Empty(plan.Warnings);
            Assert.Equal(new CatalogOverlaySummary(1, 1, 4, 1), plan.Summary);
            var card = plan.Textures.Single(item => item.Field == 7);
            Assert.Equal("UT_Hero_Card_101", card.Address);
            Assert.Equal("UT_Hero_Card_101_01", card.Source);
            var walk = Assert.Single(plan.Assets);
            Assert.Equal("Hero101_Walk_PC", walk.Address);
            Assert.Equal("Hero101_01_Walk_PC", walk.Source);
            Assert.NotEmpty(plan.Token);
        }
        finally { context.Dispose(); }
    }

    [Fact]
    public void PlanNonBaseTargetStillUsesBaseAddressAndWarns()
    {
        var context = new PlanContext();
        try
        {
            var plan = context.Service.BuildPlan(context.Sources,
                [new CatalogOverlayRow(101, 2, 1, [7, 14, 17, 23], true)]);
            Assert.Empty(plan.Errors);
            Assert.Contains(plan.Warnings, item => item.Code == "target_not_base");
            var card = plan.Textures.Single(item => item.Field == 7);
            Assert.Equal("UT_Hero_Card_101", card.Address);
            Assert.Equal("UT_Hero_Card_101_Max", card.Source);
        }
        finally { context.Dispose(); }
    }

    [Fact]
    public void PlanSourceBaseSkipsExtras()
    {
        var context = new PlanContext();
        try
        {
            var plan = context.Service.BuildPlan(context.Sources,
                [new CatalogOverlayRow(101, 2, 0, [7, 14, 17, 23], true)]);
            Assert.Empty(plan.Errors);
            Assert.Contains(plan.Warnings, item => item.Code == "source_base");
            Assert.Equal(0, plan.Summary.Textures);
            Assert.Equal(0, plan.Summary.Assets);
        }
        finally { context.Dispose(); }
    }

    [Fact]
    public void PlanRejectsDuplicateTargetAndExtraClaims()
    {
        var context = new PlanContext();
        try
        {
            var duplicate = context.Service.BuildPlan(context.Sources,
            [
                new CatalogOverlayRow(101, 0, 2, [7, 14, 17, 23], true),
                new CatalogOverlayRow(101, 0, 1, [], false)
            ]);
            Assert.Contains(duplicate.Errors, item => item.Code == "duplicate_target");

            var claimed = context.Service.BuildPlan(context.Sources,
            [
                new CatalogOverlayRow(101, 0, 2, [7, 14, 17, 23], true),
                new CatalogOverlayRow(101, 1, 2, [7, 14, 17, 23], true)
            ]);
            Assert.Contains(claimed.Errors, item => item.Code == "extras_claimed");
        }
        finally { context.Dispose(); }
    }

    [Fact]
    public void PlanSkipsMissingAddressesWithWarnings()
    {
        var context = new PlanContext();
        try
        {
            var catalog = OverlayCatalog.Parse(context.CatalogPath,
                BuildOverlayCatalog(context.Addresses.Where(address => address != "UT_Hero_Card2_100101001")
                    .Select(address => (address, address)).ToArray()));
            var sources = context.Sources with { Catalog = catalog };
            var plan = context.Service.BuildPlan(sources,
                [new CatalogOverlayRow(101, 0, 2, [7, 14, 17, 23], true)]);
            Assert.Empty(plan.Errors);
            Assert.Contains(plan.Warnings, item => item.Code == "base_missing");
            Assert.Equal(3, plan.Summary.Textures);
        }
        finally { context.Dispose(); }
    }

    [Fact]
    public void PlanSourceBaseDoesNotClaimExtrasForNextRow()
    {
        var context = new PlanContext();
        try
        {
            var plan = context.Service.BuildPlan(context.Sources,
            [
                new CatalogOverlayRow(101, 1, 0, [7, 14], false),
                new CatalogOverlayRow(101, 0, 2, [7, 14], false)
            ]);
            Assert.Empty(plan.Errors);
            Assert.Contains(plan.Warnings, item => item.Code == "source_base");
            Assert.Equal(2, plan.Summary.Textures);
        }
        finally { context.Dispose(); }
    }

    [Fact]
    public void PlanRecordsSkinIdentityAndReplayValidationRejectsChangedSkins()
    {
        var context = new PlanContext();
        try
        {
            var plan = context.Service.BuildPlan(context.Sources,
                [new CatalogOverlayRow(101, 0, 2, [7, 14, 17, 23], true)]);
            var op = Assert.Single(plan.Operations);
            Assert.Equal(100101001, op.TargetSkinId);
            Assert.Equal(100101003, op.SourceSkinId);

            CatalogOverlayService.ValidateReplayOps(context.Sources, [op]);

            // 同一下标指向的皮肤换了（如热更后重排）→ 拒绝重放
            var moved = new CatalogOverlayOperation
            {
                HeroId = 101, Target = 1, Source = 2,
                TargetSkinId = op.TargetSkinId, SourceSkinId = op.SourceSkinId
            };
            Assert.Throws<InvalidOperationException>(() =>
                CatalogOverlayService.ValidateReplayOps(context.Sources, [moved]));

            var unknownHero = new CatalogOverlayOperation
            {
                HeroId = 999, Target = 0, Source = 1, TargetSkinId = 100101001, SourceSkinId = 100101002
            };
            Assert.Throws<InvalidOperationException>(() =>
                CatalogOverlayService.ValidateReplayOps(context.Sources, [unknownHero]));

            // 旧清单没有皮肤身份字段时保持兼容
            var legacy = new CatalogOverlayOperation { HeroId = 101, Target = 0, Source = 2 };
            CatalogOverlayService.ValidateReplayOps(context.Sources, [legacy]);
        }
        finally { context.Dispose(); }
    }

    [Fact]
    public void PlanTokenStableAndSensitive()
    {
        var context = new PlanContext();
        try
        {
            var first = context.Service.BuildPlan(context.Sources,
                [new CatalogOverlayRow(101, 0, 2, [7, 14, 17, 23], true)]);
            var again = context.Service.BuildPlan(context.Sources,
                [new CatalogOverlayRow(101, 0, 2, [7, 14, 17, 23], true)]);
            Assert.Equal(first.Token, again.Token);
            var withoutWalk = context.Service.BuildPlan(context.Sources,
                [new CatalogOverlayRow(101, 0, 2, [7, 14, 17, 23], false)]);
            Assert.NotEqual(first.Token, withoutWalk.Token);
        }
        finally { context.Dispose(); }
    }

    // ---------------- 构造工具 ----------------
    private sealed class PlanContext : IDisposable
    {
        public string Directory { get; }
        public string CatalogPath { get; }
        public List<string> Addresses { get; } = [];
        public OverlaySkinTable Table { get; }
        public CatalogOverlayService Service { get; } = new();
        public CatalogOverlaySources Sources { get; }

        public PlanContext()
        {
            Directory = NewTempDir();
            CatalogPath = Path.Combine(Directory, "catalog_3.3.0.json");
            byte[] tableBytes = BuildSkinTable();
            Table = OverlaySkinTable.Parse(tableBytes);
            var (heroRow, _) = Table.FindHero(101);
            foreach (var entry in Table.Skins(heroRow))
            {
                var names = entry.AssetNames();
                foreach (int field in CatalogOverlayService.TextureFields)
                    Addresses.Add(names[field]);
                string controller = names[13];
                Addresses.Add(controller + "_Walk_PC");
            }
            Addresses = Addresses.Distinct().ToList();
            var assets = Addresses.Select(address => (address, address)).ToArray();
            File.WriteAllBytes(CatalogPath, BuildOverlayCatalog(assets));
            string bundlePath = Path.Combine(Directory, "GameData_CN.bundle");
            File.WriteAllBytes(bundlePath, new byte[128]);
            var layout = new AstralGameLayout(Directory, Directory, "co", "prod", "3.3.0",
                CatalogPath, "", "", []);
            var catalog = OverlayCatalog.Parse(CatalogPath, File.ReadAllBytes(CatalogPath));
            Sources = new CatalogOverlaySources(layout, catalog, CatalogPath, bundlePath, tableBytes, Table,
                "not_installed");
        }

        public void Dispose()
        {
            try { System.IO.Directory.Delete(Directory, true); } catch (IOException) { }
        }
    }

    private static byte[] BuildSkinTable()
    {
        byte[] e0 = SkinEntry(0, 100101001, "Hero101", "UT_Hero_Card_101", "UT_Hero_RolePhoto_101");
        byte[] e1 = SkinEntry(1, 100101002, "Hero101_Max", "UT_Hero_Card_101_Max", "UT_Hero_RolePhoto_101_Max");
        byte[] e2 = SkinEntry(2, 100101003, "Hero101_01", "UT_Hero_Card_101_01", "UT_Hero_RolePhoto_101_01");
        return Concat(HeroRow(101, e0, e1, e2), HeroGroup(101, e0, e1, e2));
    }

    private static int Numeric(OverlaySkinEntry entry, int field)
    {
        foreach (var item in entry.Message.Fields)
            if (item.Number == field && item.Wire != 2) return checked((int)item.Value);
        throw new InvalidOperationException($"no field {field}");
    }

    private static byte[] SkinEntry(int index, int skinId, string controller, string card, string rolePhoto)
    {
        byte[] body = Concat(
            FieldFixed32(1, index), FieldFixed32(3, skinId), FieldFixed32(12, skinId),
            FieldText(13, controller), FieldText(14, $"UT_Hero_ProfilePhoto_{skinId}"),
            FieldText(17, $"UT_Hero_Card2_{skinId}"), FieldText(7, card), FieldText(23, rolePhoto));
        return FieldBytes(2, body);
    }

    private static byte[] HeroRow(int heroId, params byte[][] skins) =>
        FieldBytes(1, Concat(FieldFixed32(1, heroId), Concat(skins)));

    private static byte[] HeroGroup(int heroId, params byte[][] skins)
    {
        byte[] inner = Concat(FieldFixed32(1, heroId), Concat(skins));
        return FieldBytes(2, Concat(FieldFixed32(1, heroId), FieldBytes(2, inner)));
    }

    private static byte[] BuildOverlayCatalog((string Address, string Inner)[] assets)
    {
        int count = assets.Length;
        var keys = new List<string>();
        void AddKey(string text)
        {
            if (!keys.Contains(text)) keys.Add(text);
        }
        foreach (var (address, inner) in assets)
        {
            AddKey(inner);
            AddKey(address);
            AddKey(address + ".bundle");
        }
        var keyOffsets = new List<int>();
        int cursor = 4;
        foreach (var key in keys)
        {
            keyOffsets.Add(cursor);
            cursor += 5 + Encoding.UTF8.GetByteCount(key);
        }
        int KeyIndex(string text) => keys.IndexOf(text);
        var internalIds = new List<string>();
        var entries = new List<int[]>();
        var extra = new List<byte>();
        var bucketEntries = new Dictionary<int, List<int>>();
        void AddBucket(string key, int entryIndex)
        {
            int offset = keyOffsets[KeyIndex(key)];
            if (!bucketEntries.TryGetValue(offset, out var list)) bucketEntries[offset] = list = [];
            list.Add(entryIndex);
        }
        // 每个地址两条 internalId：inner 与 <address>.bundle；资产条目 0..n-1，包条目 n..2n-1
        for (int i = 0; i < count; i++)
        {
            var (address, inner) = assets[i];
            int innerIdIndex = internalIds.Count;
            internalIds.Add(inner);
            internalIds.Add(address + ".bundle");
            entries.Add([innerIdIndex, OverlayCatalog.AssetProvider, KeyIndex(address + ".bundle"), 0, -1,
                KeyIndex(address), 16]);
            AddBucket(address, i);
        }
        for (int i = 0; i < count; i++)
        {
            var (address, _) = assets[i];
            int extraOffset = extra.Count;
            extra.AddRange(BuildOptions(address + ".bundle", 64));
            entries.Add([i * 2 + 1, OverlayCatalog.BundleProvider, -1, 0, extraOffset,
                KeyIndex(address + ".bundle"), 0]);
            AddBucket(address + ".bundle", count + i);
        }
        var buckets = bucketEntries.OrderBy(item => item.Key)
            .Select(item => (Offset: item.Key, Entries: item.Value)).ToList();

        byte[] keyBlob = BuildKeyBlob(keys);
        byte[] bucketBlob = BuildBucketBlob(buckets);
        byte[] entryBlob = new byte[4 + entries.Count * 28];
        BinaryPrimitives.WriteInt32LittleEndian(entryBlob, entries.Count);
        for (int i = 0; i < entries.Count; i++)
            for (int j = 0; j < 7; j++)
                BinaryPrimitives.WriteInt32LittleEndian(entryBlob.AsSpan(4 + i * 28 + j * 4), entries[i][j]);

        var data = new Dictionary<string, object?>
        {
            ["m_LocatorId"] = "overlay-test",
            ["m_InternalIds"] = internalIds,
            ["m_ProviderIds"] = new List<string> { "BundleProvider", "AssetProvider" },
            ["m_KeyDataString"] = Convert.ToBase64String(keyBlob),
            ["m_BucketDataString"] = Convert.ToBase64String(bucketBlob),
            ["m_EntryDataString"] = Convert.ToBase64String(entryBlob),
            ["m_ExtraDataString"] = Convert.ToBase64String(extra.ToArray()),
        };
        return JsonSerializer.SerializeToUtf8Bytes(data);
    }

    private static byte[] BuildKeyBlob(List<string> keys)
    {
        using var stream = new MemoryStream();
        Span<byte> int32 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(int32, keys.Count);
        stream.Write(int32);
        foreach (var key in keys)
        {
            var raw = Encoding.UTF8.GetBytes(key);
            stream.WriteByte(0);
            BinaryPrimitives.WriteInt32LittleEndian(int32, raw.Length);
            stream.Write(int32);
            stream.Write(raw);
        }
        return stream.ToArray();
    }

    private static byte[] BuildBucketBlob(List<(int Offset, List<int> Entries)> buckets)
    {
        using var stream = new MemoryStream();
        Span<byte> int32 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(int32, buckets.Count);
        stream.Write(int32);
        foreach (var (offset, items) in buckets)
        {
            BinaryPrimitives.WriteInt32LittleEndian(int32, offset);
            stream.Write(int32);
            BinaryPrimitives.WriteInt32LittleEndian(int32, items.Count);
            stream.Write(int32);
            foreach (int item in items)
            {
                BinaryPrimitives.WriteInt32LittleEndian(int32, item);
                stream.Write(int32);
            }
        }
        return stream.ToArray();
    }

    private static byte[] BuildOptions(string bundleName, int size)
    {
        string json = JsonSerializer.Serialize(new
        {
            m_Hash = "abc", m_Crc = 0, m_Timeout = 60, m_RedirectLimit = 255, m_RetryCount = 10,
            m_BundleName = bundleName, m_BundleSize = size, m_ChunkedTransfer = false, m_AssetLoadMode = 0,
            m_UseCrcForCachedBundles = true, m_UWRForLocalBundles = false,
            m_ClearOtherCachedVersionsWhenLoaded = true
        });
        byte[] payload = new UnicodeEncoding(false, false).GetBytes(json);
        byte[] assembly = Encoding.ASCII.GetBytes("Unity.ResourceManager, Version=0.0.0.0");
        byte[] className = Encoding.ASCII.GetBytes(OverlayCatalog.OptionsType);
        using var stream = new MemoryStream();
        stream.WriteByte(7);
        stream.WriteByte((byte)assembly.Length);
        stream.Write(assembly);
        stream.WriteByte((byte)className.Length);
        stream.Write(className);
        Span<byte> int32 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(int32, payload.Length);
        stream.Write(int32);
        stream.Write(payload);
        return stream.ToArray();
    }

    private static byte[] Varint(ulong value) => OverlayProtoMessage.Varint(value);

    private static byte[] FieldVarint(int number, ulong value) =>
        Concat(Varint((ulong)(number << 3)), Varint(value));

    private static byte[] FieldFixed32(int number, int value) =>
        Concat(Varint((ulong)((number << 3) | 5)), BitConverter.GetBytes(value));

    private static byte[] FieldBytes(int number, byte[] payload) =>
        Concat(Varint((ulong)((number << 3) | 2)), Varint((ulong)payload.Length), payload);

    private static byte[] FieldText(int number, string text) =>
        FieldBytes(number, Encoding.UTF8.GetBytes(text));

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(part => part.Length);
        var result = new byte[total];
        int offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }

    private static string NewTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), "toys-overlay-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
