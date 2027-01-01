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
