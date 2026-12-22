using System.Text.Json;
using AstralParty.Toys.AssetEngine.Layout;
using AstralParty.Toys.Services.Skins.CatalogOverlay;

namespace AstralParty.Toys.Tests;

/// <summary>
/// 用本机真实游戏资源的副本跑一遍 计划 → 缩略图 → 安装 → 还原。
/// 默认跳过；设置 <c>TOYS_OVERLAY_REAL_GAME</c> 为游戏目录后启用（需要把用到的 bundle 复制进临时假游戏目录，不碰真实 catalog）。
/// </summary>
public sealed class CatalogOverlayRealGameTests
{
    [Fact]
    public void ThumbnailsApplyAndRevertOnCopiedRealGame()
    {
        string? realGame = Environment.GetEnvironmentVariable("TOYS_OVERLAY_REAL_GAME");
        if (string.IsNullOrWhiteSpace(realGame) || !Directory.Exists(realGame)) return;
        var realLayout = AstralGameLayout.TryResolve(realGame);
        Assert.NotNull(realLayout);
        Assert.True(realLayout!.CatalogJsonExists, "真实游戏目录里没有 catalog");

        string company = "toys-overlay-e2e";
        string product = "OverlayE2E-" + Guid.NewGuid().ToString("N");
        string fakeRoot = Path.Combine(Path.GetTempPath(), "toys-overlay-game-" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(fakeRoot, "AstralParty_CN_Data");
        string streaming = Path.Combine(dataDir, "StreamingAssets", "aa");
        string fakeBundles = Path.Combine(streaming, "StandaloneWindows64");
        Directory.CreateDirectory(fakeBundles);
        Directory.CreateDirectory(Path.Combine(dataDir, "com.unity.addressables", "AssetBundles"));
        File.WriteAllText(Path.Combine(dataDir, "app.info"), company + "\n" + product);
        File.WriteAllText(Path.Combine(streaming, "settings.json"),
            "{\"m_CatalogLocations\":[{\"m_InternalId\":\"{App.WebServerConfig.Path}/catalog_" +
            realLayout.CatalogVersion + ".hash\"}]}");

        string localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", company, product, "com.unity.addressables");
        Directory.CreateDirectory(localLow);
        string fakeCatalogPath = Path.Combine(localLow, $"catalog_{realLayout.CatalogVersion}.json");
        byte[] originalCatalog = File.ReadAllBytes(realLayout.CatalogJsonPath);
        File.WriteAllBytes(fakeCatalogPath, originalCatalog);

        try
        {
            var realCatalog = OverlayCatalog.Parse(realLayout.CatalogJsonPath, originalCatalog);
            var realIndex = CatalogOverlayBundleIndex.Build(realLayout);
            string CopyBundle(int bundleEntry, string targetDirectory)
            {
                string source = CatalogOverlayService.ResolveBundlePath(realCatalog, bundleEntry, realIndex);
                string internalId = realCatalog.InternalIds[realCatalog.Entries[bundleEntry][0]];
                string fileName = Path.GetFileName(internalId.Replace('\\', '/'));
                string target = Path.Combine(targetDirectory, fileName);
                File.Copy(source, target, overwrite: true);
                return target;
            }

            int tableAsset = realCatalog.AssetEntries("GameData_CN")[0];
            int tableBundle = realCatalog.BundleEntryOf(tableAsset);
            string gameDataBundle = CopyBundle(tableBundle, fakeBundles);
            byte[] skinBytes = CatalogOverlayService.ReadTextAsset(gameDataBundle, "Skin")
                ?? throw new InvalidOperationException("GameData_CN 里没有 Skin 表");
            var table = OverlaySkinTable.Parse(skinBytes);

            var service = new CatalogOverlayService();
            int? chosenHero = null;
            foreach (var rowField in table.HeroRows())
            {
                int heroId;
                try { heroId = OverlaySkinTable.HeroId(rowField); }
                catch (Exception) { continue; }
                var skins = table.Skins(rowField);
                if (skins.Count < 2) continue;
                var baseNames = skins[0].AssetNames();
                var sourceNames = skins[1].AssetNames();
                if (!realCatalog.Exists(baseNames.GetValueOrDefault(7, ""))
                    || !realCatalog.Exists(sourceNames.GetValueOrDefault(7, ""))
                    || !realCatalog.Exists(baseNames.GetValueOrDefault(14, ""))
                    || !realCatalog.Exists(sourceNames.GetValueOrDefault(14, "")))
                    continue;
                chosenHero = heroId;
                break;
            }
            Assert.NotNull(chosenHero);
            int hero = chosenHero!.Value;
            var (heroRow, _) = table.FindHero(hero);
            var heroSkins = table.Skins(heroRow);
            // 先把缩略图要用的资源包（卡面/头像）复制进临时假游戏目录，再让服务扫描目录索引
            foreach (int field in new[] { 7, 14 })
            {
                foreach (var skin in new[] { heroSkins[0], heroSkins[1] })
                {
                    string address = skin.AssetNames().GetValueOrDefault(field, "");
                    if (!realCatalog.Exists(address)) continue;
                    int asset = realCatalog.AssetEntry(address);
                    CopyBundle(realCatalog.BundleEntryOf(asset), fakeBundles);
                }
            }
            var rows = new List<CatalogOverlayRow> { new(hero, 0, 1, [7, 14, 17, 23], true) };
            var plan = service.GetPlan(fakeRoot, rows);
            Assert.Empty(plan.Errors);
            Assert.NotEmpty(plan.Textures);

            var thumbAddresses = plan.Textures.Where(item => item.Field == 7)
                .SelectMany(item => new[] { item.Address, item.Source }).Distinct().ToArray();
            object thumbResult = service.GetThumbnails(fakeRoot, thumbAddresses);
            string thumbJson = JsonSerializer.Serialize(thumbResult);
            Assert.True(!thumbJson.Contains("\"error\"", StringComparison.Ordinal), thumbJson);
            Assert.Contains("\"data\":\"", thumbJson);

            var applied = service.Apply(fakeRoot, rows, plan.Token);
            Assert.True(applied.Installed);
            Assert.True(File.Exists(applied.SkinBundle));
            Assert.Equal("installed", service.GetStatus(fakeRoot).State);

            var appliedCatalog = OverlayCatalog.Load(fakeCatalogPath);
            int appliedTableAsset = appliedCatalog.AssetEntries("GameData_CN")[0];
            int appliedTableBundle = appliedCatalog.BundleEntryOf(appliedTableAsset);
            Assert.Equal(Path.GetFullPath(applied.SkinBundle),
                Path.GetFullPath(appliedCatalog.InternalIds[appliedCatalog.Entries[appliedTableBundle][0]]));
            foreach (var texture in plan.Textures)
            {
                int target = appliedCatalog.AssetEntry(texture.Address);
                int source = appliedCatalog.AssetEntry(texture.Source);
                Assert.Equal(appliedCatalog.InternalIds[appliedCatalog.Entries[source][0]],
                    appliedCatalog.InternalIds[appliedCatalog.Entries[target][0]]);
            }

            var repaired = service.Repair(fakeRoot);
            Assert.False(repaired.Repaired);
            Assert.Contains("无需重放", repaired.Reason);

            service.Revert(fakeRoot);
            Assert.Equal("reverted", service.GetStatus(fakeRoot).State);
            Assert.Equal(originalCatalog, File.ReadAllBytes(fakeCatalogPath));

            // 热更后重放：catalog 被外部改动（末尾追加空白，语义不变）→ needs_reapply → 重放 → 还原到热更后的内容
            byte[] hotUpdated = [.. File.ReadAllBytes(fakeCatalogPath), (byte)' '];
            File.WriteAllBytes(fakeCatalogPath, hotUpdated);
            Assert.Equal("needs_reapply", service.GetStatus(fakeRoot).State);
            var replayed = service.Repair(fakeRoot);
            Assert.True(replayed.Repaired);
            Assert.Equal("installed", service.GetStatus(fakeRoot).State);
            service.Revert(fakeRoot);
            Assert.Equal("reverted", service.GetStatus(fakeRoot).State);
            Assert.Equal(hotUpdated, File.ReadAllBytes(fakeCatalogPath));

            // 热更后又被改动：不带确认的还原必须被拒绝且不动当前 catalog；确认放弃后才收敛为已还原
            byte[] hotAgain = [.. hotUpdated, (byte)'\n'];
            File.WriteAllBytes(fakeCatalogPath, hotAgain);
            Assert.Equal("needs_reapply", service.GetStatus(fakeRoot).State);
            Assert.Throws<InvalidOperationException>(() => service.Revert(fakeRoot));
            Assert.Equal(hotAgain, File.ReadAllBytes(fakeCatalogPath));
            service.Revert(fakeRoot, acceptCurrent: true);
            Assert.Equal("reverted", service.GetStatus(fakeRoot).State);
            Assert.Equal(hotAgain, File.ReadAllBytes(fakeCatalogPath));
        }
        finally
        {
            try { if (Directory.Exists(fakeRoot)) Directory.Delete(fakeRoot, true); } catch (IOException) { }
            try
            {
                string localLowRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", company);
                if (Directory.Exists(localLowRoot)) Directory.Delete(localLowRoot, true);
            }
            catch (IOException) { }
        }
    }
}
