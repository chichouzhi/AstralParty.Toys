using System.Text;

namespace AstralParty.Toys.Services.Skins.CatalogOverlay;

/// <summary>
/// 保序 protobuf 树：只认识线型 0/1/2/5；未修改的字段原样输出。
/// 移植自 JiXingModHelper 的 skin_table.py —— 用来把一条皮肤记录整条换成另一条，同时保持其余字节不变。
/// </summary>
internal sealed class OverlayProtoField
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public int Number { get; }
    public int Wire { get; }
    public byte[] Raw { get; set; }
    public byte[] Payload { get; set; }
    public long Value { get; set; }
    public OverlayProtoMessage? Message { get; set; }
    public bool Changed { get; set; }

    public OverlayProtoField(int number, int wire, byte[] raw, byte[] payload, long value = 0)
    {
        Number = number;
        Wire = wire;
        Raw = raw;
        Payload = payload;
        Value = value;
    }

    public OverlayProtoMessage GetChild(int depth = 0)
    {
        if (Wire != 2) throw new InvalidDataException($"字段 {Number} 不是子消息。");
        if (Message is null)
        {
            if (depth > 24) throw new InvalidDataException("protobuf 嵌套过深。");
            Message = OverlayProtoMessage.Parse(Payload, depth + 1);
        }
        return Message;
    }

    public string AsText()
    {
        if (Wire != 2) throw new InvalidDataException($"字段 {Number} 不是字符串。");
        try { return StrictUtf8.GetString(Payload); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"字段 {Number} 不是 UTF-8 字符串。", ex); }
    }

    public byte[] Encode()
    {
        if (Message is not null && Message.Changed)
        {
            Payload = Message.Encode();
            return Concat(OverlayProtoMessage.Varint((ulong)((Number << 3) | 2)),
                OverlayProtoMessage.Varint((ulong)Payload.Length), Payload);
        }
        if (Changed)
        {
            if (Wire == 2)
                return Concat(OverlayProtoMessage.Varint((ulong)((Number << 3) | 2)),
                    OverlayProtoMessage.Varint((ulong)Payload.Length), Payload);
            return Concat(OverlayProtoMessage.Varint((ulong)((Number << 3) | Wire)), Payload);
        }
        return Raw;
    }

    public OverlayProtoField Clone() => new(Number, Wire, (byte[])Raw.Clone(), (byte[])Payload.Clone(), Value)
    {
        Changed = Changed,
        Message = Message?.Clone()
    };

    private static byte[] Concat(params byte[][] parts)
    {
        int total = 0;
        foreach (var part in parts) total += part.Length;
        var result = new byte[total];
        int offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }
}

internal sealed class OverlayProtoMessage
{
    private const int MaxDepth = 24;
    private const int MaxBytes = 8 * 1024 * 1024;

    public List<OverlayProtoField> Fields { get; } = [];

    public bool Changed => Fields.Any(f => f.Changed || (f.Message is not null && f.Message.Changed));

    public static OverlayProtoMessage Parse(byte[] data, int depth = 0)
    {
        if (depth > MaxDepth) throw new InvalidDataException("protobuf 嵌套过深。");
        if (data.Length > MaxBytes) throw new InvalidDataException("表格字段超出允许大小。");
        var result = new OverlayProtoMessage();
        int cursor = 0;
        int total = data.Length;
        while (cursor < total)
        {
            int start = cursor;
            var (key, afterKey) = ReadVarint(data, cursor);
            cursor = afterKey;
            int number = (int)(key >> 3);
            int wire = (int)(key & 7);
            if (number == 0) throw new InvalidDataException("protobuf 字段号为 0。");
            if (wire == 0)
            {
                int valueStart = cursor;
                var (value, afterValue) = ReadVarint(data, cursor);
                cursor = afterValue;
                result.Fields.Add(new OverlayProtoField(number, wire, data[start..cursor],
                    data[valueStart..cursor], unchecked((long)value)));
            }
            else if (wire == 1)
            {
                if (cursor + 8 > total) throw new InvalidDataException("protobuf 64 位字段被截断。");
                var payload = data[cursor..(cursor + 8)];
                cursor += 8;
                result.Fields.Add(new OverlayProtoField(number, wire, data[start..cursor], payload,
                    unchecked((long)BitConverter.ToUInt64(payload, 0))));
            }
            else if (wire == 5)
            {
                if (cursor + 4 > total) throw new InvalidDataException("protobuf 32 位字段被截断。");
                var payload = data[cursor..(cursor + 4)];
                cursor += 4;
                result.Fields.Add(new OverlayProtoField(number, wire, data[start..cursor], payload,
                    BitConverter.ToUInt32(payload, 0)));
            }
            else if (wire == 2)
            {
                var (length, afterLength) = ReadVarint(data, cursor);
                cursor = afterLength;
                if (length > (ulong)(total - cursor)) throw new InvalidDataException("protobuf 长度前缀字段被截断。");
                int size = (int)length;
                var payload = data[cursor..(cursor + size)];
                cursor += size;
                result.Fields.Add(new OverlayProtoField(number, wire, data[start..cursor], payload));
            }
            else
            {
                throw new InvalidDataException($"不支持 protobuf 线型 {wire}。");
            }
        }
        return result;
    }

    public List<OverlayProtoField> Select(int number) => Fields.Where(f => f.Number == number).ToList();

    public OverlayProtoField Require(int number) =>
        Fields.FirstOrDefault(f => f.Number == number) ?? throw new InvalidDataException($"缺少字段 {number}。");

    public OverlayProtoField One(int number)
    {
        var found = Select(number);
        if (found.Count != 1) throw new InvalidDataException($"字段 {number} 应出现一次，实际 {found.Count} 次。");
        return found[0];
    }

    public byte[] Encode()
    {
        using var stream = new MemoryStream();
        foreach (var field in Fields)
        {
            var bytes = field.Encode();
            stream.Write(bytes);
        }
        return stream.ToArray();
    }

    public OverlayProtoMessage Clone()
    {
        var copy = new OverlayProtoMessage();
        foreach (var field in Fields) copy.Fields.Add(field.Clone());
        return copy;
    }

    public static byte[] Varint(ulong value)
    {
        var output = new List<byte>(10);
        while (true)
        {
            byte current = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) output.Add((byte)(current | 0x80));
            else
            {
                output.Add(current);
                return output.ToArray();
            }
        }
    }

    private static (ulong Value, int Next) ReadVarint(byte[] data, int offset)
    {
        ulong value = 0;
        int shift = 0;
        int start = offset;
        while (true)
        {
            if (offset >= data.Length || offset - start >= 10)
                throw new InvalidDataException("protobuf 变长整数被截断或过长。");
            byte current = data[offset++];
            value |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0) return (value, offset);
            shift += 7;
        }
    }
}

internal sealed record OverlaySkinEntry(int Index, OverlayProtoField Field)
{
    public OverlayProtoMessage Message => Field.GetChild();

    /// <summary>字段号 → 文本（只取可解码为 UTF-8 的长度前缀字段，与 Python 版一致）。</summary>
    public Dictionary<int, string> AssetNames()
    {
        var names = new Dictionary<int, string>();
        foreach (var item in Message.Fields)
        {
            if (item.Wire != 2) continue;
            try { names[item.Number] = item.AsText(); }
            catch (InvalidDataException) { }
        }
        return names;
    }

    public Dictionary<int, List<string>> TextSequence()
    {
        var grouped = new Dictionary<int, List<string>>();
        foreach (var item in Message.Fields)
        {
            if (item.Wire != 2) continue;
            try
            {
                if (!grouped.TryGetValue(item.Number, out var list)) grouped[item.Number] = list = [];
                list.Add(item.AsText());
            }
            catch (InvalidDataException) { }
        }
        return grouped;
    }
}

internal sealed record OverlayReplaceReport(
    int HeroId,
    int Target,
    int Source,
    int[] Keep,
    int FieldsBefore,
    int FieldsAfter,
    Dictionary<int, (List<string>? Before, List<string>? After)> Changed);

/// <summary><c>Skin</c> 配置表：root.1 = 角色行（按 heroId），root.2 = 皮肤组；两者都按 heroId 定位。</summary>
internal sealed class OverlaySkinTable
{
    public OverlayProtoMessage Message { get; }

    private OverlaySkinTable(OverlayProtoMessage message) => Message = message;

    public static OverlaySkinTable Parse(byte[] data)
    {
        if (data.Length == 0) throw new InvalidDataException("皮肤表为空。");
        return new OverlaySkinTable(OverlayProtoMessage.Parse(data));
    }

    public byte[] ToBytes() => Message.Encode();

    public List<OverlayProtoField> HeroRows() => Message.Select(1);

    public static int HeroId(OverlayProtoField row) => checked((int)row.GetChild().Require(1).Value);

    public (OverlayProtoField Row, OverlayProtoField Group) FindHero(int heroId)
    {
        var rows = new List<OverlayProtoField>();
        foreach (var row in HeroRows())
        {
            try { if (HeroId(row) == heroId) rows.Add(row); }
            catch (InvalidDataException) { }
        }
        var groups = new List<OverlayProtoField>();
        foreach (var group in Message.Select(2))
        {
            try { if (group.GetChild().Require(1).Value == heroId) groups.Add(group); }
            catch (InvalidDataException) { }
        }
        if (rows.Count != 1 || groups.Count != 1)
            throw new InvalidOperationException($"heroId={heroId} 的角色行或皮肤组数量异常（行 {rows.Count}，组 {groups.Count}）。");
        return (rows[0], groups[0]);
    }

    public List<OverlaySkinEntry> Skins(OverlayProtoField heroRow) => Enumerate(heroRow.GetChild().Select(2));

    public List<OverlaySkinEntry> GroupSkins(OverlayProtoField groupField)
    {
        var inner = groupField.GetChild().Require(2).GetChild();
        return Enumerate(inner.Select(2));
    }

    private static List<OverlaySkinEntry> Enumerate(List<OverlayProtoField> fields) =>
        fields.Select((field, index) => new OverlaySkinEntry(index, field)).ToList();

    public OverlayReplaceReport ReplaceSkin(int heroId, int targetIndex, int sourceIndex, int[] keep, bool group = false)
    {
        var (row, groupField) = FindHero(heroId);
        var holder = group ? GroupSkins(groupField) : Skins(row);
        if (targetIndex < 0 || targetIndex >= holder.Count || sourceIndex < 0 || sourceIndex >= holder.Count)
            throw new InvalidOperationException($"皮肤序号越界：目标 {targetIndex}、来源 {sourceIndex}，共 {holder.Count} 条。");
        var target = holder[targetIndex];
        var source = holder[sourceIndex];
        var before = target.TextSequence();
        var after = source.TextSequence();
        if (after.Count == 0) throw new InvalidOperationException("来源皮肤没有任何资源字段。");
        var merged = MergeMessage(target.Message, source.Message, keep);
        var payload = merged.Encode();
        if (payload.Length == 0) throw new InvalidOperationException("替换后的皮肤记录为空。");
        target.Field.Payload = payload;
        target.Field.Message = null;
        target.Field.Changed = true;
        var changed = new Dictionary<int, (List<string>? Before, List<string>? After)>();
        foreach (var number in before.Keys.Union(after.Keys).OrderBy(item => item))
        {
            before.TryGetValue(number, out var left);
            after.TryGetValue(number, out var right);
            bool same = (left is null) == (right is null)
                && (left is null || left.SequenceEqual(right!));
            if (!same) changed[number] = (left, right);
        }
        return new OverlayReplaceReport(heroId, targetIndex, sourceIndex, keep,
            before.Count, merged.Fields.Count, changed);
    }

    private static OverlayProtoMessage MergeMessage(OverlayProtoMessage target, OverlayProtoMessage source, int[] keep)
    {
        var merged = source.Clone();
        foreach (var number in keep)
        {
            var replacements = target.Fields.Where(f => f.Number == number).Select(f => f.Clone()).ToList();
            if (replacements.Count == 0) continue;
            var positions = new List<int>();
            for (int i = 0; i < merged.Fields.Count; i++)
                if (merged.Fields[i].Number == number) positions.Add(i);
            if (positions.Count > 0)
            {
                merged.Fields.RemoveAt(positions[0]);
                merged.Fields.InsertRange(positions[0], replacements);
            }
            else
            {
                merged.Fields.Add(replacements[0]);
            }
        }
        return merged;
    }
}
