using System.Text;
using System.Text.Json;
using AstralParty.Toys.Services.Skins.CatalogOverlay;

namespace AstralParty.Toys.Tests;

/// <summary>
/// catalog 覆盖的状态机与还原/重放安全边界：用临时假游戏目录（真实 LocalLow 下用随机产品名并在结束时清理），
/// 不依赖真实游戏资源与可解析的 bundle。
/// </summary>
public sealed class CatalogOverlayLifecycleTests
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    [Fact]
    public void StatusDistinguishesInstalledRevertedAndNeedsReapply()
    {
        using var game = new FakeGame();
        var service = new CatalogOverlayService();
        Assert.Equal("not_installed", service.GetStatus(game.Root).State);

        game.WriteManifest();
        File.WriteAllBytes(game.CatalogPath, game.Applied);
        Assert.Equal("installed", service.GetStatus(game.Root).State);

        File.WriteAllBytes(game.CatalogPath, game.Baseline);
        Assert.Equal("reverted", service.GetStatus(game.Root).State);

        File.WriteAllBytes(game.CatalogPath, Encoding.UTF8.GetBytes("{\"hot_updated\":true}"));
        Assert.Equal("needs_reapply", service.GetStatus(game.Root).State);

        File.WriteAllBytes(game.CatalogPath, game.Applied);
        File.Delete(game.BundlePath);
        Assert.Equal("needs_reapply", service.GetStatus(game.Root).State);
    }

    [Fact]
    public void RevertRestoresBaselineBackupAfterInstall()
    {
        using var game = new FakeGame();
        game.WriteManifest();
        File.WriteAllBytes(game.CatalogPath, game.Applied);
        var service = new CatalogOverlayService();

        service.Revert(game.Root);
        Assert.Equal(game.Baseline, File.ReadAllBytes(game.CatalogPath));
        Assert.Equal("reverted", service.GetStatus(game.Root).State);

        // 已是官方基线时再次还原是幂等的
        service.Revert(game.Root);
        Assert.Equal(game.Baseline, File.ReadAllBytes(game.CatalogPath));
        Assert.Equal("reverted", service.GetStatus(game.Root).State);
    }

    [Fact]
    public void RevertRefusesHotUpdatedCatalogUnlessAccepted()
    {
        using var game = new FakeGame();
        game.WriteManifest();
        byte[] hot = Encoding.UTF8.GetBytes("{\"hot_updated\":true}");
        File.WriteAllBytes(game.CatalogPath, hot);
        var service = new CatalogOverlayService();
        Assert.Equal("needs_reapply", service.GetStatus(game.Root).State);

        var error = Assert.Throws<InvalidOperationException>(() => service.Revert(game.Root));
        Assert.Contains("热更", error.Message);
        Assert.Equal(hot, File.ReadAllBytes(game.CatalogPath));
        Assert.Equal("needs_reapply", service.GetStatus(game.Root).State);

        service.Revert(game.Root, acceptCurrent: true);
        Assert.Equal(hot, File.ReadAllBytes(game.CatalogPath));
        var status = service.GetStatus(game.Root);
        Assert.Equal("reverted", status.State);
        Assert.False(status.Installed);
        Assert.False(status.NeedsReapply);
    }

    [Fact]
    public void RevertDetachesWhenCatalogVersionChangedWithoutTouchingNewCatalog()
    {
        using var game = new FakeGame("3.3.0");
        game.WriteManifest();
        string oldCatalog = game.CatalogPath;
        File.WriteAllBytes(oldCatalog, game.Applied);

        // 游戏资源版本更新：settings 指向 3.4.0，本地出现新版官方 catalog
        game.SetVersion("3.4.0");
        string newCatalog = Path.Combine(game.LocalLowAa, "catalog_3.4.0.json");
        byte[] officialNew = Encoding.UTF8.GetBytes("{\"official\":\"3.4.0\"}");
        File.WriteAllBytes(newCatalog, officialNew);
        var service = new CatalogOverlayService();
        Assert.Equal("needs_reapply", service.GetStatus(game.Root).State);

        service.Revert(game.Root);
        // 旧备份绝不能写进新版本 catalog；旧版本文件也不动
        Assert.Equal(officialNew, File.ReadAllBytes(newCatalog));
        Assert.Equal(game.Applied, File.ReadAllBytes(oldCatalog));
        var status = service.GetStatus(game.Root);
        Assert.Equal("reverted", status.State);
        Assert.Equal(newCatalog, status.Catalog);
    }

    private sealed class FakeGame : IDisposable
    {
        public string Root { get; }
        public string CatalogPath => Path.Combine(LocalLowAa, $"catalog_{Version}.json");
        public string LocalLowAa { get; }
        public string BackupPath { get; }
        public string BundlePath { get; }
        public byte[] Baseline { get; } = Encoding.UTF8.GetBytes("{\"baseline\":true}");
        public byte[] Applied { get; } = Encoding.UTF8.GetBytes("{\"applied\":true}");
        private readonly string _localLowProductDir;
        private readonly string _settingPath;
        private string Version { get; set; } = "";

        public FakeGame(string version = "3.3.0")
        {
            Root = Path.Combine(Path.GetTempPath(), "toys-overlay-life-" + Guid.NewGuid().ToString("N"));
            string company = "toys-overlay-tests";
            string product = "Unit-" + Guid.NewGuid().ToString("N");
            string dataDir = Path.Combine(Root, "AstralParty_CN_Data");
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(Path.Combine(dataDir, "app.info"), company + "\n" + product);
            _settingPath = Path.Combine(dataDir, "StreamingAssets", "aa", "settings.json");
            _localLowProductDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", company, product);
            LocalLowAa = Path.Combine(_localLowProductDir, "com.unity.addressables");
            Directory.CreateDirectory(LocalLowAa);
            SetVersion(version);
            BackupPath = Path.Combine(Root, "AstralParty_ModLoader", "catalog-overlay", "catalog_backups",
                $"catalog-{Sha256(Baseline)}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(BackupPath)!);
            File.WriteAllBytes(BackupPath, Baseline);
            BundlePath = Path.Combine(Root, "AstralParty_ModLoader", "catalog-overlay", "skin_overlay",
                "gamedata_101_0_from_1.bundle");
            Directory.CreateDirectory(Path.GetDirectoryName(BundlePath)!);
            File.WriteAllBytes(BundlePath, [1, 2, 3]);
        }

        public void SetVersion(string version)
        {
            Version = version;
            Directory.CreateDirectory(Path.GetDirectoryName(_settingPath)!);
            File.WriteAllText(_settingPath,
                "{\"m_CatalogLocations\":[{\"m_InternalId\":\"catalog_" + version + ".hash\"}]}");
        }

        public void WriteManifest()
        {
            string path = Path.Combine(Root, "AstralParty_ModLoader", "catalog-overlay", "manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var manifest = new CatalogOverlayManifest
            {
                Format = "astralparty-catalog-overlay",
                Version = 1,
                Created = "2026-12-22T00:00:00Z",
                Catalog = new CatalogOverlayManifestCatalog
                {
                    Path = CatalogPath,
                    BaselineSha256 = Sha256(Baseline),
                    AppliedSha256 = Sha256(Applied),
                    Backup = BackupPath
                },
                SkinBundle = BundlePath,
                Ops = [new CatalogOverlayOperation { HeroId = 101, Target = 0, Source = 1, Keep = [3] }]
            };
            File.WriteAllText(path, JsonSerializer.Serialize(manifest, ManifestJson), new UTF8Encoding(false));
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch (IOException) { }
            try
            {
                if (Directory.Exists(_localLowProductDir)) Directory.Delete(_localLowProductDir, true);
            }
            catch (IOException) { }
        }

        private static string Sha256(byte[] bytes) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
