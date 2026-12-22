using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AstralParty.Toys.AssetEngine.Layout;

namespace AstralParty.Toys.Services.Skins.CatalogOverlay;

internal sealed record CatalogOverlayRow(int HeroId, int Target, int Source, int[] Textures, bool Walk);

internal sealed class CatalogOverlayOperation
{
    public int HeroId { get; set; }
    public int Target { get; set; }
    public int Source { get; set; }
    public int[] Keep { get; set; } = [3];
    public bool Group { get; set; }
    public int? TargetSkinId { get; set; }
    public int? SourceSkinId { get; set; }
}

internal sealed record CatalogOverlayTexturePlan(int Row, int Field, string Address, string Source);

internal sealed record CatalogOverlayAssetPlan(int Row, string Address, string Source);

internal sealed record CatalogOverlayIssue(int Row, string Code, string Message);

internal sealed record CatalogOverlaySummary(int Rows, int Operations, int Textures, int Assets);

internal sealed record CatalogOverlayPlan(
    string Token,
    List<CatalogOverlayRow> Rows,
    List<CatalogOverlayOperation> Operations,
    List<CatalogOverlayTexturePlan> Textures,
    List<CatalogOverlayAssetPlan> Assets,
    List<CatalogOverlayIssue> Errors,
    List<CatalogOverlayIssue> Warnings,
    CatalogOverlaySummary Summary,
    string State);

internal sealed record CatalogOverlaySkinPlan(int Index, string Controller, int? SkinId, string Card, string Profile,
    string Card2, string RolePhoto, string Walk, List<string> Missing);

internal sealed record CatalogOverlayHeroPlan(int HeroId, int SkinCount, List<CatalogOverlaySkinPlan> Skins);

internal sealed record CatalogOverlayCatalogResult(List<CatalogOverlayHeroPlan> Heroes, int Total, string State);

internal sealed record CatalogOverlayLink(string Address, string Source);

internal sealed class CatalogOverlayManifestCatalog
{
    public string Path { get; set; } = "";
    public string BaselineSha256 { get; set; } = "";
    public string AppliedSha256 { get; set; } = "";
    public string Backup { get; set; } = "";
}

internal sealed class CatalogOverlayManifest
{
    public string Format { get; set; } = "";
    public int Version { get; set; }
    public string Created { get; set; } = "";
    public CatalogOverlayManifestCatalog Catalog { get; set; } = new();
    public string SkinBundle { get; set; } = "";
    public List<CatalogOverlayOperation> Ops { get; set; } = [];
    public List<CatalogOverlayLink> Textures { get; set; } = [];
    public List<CatalogOverlayLink> Assets { get; set; } = [];
}

internal sealed class CatalogOverlayStatus
{
    public string State { get; set; } = "not_installed";
    public bool Installed { get; set; }
    public bool Reverted { get; set; }
    public bool NeedsReapply { get; set; }
    public int RedirectCount { get; set; }
    public string Catalog { get; set; } = "";
    public string CatalogName { get; set; } = "";
    public long CatalogSize { get; set; }
    public string SkinBundle { get; set; } = "";
    public int OpCount { get; set; }
    public int TextureCount { get; set; }
    public int AssetCount { get; set; }
    public string Error { get; set; } = "";
}

internal sealed class CatalogOverlayApplied
{
    public bool Installed { get; set; }
    public int Redirects { get; set; }
    public int Tables { get; set; }
    public string SkinBundle { get; set; } = "";
    public CatalogOverlayPlan Plan { get; set; } = null!;
}

internal sealed class CatalogOverlayRepairResult
{
    public bool Repaired { get; set; }
    public string Reason { get; set; } = "";
    public CatalogOverlayApplied? Result { get; set; }
}

internal sealed record CatalogOverlaySources(
    AstralGameLayout Layout,
    OverlayCatalog Catalog,
    string CatalogPath,
    string GameDataBundlePath,
    byte[] SkinBytes,
    OverlaySkinTable Table,
    string State)
{
    public string OverlayDirectory => Path.Combine(Layout.GameDirectory, "AstralParty_ModLoader", "catalog-overlay");
}

internal sealed class CatalogOverlayBundleIndex
{
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

    public string? Find(string name) => _files.GetValueOrDefault(name);

    public static CatalogOverlayBundleIndex Build(AstralGameLayout layout)
    {
        var index = new CatalogOverlayBundleIndex();
        var directories = layout.BundleCacheDirectories
            .Concat([Path.Combine(layout.StreamingAssetsAaDirectory, "StandaloneWindows64")]);
        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory)) continue;
            var local = LocalMap(directory);
            foreach (var pair in local) index._files.TryAdd(pair.Key, pair.Value);
        }
        return index;
    }

    private static Dictionary<string, string> LocalMap(string directory)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(directory, "*.bundle", SearchOption.TopDirectoryOnly))
            map[Path.GetFileName(file)] = file;
        foreach (var first in Directory.EnumerateDirectories(directory))
        {
            foreach (var second in Directory.EnumerateDirectories(first))
            {
                var data = Path.Combine(second, "__data");
                if (!File.Exists(data)) continue;
                string key = Path.GetFileName(second) + ".bundle";
                if (!map.TryGetValue(key, out var previous)
                    || File.GetLastWriteTimeUtc(data) > File.GetLastWriteTimeUtc(previous))
                    map[key] = data;
            }
        }
        return map;
    }
}

/// <summary>
/// 「全量覆盖（catalog）」业务层：把多行「角色 / 目标皮肤 / 来源皮肤」解析成计划，
/// 打包只改了 Skin 表的 GameData_CN bundle，再把目标地址在 catalog 里重定向到来源皮肤。
/// 移植自 JiXingModHelper 的 overlay_planner / overlay_service / skin_identity。
/// </summary>
internal sealed class CatalogOverlayService
{
    public static readonly int[] TextureFields = [7, 14, 17, 23];
    public static readonly int[] ThumbFields = [7, 14];
    private const int MaxRows = 32;
    private const int MaxThumbnails = 16;
    private const int PreviewMaxSize = 224;
    private const int PreviewCacheLimit = 400;
    private const string ManifestFormat = "astralparty-catalog-overlay";
    private const string OverlayDirName = "catalog-overlay";

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private readonly Dictionary<string, (DateTime At, CatalogOverlayBundleIndex Index)> _indexCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private (string Path, long Length, DateTime LastWriteUtc, OverlayCatalog Catalog)? _catalogCache;

    // ---------------- 状态 / 清单 ----------------
    public static string OverlayDirectory(string gameDirectory) =>
        Path.Combine(gameDirectory, "AstralParty_ModLoader", OverlayDirName);

    public CatalogOverlayStatus GetStatus(string? gameDirectory)
    {
        lock (_gate) return GetStatusLocked(gameDirectory);
    }

    private CatalogOverlayStatus GetStatusLocked(string? gameDirectory)
    {
        var status = new CatalogOverlayStatus { Catalog = gameDirectory ?? "" };
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            status.Error = "尚未选择有效的游戏目录。";
            return status;
        }
        var layout = AstralGameLayout.TryResolve(gameDirectory);
        if (layout is null)
        {
            status.Error = "未能识别游戏目录，请先在「模组管理」里选择游戏目录。";
            return status;
        }
        status.Catalog = layout.CatalogJsonPath;
        status.CatalogName = Path.GetFileName(layout.CatalogJsonPath);
        if (!layout.CatalogJsonExists)
        {
            status.Error = "尚未找到资源目录，请先启动一次游戏，让客户端下载资源。";
            return status;
        }
        status.CatalogSize = new FileInfo(layout.CatalogJsonPath).Length;
        var manifest = LoadManifest(layout.GameDirectory);
        string current = Sha256File(layout.CatalogJsonPath);
        if (manifest is null)
        {
            status.State = "not_installed";
            return status;
        }
        bool bundleExists = !string.IsNullOrEmpty(manifest.SkinBundle) && File.Exists(manifest.SkinBundle);
        if (current == manifest.Catalog.AppliedSha256 && bundleExists) status.State = "installed";
        else if (current == manifest.Catalog.BaselineSha256) status.State = "reverted";
        else status.State = "needs_reapply";
        status.Installed = status.State == "installed";
        status.Reverted = status.State == "reverted";
        status.NeedsReapply = status.State == "needs_reapply";
        status.RedirectCount = 1 + manifest.Textures.Count + manifest.Assets.Count;
        status.SkinBundle = manifest.SkinBundle;
        status.OpCount = manifest.Ops.Count;
        status.TextureCount = manifest.Textures.Count;
        status.AssetCount = manifest.Assets.Count;
        return status;
    }

    private static CatalogOverlayManifest? LoadManifest(string gameDirectory)
    {
        string path = Path.Combine(OverlayDirectory(gameDirectory), "manifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            var manifest = JsonSerializer.Deserialize<CatalogOverlayManifest>(File.ReadAllText(path), ManifestJson);
            if (manifest is null || manifest.Format != ManifestFormat || manifest.Version != 1
                || manifest.Catalog is null || string.IsNullOrEmpty(manifest.Catalog.AppliedSha256))
                throw new InvalidOperationException("这不是本工具支持的覆盖清单。");
            return manifest;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("覆盖清单无法读取。", ex);
        }
    }

    private static void SaveManifest(string gameDirectory, CatalogOverlayManifest manifest)
    {
        string path = Path.Combine(OverlayDirectory(gameDirectory), "manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, ManifestJson), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    // ---------------- 官方数据源 ----------------
    private CatalogOverlaySources ResolveSources(string gameDirectory)
    {
        var layout = AstralGameLayout.TryResolve(gameDirectory)
            ?? throw new InvalidOperationException("未能识别游戏目录，请先在「模组管理」里选择游戏目录。");
        if (!layout.CatalogJsonExists)
            throw new InvalidOperationException("尚未找到资源目录，请先启动一次游戏，让客户端下载资源。");
        var status = GetStatus(gameDirectory);
        string catalogPath = layout.CatalogJsonPath;
        if (status.State == "installed")
        {
            var manifest = LoadManifest(layout.GameDirectory);
            if (manifest is not null && File.Exists(manifest.Catalog.Backup)
                && SameFullPath(manifest.Catalog.Path, layout.CatalogJsonPath))
                catalogPath = manifest.Catalog.Backup;
        }
        var catalog = LoadCatalogCached(catalogPath);
        int assetEntry = FirstTableAssetEntry(catalog);
        int bundleEntry = catalog.BundleEntryOf(assetEntry);
        var index = GetIndex(layout);
        string gameDataPath = ResolveBundlePath(catalog, bundleEntry, index);
        byte[] skinBytes = ReadTextAsset(gameDataPath, "Skin")
            ?? throw new InvalidOperationException("GameData_CN 包里没有 Skin 表。");
        var table = OverlaySkinTable.Parse(skinBytes);
        return new CatalogOverlaySources(layout, catalog, catalogPath, gameDataPath, skinBytes, table, status.State);
    }

    private OverlayCatalog LoadCatalogCached(string catalogPath)
    {
        var info = new FileInfo(catalogPath);
        if (!info.Exists) throw new InvalidOperationException("目录文件缺失或超过 32 MB。");
        long length = info.Length;
        DateTime stamp = info.LastWriteTimeUtc;
        var cached = _catalogCache;
        if (cached is not null
            && string.Equals(cached.Value.Path, catalogPath, StringComparison.OrdinalIgnoreCase)
            && cached.Value.Length == length && cached.Value.LastWriteUtc == stamp)
            return cached.Value.Catalog;
        var catalog = OverlayCatalog.Load(catalogPath);
        _catalogCache = (catalogPath, length, stamp, catalog);
        return catalog;
    }

    private static bool SameFullPath(string left, string right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int FirstTableAssetEntry(OverlayCatalog catalog)
    {
        var assets = catalog.AssetEntries("GameData_CN");
        if (assets.Count > 0) return assets[0];
        var entries = catalog.EntriesOf("GameData_CN");
        if (entries.Count == 0) throw new InvalidOperationException("目录里没有 GameData_CN 地址。");
        return entries[0];
    }

    private CatalogOverlayBundleIndex GetIndex(AstralGameLayout layout)
    {
        string key = layout.GameDirectory;
        if (_indexCache.TryGetValue(key, out var cached) && (DateTime.UtcNow - cached.At).TotalMinutes < 10)
            return cached.Index;
        var index = CatalogOverlayBundleIndex.Build(layout);
        _indexCache[key] = (DateTime.UtcNow, index);
        return index;
    }

    internal static string ResolveBundlePath(OverlayCatalog catalog, int bundleEntry, CatalogOverlayBundleIndex index)
    {
        string internalId = catalog.InternalIds[catalog.Entries[bundleEntry][0]];
        var options = catalog.Options(bundleEntry).Value;
        string? bundleName = options["m_BundleName"] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text : null;
        long? expectedSize = options["m_BundleSize"] is JsonValue sizeValue
            && sizeValue.TryGetValue<long>(out var size) ? size : null;
        var names = new List<string>();
        string fileName = Path.GetFileName(internalId.Replace('\\', '/'));
        if (fileName.Length > 0) names.Add(fileName);
        if (!string.IsNullOrEmpty(bundleName))
        {
            names.Add(bundleName.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase) ? bundleName : bundleName + ".bundle");
            names.Add(bundleName);
        }
        foreach (var name in names)
        {
            var path = index.Find(name);
            if (path is not null && (expectedSize is null || new FileInfo(path).Length == expectedSize)) return path;
        }
        foreach (var name in names)
        {
            var path = index.Find(name);
            if (path is not null) return path;
        }
        throw new InvalidOperationException(
            $"磁盘上找不到官方包 {bundleName ?? fileName}；请先启动一次游戏让它下载资源。");
    }

    // ---------------- 角色 / 皮肤目录 ----------------
    public CatalogOverlayCatalogResult GetCatalog(string gameDirectory)
    {
        lock (_gate)
        {
            var sources = ResolveSources(gameDirectory);
            var heroes = new List<CatalogOverlayHeroPlan>();
            foreach (var row in sources.Table.HeroRows())
            {
                int heroId;
                try { heroId = OverlaySkinTable.HeroId(row); }
                catch (Exception) { continue; }
                List<OverlaySkinEntry> skins;
                try { skins = sources.Table.Skins(row); }
                catch (Exception) { continue; }
                if (skins.Count == 0) continue;
                var items = new List<CatalogOverlaySkinPlan>();
                foreach (var entry in skins)
                {
                    var names = entry.AssetNames();
                    int? skinId = SkinIdentity(entry);
                    string controller = names.GetValueOrDefault(13, "");
                    string card = names.GetValueOrDefault(7, "");
                    string profile = names.GetValueOrDefault(14, "");
                    string card2 = names.GetValueOrDefault(17, "");
                    string role = names.GetValueOrDefault(23, "");
                    string walk = controller.Length > 0 ? controller + "_Walk_PC" : "";
                    var missing = new List<string>();
                    if (card.Length == 0 || !sources.Catalog.Exists(card)) missing.Add("card");
                    if (profile.Length == 0 || !sources.Catalog.Exists(profile)) missing.Add("profile");
                    if (card2.Length == 0 || !sources.Catalog.Exists(card2)) missing.Add("card2");
                    if (role.Length == 0 || !sources.Catalog.Exists(role)) missing.Add("rolephoto");
                    if (walk.Length == 0 || !sources.Catalog.Exists(walk)) missing.Add("walk");
                    items.Add(new CatalogOverlaySkinPlan(entry.Index, controller, skinId, card, profile, card2, role, walk, missing));
                }
                heroes.Add(new CatalogOverlayHeroPlan(heroId, items.Count, items));
            }
            return new CatalogOverlayCatalogResult(heroes, heroes.Count, sources.State);
        }
    }

    private static int? SkinIdentity(OverlaySkinEntry entry)
    {
        try { return NumericValue(entry.Message, 12) ?? NumericValue(entry.Message, 3); }
        catch (Exception) { return null; }
    }

    private static int? NumericValue(OverlayProtoMessage message, int number)
    {
        foreach (var field in message.Fields)
        {
            if (field.Number != number || field.Wire == 2) continue;
            return checked((int)field.Value);
        }
        return null;
    }

    // ---------------- 计划 ----------------
    public CatalogOverlayPlan GetPlan(string gameDirectory, List<CatalogOverlayRow> rows)
    {
        lock (_gate)
        {
            var sources = ResolveSources(gameDirectory);
            return BuildPlan(sources, rows);
        }
    }

    internal CatalogOverlayPlan BuildPlan(CatalogOverlaySources sources, List<CatalogOverlayRow> rows)
    {
        if (rows.Count == 0) throw new InvalidOperationException("还没有添加任何行。");
        if (rows.Count > MaxRows) throw new InvalidOperationException($"一次最多 {MaxRows} 行。");
        var errors = new List<CatalogOverlayIssue>();
        var warnings = new List<CatalogOverlayIssue>();
        var operations = new List<CatalogOverlayOperation>();
        var textures = new List<CatalogOverlayTexturePlan>();
        var assets = new List<CatalogOverlayAssetPlan>();
        var parsed = new List<CatalogOverlayRow>();
        var seenPairs = new HashSet<(int Hero, int Target)>();
        var extrasOwner = new Dictionary<int, int>();

        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var wantedTextureFields = TextureFields.Where(field => row.Textures.Contains(field)).ToArray();
            parsed.Add(new CatalogOverlayRow(row.HeroId, row.Target, row.Source, wantedTextureFields, row.Walk));
            List<OverlaySkinEntry> skins;
            try
            {
                var (heroRow, _) = sources.Table.FindHero(row.HeroId);
                skins = sources.Table.Skins(heroRow);
            }
            catch (Exception ex)
            {
                errors.Add(new CatalogOverlayIssue(index, "unknown_hero", ex.Message));
                continue;
            }
            if (row.Target < 0 || row.Target >= skins.Count || row.Source < 0 || row.Source >= skins.Count)
            {
                errors.Add(new CatalogOverlayIssue(index, "index_out_of_range",
                    $"角色 {row.HeroId} 只有 {skins.Count} 条皮肤，目标 {row.Target} / 来源 {row.Source} 越界。"));
                continue;
            }
            if (row.Target == row.Source)
            {
                errors.Add(new CatalogOverlayIssue(index, "same_skin",
                    $"角色 {row.HeroId} 的目标和来源是同一条皮肤（{row.Target}）。"));
                continue;
            }
            if (!seenPairs.Add((row.HeroId, row.Target)))
            {
                errors.Add(new CatalogOverlayIssue(index, "duplicate_target",
                    $"角色 {row.HeroId} 的第 {row.Target} 条皮肤出现了两次。"));
                continue;
            }
            operations.Add(new CatalogOverlayOperation
            {
                HeroId = row.HeroId, Target = row.Target, Source = row.Source, Keep = [3], Group = false,
                TargetSkinId = SkinIdentity(skins[row.Target]),
                SourceSkinId = SkinIdentity(skins[row.Source])
            });
            bool wantsExtras = wantedTextureFields.Length > 0 || row.Walk;
            if (!wantsExtras) continue;
            if (row.Source == 0)
            {
                warnings.Add(new CatalogOverlayIssue(index, "source_base",
                    "来源就是基础皮肤，贴图/走路无需替换，已跳过。"));
                continue;
            }
            if (extrasOwner.TryGetValue(row.HeroId, out int owner))
            {
                errors.Add(new CatalogOverlayIssue(index, "extras_claimed",
                    $"角色 {row.HeroId} 的贴图/走路已被第 {owner + 1} 行占用；同一角色的基础地址只能指向一个来源。"));
                continue;
            }
            extrasOwner[row.HeroId] = index;
            var baseSkin = skins[0];
            var sourceSkin = skins[row.Source];
            var baseNames = baseSkin.AssetNames();
            var sourceNames = sourceSkin.AssetNames();
            if (row.Target != 0)
            {
                warnings.Add(new CatalogOverlayIssue(index, "target_not_base",
                    "目标不是基础皮肤：贴图/走路改的是基础皮肤（第 0 条）的地址，基础皮肤会跟着变。"));
            }
            foreach (var field in wantedTextureFields)
            {
                string label = FieldLabel(field);
                string address = baseNames.GetValueOrDefault(field, "");
                string origin = sourceNames.GetValueOrDefault(field, "");
                if (address.Length == 0 || origin.Length == 0)
                {
                    warnings.Add(new CatalogOverlayIssue(index, "missing_field",
                        $"{label}：{(address.Length == 0 ? "基础皮肤" : "来源皮肤")}没有这条地址，已跳过。"));
                    continue;
                }
                if (address == origin)
                {
                    warnings.Add(new CatalogOverlayIssue(index, "same_address",
                        $"{label}：基础皮肤和来源是同一条地址，已跳过。"));
                    continue;
                }
                if (!sources.Catalog.Exists(address))
                {
                    warnings.Add(new CatalogOverlayIssue(index, "base_missing",
                        $"{label}：目录里找不到 {address}，已跳过。"));
                    continue;
                }
                if (!sources.Catalog.Exists(origin))
                {
                    warnings.Add(new CatalogOverlayIssue(index, "source_missing",
                        $"{label}：目录里找不到 {origin}，已跳过。"));
                    continue;
                }
                textures.Add(new CatalogOverlayTexturePlan(index, field, address, origin));
            }
            if (row.Walk)
            {
                string baseController = baseNames.GetValueOrDefault(13, "");
                string sourceController = sourceNames.GetValueOrDefault(13, "");
                string address = baseController.Length > 0 ? baseController + "_Walk_PC" : "";
                string origin = sourceController.Length > 0 ? sourceController + "_Walk_PC" : "";
                if (address.Length == 0 || origin.Length == 0)
                {
                    warnings.Add(new CatalogOverlayIssue(index, "walk_missing", "走路：控制器名缺失，已跳过。"));
                }
                else if (address == origin)
                {
                    warnings.Add(new CatalogOverlayIssue(index, "walk_same",
                        "走路：基础皮肤和来源是同一条地址，已跳过。"));
                }
                else if (!sources.Catalog.Exists(address) || !sources.Catalog.Exists(origin))
                {
                    warnings.Add(new CatalogOverlayIssue(index, "walk_missing",
                        $"走路：目录里找不到 {address} → {origin}，已跳过。"));
                }
                else
                {
                    assets.Add(new CatalogOverlayAssetPlan(index, address, origin));
                }
            }
        }

        string token = ComputeToken(sources, operations, textures, assets);
        return new CatalogOverlayPlan(token, parsed, operations, textures, assets, errors, warnings,
            new CatalogOverlaySummary(parsed.Count, operations.Count, textures.Count, assets.Count), sources.State);
    }

    private static string FieldLabel(int field) => field switch
    {
        7 => "卡面",
        14 => "头像",
        17 => "卡2",
        23 => "角色照片",
        _ => $"字段{field}"
    };

    private static string ComputeToken(CatalogOverlaySources sources, List<CatalogOverlayOperation> operations,
        List<CatalogOverlayTexturePlan> textures, List<CatalogOverlayAssetPlan> assets)
    {
        var file = new FileInfo(sources.GameDataBundlePath);
        var body = new
        {
            official = new { name = file.Name, size = file.Length },
            operations = operations.Select(item => new { heroId = item.HeroId, target = item.Target, source = item.Source }),
            textures = textures.Select(item => new { address = item.Address, source = item.Source }),
            assets = assets.Select(item => new { address = item.Address, source = item.Source })
        };
        return Sha256Text(JsonSerializer.Serialize(body, CompactJson));
    }

    // ---------------- 缩略图 ----------------
    public object GetThumbnails(string gameDirectory, string[] addresses)
    {
        lock (_gate)
        {
            var clean = addresses.Select(item => (item ?? "").Trim()).Where(item => item.Length > 0)
                .Distinct().ToList();
            if (clean.Count == 0) throw new InvalidOperationException("没有要预览的地址。");
            if (clean.Count > MaxThumbnails) throw new InvalidOperationException($"一次最多预览 {MaxThumbnails} 张。");
            var sources = ResolveSources(gameDirectory);
            var index = GetIndex(sources.Layout);
            var items = new List<object>();
            // 同一批地址常落在同一个大包里：按包路径复用已加载的 bundle，避免每个地址重复 Load。
            var loaded = new Dictionary<string, CharacterUnityResources>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var address in clean)
                {
                    try
                    {
                        var (path, width, height) = BuildThumbnail(sources, index, address, loaded);
                        items.Add(new { address, data = Convert.ToBase64String(File.ReadAllBytes(path)), size = new[] { width, height } });
                    }
                    catch (Exception ex)
                    {
                        items.Add(new { address, data = "", size = new[] { 0, 0 }, error = ex.Message });
                    }
                }
            }
            finally
            {
                foreach (var resources in loaded.Values)
                {
                    try { resources.Dispose(); } catch (Exception) { }
                }
            }
            return new { items };
        }
    }

    private (string Path, int Width, int Height) BuildThumbnail(CatalogOverlaySources sources,
        CatalogOverlayBundleIndex index, string address, Dictionary<string, CharacterUnityResources> loaded)
    {
        int assetEntry = sources.Catalog.AssetEntry(address);
        int bundleEntry = sources.Catalog.BundleEntryOf(assetEntry);
        string bundlePath = ResolveBundlePath(sources.Catalog, bundleEntry, index);
        var stat = new FileInfo(bundlePath);
        string key = Sha1Text($"{address}|{bundlePath}|{stat.LastWriteTimeUtc.Ticks}|{stat.Length}|{PreviewMaxSize}")[..16];
        string folder = Path.Combine(sources.OverlayDirectory, "preview");
        Directory.CreateDirectory(folder);
        string safe = SafeName(address);
        string existing = Directory.EnumerateFiles(folder, $"{safe}-*-{key}.png").FirstOrDefault() ?? "";
        if (existing.Length > 0)
        {
            var dims = DimensionsFromName(Path.GetFileName(existing));
            if (dims.HasValue) return (existing, dims.Value.Width, dims.Value.Height);
        }
        if (!loaded.TryGetValue(bundlePath, out var resources))
        {
            resources = new CharacterUnityResources();
            try
            {
                resources.Load([bundlePath]);
            }
            catch (Exception)
            {
                try { resources.Dispose(); } catch (Exception) { }
                throw;
            }
            loaded[bundlePath] = resources;
        }
        var target = resources.Objects.FirstOrDefault(obj => obj.Info.TypeId == 28
            && obj.Value["m_Name"].AsString == address)
            ?? throw new InvalidOperationException($"包里没有贴图 {address}。");
        var (width, height, pixels) = resources.Texture(target);
        var (scaledWidth, scaledHeight, scaled) = ScaleBottomUp(width, height, pixels, PreviewMaxSize);
        string path = Path.Combine(folder, $"{safe}-{width}x{height}-{key}.png");
        CharacterUnityResources.SavePng(path, scaledWidth, scaledHeight, scaled);
        PrunePreview(folder);
        return (path, width, height);
    }

    private static (int Width, int Height, byte[] Pixels) ScaleBottomUp(int width, int height, byte[] pixels, int maxSize)
    {
        if (width <= maxSize && height <= maxSize) return (width, height, pixels);
        double scale = Math.Min((double)maxSize / width, (double)maxSize / height);
        int newWidth = Math.Max(1, (int)Math.Round(width * scale));
        int newHeight = Math.Max(1, (int)Math.Round(height * scale));
        var output = new byte[newWidth * newHeight * 4];
        for (int y = 0; y < newHeight; y++)
        {
            double sy = (y + 0.5) * height / newHeight - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, height - 1);
            int y1 = Math.Min(height - 1, y0 + 1);
            double fy = Math.Clamp(sy - y0, 0, 1);
            for (int x = 0; x < newWidth; x++)
            {
                double sx = (x + 0.5) * width / newWidth - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, width - 1);
                int x1 = Math.Min(width - 1, x0 + 1);
                double fx = Math.Clamp(sx - x0, 0, 1);
                int i00 = (y0 * width + x0) * 4, i10 = (y0 * width + x1) * 4;
                int i01 = (y1 * width + x0) * 4, i11 = (y1 * width + x1) * 4;
                int offset = (y * newWidth + x) * 4;
                for (int channel = 0; channel < 4; channel++)
                {
                    double top = pixels[i00 + channel] * (1 - fx) + pixels[i10 + channel] * fx;
                    double bottom = pixels[i01 + channel] * (1 - fx) + pixels[i11 + channel] * fx;
                    output[offset + channel] = (byte)Math.Clamp((int)Math.Round(top * (1 - fy) + bottom * fy), 0, 255);
                }
            }
        }
        return (newWidth, newHeight, output);
    }

    private static void PrunePreview(string folder)
    {
        var files = Directory.EnumerateFiles(folder, "*.png").Select(path => new FileInfo(path))
            .OrderBy(info => info.LastWriteTimeUtc).ToList();
        for (int i = 0; i < files.Count - PreviewCacheLimit; i++)
        {
            try { files[i].Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static (int Width, int Height)? DimensionsFromName(string name)
    {
        var match = Regex.Match(name, @"-(\d+)x(\d+)-[0-9a-f]+\.png$");
        if (!match.Success) return null;
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    private static string SafeName(string address)
    {
        var chars = address.Select(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '_').ToArray();
        string text = new(chars);
        return text.Length > 48 ? text[..48] : text;
    }

    // ---------------- 安装 / 重放 / 还原 ----------------
    public CatalogOverlayApplied Apply(string gameDirectory, List<CatalogOverlayRow> rows, string token)
    {
        lock (_gate)
        {
            var layout = AstralGameLayout.TryResolve(gameDirectory)
                ?? throw new InvalidOperationException("未能识别游戏目录，请先在「模组管理」里选择游戏目录。");
            var status = GetStatus(gameDirectory);
            if (status.State == "installed")
                throw new InvalidOperationException("已经安装过 overlay；请先还原再重新安装。");
            if (status.State == "needs_reapply")
                throw new InvalidOperationException("catalog 已被热更改动（需要重放）；请先「热更后重放」或「还原」，否则会丢掉可还原的基线。");
            if (SpeedhackManager.IsGameRunning())
                throw new InvalidOperationException("请先退出游戏，再安装 catalog 覆盖。");
            var sources = ResolveSources(gameDirectory);
            var plan = BuildPlan(sources, rows);
            if (plan.Errors.Count > 0) throw new InvalidOperationException(plan.Errors[0].Message);
            if (string.IsNullOrEmpty(token) || !string.Equals(token, plan.Token, StringComparison.Ordinal))
                throw new InvalidOperationException("资源或选择已经变化，请重新预览后再安装。");
            if (plan.Operations.Count == 0 && plan.Textures.Count == 0 && plan.Assets.Count == 0)
                throw new InvalidOperationException("计划里没有任何要改的内容。");
            var applied = Install(layout, sources, plan.Operations,
                plan.Textures.Select(item => new CatalogOverlayLink(item.Address, item.Source)).ToList(),
                plan.Assets.Select(item => new CatalogOverlayLink(item.Address, item.Source)).ToList());
            applied.Plan = plan;
            return applied;
        }
    }

    private CatalogOverlayApplied Install(AstralGameLayout layout, CatalogOverlaySources sources,
        List<CatalogOverlayOperation> operations, List<CatalogOverlayLink> textures, List<CatalogOverlayLink> assets)
    {
        string catalogPath = layout.CatalogJsonPath;
        byte[] baseline = File.ReadAllBytes(catalogPath);
        string baselineSha = Sha256Bytes(baseline);
        string overlayDir = Path.Combine(layout.GameDirectory, "AstralParty_ModLoader", OverlayDirName);
        string backupDir = Path.Combine(overlayDir, "catalog_backups");
        Directory.CreateDirectory(backupDir);
        string backup = Path.Combine(backupDir, $"catalog-{baselineSha}.json");
        if (!File.Exists(backup)) File.WriteAllBytes(backup, baseline);

        var table = OverlaySkinTable.Parse(sources.SkinBytes);
        foreach (var operation in operations)
            table.ReplaceSkin(operation.HeroId, operation.Target, operation.Source,
                operation.Keep is { Length: > 0 } ? operation.Keep : [3], operation.Group);
        byte[] patchedTable = table.ToBytes();
        if (patchedTable.AsSpan().SequenceEqual(sources.SkinBytes))
            throw new InvalidOperationException("替换后的 Skin 表与原来完全相同，请检查皮肤序号。");

        string skinDir = Path.Combine(overlayDir, "skin_overlay");
        string bundleName = operations.Count == 1
            ? $"gamedata_{operations[0].HeroId}_{operations[0].Target}_from_{operations[0].Source}.bundle"
            : $"gamedata_multi_{operations.Count}.bundle";
        string bundlePath = Path.Combine(skinDir, bundleName);
        WritePatchedTextBundle(sources.GameDataBundlePath, "Skin", patchedTable, bundlePath);
        VerifyPatchedBundle(sources.GameDataBundlePath, bundlePath, patchedTable);

        var catalog = OverlayCatalog.Parse(catalogPath, baseline);
        int tableAsset = FirstTableAssetEntry(catalog);
        int tableBundle = catalog.BundleEntryOf(tableAsset);
        catalog.RedirectBundle(tableBundle, bundlePath);
        var textureEntries = new List<(int Entry, string Inner)>();
        foreach (var link in textures)
        {
            int targetEntry = catalog.AssetEntry(link.Address);
            int sourceEntry = catalog.AssetEntry(link.Source);
            catalog.RedirectAsset(targetEntry, sourceEntry);
            textureEntries.Add((targetEntry, catalog.InternalIds[catalog.Entries[sourceEntry][0]]));
        }
        var assetEntries = new List<(int Entry, string Inner)>();
        foreach (var link in assets)
        {
            int targetEntry = catalog.AssetEntry(link.Address);
            int sourceEntry = catalog.AssetEntry(link.Source);
            catalog.RedirectAsset(targetEntry, sourceEntry);
            assetEntries.Add((targetEntry, catalog.InternalIds[catalog.Entries[sourceEntry][0]]));
        }
        byte[] appliedBytes = catalog.Dump();
        var verify = OverlayCatalog.Parse(catalogPath, appliedBytes);
        verify.VerifyBundle(tableBundle, bundlePath);
        foreach (var (entry, inner) in textureEntries) verify.VerifyAsset(entry, inner);
        foreach (var (entry, inner) in assetEntries) verify.VerifyAsset(entry, inner);
        if (verify.Entries.Count != catalog.Entries.Count || verify.Entries.Count < tableBundle)
            throw new InvalidOperationException("重定向后的 catalog 结构与原目录不一致。");
        string tempCatalog = catalogPath + ".overlay-tmp";
        File.WriteAllBytes(tempCatalog, appliedBytes);
        string appliedSha = Sha256Bytes(appliedBytes);

        var manifest = new CatalogOverlayManifest
        {
            Format = ManifestFormat,
            Version = 1,
            Created = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Catalog = new CatalogOverlayManifestCatalog
            {
                Path = catalogPath, BaselineSha256 = baselineSha, AppliedSha256 = appliedSha, Backup = backup
            },
            SkinBundle = bundlePath,
            Ops = operations,
            Textures = textures,
            Assets = assets
        };
        // 先写清单再替换 catalog：替换前若失败/崩溃，catalog 仍是官方基线、状态显示为已还原，
        // 不会出现“catalog 已打补丁却没有清单/清单过期”而把补丁后的 catalog 当成官方基线备份的情况。
        SaveManifest(layout.GameDirectory, manifest);
        _catalogCache = null;
        try
        {
            File.Move(tempCatalog, catalogPath, overwrite: true);
        }
        catch (Exception)
        {
            try { File.Delete(tempCatalog); } catch (Exception) { }
            throw;
        }
        return new CatalogOverlayApplied
        {
            Installed = true,
            Redirects = 1 + textures.Count + assets.Count,
            Tables = CountTextAssets(bundlePath),
            SkinBundle = bundlePath
        };
    }

    public CatalogOverlayRepairResult Repair(string gameDirectory)
    {
        lock (_gate)
        {
            var layout = AstralGameLayout.TryResolve(gameDirectory)
                ?? throw new InvalidOperationException("未能识别游戏目录，请先在「模组管理」里选择游戏目录。");
            var manifest = LoadManifest(layout.GameDirectory)
                ?? throw new InvalidOperationException("没有安装记录，先做一次身份互换。");
            var status = GetStatus(gameDirectory);
            if (status.State == "reverted")
                return new CatalogOverlayRepairResult { Repaired = false, Reason = "当前已是官方 catalog（已还原），无需重放。" };
            if (status.State != "needs_reapply")
                return new CatalogOverlayRepairResult { Repaired = false, Reason = "catalog 与本地包都没变，无需重放。" };
            if (SpeedhackManager.IsGameRunning())
                throw new InvalidOperationException("请先退出游戏，再重放 catalog 覆盖。");
            string catalogPath = layout.CatalogJsonPath;
            if (File.Exists(catalogPath) && Sha256File(catalogPath) == manifest.Catalog.AppliedSha256)
            {
                var backup = File.ReadAllBytes(manifest.Catalog.Backup);
                if (Sha256Bytes(backup) != manifest.Catalog.BaselineSha256)
                    throw new InvalidOperationException("安装前备份缺失或被修改，无法安全还原。");
                string temp = catalogPath + ".overlay-revert-tmp";
                File.WriteAllBytes(temp, backup);
                _catalogCache = null;
                File.Move(temp, catalogPath, overwrite: true);
            }
            var sources = ResolveSources(gameDirectory);
            ValidateReplayOps(sources, manifest.Ops);
            var applied = Install(layout, sources, manifest.Ops, manifest.Textures, manifest.Assets);
            return new CatalogOverlayRepairResult { Repaired = true, Result = applied };
        }
    }

    /// <summary>
    /// 热更后重放前核对：清单里记录的来源/目标皮肤身份必须和当前 Skin 表同下标处的皮肤一致，
    /// 防止版本更新增删/重排皮肤后把旧下标套到另一条皮肤上。旧清单没有记录皮肤身份时跳过该项。
    /// </summary>
    internal static void ValidateReplayOps(CatalogOverlaySources sources, List<CatalogOverlayOperation> ops)
    {
        foreach (var op in ops)
        {
            if (op.TargetSkinId is null && op.SourceSkinId is null) continue;
            OverlayProtoField heroRow;
            try { (heroRow, _) = sources.Table.FindHero(op.HeroId); }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"热更后的皮肤表里找不到角色 {op.HeroId}，无法安全重放；请点「还原」放弃当前覆盖后重新配置。", ex);
            }
            var skins = sources.Table.Skins(heroRow);
            if (op.Target < 0 || op.Target >= skins.Count || op.Source < 0 || op.Source >= skins.Count)
                throw new InvalidOperationException(
                    $"热更后的皮肤表里角色 {op.HeroId} 的皮肤数量已变化，无法安全重放；请点「还原」放弃当前覆盖后重新配置。");
            bool targetSame = op.TargetSkinId is null || SkinIdentity(skins[op.Target]) == op.TargetSkinId;
            bool sourceSame = op.SourceSkinId is null || SkinIdentity(skins[op.Source]) == op.SourceSkinId;
            if (!targetSame || !sourceSame)
                throw new InvalidOperationException(
                    $"热更后的皮肤表里角色 {op.HeroId} 的皮肤对应关系已变化，无法安全重放；请点「还原」放弃当前覆盖后重新配置。");
        }
    }

    public object Revert(string gameDirectory, bool acceptCurrent = false)
    {
        lock (_gate)
        {
            var layout = AstralGameLayout.TryResolve(gameDirectory)
                ?? throw new InvalidOperationException("未能识别游戏目录，请先在「模组管理」里选择游戏目录。");
            var manifest = LoadManifest(layout.GameDirectory)
                ?? throw new InvalidOperationException("没有安装记录，无法还原。");
            if (SpeedhackManager.IsGameRunning())
                throw new InvalidOperationException("请先退出游戏，再还原 catalog 覆盖。");
            string catalogPath = layout.CatalogJsonPath;
            if (!layout.CatalogJsonExists)
                throw new InvalidOperationException("尚未找到资源目录，请先启动一次游戏，让客户端下载资源。");
            string currentSha = Sha256File(catalogPath);
            bool samePath = SameFullPath(manifest.Catalog.Path, catalogPath);
            if (samePath && currentSha == manifest.Catalog.BaselineSha256)
                return new { reverted = true, catalog = catalogPath, already = true };
            if (!samePath || currentSha != manifest.Catalog.AppliedSha256)
            {
                if (samePath && !acceptCurrent)
                    throw new InvalidOperationException(
                        "catalog 在安装后已被游戏热更改动，旧备份不能安全写回；请先「热更后重放」再还原，或确认放弃当前覆盖（以现有 catalog 作为官方版本，不再写回旧备份）。");
                // 覆盖从未写入当前 catalog（资源版本换了新文件），或用户确认放弃热更后的覆盖：
                // 只把清单收敛为“已还原”，不改动当前 catalog 的任何字节。
                manifest.Catalog.Path = catalogPath;
                manifest.Catalog.BaselineSha256 = currentSha;
                manifest.Catalog.Backup = "";
                SaveManifest(layout.GameDirectory, manifest);
                _catalogCache = null;
                return new { reverted = true, catalog = catalogPath, detached = true };
            }
            string backupPath = manifest.Catalog.Backup;
            if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath))
                throw new InvalidOperationException("安装前备份缺失或被修改，无法安全还原。");
            byte[] backup = File.ReadAllBytes(backupPath);
            if (Sha256Bytes(backup) != manifest.Catalog.BaselineSha256)
                throw new InvalidOperationException("安装前备份缺失或被修改，无法安全还原。");
            string temp = catalogPath + ".overlay-revert-tmp";
            File.WriteAllBytes(temp, backup);
            _catalogCache = null;
            File.Move(temp, catalogPath, overwrite: true);
            if (Sha256File(catalogPath) != manifest.Catalog.BaselineSha256)
                throw new InvalidOperationException("还原后的 catalog 校验失败。");
            return new { reverted = true, catalog = catalogPath };
        }
    }

    // ---------------- bundle 读写 ----------------
    internal static byte[]? ReadTextAsset(string bundlePath, string assetName)
    {
        using var resources = new CharacterUnityResources();
        resources.Load([bundlePath]);
        foreach (var obj in resources.Objects)
        {
            if (obj.Info.TypeId != 49) continue;
            if (obj.Value["m_Name"].AsString != assetName) continue;
            return obj.Value["m_Script"].AsByteArray;
        }
        return null;
    }

    private static Dictionary<string, byte[]> ReadAllTextAssets(string bundlePath)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var resources = new CharacterUnityResources();
        resources.Load([bundlePath]);
        foreach (var obj in resources.Objects)
        {
            if (obj.Info.TypeId != 49) continue;
            result[obj.Value["m_Name"].AsString] = obj.Value["m_Script"].AsByteArray;
        }
        return result;
    }

    private static int CountTextAssets(string bundlePath) => ReadAllTextAssets(bundlePath).Count;

    private static void WritePatchedTextBundle(string sourceBundlePath, string assetName, byte[] newScript, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        string temp = outputPath + ".tmp";
        var manager = new AssetsManager();
        try
        {
            var bundle = manager.LoadBundleFile(sourceBundlePath, unpackIfPacked: true);
            int targetFileIndex = -1;
            AssetsFileInstance? targetFile = null;
            AssetFileInfo? targetInfo = null;
            AssetTypeValueField? targetField = null;
            for (int i = 0; i < bundle.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
            {
                if (!bundle.file.IsAssetsFile(i)) continue;
                var assets = manager.LoadAssetsFileFromBundle(bundle, i, false);
                if (assets is null) continue;
                foreach (var info in assets.file.AssetInfos)
                {
                    if (info.TypeId != 49) continue;
                    var field = manager.GetBaseField(assets, info);
                    if (field["m_Name"].AsString != assetName) continue;
                    if (targetInfo is not null)
                        throw new InvalidOperationException($"官方包里 {assetName} 出现多次，无法安全替换。");
                    targetFileIndex = i;
                    targetFile = assets;
                    targetInfo = info;
                    targetField = field;
                }
            }
            if (targetInfo is null || targetFile is null || targetField is null)
                throw new InvalidOperationException($"官方包里没有 TextAsset {assetName}。");
            targetField["m_Script"].AsByteArray = newScript;
            targetInfo.SetNewData(targetField);
            bundle.file.BlockAndDirInfo.DirectoryInfos[targetFileIndex].SetNewData(targetFile.file);
            using (var stream = File.Create(temp))
                bundle.file.Write(new AssetsFileWriter(stream));
            File.Move(temp, outputPath, overwrite: true);
        }
        finally
        {
            try { manager.UnloadAll(); } catch (IOException) { } catch (InvalidOperationException) { }
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void VerifyPatchedBundle(string originalBundlePath, string patchedBundlePath, byte[] patchedTable)
    {
        var original = ReadAllTextAssets(originalBundlePath);
        var patched = ReadAllTextAssets(patchedBundlePath);
        if (patched.Count != original.Count)
            throw new InvalidOperationException($"重打包后表数量 {patched.Count}，与官方 {original.Count} 不一致。");
        if (!patched.TryGetValue("Skin", out var skin) || !skin.AsSpan().SequenceEqual(patchedTable))
            throw new InvalidOperationException("重打包后目标表内容不一致。");
        foreach (var pair in original)
        {
            if (pair.Key == "Skin") continue;
            if (!patched.TryGetValue(pair.Key, out var other) || !other.AsSpan().SequenceEqual(pair.Value))
                throw new InvalidOperationException($"重打包影响了其它表：{pair.Key}");
        }
    }

    // ---------------- 哈希 / 编码工具 ----------------
    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Sha256Bytes(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Sha256Text(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string Sha1Text(string text) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
