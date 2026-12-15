using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using XivTreasureParty.Firebase;

namespace XivTreasureParty.Party.Models;

public class PartyMeta
{
    [JsonPropertyName("createdBy")] public string? CreatedBy { get; set; }
    [JsonPropertyName("expiresAt")] public long? ExpiresAt { get; set; }
    [JsonPropertyName("orderLocked")] public bool OrderLocked { get; set; }
}

public class PartyMember
{
    [JsonPropertyName("nickname")] public string Nickname { get; set; } = "";
    [JsonPropertyName("isLeader")] public bool IsLeader { get; set; }
    [JsonPropertyName("lastSeen")] public long? LastSeen { get; set; }
}

public class TreasureCoords
{
    [JsonPropertyName("x")] public float X { get; set; }
    [JsonPropertyName("y")] public float Y { get; set; }
}

public class Treasure
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("coords")] public TreasureCoords Coords { get; set; } = new();
    [JsonPropertyName("mapId")] public int MapId { get; set; }
    [JsonPropertyName("gradeItemId")] public int GradeItemId { get; set; }
    [JsonPropertyName("partySize")] public int PartySize { get; set; }
    [JsonPropertyName("addedBy")] public string? AddedBy { get; set; }
    [JsonPropertyName("addedByNickname")] public string? AddedByNickname { get; set; }
    [JsonPropertyName("addedAt")] public object? AddedAt { get; set; }
    [JsonPropertyName("order")] public int Order { get; set; }
    [JsonPropertyName("completed")] public bool Completed { get; set; }
    [JsonPropertyName("player")] public string? Player { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }

    [JsonIgnore] public string FirebaseKey { get; set; } = "";
}

/// <summary>
/// 伺服器資料的唯一進入點：REST 與串流收到的隊伍資料都在這裡驗過才成為物件，後面的畫面與計算不再檢查。
/// 壞的欄位當成沒有、壞的藏寶圖整筆略過；一筆壞資料不影響其他筆。
/// </summary>
internal static class PartyJson
{
    // 遊戲地圖座標約 1～44；放寬到這裡只為擋掉會讓距離計算溢位的值。
    private const float MaxCoord = 1000f;

    private static readonly long MaxUnixMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public static PartyMeta? ReadMeta(JsonElement node) => node.ValueKind != JsonValueKind.Object ? null : new PartyMeta
    {
        CreatedBy = Text(Child(node, "createdBy")),
        ExpiresAt = UnixMs(Child(node, "expiresAt")),
        OrderLocked = Child(node, "orderLocked").ValueKind == JsonValueKind.True,
    };

    public static Dictionary<string, PartyMember> ReadMembers(JsonElement node)
    {
        var result = new Dictionary<string, PartyMember>();
        foreach (var (key, value) in Children(node))
            if (ReadMember(key, value) is { } m) result[key] = m;
        return result;
    }

    public static Dictionary<string, Treasure> ReadTreasures(JsonElement node)
    {
        var result = new Dictionary<string, Treasure>();
        foreach (var (key, value) in Children(node))
            if (ReadTreasure(key, value) is { } t) result[key] = t;
        return result;
    }

    public static PartyMember? ReadMember(string key, JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            Plugin.Log.Debug($"[Sync] Skipping non-object member value at key={key}, kind={node.ValueKind}");
            return null;
        }
        return new PartyMember
        {
            Nickname = Text(Child(node, "nickname")) ?? "",
            IsLeader = Child(node, "isLeader").ValueKind == JsonValueKind.True,
            LastSeen = UnixMs(Child(node, "lastSeen")),
        };
    }

    public static Treasure? ReadTreasure(string key, JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            // 例如 Firebase 的 .priority 標記或孤立的非物件鍵，直接略過
            Plugin.Log.Debug($"[Sync] Skipping non-object treasure value at key={key}, kind={node.ValueKind}");
            return null;
        }
        try
        {
            var t = node.Deserialize<Treasure>(FirebaseDatabaseClient.JsonOptions)!;
            t.Coords ??= new TreasureCoords();
            if (!(MathF.Abs(t.Coords.X) <= MaxCoord && MathF.Abs(t.Coords.Y) <= MaxCoord))
                throw new JsonException("座標超出範圍");
            t.FirebaseKey = key;
            return t;
        }
        catch (JsonException ex)
        {
            Plugin.Log.Warning($"[Sync] 無法解析藏寶圖 {key}: {ex.Message} raw={node.GetRawText()}");
            return null;
        }
    }

    /// <summary>節點底下的每一筆；Firebase 會把連續整數鍵的節點回成陣列，索引就是鍵。</summary>
    public static IEnumerable<(string Key, JsonElement Value)> Children(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in node.EnumerateObject())
                if (!prop.Name.StartsWith('.')) yield return (prop.Name, prop.Value);
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var item in node.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Null) yield return (i.ToString(), item);
                i++;
            }
        }
    }

    public static JsonElement Child(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var v) ? v : default;

    /// <summary>不是字串，或字串含單邊的代理字元（<c>GetString</c> 會擲）時回 null。</summary>
    public static string? Text(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>伺服器時間（毫秒）；不是數字或超出 <see cref="DateTimeOffset"/> 範圍時回 null。</summary>
    public static long? UnixMs(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var ms) && ms >= 0 && ms <= MaxUnixMs ? ms : null;
}

public static class TreasureFactory
{
    public static Dictionary<string, object?> BuildNewTreasurePayload(
        Treasure treasure, int order, string userId, string nickname)
    {
        return new Dictionary<string, object?>
        {
            ["id"] = treasure.Id,
            ["coords"] = new Dictionary<string, object?>
            {
                ["x"] = treasure.Coords.X,
                ["y"] = treasure.Coords.Y
            },
            ["mapId"] = treasure.MapId,
            ["gradeItemId"] = treasure.GradeItemId,
            ["partySize"] = treasure.PartySize,
            ["addedBy"] = userId,
            ["addedByNickname"] = nickname,
            ["addedAt"] = ServerTimestamp.Instance,
            ["order"] = order,
            ["completed"] = false,
            ["player"] = nickname
        };
    }
}
