using System.Text.Json;
using AstralParty.Toys.Services.Skins.CatalogOverlay;

namespace AstralParty.Toys;

/// <summary>
/// 「全量覆盖（catalog）」页的消息入口：状态 / 角色皮肤清单 / 计划 / 缩略图 / 安装 / 重放 / 还原。
/// 响应都会带上请求里的 <c>requestId</c>，前端据此丢弃迟到的旧响应。
/// </summary>
public partial class HybridWindow
{
    private readonly CatalogOverlayService _catalogOverlay = new();

    private bool HandleCatalogOverlayMessage(string? type, JsonElement root)
    {
        switch (type)
        {
            case "catalogOverlayStatus":
            case "catalogOverlayCatalog":
            case "catalogOverlayPlan":
            case "catalogOverlayThumbs":
            case "catalogOverlayApply":
            case "catalogOverlayRepair":
            case "catalogOverlayRevert":
                HandleCatalogOverlay(type, root);
                return true;
            default:
                return false;
        }
    }

    private void HandleCatalogOverlay(string type, JsonElement root)
    {
        string? requestId = root.TryGetProperty("requestId", out var requestElement)
            && requestElement.ValueKind == JsonValueKind.String
            ? requestElement.GetString() : null;
        try
        {
            string game = RequireModGameDirectory();
            switch (type)
            {
                case "catalogOverlayStatus":
                    Post(new
                    {
                        type = "catalogOverlayStatus", requestId, payload = _catalogOverlay.GetStatus(game)
                    });
                    break;
                case "catalogOverlayCatalog":
                    Post(new
                    {
                        type = "catalogOverlayCatalog", requestId, payload = _catalogOverlay.GetCatalog(game)
                    });
                    break;
                case "catalogOverlayPlan":
                    Post(new
                    {
                        type = "catalogOverlayPlan",
                        requestId,
                        payload = _catalogOverlay.GetPlan(game, ReadCatalogOverlayRows(root))
                    });
                    break;
                case "catalogOverlayThumbs":
                {
                    var addresses = new List<string>();
                    if (root.TryGetProperty("addresses", out var array) && array.ValueKind == JsonValueKind.Array)
                        addresses.AddRange(array.EnumerateArray().Select(item => item.GetString() ?? ""));
                    Post(new
                    {
                        type = "catalogOverlayThumbs",
                        requestId,
                        payload = _catalogOverlay.GetThumbnails(game, addresses.ToArray())
                    });
                    break;
                }
                case "catalogOverlayApply":
                {
                    string token = root.TryGetProperty("token", out var tokenElement)
                        ? tokenElement.GetString() ?? "" : "";
                    var result = _catalogOverlay.Apply(game, ReadCatalogOverlayRows(root), token);
                    Post(new { type = "catalogOverlayApplied", requestId, payload = result });
                    Post(new { type = "catalogOverlayStatus", payload = _catalogOverlay.GetStatus(game) });
                    break;
                }
                case "catalogOverlayRepair":
                    Post(new
                    {
                        type = "catalogOverlayRepaired", requestId, payload = _catalogOverlay.Repair(game)
                    });
                    Post(new { type = "catalogOverlayStatus", payload = _catalogOverlay.GetStatus(game) });
                    break;
                case "catalogOverlayRevert":
                    Post(new
                    {
                        type = "catalogOverlayReverted", requestId, payload = _catalogOverlay.Revert(game)
                    });
                    Post(new { type = "catalogOverlayStatus", payload = _catalogOverlay.GetStatus(game) });
                    break;
            }
        }
        catch (Exception ex)
        {
            Post(new { type = "catalogOverlayError", requestId, message = "catalog 覆盖操作失败：" + ex.Message });
        }
    }

    private static List<CatalogOverlayRow> ReadCatalogOverlayRows(JsonElement root)
    {
        var rows = new List<CatalogOverlayRow>();
        if (!root.TryGetProperty("rows", out var rowsElement) || rowsElement.ValueKind != JsonValueKind.Array)
            return rows;
        foreach (var item in rowsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("行数据格式不正确。");
            int heroId = ReadOverlayInt(item, "heroId");
            int target = ReadOverlayInt(item, "target");
            int source = ReadOverlayInt(item, "source");
            int[] textures = CatalogOverlayService.TextureFields;
            if (item.TryGetProperty("textures", out var textureElement) && textureElement.ValueKind != JsonValueKind.Null)
            {
                if (textureElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("贴图勾选项必须是列表。");
                var wanted = textureElement.EnumerateArray().Select(element => element.GetInt32()).ToHashSet();
                textures = CatalogOverlayService.TextureFields.Where(wanted.Contains).ToArray();
            }
            bool walk = !item.TryGetProperty("walk", out var walkElement) || walkElement.ValueKind != JsonValueKind.False;
            rows.Add(new CatalogOverlayRow(heroId, target, source, textures, walk));
        }
        return rows;
    }

    private static int ReadOverlayInt(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value)) throw new InvalidOperationException("行里缺少角色或皮肤序号。");
        try { return value.GetInt32(); }
        catch (FormatException) { throw new InvalidOperationException("行里的角色或皮肤序号不是数字。"); }
        catch (InvalidOperationException) { throw new InvalidOperationException("行里的角色或皮肤序号不是数字。"); }
    }
}
