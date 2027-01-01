using System.Text.Json.Nodes;
using FusionRpg.Core.Content;
using FusionRpg.Core.Cultivation;

namespace Keepverse.VcmiBridge;

/// <summary>
/// W12 T12.4 deterministic qi adventure-map layer ported from Story Teller
/// bridge v1/map-layers.mjs. Reuses gk-core QiField (world-forge) and
/// QiAvailability (cultivation host) as single formula owners; only bridge
/// manifest/terrain tag/frame projection lives here. Host store refresh/view
/// wiring stays Story Teller shell/gk-web.
/// </summary>
public static class VcmiMapLayersCore
{
    public const string QiLayerId = "qi";
    public static readonly IReadOnlyDictionary<string, string[]> TerrainTagsMap =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["water"] = new[] { "water" }, ["swamp"] = new[] { "swamp" }, ["sand"] = new[] { "desert" },
            ["lava"] = new[] { "volcanic" }, ["rough"] = new[] { "mountain" }, ["rock"] = new[] { "mountain" },
            ["subterranean"] = new[] { "mountain" },
        };

    public static JsonObject QiLayerManifest => new()
    {
        ["id"] = QiLayerId, ["version"] = 1, ["ownerSystem"] = "cultivation", ["labelKey"] = "map.layer.qi",
        ["group"] = "Cultivation", ["kind"] = "field", ["render"] = "bands", ["sourceId"] = "qi-field",
        ["priority"] = 10, ["tint"] = "#7dd3fc", ["zoomMin"] = 0, ["zoomMax"] = 99, ["order"] = 10,
        ["legend"] = new JsonArray(
            new[] { "absent", "barren", "thin", "ordinary", "rich", "blessed" }
            .Select(b => (JsonNode?)new JsonObject { ["band"] = b, ["labelKey"] = $"qi.density.{b}" }).ToArray()),
        ["defaultVisible"] = true,
    };

    public static JsonArray MapLayerCatalog => new() { QiLayerManifest };

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static double? Num(JsonNode? n)
    {
        if (n is null) return null;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : null;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var p) && double.IsFinite(p)) return p;
        }
        return null;
    }
    static int IntOf(JsonNode? n, int fallback = 0) =>
        Num(n) is { } d ? (int)Math.Floor(d) : fallback;

    public static string[] TerrainTagsForVcmiTerrain(JsonNode? terrain)
    {
        var key = (Str(terrain) ?? "").Trim().ToLowerInvariant();
        return TerrainTagsMap.TryGetValue(key, out var tags) ? tags : Array.Empty<string>();
    }

    public static uint QiMapSeed(JsonObject? snapshot, int level = 0)
    {
        var text = Str(snapshot?["mapRef"]) ?? Str(snapshot?["mapId"]) ?? Str(snapshot?["sceneId"]) ?? "default-map";
        unchecked
        {
            return (QiField.QiSeedFromString(text) + (uint)(level * 131)) & 0xffffffffu;
        }
    }

    static (int Width, int Height) MapDimensions(JsonObject? snapshot)
    {
        var width = 0; var height = 0;
        if (snapshot?["tiles"] is JsonArray tiles)
            foreach (var t in tiles.OfType<JsonObject>())
            {
                var x = Num(t["x"]); var y = Num(t["y"]);
                if (x.HasValue) width = Math.Max(width, (int)Math.Floor(x.Value) + 1);
                if (y.HasValue) height = Math.Max(height, (int)Math.Floor(y.Value) + 1);
            }
        return (width, height);
    }

    public static string? QiFieldBandAt(JsonObject? snapshot, JsonNode? tileNode)
    {
        if (tileNode is not JsonObject tile) return null;
        var (width, height) = MapDimensions(snapshot);
        if (width <= 0 || height <= 0) return null;
        var x = Num(tile["x"]); var y = Num(tile["y"]); var z = IntOf(tile["z"], 0);
        if (!x.HasValue || !y.HasValue) return null;
        return QiField.CellAt(new QiFieldCellInput(
            QiMapSeed(snapshot, z), (int)x.Value, (int)y.Value, width, height,
            TerrainTags: TerrainTagsForVcmiTerrain(tile["terrain"]))).Band;
    }

    public static string? HeroQiFieldBand(JsonObject? snapshot)
    {
        if (snapshot?["heroes"] is not JsonArray heroes || heroes.Count == 0) return null;
        var hero = heroes[0] as JsonObject;
        if (hero?["position"] is not JsonObject pos) return null;
        if (snapshot?["tiles"] is not JsonArray tiles) return null;
        var px = Num(pos["x"]); var py = Num(pos["y"]); var pz = Num(pos["z"]);
        foreach (var entry in tiles.OfType<JsonObject>())
        {
            var ex = Num(entry["x"]); var ey = Num(entry["y"]); var ez = Num(entry["z"]);
            if (px.HasValue && ex.HasValue && py.HasValue && ey.HasValue && pz.HasValue && ez.HasValue
                && px.Value == ex.Value && py.Value == ey.Value && pz.Value == ez.Value)
                return QiFieldBandAt(snapshot, entry);
        }
        return null;
    }

    public static JsonObject ComputeQiLayerFrame(JsonObject? options)
    {
        var snapshot = options?["snapshot"] as JsonObject;
        var geometry = options?["geometry"] as JsonObject ?? new JsonObject();
        var stock = options?["stock"];
        var capacity = options?["capacity"];
        var maxCells = IntOf(options?["maxCells"], 8192);
        var tiles = snapshot?["tiles"] as JsonArray ?? new JsonArray();
        var level = IntOf(geometry["level"], 0);
        var visibleX = IntOf(geometry["visibleX"], 0);
        var visibleY = IntOf(geometry["visibleY"], 0);
        var visibleW = IntOf(geometry["visibleW"], 0);
        var visibleH = IntOf(geometry["visibleH"], 0);
        var hasViewport = visibleW > 0 && visibleH > 0;
        var (width, height) = MapDimensions(snapshot);
        var seed = QiMapSeed(snapshot, level);
        var stockNum = Num(stock);
        var capNum = Num(capacity);
        var hasStock = stockNum.HasValue && capNum.HasValue && capNum.Value > 0;
        var cells = new List<(double X, double Y, int Z, string Band)>();
        foreach (var tile in tiles.OfType<JsonObject>())
        {
            var x = Num(tile["x"]); var y = Num(tile["y"]); var z = IntOf(tile["z"], 0);
            if (!x.HasValue || !y.HasValue || z != level) continue;
            if (hasViewport && (x.Value < visibleX || y.Value < visibleY || x.Value >= visibleX + visibleW || y.Value >= visibleY + visibleH)) continue;
            if (width <= 0 || height <= 0) continue;
            var fieldBand = QiField.CellAt(new QiFieldCellInput(
                seed, (int)x.Value, (int)y.Value, width, height,
                TerrainTags: TerrainTagsForVcmiTerrain(tile["terrain"]))).Band;
            var band = hasStock ? QiAvailability.EffectiveQiBand(fieldBand, stockNum!.Value, capNum!.Value) : fieldBand;
            cells.Add((x.Value, y.Value, z, band));
            if (cells.Count >= maxCells) break;
        }
        cells.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        var cellNodes = new JsonArray(cells.Select(c => (JsonNode?)new JsonObject
        {
            ["x"] = c.X, ["y"] = c.Y, ["z"] = c.Z, ["band"] = c.Band,
        }).ToArray());
        JsonNode? heroTile = null;
        if (snapshot?["heroes"] is JsonArray heroes && heroes.Count > 0 && heroes[0] is JsonObject hero
            && hero["position"] is JsonObject pos)
        {
            var heroZ = IntOf(pos["z"], 0);
            var px = Num(pos["x"]); var py = Num(pos["y"]);
            if (px.HasValue && py.HasValue && heroZ == level)
                heroTile = new JsonObject { ["x"] = px.Value, ["y"] = py.Value, ["z"] = heroZ };
        }
        var revision = Num(snapshot?["revision"]) ?? 0;
        return new JsonObject
        {
            ["layerId"] = QiLayerId,
            ["revision"] = revision,
            ["viewport"] = new JsonObject
            {
                ["level"] = level, ["visibleX"] = visibleX, ["visibleY"] = visibleY,
                ["visibleW"] = visibleW, ["visibleH"] = visibleH,
            },
            ["width"] = width,
            ["height"] = height,
            ["cells"] = cellNodes,
            ["heroTile"] = heroTile,
        };
    }
}

/// <summary>
/// W12 T12.4 deterministic Keepverse marked-loot tile selection/probe ported
/// from bridge v1/keepverse-marked-loot.mjs. HTTP profile check and world
/// gateway patch execution remain host shell/gk-vcmi port composition.
/// </summary>
public static class VcmiMarkedLootCore
{
    public const string KeepverseMarkedLootContentRef = "dss:object:tome-of-earth";
    public const string KeepverseMarkedLootStoryId = "keepverse-marked-loot";

    static JsonObject? Obj(JsonNode? n) => n as JsonObject;
    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool IsInteger(JsonNode? n)
    {
        if (n is not JsonValue v) return false;
        if (v.TryGetValue<int>(out _) || v.TryGetValue<long>(out _)) return true;
        return v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Floor(d) == d;
    }
    static int Int(JsonNode? n) => n is JsonValue v
        ? (v.TryGetValue<int>(out var i) ? i : (v.TryGetValue<long>(out var l) ? (int)l : (v.TryGetValue<double>(out var d) ? (int)d : 0)))
        : 0;
    static string Key(int x, int y, int z) => $"{x},{y},{z}";

    public static JsonObject? PickKeepverseLootTile(JsonObject? snapshot)
    {
        var heroes = snapshot?["heroes"] as JsonArray;
        var hero = heroes?.Count > 0 ? heroes[0] as JsonObject : null;
        var start = hero?["position"] as JsonObject;
        if (start is null || !IsInteger(start["x"]) || !IsInteger(start["y"]) || !IsInteger(start["z"])) return null;
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        if (snapshot?["objects"] is JsonArray objects)
            foreach (var obj in objects.OfType<JsonObject>())
                if (obj["position"] is JsonObject pos && IsInteger(pos["x"]) && IsInteger(pos["y"]) && IsInteger(pos["z"]))
                    occupied.Add(Key(Int(pos["x"]), Int(pos["y"]), Int(pos["z"])));
        var hx = Int(start["x"]); var hy = Int(start["y"]); var hz = Int(start["z"]);
        occupied.Add(Key(hx, hy, hz));
        var tiles = snapshot?["tiles"] as JsonArray ?? new JsonArray();
        var candidates = new List<(JsonObject Node, int X, int Y, int Z, int Dist)>();
        foreach (var entry in tiles.OfType<JsonObject>())
        {
            if (entry["blocked"] is JsonValue bv && bv.TryGetValue<bool>(out var blocked) && blocked) continue;
            if (entry["terrain"] is null) continue;
            if (!IsInteger(entry["z"]) || Int(entry["z"]) != hz) continue;
            var terrain = Str(entry["terrain"]) ?? "";
            if (terrain is "water" or "rock" or "unknown") continue;
            if (!IsInteger(entry["x"]) || !IsInteger(entry["y"])) continue;
            var x = Int(entry["x"]); var y = Int(entry["y"]); var z = Int(entry["z"]);
            if (occupied.Contains(Key(x, y, z))) continue;
            candidates.Add((entry, x, y, z, Math.Abs(x - hx) + Math.Abs(y - hy)));
        }
        var best = candidates.OrderBy(c => c.Dist).ThenBy(c => c.X).ThenBy(c => c.Y).FirstOrDefault();
        if (best.Node is null) return null;
        return new JsonObject { ["x"] = best.X, ["y"] = best.Y, ["z"] = best.Z, ["dist"] = best.Dist };
    }

    public static bool SnapshotHasMarkedLoot(JsonObject? snapshot)
    {
        if (snapshot?["objects"] is not JsonArray objects) return false;
        return objects.OfType<JsonObject>().Any(obj =>
            (obj["rpgItem"] is JsonValue rv && rv.TryGetValue<bool>(out var flag) && flag)
            || Str(obj["storyId"]) == KeepverseMarkedLootStoryId
            || Str(obj["objectKey"]) == KeepverseMarkedLootStoryId);
    }
}
