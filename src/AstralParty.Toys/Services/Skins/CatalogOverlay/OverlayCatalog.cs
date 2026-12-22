using System.Buffers.Binary;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AstralParty.Toys.Services.Skins.CatalogOverlay;

internal sealed record OverlayOptions(byte[] Assembly, byte[] ClassName, JsonObject Value);

internal sealed record OverlayBundleRedirect(bool Changed, string Before, string After);

/// <summary>
/// Addressables JSON catalog 的最小重定向补丁（包级 / 资产级），不重排、不重编号。
/// 移植自 JiXingModHelper 的 catalog_bundle_redirect.py：
///   * m_InternalIds 追加、m_ExtraDataString 末尾追加 ABRO、改目标 entry 的两个 int；
///   * keys 与 buckets 原样保留。
/// </summary>
internal sealed class OverlayCatalog
{
    public const int BundleProvider = 0;
    public const int AssetProvider = 1;
    public const string OptionsType = "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions";
    private const int MaxCatalogBytes = 32 * 1024 * 1024;
    private const int MaxBundleBytes = 256 * 1024 * 1024;

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private readonly JsonObject _data;
    private readonly byte[] _rawKeys;
    private readonly byte[] _rawBuckets;
    private readonly List<(int Offset, byte Kind, string? Text, int IntValue)> _keys = [];
    private readonly Dictionary<string, int> _keyIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<int, int[]> _buckets = [];
    private Dictionary<string, int>? _internalIdLookup;
    private byte[] _extra;

    public List<string> InternalIds { get; }
    public List<int[]> Entries { get; }
    public string Path { get; }

    private OverlayCatalog(string path, JsonObject data, byte[] rawKeys, byte[] rawBuckets,
        byte[] rawEntries, byte[] extra)
    {
        Path = path;
        _data = data;
        _rawKeys = rawKeys;
        _rawBuckets = rawBuckets;
        _extra = extra;

        if (!(data["m_InternalIds"] is JsonArray ids)) throw new InvalidOperationException("目录缺少 m_InternalIds。");
        InternalIds = ids.Select(item => item?.GetValue<string>() ?? "").ToList();
        if (InternalIds.Count != ids.Count) throw new InvalidOperationException("目录的 m_InternalIds 不合法。");

        ParseKeys(rawKeys);
        ParseBuckets(rawBuckets);
        Entries = ParseEntries(rawEntries);
    }

    public static OverlayCatalog Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0 || bytes.Length > MaxCatalogBytes)
            throw new InvalidOperationException("目录文件缺失或超过 32 MB。");
        return Parse(path, bytes);
    }

    public static OverlayCatalog Parse(string path, byte[] bytes)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(bytes); }
        catch (JsonException ex) { throw new InvalidOperationException("目录无法解析。", ex); }
        if (node is not JsonObject data) throw new InvalidOperationException("目录不是 JSON 对象。");
        var rawKeys = DecodeSection(data, "m_KeyDataString");
        var rawBuckets = DecodeSection(data, "m_BucketDataString");
        var rawEntries = DecodeSection(data, "m_EntryDataString");
        var rawExtra = DecodeSection(data, "m_ExtraDataString");
        return new OverlayCatalog(path, data, rawKeys, rawBuckets, rawEntries, rawExtra);
    }

    private static byte[] DecodeSection(JsonObject data, string name)
    {
        if (data[name] is not JsonValue value || !value.TryGetValue<string>(out var text) || text.Length == 0)
            throw new InvalidOperationException($"目录字段 {name} 缺失。");
        try { return Convert.FromBase64String(text); }
        catch (FormatException ex) { throw new InvalidOperationException($"目录字段 {name} 编码无效。", ex); }
    }

    private void ParseKeys(byte[] rawKeys)
    {
        if (rawKeys.Length < 4) throw new InvalidOperationException("目录键段被截断。");
        int count = BinaryPrimitives.ReadInt32LittleEndian(rawKeys);
        int cursor = 4;
        for (int i = 0; i < count; i++)
        {
            int offset = cursor;
            if (cursor >= rawKeys.Length) throw new InvalidOperationException("目录键被截断。");
            byte kind = rawKeys[cursor++];
            if (kind == 1)
            {
                if (cursor + 4 > rawKeys.Length) throw new InvalidOperationException("目录键被截断。");
                int intValue = BinaryPrimitives.ReadInt32LittleEndian(rawKeys.AsSpan(cursor));
                cursor += 4;
                _keys.Add((offset, kind, null, intValue));
            }
            else if (kind is 0 or 2)
            {
                if (cursor + 4 > rawKeys.Length) throw new InvalidOperationException("目录键被截断。");
                int size = BinaryPrimitives.ReadInt32LittleEndian(rawKeys.AsSpan(cursor));
                cursor += 4;
                if (size < 0 || cursor + size > rawKeys.Length) throw new InvalidOperationException("目录键被截断。");
                string text = kind == 0
                    ? Encoding.ASCII.GetString(rawKeys, cursor, size)
                    : Encoding.Unicode.GetString(rawKeys, cursor, size);
                cursor += size;
                _keys.Add((offset, kind, text, 0));
                // 与原先线性查找一致：重复文本取第一次出现的下标。
                _keyIndex.TryAdd(text, i);
            }
            else
            {
                throw new InvalidOperationException($"未知的目录键类型 {kind}。");
            }
        }
        if (cursor != rawKeys.Length) throw new InvalidOperationException("目录键段长度不一致。");
    }

    private void ParseBuckets(byte[] rawBuckets)
    {
        if (rawBuckets.Length < 4) throw new InvalidOperationException("目录桶段被截断。");
        int count = BinaryPrimitives.ReadInt32LittleEndian(rawBuckets);
        int cursor = 4;
        for (int i = 0; i < count; i++)
        {
            if (cursor + 8 > rawBuckets.Length) throw new InvalidOperationException("目录桶被截断。");
            int offset = BinaryPrimitives.ReadInt32LittleEndian(rawBuckets.AsSpan(cursor));
            int size = BinaryPrimitives.ReadInt32LittleEndian(rawBuckets.AsSpan(cursor + 4));
            cursor += 8;
            if (size < 0 || cursor + size * 4 > rawBuckets.Length) throw new InvalidOperationException("目录桶被截断。");
            var indexes = new int[size];
            for (int j = 0; j < size; j++)
                indexes[j] = BinaryPrimitives.ReadInt32LittleEndian(rawBuckets.AsSpan(cursor + j * 4));
            cursor += size * 4;
            _buckets[offset] = indexes;
        }
        if (cursor != rawBuckets.Length) throw new InvalidOperationException("目录桶段长度不一致。");
        if (_keys.Count != count) throw new InvalidOperationException("目录键数量与桶数量不一致。");
    }

    private static List<int[]> ParseEntries(byte[] rawEntries)
    {
        if (rawEntries.Length < 4) throw new InvalidOperationException("目录条目段被截断。");
        int count = BinaryPrimitives.ReadInt32LittleEndian(rawEntries);
        if (4 + count * 28 != rawEntries.Length) throw new InvalidOperationException("目录条目段长度不一致。");
        var entries = new List<int[]>(count);
        for (int i = 0; i < count; i++)
        {
            var row = new int[7];
            for (int j = 0; j < 7; j++)
                row[j] = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(4 + i * 28 + j * 4));
            entries.Add(row);
        }
        return entries;
    }

    // ---- 查询 ----
    public int KeyIndex(string value)
    {
        if (_keyIndex.TryGetValue(value, out int index)) return index;
        throw new InvalidOperationException($"目录里没有键 {value}。");
    }

    public List<int> EntriesOf(string key)
    {
        int index = KeyIndex(key);
        int offset = _keys[index].Offset;
        return _buckets.TryGetValue(offset, out var indexes) ? indexes.ToList() : [];
    }

    public List<int> AssetEntries(string address, string? inner = null)
    {
        if (string.IsNullOrEmpty(address)) return [];
        List<int> bucket;
        try { bucket = EntriesOf(address); }
        catch (InvalidOperationException) { return []; }
        return bucket
            .Where(index => Entries[index][1] == AssetProvider)
            .Where(index => inner is null || InternalIds[Entries[index][0]] == inner)
            .ToList();
    }

    public int AssetEntry(string address, string? inner = null)
    {
        var candidates = AssetEntries(address, inner);
        if (candidates.Count != 1)
            throw new InvalidOperationException($"地址 {address} 命中 {candidates.Count} 个资产条目，无法唯一定位。");
        return candidates[0];
    }

    public bool Exists(string address, string? inner = null) => AssetEntries(address, inner).Count == 1;

    public int BundleEntryOf(int entryIndex)
    {
        if (entryIndex < 0 || entryIndex >= Entries.Count) throw new InvalidOperationException("资产条目越界。");
        int dependency = Entries[entryIndex][2];
        if (dependency < 0) throw new InvalidOperationException("该资产条目没有依赖（不是包内资产）。");
        if (dependency >= _keys.Count) throw new InvalidOperationException("资产条目的依赖键越界。");
        int offset = _keys[dependency].Offset;
        if (!_buckets.TryGetValue(offset, out var bucket))
            throw new InvalidOperationException("依赖键没有对应的桶。");
        var bundles = bucket.Where(index => Entries[index][1] == BundleProvider).ToList();
        if (bundles.Count != 1)
            throw new InvalidOperationException($"依赖键命中 {bundles.Count} 个包条目，无法唯一定位。");
        return bundles[0];
    }

    public OverlayOptions Options(int entryIndex)
    {
        if (entryIndex < 0 || entryIndex >= Entries.Count) throw new InvalidOperationException("条目越界。");
        int offset = Entries[entryIndex][4];
        if (offset < 0) throw new InvalidOperationException("该条目没有加载参数。");
        var raw = _extra;
        if (offset >= raw.Length || raw[offset] != 7) throw new InvalidOperationException("加载参数头部不可识别。");
        int cursor = offset + 1;
        if (cursor >= raw.Length) throw new InvalidOperationException("加载参数被截断。");
        int assemblyLength = raw[cursor++];
        if (cursor + assemblyLength > raw.Length) throw new InvalidOperationException("加载参数被截断。");
        byte[] assembly = raw[cursor..(cursor + assemblyLength)];
        cursor += assemblyLength;
        if (cursor >= raw.Length) throw new InvalidOperationException("加载参数被截断。");
        int classLength = raw[cursor++];
        if (cursor + classLength + 4 > raw.Length) throw new InvalidOperationException("加载参数被截断。");
        byte[] className = raw[cursor..(cursor + classLength)];
        cursor += classLength;
        int length = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(cursor));
        cursor += 4;
        if (length <= 0 || cursor + length > raw.Length) throw new InvalidOperationException("加载参数长度无效。");
        if (Encoding.ASCII.GetString(className) != OptionsType)
            throw new InvalidOperationException("不支持的加载参数类型。");
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(Encoding.Unicode.GetString(raw, cursor, length)); }
        catch (JsonException ex) { throw new InvalidOperationException("加载参数不是 JSON。", ex); }
        if (parsed is not JsonObject value) throw new InvalidOperationException("加载参数不是 JSON 对象。");
        return new OverlayOptions(assembly, className, value);
    }

    private static byte[] EncodeOptions(OverlayOptions template, JsonObject value)
    {
        string json = value.ToJsonString(CompactJson);
        byte[] payload = new UnicodeEncoding(false, false).GetBytes(json);
        var output = new List<byte>(payload.Length + 64);
        output.Add(7);
        if (template.Assembly.Length > 255 || template.ClassName.Length > 255)
            throw new InvalidOperationException("加载参数的类型名过长。");
        output.Add((byte)template.Assembly.Length);
        output.AddRange(template.Assembly);
        output.Add((byte)template.ClassName.Length);
        output.AddRange(template.ClassName);
        byte[] length = BitConverter.GetBytes(payload.Length);
        if (!BitConverter.IsLittleEndian) Array.Reverse(length);
        output.AddRange(length);
        output.AddRange(payload);
        return output.ToArray();
    }

    // ---- 补丁 ----
    public OverlayBundleRedirect RedirectBundle(int entryIndex, string bundlePath)
    {
        if (entryIndex < 0 || entryIndex >= Entries.Count)
            throw new InvalidOperationException($"包条目 {entryIndex} 越界。");
        if (Entries[entryIndex][1] != BundleProvider)
            throw new InvalidOperationException("只有包条目可以做包级重定向。");
        string path = CheckBundlePath(bundlePath);
        long size = new FileInfo(path).Length;
        if (size <= 0 || size > MaxBundleBytes) throw new InvalidOperationException("资源包大小无效。");
        string before = InternalIds[Entries[entryIndex][0]];
        if (SamePath(before, path)) return new OverlayBundleRedirect(false, before, before);
        var template = Options(entryIndex);
        var value = (JsonObject)template.Value.DeepClone();
        value["m_Hash"] = "";
        value["m_Crc"] = 0;
        value["m_BundleName"] = System.IO.Path.GetFileName(path);
        value["m_BundleSize"] = size;
        byte[] encoded = EncodeOptions(template, value);
        int extraOffset = _extra.Length;
        _extra = Concat(_extra, encoded);
        InternalIds.Add(path);
        int added = InternalIds.Count - 1;
        _internalIdLookup?.TryAdd(path, added);
        Entries[entryIndex][0] = added;
        Entries[entryIndex][4] = extraOffset;
        return new OverlayBundleRedirect(true, before, path);
    }

    private int IndexOfInternalId(string value)
    {
        if (_internalIdLookup is null)
        {
            var lookup = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < InternalIds.Count; i++) lookup.TryAdd(InternalIds[i], i);
            _internalIdLookup = lookup;
        }
        if (_internalIdLookup.TryGetValue(value, out int existing)) return existing;
        InternalIds.Add(value);
        int added = InternalIds.Count - 1;
        _internalIdLookup[value] = added;
        return added;
    }

    public (string Inner, string SourceInner) RedirectAsset(int target, int source)
    {
        if (target < 0 || target >= Entries.Count || source < 0 || source >= Entries.Count)
            throw new InvalidOperationException("资产条目越界。");
        if (Entries[target][1] != AssetProvider || Entries[source][1] != AssetProvider)
            throw new InvalidOperationException("资产级重定向只支持资产条目。");
        string inner = InternalIds[Entries[source][0]];
        int index = IndexOfInternalId(inner);
        Entries[target][0] = index;
        Entries[target][2] = Entries[source][2];
        Entries[target][3] = Entries[source][3];
        if (Entries[source][4] >= 0) Entries[target][4] = Entries[source][4];
        return (inner, InternalIds[Entries[source][0]]);
    }

    // ---- 校验 ----
    public void VerifyBundle(int entryIndex, string expectedPath)
    {
        var row = Entries[entryIndex];
        string actual = InternalIds[row[0]];
        if (!SamePath(actual, expectedPath))
            throw new InvalidOperationException($"包条目 {entryIndex} 指向 {actual}，不是 {expectedPath}。");
        var options = Options(entryIndex).Value;
        if (!string.Equals(Str(options["m_Hash"]), "", StringComparison.Ordinal) || Num(options["m_Crc"]) != 0)
            throw new InvalidOperationException("包条目的加载参数没有改成本地文件模式。");
        if (!string.Equals(Str(options["m_BundleName"]), System.IO.Path.GetFileName(expectedPath), StringComparison.Ordinal))
            throw new InvalidOperationException("包条目的 m_BundleName 与文件名不一致。");
    }

    public void VerifyAsset(int entryIndex, string expectedInner)
    {
        var row = Entries[entryIndex];
        string actual = InternalIds[row[0]];
        if (actual != expectedInner)
            throw new InvalidOperationException($"资产条目 {entryIndex} 的包内路径是 {actual}，不是 {expectedInner}。");
    }

    public byte[] Dump()
    {
        var ids = new JsonArray();
        foreach (var id in InternalIds) ids.Add(id);
        _data["m_InternalIds"] = ids;
        var entries = new byte[4 + Entries.Count * 28];
        BinaryPrimitives.WriteInt32LittleEndian(entries, Entries.Count);
        for (int i = 0; i < Entries.Count; i++)
            for (int j = 0; j < 7; j++)
                BinaryPrimitives.WriteInt32LittleEndian(entries.AsSpan(4 + i * 28 + j * 4), Entries[i][j]);
        _data["m_EntryDataString"] = Convert.ToBase64String(entries);
        _data["m_KeyDataString"] = Convert.ToBase64String(_rawKeys);
        _data["m_BucketDataString"] = Convert.ToBase64String(_rawBuckets);
        _data["m_ExtraDataString"] = Convert.ToBase64String(_extra);
        return Encoding.UTF8.GetBytes(_data.ToJsonString(CompactJson));
    }

    // ---- 工具 ----
    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(System.IO.Path.GetFullPath(left), System.IO.Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string? Str(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return null;
    }

    private static long? Num(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var number)) return number;
            if (value.TryGetValue<int>(out var intNumber)) return intNumber;
            if (value.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Number
                && element.TryGetInt64(out var elementNumber)) return elementNumber;
        }
        return null;
    }

    private static string CheckBundlePath(string bundlePath)
    {
        if (string.IsNullOrEmpty(bundlePath) || bundlePath.Length > 4096)
            throw new InvalidOperationException("资源包路径无效。");
        if (bundlePath.Any(ch => ch is '\0' or '\r' or '\n' or '{' or '}') || bundlePath.Contains("://", StringComparison.Ordinal))
            throw new InvalidOperationException("资源包路径不能包含控制字符、花括号或协议前缀。");
        if (!System.IO.Path.IsPathFullyQualified(bundlePath))
            throw new InvalidOperationException("资源包必须使用本地绝对路径。");
        if (!bundlePath.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("资源包必须是 .bundle 文件。");
        if (!File.Exists(bundlePath)) throw new InvalidOperationException($"资源包不存在：{bundlePath}");
        return bundlePath;
    }

    private static byte[] Concat(byte[] left, byte[] right)
    {
        var result = new byte[left.Length + right.Length];
        Buffer.BlockCopy(left, 0, result, 0, left.Length);
        Buffer.BlockCopy(right, 0, result, left.Length, right.Length);
        return result;
    }
}
