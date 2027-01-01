using System.Text.Json;
using System.Text.Json.Nodes;
using FusionRpg.Contracts;
using FusionRpg.Core.GameFlow;
using FusionRpg.Core.MapBridge;
using FusionRpg.Data.Kernel;

namespace Keepverse.VcmiBridge;

/// <summary>
/// Host adapter resolving canonical GameFlow map context for the VCMI bridge
/// ports (no second map/session store). Fail-closed on missing/ambiguous context.
/// </summary>
public sealed class GameFlowMapContextSource : IVcmiMapContextSource
{
    readonly GameFlowStore _flow;
    public GameFlowMapContextSource(GameFlowStore flow) =>
        _flow = flow ?? throw new ArgumentNullException(nameof(flow));

    public Task<ReadResult<VcmiMapContext>> ResolveAsync(MapObservationQuery query)
    {
        if (query is null) return Task.FromResult(ReadResult<VcmiMapContext>.Refused(new Refusal("invalid_query", "Map observation query is required")));
        var state = _flow.GetState();
        MapInstanceNode? map = null;
        ChatSessionNode? session = null;
        if (query.By == "chat")
        {
            var chatId = (query.ChatId ?? "").Trim();
            if (chatId.Length == 0)
                return Task.FromResult(ReadResult<VcmiMapContext>.Refused(new Refusal("invalid_query", "Map observation query requires chatId")));
            var matches = state.ChatSessions.Values.Where(s => s.ChatRef.ChatId == chatId).ToList();
            if (matches.Count == 0)
                return Task.FromResult(ReadResult<VcmiMapContext>.Refused(new Refusal("map_context_unavailable", "No active VCMI map context for this chat")));
            if (matches.Count > 1)
                return Task.FromResult(ReadResult<VcmiMapContext>.Refused(new Refusal("scope_mismatch", "Chat belongs to multiple chat sessions (fail closed)")));
            session = matches[0];
            if (!string.IsNullOrWhiteSpace(session.ActiveMapInstanceId)
                && state.MapInstances.TryGetValue(session.ActiveMapInstanceId!, out var active))
                map = active;
            else
                map = state.MapInstances.Values.FirstOrDefault(m => m.CampaignId == session.CampaignId && m.State != FsmMapInstanceState.Completed && m.State != FsmMapInstanceState.Abandoned);
        }
        else if (query.By == "mapInstance")
        {
            var mapId = (query.MapInstanceId ?? "").Trim();
            if (mapId.Length == 0 || !state.MapInstances.TryGetValue(mapId, out map))
                return Task.FromResult(ReadResult<VcmiMapContext>.Refused(new Refusal("map_context_unavailable", "No active VCMI map context for this map instance")));
            session = state.ChatSessions.Values.FirstOrDefault(s => s.ActiveMapInstanceId == mapId)
                ?? state.ChatSessions.Values.FirstOrDefault(s => s.CampaignId == map.CampaignId);
        }
        else
            return Task.FromResult(ReadResult<VcmiMapContext>.Refused(new Refusal("invalid_query", "Map observation query by must be chat or mapInstance")));
        if (map is null)
            return Task.FromResult(ReadResult<VcmiMapContext>.Refused(new Refusal("map_context_unavailable", "No active VCMI map context for this query")));
        return Task.FromResult(ReadResult<VcmiMapContext>.Success(new VcmiMapContext(
            map.Id, session?.Id ?? "", map.MapRef ?? "", MapLifecycleCore.Wire(map.State))));
    }
}

/// <summary>
/// Resolves VCMI port/token env for the bridge host, and builds the default
/// tick gate from canonical GameFlow state using MapLifecycleCore.TickingAllowed
/// (same invariant as MapLifecycleService.IsTickable; host may also inject its
/// own delegate).
/// </summary>
/// <summary>
/// WorldSim/tool gateway port over the canonical W4 ActionGatewayPort
/// (ProposeWorldPatch action): gk-vcmi supplies scope resolution only; the core
/// gateway validates ops/authority/receipt and calls WorldPatchApplyPort, which
/// writes via VCMI World API. No second gateway or patch validator in gk-vcmi.
/// </summary>
public sealed class VcmiActionGatewayPort : IVcmiWorldGatewayPort
{
    readonly ActionGatewayPort? _gateway;
    readonly GameFlowStore _flow;
    public VcmiActionGatewayPort(ActionGatewayPort? gateway, GameFlowStore flow)
    {
        _gateway = gateway;
        _flow = flow ?? throw new ArgumentNullException(nameof(flow));
    }

    static JsonObject Refused(string code, string message, JsonObject? details = null)
    {
        var refusal = new JsonObject { ["code"] = code, ["message"] = message };
        if (details is not null) refusal["details"] = details;
        return new JsonObject { ["ok"] = false, ["status"] = "refused", ["refusal"] = refusal, ["receipt"] = null };
    }
    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public Task<JsonObject> ExecuteProposalAsync(JsonObject proposal, string? sessionId)
    {
        if (proposal is null) return Task.FromResult(Refused("invalid_request", "world patch proposal must be an object"));
        if (_gateway is null) return Task.FromResult(Refused("world_not_configured", "World Action Gateway is unavailable"));
        if (Str(proposal["action"]) != "apply_world_patch")
            return Task.FromResult(Refused("unsupported_operation", "Only action \"apply_world_patch\" is supported"));
        if (Str(proposal["source"]) != "world_sim")
            return Task.FromResult(Refused("forbidden_source", "World patch proposals require source \"world_sim\""));
        var payload = proposal["payload"] as JsonObject;
        var chatId = Str(payload?["chatId"]) ?? "";
        if (chatId.Trim().Length == 0)
            return Task.FromResult(Refused("invalid_request", "payload.chatId is required for world_sim proposals"));
        var state = _flow.GetState();
        var sessions = state.ChatSessions.Values.Where(s => s.ChatRef.ChatId == chatId).ToList();
        if (sessions.Count == 0) return Task.FromResult(Refused("chat_session_not_found", $"No chat session for chat \"{chatId}\""));
        if (sessions.Count > 1) return Task.FromResult(Refused("scope_mismatch", "Chat belongs to multiple chat sessions (fail closed)"));
        var session = sessions[0];
        if (!string.IsNullOrWhiteSpace(sessionId) && sessionId != session.Id)
            return Task.FromResult(Refused("scope_mismatch", "sessionId does not match chat session (fail closed)"));
        var map = !string.IsNullOrWhiteSpace(session.ActiveMapInstanceId) && state.MapInstances.TryGetValue(session.ActiveMapInstanceId!, out var active)
            ? active
            : state.MapInstances.Values.FirstOrDefault(m => m.CampaignId == session.CampaignId && m.State != FsmMapInstanceState.Completed && m.State != FsmMapInstanceState.Abandoned);
        if (map is null) return Task.FromResult(Refused("map_context_unavailable", "No active map context for world patch"));
        long? expectedRevision = null;
        if (proposal.ContainsKey("expectedRevision") && proposal["expectedRevision"] is JsonValue rv)
        {
            if (rv.TryGetValue<long>(out var l)) expectedRevision = l;
            else if (rv.TryGetValue<int>(out var i)) expectedRevision = i;
        }
        var requestId = Str(proposal["requestId"]) ?? "";
        if (requestId.Length == 0) return Task.FromResult(Refused("invalid_request", "requestId is required"));
        var ops = payload?["ops"] is JsonNode opsNode ? JsonNode.Parse(opsNode.ToJsonString()) : null;
        var actionProposal = new ActionProposal<WorldPatchActionRequest, WorldPatchApplyResult>(ActionName.ProposeWorldPatch)
        {
            ProposalId = requestId,
            Payload = new WorldPatchActionRequest(ops),
            Source = OperationSource.Vcmi,
            ExpectedRevision = expectedRevision,
        };
        var context = new ActionGatewayContext(requestId, ChatId: chatId, ChatSessionId: session.Id,
            CampaignId: session.CampaignId, MapInstanceId: map.Id);
        var result = _gateway.ExecuteAsync(actionProposal, context).GetAwaiter().GetResult();
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        if (!result.Ok)
        {
            var refused = Refused(result.Refusal?.Code ?? "invalid_request", result.Refusal?.Message ?? "world patch refused");
            if (result.Receipt is not null) refused["receipt"] = JsonSerializer.SerializeToNode(result.Receipt, options);
            return Task.FromResult(refused);
        }
        return Task.FromResult(new JsonObject
        {
            ["ok"] = true,
            ["status"] = result.Status == MutationStatus.Replayed ? "replayed" : "committed",
            ["value"] = result.Value is null ? null : JsonSerializer.SerializeToNode(result.Value, options),
            ["receipt"] = result.Receipt is null ? null : JsonSerializer.SerializeToNode(result.Receipt, options),
        });
    }
}

public static class VcmiBridgeHostComposition
{
    public static VcmiWorldClient CreateWorldClientFromEnvironment()
    {
        var port = Environment.GetEnvironmentVariable("STORY_TELLER_WORLD_PORT") ?? "";
        var token = Environment.GetEnvironmentVariable("STORY_TELLER_WORLD_TOKEN") ?? "";
        var simToken = Environment.GetEnvironmentVariable("STORY_TELLER_WORLD_SIM_TOKEN");
        var baseUrl = int.TryParse(port, out var p) && p > 0 && p <= 65535 ? $"http://127.0.0.1:{p}" : "";
        return new VcmiWorldClient(baseUrl, token, simToken: simToken);
    }

    public static VcmiRuntimeTickGate CreateTickGate(GameFlowStore flow) => new(id =>
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var state = flow.GetState();
        if (!state.MapInstances.TryGetValue(id, out var map)) return false;
        var session = state.ChatSessions.Values.FirstOrDefault(s => s.ActiveMapInstanceId == id);
        var sessionActive = session is not null && session.State == FsmChatSessionState.SuspendedWhileMapActive;
        var liveLease = map.Runtime is not null;
        return MapLifecycleCore.TickingAllowed(map.State, sessionActive, liveLease);
    });

    public static VcmiTemplateProvisioner CreateTemplateProvisionerFromEnvironment()
    {
        var raw = Environment.GetEnvironmentVariable("STORY_TELLER_MAP_TEMPLATES") ?? "";
        var templates = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new VcmiTemplateProvisioner(templates);
    }
}
