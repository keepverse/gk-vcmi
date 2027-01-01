using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Keepverse.VcmiBridge;

public static class VcmiRefusal
{
    public static JsonObject Refused(string code, string message, JsonObject? details = null)
    {
        var refusal = new JsonObject { ["code"] = code, ["message"] = message };
        if (details is not null) refusal["details"] = details;
        return new JsonObject { ["ok"] = false, ["status"] = "refused", ["refusal"] = refusal, ["receipt"] = null };
    }
}

/// <summary>W12 T12.4 propose-only defeat outcome tool core ported from bridge v1/defeat-outcome-tool.mjs.</summary>
public static class VcmiDefeatOutcomeToolCore
{
    static readonly HashSet<string> AllowedTop = new(StringComparer.Ordinal)
        { "requestId", "chatId", "tool", "actor", "defeatEventId", "outcome", "reason" };
    static readonly HashSet<string> Outcomes = new(StringComparer.Ordinal)
        { "respawn_hero", "suspend_map", "end_session" };
    static readonly HashSet<string> Actors = new(StringComparer.Ordinal) { "director", "gm", "llm", "fixture" };
    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool NonEmpty(JsonNode? n) => Str(n) is { } s && s.Trim().Length > 0;

    public static async Task<JsonObject> ProposeAsync(JsonObject? input, Func<JsonObject, string?, Task<JsonObject>>? proposeDefeatOutcome, string? sessionId = null)
    {
        if (input is null) return VcmiRefusal.Refused("invalid_request", "defeat outcome proposal must be an object");
        foreach (var key in input.Select(p => p.Key))
            if (!AllowedTop.Contains(key)) return VcmiRefusal.Refused("invalid_field", $"Unsupported field \"{key}\"");
        if (input.ContainsKey("tool") && Str(input["tool"]) != "propose_defeat_outcome")
            return VcmiRefusal.Refused("unsupported_operation", "Only propose_defeat_outcome is supported");
        if (input.ContainsKey("actor") && !Actors.Contains(Str(input["actor"]) ?? ""))
            return VcmiRefusal.Refused("invalid_field", "actor must be director|gm|llm|fixture");
        if (!NonEmpty(input["requestId"])) return VcmiRefusal.Refused("invalid_request", "requestId is required");
        if (!NonEmpty(input["chatId"])) return VcmiRefusal.Refused("invalid_request", "chatId is required");
        if (!NonEmpty(input["defeatEventId"])) return VcmiRefusal.Refused("invalid_request", "defeatEventId is required");
        var outcome = Str(input["outcome"]);
        if (outcome is null || !Outcomes.Contains(outcome))
            return VcmiRefusal.Refused("invalid_outcome", "outcome must be respawn_hero, suspend_map or end_session");
        if (input.ContainsKey("reason"))
        {
            var reason = Str(input["reason"]);
            if (reason is null || reason.Length > 500)
                return VcmiRefusal.Refused("invalid_field", "reason must be a string up to 500 chars");
        }
        if (proposeDefeatOutcome is null)
            return VcmiRefusal.Refused("defeat_outcome_unavailable", "Hero defeat outcome handler is unavailable");
        var proposal = new JsonObject
        {
            ["requestId"] = Str(input["requestId"])!.Trim(),
            ["chatId"] = Str(input["chatId"])!.Trim(),
            ["defeatEventId"] = Str(input["defeatEventId"])!.Trim(),
            ["outcome"] = outcome,
        };
        if (input.ContainsKey("reason")) proposal["reason"] = Clone(input["reason"]);
        var result = await proposeDefeatOutcome(proposal, sessionId).ConfigureAwait(false);
        var copy = (JsonObject)Clone(result)!;
        copy["tool"] = "propose_defeat_outcome";
        var actor = Str(input["actor"]);
        copy["proposedBy"] = actor == "fixture" ? "fixture" : actor ?? "director";
        return copy;
    }
    static JsonNode? Clone(JsonNode? n) => n is null ? null : JsonNode.Parse(n.ToJsonString());
}

/// <summary>W12 T12.4 propose-only world authoring tool core ported from bridge v1/world-proposal-tool.mjs.</summary>
public static class VcmiWorldProposalToolCore
{
    static readonly HashSet<string> AllowedTop = new(StringComparer.Ordinal)
        { "requestId", "chatId", "expectedRevision", "ops", "tool", "actor" };
    static readonly HashSet<string> AllowedAuthoringOps = new(StringComparer.Ordinal)
    {
        "spawn_object", "remove_object", "move_object", "update_object", "set_hero_army",
        "set_fog", "set_tile_terrain", "set_tile_road", "set_tile_river", "set_tile_flags",
    };
    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool NonEmpty(JsonNode? n) => Str(n) is { } s && s.Trim().Length > 0;
    static int? IntOf(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l) && l <= int.MaxValue) return (int)l;
        return null;
    }

    public static async Task<JsonObject> ProposeAsync(JsonObject? input, Func<JsonObject, string?, Task<JsonObject>>? gateway, string? sessionId = null)
    {
        if (input is null) return VcmiRefusal.Refused("invalid_request", "proposal must be an object");
        foreach (var key in input.Select(p => p.Key))
            if (!AllowedTop.Contains(key)) return VcmiRefusal.Refused("invalid_field", $"Unsupported field \"{key}\"");
        if (input.ContainsKey("tool") && Str(input["tool"]) != "propose_world_patch")
            return VcmiRefusal.Refused("unsupported_operation", "Only propose_world_patch is supported");
        if (input.ContainsKey("actor"))
        {
            var actor = Str(input["actor"]);
            if (actor is not ("director" or "gm" or "llm"))
                return VcmiRefusal.Refused("invalid_field", "actor must be director|gm|llm");
        }
        if (!NonEmpty(input["requestId"])) return VcmiRefusal.Refused("invalid_request", "requestId is required");
        if (!NonEmpty(input["chatId"])) return VcmiRefusal.Refused("invalid_request", "chatId is required");
        if (input["ops"] is not JsonArray ops || ops.Count == 0)
            return VcmiRefusal.Refused("invalid_request", "ops must be a non-empty array");
        foreach (var opNode in ops)
        {
            if (opNode is not JsonObject opObj || Str(opObj["op"]) is not { } opName)
                return VcmiRefusal.Refused("invalid_field", "each op must be an object with a string op");
            if (!AllowedAuthoringOps.Contains(opName))
                return VcmiRefusal.Refused("unsupported_operation", $"Operation \"{opName}\" is not allowed through the GM authoring tool",
                    new JsonObject { ["op"] = opName });
        }
        int? expectedRevision = null;
        if (input.ContainsKey("expectedRevision"))
        {
            expectedRevision = IntOf(input["expectedRevision"]);
            if (expectedRevision is null || expectedRevision < 0)
                return VcmiRefusal.Refused("invalid_field", "expectedRevision must be a non-negative integer");
        }
        if (gateway is null) return VcmiRefusal.Refused("world_not_configured", "World Action Gateway is unavailable");
        var proposal = new JsonObject
        {
            ["requestId"] = Str(input["requestId"])!.Trim(),
            ["action"] = "apply_world_patch",
            ["source"] = "world_sim",
        };
        if (expectedRevision.HasValue) proposal["expectedRevision"] = expectedRevision.Value;
        proposal["payload"] = new JsonObject
        {
            ["chatId"] = Str(input["chatId"])!.Trim(),
            ["ops"] = JsonNode.Parse(ops.ToJsonString()),
        };
        var result = await gateway(proposal, sessionId).ConfigureAwait(false);
        var copy = (JsonObject)JsonNode.Parse(result.ToJsonString())!;
        copy["tool"] = "propose_world_patch";
        copy["proposedBy"] = Str(input["actor"]) ?? "director";
        return copy;
    }
}

public interface IVcmiWorldProjectionPort
{
    Task<JsonObject> EnsureSyncedAsync(string? sessionId, string? chatId);
    Task<JsonObject> ResyncAsync(string? sessionId, string? chatId);
}

public interface IVcmiWorldGatewayPort
{
    Task<JsonObject> ExecuteProposalAsync(JsonObject proposal, string? sessionId);
}

public sealed class VcmiWorldProjectionAdapter : IVcmiWorldProjectionPort
{
    readonly VcmiWorldProjectionCore _core;
    public VcmiWorldProjectionAdapter(VcmiWorldProjectionCore core) => _core = core;
    public Task<JsonObject> EnsureSyncedAsync(string? sessionId, string? chatId) => _core.EnsureSyncedAsync(sessionId, chatId);
    public Task<JsonObject> ResyncAsync(string? sessionId, string? chatId) => _core.ResyncAsync(sessionId, chatId);
}

/// <summary>W12 T12.4 WorldSim -> gateway -> VCMI world producer core ported from bridge v1/world-sim-producer.mjs applyWorldSimEvents.</summary>
public static class VcmiWorldSimProducerCore
{
    public const string DefaultRespawnContentRef = "dss:monster:field_critter";

    static JsonNode? Clone(JsonNode? n) => n is null ? null : JsonNode.Parse(n.ToJsonString());
    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool IsInteger(JsonNode? n)
    {
        if (n is not JsonValue v) return false;
        if (v.TryGetValue<int>(out _) || v.TryGetValue<long>(out _)) return true;
        return v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Floor(d) == d;
    }
    static int IntOf(JsonNode? n) => n is JsonValue v
        ? (v.TryGetValue<int>(out var i) ? i : (v.TryGetValue<long>(out var l) ? (int)l : (v.TryGetValue<double>(out var d) ? (int)d : 0)))
        : 0;

    public static string SanitizeStoryId(JsonNode? value)
    {
        var text = value is null ? "" : (value is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : value.ToString());
        text = Regex.Replace(text, "[^A-Za-z0-9-]", "-");
        text = Regex.Replace(text, "-+", "-").Trim('-');
        if (text.Length > 64) text = text[..64];
        return text.Length == 0 ? "respawn" : text;
    }

    public static async Task<JsonObject> ApplyWorldSimEventsAsync(
        JsonArray? events, string? chatId, string? sessionId, string? tickKey,
        IVcmiWorldGatewayPort? worldGateway, IVcmiWorldProjectionPort? worldProjection,
        string? respawnContentRef = null)
    {
        if (worldGateway is null || worldProjection is null)
            return new JsonObject { ["ok"] = false, ["error"] = "world_gateway_unavailable" };
        if (string.IsNullOrWhiteSpace(chatId))
            return new JsonObject { ["ok"] = false, ["error"] = "chat_id_required" };
        var contentRef = string.IsNullOrWhiteSpace(respawnContentRef) ? DefaultRespawnContentRef : respawnContentRef!.Trim();
        var applied = new JsonArray();
        JsonObject? cachedSnapshot = null;
        JsonObject? snapshotError = null;
        foreach (var eventNode in events ?? new JsonArray())
        {
            if (eventNode is not JsonObject ev || Str(ev["type"]) != "zone.respawn.ready") continue;
            var payload = ev["payload"] as JsonObject;
            var zoneId = Str(payload?["zoneId"]) is { } z && z.Trim().Length > 0 ? z.Trim() : null;
            if (zoneId is null) continue;
            if (cachedSnapshot is null && snapshotError is null)
            {
                var synced = await worldProjection.EnsureSyncedAsync(sessionId, chatId).ConfigureAwait(false);
                if (!(synced["ok"] is JsonValue ov && ov.TryGetValue<bool>(out var syncedOk) && syncedOk))
                    snapshotError = synced["refusal"] as JsonObject ?? new JsonObject { ["code"] = "snapshot_unavailable", ["message"] = "World projection snapshot unavailable" };
                else
                {
                    var fresh = await worldProjection.ResyncAsync(sessionId, chatId).ConfigureAwait(false);
                    if (!(fresh["ok"] is JsonValue fv && fv.TryGetValue<bool>(out var freshOk) && freshOk))
                        snapshotError = fresh["refusal"] as JsonObject ?? new JsonObject { ["code"] = "snapshot_unavailable", ["message"] = "World projection resync failed" };
                    else cachedSnapshot = fresh["snapshot"] as JsonObject;
                }
            }
            if (cachedSnapshot is null)
            {
                applied.Add(new JsonObject
                {
                    ["zoneId"] = zoneId, ["ok"] = false,
                    ["code"] = Str(snapshotError?["code"]) ?? "snapshot_unavailable",
                });
                continue;
            }
            var respawnAt = IsInteger(payload?["respawnAtMinute"]) ? Clone(payload!["respawnAtMinute"]) : JsonValue.Create("tick");
            var storyId = SanitizeStoryId($"respawn-{zoneId}-{(respawnAt is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : respawnAt?.ToString())}");
            var objects = cachedSnapshot["objects"] as JsonArray ?? new JsonArray();
            var existing = objects.OfType<JsonObject>().Any(o => Str(o["storyId"]) == storyId || Str(o["objectKey"]) == storyId);
            if (existing)
            {
                applied.Add(new JsonObject { ["zoneId"] = zoneId, ["storyId"] = storyId, ["ok"] = false, ["skipped"] = true, ["code"] = "already_spawned" });
                continue;
            }
            var occupied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var obj in objects.OfType<JsonObject>())
                if (obj["position"] is JsonObject pos && IsInteger(pos["x"]) && IsInteger(pos["y"]) && IsInteger(pos["z"]))
                    occupied.Add($"{IntOf(pos["x"])},{IntOf(pos["y"])},{IntOf(pos["z"])}");
            JsonObject? tile = null;
            if (cachedSnapshot["tiles"] is JsonArray tiles)
                foreach (var t in tiles.OfType<JsonObject>())
                {
                    if (t["blocked"] is JsonValue bv && bv.TryGetValue<bool>(out var blocked) && blocked) continue;
                    if (t["terrain"] is null) continue;
                    var terrain = Str(t["terrain"]) ?? "";
                    if (terrain is "water" or "rock" or "unknown") continue;
                    if (occupied.Contains($"{IntOf(t["x"])},{IntOf(t["y"])},{IntOf(t["z"])}")) continue;
                    tile = t; break;
                }
            if (tile is null)
            {
                applied.Add(new JsonObject { ["zoneId"] = zoneId, ["storyId"] = storyId, ["ok"] = false, ["code"] = "no_free_tile" });
                continue;
            }
            var x = IntOf(tile["x"]); var y = IntOf(tile["y"]); var zCoord = IntOf(tile["z"]);
            var requestId = $"world-sim:{(!string.IsNullOrWhiteSpace(tickKey) ? tickKey : !string.IsNullOrWhiteSpace(sessionId) ? sessionId : chatId)}:{storyId}";
            var proposal = new JsonObject
            {
                ["requestId"] = requestId,
                ["action"] = "apply_world_patch",
                ["source"] = "world_sim",
                ["payload"] = new JsonObject
                {
                    ["chatId"] = chatId,
                    ["ops"] = new JsonArray(new JsonObject
                    {
                        ["op"] = "spawn_object",
                        ["contentRef"] = contentRef,
                        ["position"] = new JsonObject { ["x"] = x, ["y"] = y, ["z"] = zCoord },
                        ["storyId"] = storyId,
                    }),
                },
            };
            var result = await worldGateway.ExecuteProposalAsync(proposal, sessionId).ConfigureAwait(false);
            var ok = result["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var resultOk) && resultOk;
            applied.Add(new JsonObject
            {
                ["zoneId"] = zoneId,
                ["storyId"] = storyId,
                ["position"] = new JsonObject { ["x"] = x, ["y"] = y, ["z"] = zCoord },
                ["ok"] = ok,
                ["code"] = ok ? null : Str(result["refusal"]?["code"]) ?? "refused",
            });
        }
        return new JsonObject { ["ok"] = true, ["applied"] = applied };
    }
}
