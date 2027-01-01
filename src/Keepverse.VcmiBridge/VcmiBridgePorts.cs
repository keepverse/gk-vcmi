using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FusionRpg.Contracts;

namespace Keepverse.VcmiBridge;

public sealed record VcmiMapContext(string MapInstanceId, string ChatSessionId, string MapRef, string State);

/// <summary>Host-supplied canonical map-context lookup (GameFlow owner stays in gk-core).</summary>
public interface IVcmiMapContextSource
{
    Task<ReadResult<VcmiMapContext>> ResolveAsync(MapObservationQuery query);
}

public static class VcmiPositionParser
{
    public static GridPosition? Parse(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            static int? Int(JsonNode? n) => n is JsonValue v
                ? (v.TryGetValue<int>(out var i) ? i : (v.TryGetValue<long>(out var l) ? (int)l : (v.TryGetValue<double>(out var d) && Math.Floor(d) == d ? (int)d : null)))
                : null;
            var x = Int(o["x"]); var y = Int(o["y"]); var z = Int(o["z"]);
            return x.HasValue && y.HasValue ? new GridPosition(x.Value, y.Value, z) : null;
        }
        if (node is JsonValue sv && sv.TryGetValue<string>(out var text))
        {
            var m = System.Text.RegularExpressions.Regex.Match(text.Trim(),
                @"^\((-?\d+)\s+(-?\d+)\s+(-?\d+)\)(?:,|$)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var x)
                && int.TryParse(m.Groups[2].Value, out var y)
                && int.TryParse(m.Groups[3].Value, out var z))
                return new GridPosition(x, y, z);
        }
        return null;
    }
}

/// <summary>
/// W12 T12.3/T12.4 gk-vcmi implementations of the W9 optional bridge ports:
/// MapObservationPort (player snapshot observation), MapOutcomePort (cleared/
/// defeated removes source object through VCMI World apply), WorldPatchApplyPort
/// (application only; validation/receipt authority stays W4/W9 core),
/// HeroRespawnPort and MapTemplatePickPort. No legacy vcmi console/battle action
/// paths (D6); no game rules/state writes in gk-vcmi beyond VCMI wire requests.
/// </summary>
public sealed class VcmiMapObservationPort : MapObservationPort
{
    readonly VcmiWorldClient _client;
    readonly IVcmiMapContextSource _contexts;

    public VcmiMapObservationPort(VcmiWorldClient client, IVcmiMapContextSource contexts)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public async Task<ReadResult<MapObservation>> ObserveAsync(MapObservationQuery query)
    {
        if (query is null) return ReadResult<MapObservation>.Refused(new Refusal("invalid_query", "Map observation query is required"));
        var contextResult = await _contexts.ResolveAsync(query).ConfigureAwait(false);
        if (!contextResult.Ok || contextResult.Value is null)
            return ReadResult<MapObservation>.Refused(contextResult.Refusal ?? new Refusal("map_context_unavailable", "No active VCMI map context for this query"));
        var ctx = contextResult.Value;
        if (string.IsNullOrWhiteSpace(ctx.MapRef))
            return ReadResult<MapObservation>.Refused(new Refusal("map_context_unavailable", "No active VCMI map context for this chat"));
        if (ctx.State != "running_vcmi")
            return ReadResult<MapObservation>.Refused(new Refusal("map_not_ready", $"VCMI map runtime is not active (state {ctx.State})"));
        var snapshot = await _client.SnapshotAsync("player", 0).ConfigureAwait(false);
        if (!snapshot.Ok || snapshot.Body is null)
            return ReadResult<MapObservation>.Refused(new Refusal(
                Str(snapshot.Body?["error"]?["code"]) ?? "map_observation_unavailable",
                Str(snapshot.Body?["error"]?["message"]) ?? snapshot.TransportError ?? "Map observation unavailable"));
        var body = snapshot.Body;
        var mapRef = Str(body["mapRef"]) ?? ctx.MapRef;
        MapHeroObservation? hero = null;
        if (body["heroes"] is JsonArray heroes && heroes.OfType<JsonObject>().FirstOrDefault() is { } h)
            hero = new MapHeroObservation(Str(h["objectKey"]) ?? Str(h["heroId"]) ?? "", VcmiPositionParser.Parse(h["position"]));
        MapObjectObservation? sourceObject = null;
        if (body["objects"] is JsonArray objects && objects.OfType<JsonObject>().FirstOrDefault() is { } obj)
        {
            var objectRef = Str(obj["objectKey"]) ?? Str(obj["storyId"]) ?? "";
            var wanted = query.SourceObjectRef;
            if (string.IsNullOrWhiteSpace(wanted) || wanted == objectRef || wanted == Str(obj["storyId"]))
            {
                var kind = Str(obj["kind"]) ?? "unknown";
                string? monsterId = null;
                int? count = null;
                if (obj["army"] is JsonArray army && army.OfType<JsonObject>().FirstOrDefault() is { } stack)
                {
                    if (stack["creatureId"] is JsonValue cv)
                    {
                        if (cv.TryGetValue<int>(out var ci)) monsterId = ci.ToString();
                        else if (cv.TryGetValue<double>(out var cd) && Math.Floor(cd) == cd) monsterId = ((int)cd).ToString();
                    }
                    if (stack["count"] is JsonValue qv)
                    {
                        if (qv.TryGetValue<int>(out var qi)) count = qi;
                        else if (qv.TryGetValue<double>(out var qd) && Math.Floor(qd) == qd) count = (int)qd;
                    }
                }
                sourceObject = new MapObjectObservation(objectRef, kind, VcmiPositionParser.Parse(obj["position"]), monsterId, count);
            }
        }
        var observation = new MapObservation(
            SchemaVersion: 1,
            MapRef: mapRef,
            Source: "vcmi",
            MapInstanceId: string.IsNullOrWhiteSpace(ctx.MapInstanceId) ? query.MapInstanceId : ctx.MapInstanceId,
            Hero: hero,
            SourceObject: sourceObject,
            Terrain: null);
        return ReadResult<MapObservation>.Success(observation);
    }
}

public sealed class VcmiWorldPatchApplyPort : WorldPatchApplyPort
{
    readonly VcmiWorldClient _client;
    public VcmiWorldPatchApplyPort(VcmiWorldClient client) => _client = client ?? throw new ArgumentNullException(nameof(client));

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public async Task<MutationResult<WorldPatchApplyResult>> ApplyWorldPatchAsync(
        WorldPatchValidatedRequest request, OperationContext context)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RequestId) || string.IsNullOrWhiteSpace(request.MapInstanceId))
            return MutationResult<WorldPatchApplyResult>.Refused(new Refusal("invalid_request", "world patch requires requestId and mapInstanceId"));
        if (!string.IsNullOrWhiteSpace(context.MapInstanceId) && context.MapInstanceId != request.MapInstanceId)
            return MutationResult<WorldPatchApplyResult>.Refused(new Refusal("scope_mismatch",
                $"context mapInstanceId \"{context.MapInstanceId}\" does not match request mapInstanceId \"{request.MapInstanceId}\" (fail closed)"));
        var ops = new JsonArray(request.Ops.Select(o => (JsonNode?)JsonNode.Parse(o.ToJsonString())).ToArray());
        var response = await _client.ApplyAsync(request.RequestId, ops, request.ExpectedRevision).ConfigureAwait(false);
        if (!response.Ok || response.Body is null)
            return MutationResult<WorldPatchApplyResult>.Refused(new Refusal(
                Str(response.Body?["error"]?["code"]) ?? "world_patch_failed",
                Str(response.Body?["error"]?["message"]) ?? response.TransportError ?? "VCMI world apply refused"));
        var body = response.Body;
        var receiptId = Str(body["receipt"]?["receiptId"]) ?? $"world:{request.RequestId}";
        long? revision = null;
        if (body["revision"] is JsonValue rv)
        {
            if (rv.TryGetValue<long>(out var rl)) revision = rl;
            else if (rv.TryGetValue<int>(out var ri)) revision = ri;
            else if (rv.TryGetValue<double>(out var rd) && Math.Floor(rd) == rd) revision = (long)rd;
        }
        var events = new List<string>();
        if (body["events"] is JsonArray evArr)
            foreach (var ev in evArr.OfType<JsonObject>())
                if (Str(ev["type"]) is { Length: > 0 } type) events.Add(type);
        var value = body.ContainsKey("results") ? JsonNode.Parse(body["results"]!.ToJsonString()) : JsonNode.Parse(body.ToJsonString());
        var result = new WorldPatchApplyResult(receiptId, revision, value, events);
        var receipt = new ReceiptRef(receiptId, request.RequestId, request.IntentHash, null);
        return MutationResult<WorldPatchApplyResult>.Committed(result, receipt);
    }
}

public sealed class VcmiMapOutcomePort : MapOutcomePort
{
    readonly VcmiWorldClient _client;
    public VcmiMapOutcomePort(VcmiWorldClient client) => _client = client ?? throw new ArgumentNullException(nameof(client));

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public async Task<MutationResult<MapOutcomeResult>> ApplyOutcomeAsync(MapOutcome outcome, OperationContext context)
    {
        if (outcome is null || string.IsNullOrWhiteSpace(outcome.MapInstanceId))
            return MutationResult<MapOutcomeResult>.Refused(new Refusal("invalid_outcome", "MapOutcome must include mapInstanceId"));
        if (!string.IsNullOrWhiteSpace(context.MapInstanceId) && context.MapInstanceId != outcome.MapInstanceId)
            return MutationResult<MapOutcomeResult>.Refused(new Refusal("scope_mismatch",
                $"context mapInstanceId \"{context.MapInstanceId}\" does not match outcome mapInstanceId \"{outcome.MapInstanceId}\" (fail closed)"));
        var requestId = string.IsNullOrWhiteSpace(context.RequestId)
            ? $"map-outcome:{outcome.EncounterId ?? outcome.MapInstanceId}" : context.RequestId;
        var intentHash = $"map-outcome:{outcome.Outcome}:{outcome.SourceObjectRef ?? ""}";
        var receipt = new ReceiptRef($"vcmi-map-outcome:{requestId}", requestId, intentHash, null);
        if (outcome.Outcome != "cleared" && outcome.Outcome != "defeated")
            return MutationResult<MapOutcomeResult>.Committed(new MapOutcomeResult(false), receipt);
        if (string.IsNullOrWhiteSpace(outcome.SourceObjectRef))
            return MutationResult<MapOutcomeResult>.Refused(new Refusal("invalid_outcome",
                "MapOutcome sourceObjectRef must identify a VCMI object for removal"));
        var ops = new JsonArray(new JsonObject { ["op"] = "remove_object", ["objectKey"] = outcome.SourceObjectRef });
        var response = await _client.ApplyAsync(requestId, ops).ConfigureAwait(false);
        if (!response.Ok)
            return MutationResult<MapOutcomeResult>.Refused(new Refusal(
                Str(response.Body?["error"]?["code"]) ?? "map_outcome_failed",
                Str(response.Body?["error"]?["message"]) ?? response.TransportError ?? "VCMI map outcome apply failed"));
        return MutationResult<MapOutcomeResult>.Committed(new MapOutcomeResult(true), receipt);
    }
}

public sealed class VcmiHeroRespawnPort : HeroRespawnPort
{
    readonly VcmiWorldClient _client;
    public VcmiHeroRespawnPort(VcmiWorldClient client) => _client = client ?? throw new ArgumentNullException(nameof(client));

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public async Task<MutationResult<string>> RespawnHeroAsync(
        string campaignId, string? chatSessionId, string? mapInstanceId, string defeatEventId, OperationContext context)
    {
        if (string.IsNullOrWhiteSpace(campaignId) || string.IsNullOrWhiteSpace(defeatEventId))
            return MutationResult<string>.Refused(new Refusal("invalid_request", "hero respawn requires campaignId and defeatEventId"));
        if (!string.IsNullOrWhiteSpace(context.CampaignId) && context.CampaignId != campaignId)
            return MutationResult<string>.Refused(new Refusal("scope_mismatch", "context campaignId does not match respawn campaignId (fail closed)"));
        if (!string.IsNullOrWhiteSpace(context.MapInstanceId) && !string.IsNullOrWhiteSpace(mapInstanceId)
            && context.MapInstanceId != mapInstanceId)
            return MutationResult<string>.Refused(new Refusal("scope_mismatch", "context mapInstanceId does not match respawn mapInstanceId (fail closed)"));
        var requestId = string.IsNullOrWhiteSpace(context.RequestId) ? $"respawn:{campaignId}:{defeatEventId}" : context.RequestId;
        var ops = new JsonArray(new JsonObject { ["op"] = "respawn_hero", ["player"] = 0 });
        var response = await _client.ApplyAsync(requestId, ops).ConfigureAwait(false);
        if (!response.Ok)
            return MutationResult<string>.Refused(new Refusal(
                Str(response.Body?["error"]?["code"]) ?? "hero_respawn_failed",
                Str(response.Body?["error"]?["message"]) ?? response.TransportError ?? "VCMI hero respawn failed"));
        var respawnId = Str(response.Body?["receipt"]?["receiptId"]) ?? $"vcmi-hero-respawn:{requestId}";
        return MutationResult<string>.Committed(respawnId,
            new ReceiptRef(respawnId, requestId, $"respawn:{campaignId}:{chatSessionId}:{mapInstanceId}:{defeatEventId}", null));
    }
}

public sealed class VcmiTemplateProvisioner
{
    readonly IReadOnlyList<string> _templates;
    public VcmiTemplateProvisioner(IEnumerable<string> templates) =>
        _templates = templates.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.Ordinal).ToArray();

    public IReadOnlyList<string> Templates => _templates;

    public MutationResult<MapTemplatePickResult> Pick(MapTemplatePickRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.ChatId) || string.IsNullOrWhiteSpace(request.CampaignId)
            || string.IsNullOrWhiteSpace(request.MapRef))
            return MutationResult<MapTemplatePickResult>.Refused(new Refusal("invalid_request", "template pick requires chatId, campaignId and mapRef"));
        if (_templates.Count == 0)
            return MutationResult<MapTemplatePickResult>.Refused(new Refusal("template_catalog_unavailable", "No VCMI map templates configured"));
        string chosen;
        if (!string.IsNullOrWhiteSpace(request.TemplateRef))
        {
            chosen = request.TemplateRef.Trim();
            if (!_templates.Contains(chosen))
                return MutationResult<MapTemplatePickResult>.Refused(new Refusal("unknown_template", $"Template \"{chosen}\" is not available"));
        }
        else
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{request.ChatId.Trim()}|{request.CampaignId.Trim()}|{request.MapRef.Trim()}"));
            var index = (int)(((ulong)hash[0] << 24 | (ulong)hash[1] << 16 | (ulong)hash[2] << 8 | hash[3]) % (ulong)_templates.Count);
            chosen = _templates[index];
        }
        var result = new MapTemplatePickResult(chosen, request.MapRef.Trim());
        return MutationResult<MapTemplatePickResult>.Committed(result,
            new ReceiptRef($"template-pick:{request.ChatId}:{request.CampaignId}:{request.MapRef}", "template-pick",
                $"template-pick:{chosen}:{request.MapRef}", null));
    }
}

public sealed class VcmiMapTemplatePickPort : MapTemplatePickPort
{
    readonly VcmiTemplateProvisioner _provisioner;
    public VcmiMapTemplatePickPort(VcmiTemplateProvisioner provisioner) =>
        _provisioner = provisioner ?? throw new ArgumentNullException(nameof(provisioner));

    public Task<MutationResult<MapTemplatePickResult>> PickTemplateAsync(MapTemplatePickRequest request, OperationContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.CampaignId) && !string.IsNullOrWhiteSpace(request?.CampaignId)
            && context.CampaignId != request.CampaignId)
            return Task.FromResult(MutationResult<MapTemplatePickResult>.Refused(new Refusal("scope_mismatch",
                "context campaignId does not match template request campaignId (fail closed)")));
        if (!string.IsNullOrWhiteSpace(context.ChatId) && !string.IsNullOrWhiteSpace(request?.ChatId)
            && context.ChatId != request.ChatId)
            return Task.FromResult(MutationResult<MapTemplatePickResult>.Refused(new Refusal("scope_mismatch",
                "context chatId does not match template request chatId (fail closed)")));
        return Task.FromResult(_provisioner.Pick(request!));
    }
}

/// <summary>
/// Runtime tick gate for the VCMI runtime: host injects MapLifecycleService.IsTickable
/// (single canonical tickability owner); dormant/suspended maps are never ticked.
/// </summary>
public sealed class VcmiRuntimeTickGate
{
    readonly Func<string?, bool> _isTickable;
    public VcmiRuntimeTickGate(Func<string?, bool> isTickable) =>
        _isTickable = isTickable ?? throw new ArgumentNullException(nameof(isTickable));

    public bool CanTick(string? mapInstanceId) =>
        !string.IsNullOrWhiteSpace(mapInstanceId) && _isTickable(mapInstanceId);

    public JsonObject GateView(string? mapInstanceId, string sessionId) => new()
    {
        ["sessionId"] = sessionId,
        ["mapInstanceId"] = mapInstanceId ?? "",
        ["tickable"] = CanTick(mapInstanceId),
        ["reason"] = CanTick(mapInstanceId) ? "tickable" : "dormant_or_suspended",
    };
}

public static class VcmiBridgeLoadability
{
    public static JsonObject Report() => new()
    {
        ["bridge"] = "Keepverse.VcmiBridge",
        ["protocolVersion"] = VcmiWorldClient.DefaultProtocolVersion,
        ["hostingStartup"] = typeof(VcmiBridgeStartup).FullName,
        ["ports"] = new JsonArray(
            JsonValue.Create(nameof(MapObservationPort)), JsonValue.Create(nameof(MapOutcomePort)),
            JsonValue.Create(nameof(WorldPatchApplyPort)), JsonValue.Create(nameof(HeroRespawnPort)),
            JsonValue.Create(nameof(MapTemplatePickPort))),
        ["d6DroppedActions"] = new JsonArray(JsonValue.Create("vcmi_battle"), JsonValue.Create("rpg_combat")),
        ["d4Resume"] = "regeneration",
    };
}
