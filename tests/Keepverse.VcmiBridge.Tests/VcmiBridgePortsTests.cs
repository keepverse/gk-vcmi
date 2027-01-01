using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FusionRpg.Contracts;
using Keepverse.VcmiBridge;
using Xunit;

namespace Keepverse.VcmiBridge.Tests;

public class VcmiBridgePortsTests
{
    sealed class StubHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Auth, string? Body)> Calls { get; } = new();
        public Func<HttpRequestMessage, string, HttpResponseMessage> Respond { get; set; } =
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!.PathAndQuery, request.Headers.Authorization?.ToString(), body));
            return Respond(request, body ?? "");
        }
    }

    static HttpResponseMessage Json(string raw, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(raw, Encoding.UTF8, "application/json") };

    sealed class ContextSource : IVcmiMapContextSource
    {
        public VcmiMapContext? Context;
        public Task<ReadResult<VcmiMapContext>> ResolveAsync(MapObservationQuery query) =>
            Task.FromResult(Context is null
                ? ReadResult<VcmiMapContext>.Refused(new Refusal("map_context_unavailable", "no context"))
                : ReadResult<VcmiMapContext>.Success(Context));
    }

    static (VcmiWorldClient Client, StubHandler Handler) Client(StubHandler handler) =>
        (new VcmiWorldClient("http://127.0.0.1:8791", "secret-token", new HttpClient(handler)), handler);

    [Fact]
    public async Task Observation_reads_player_snapshot_and_maps_hero_and_source_object()
    {
        var handler = new StubHandler
        {
            Respond = (_, _) => Json("""
            {"ok":true,"protocolVersion":1,"mapRef":"Maps/X","revision":4,"objects":[
              {"objectKey":"monster-a","storyId":"monster-a","kind":"monster","position":{"x":1,"y":2,"z":0},"army":[{"creatureId":150,"count":2}]}
            ],"heroes":[{"objectKey":"vcmi:hero_1","kind":"hero","position":{"x":3,"y":4,"z":0}}],"tiles":[]}
            """),
        };
        var (client, _) = Client(handler);
        var contexts = new ContextSource { Context = new VcmiMapContext("m1", "sess-1", "Maps/X", "running_vcmi") };
        var port = new VcmiMapObservationPort(client, contexts);
        var result = await port.ObserveAsync(MapObservationQuery.ForChat("chat-1", "monster-a"));
        Assert.True(result.Ok, result.Refusal?.Message);
        var obs = result.Value!;
        Assert.Equal("vcmi", obs.Source);
        Assert.Equal("Maps/X", obs.MapRef);
        Assert.Equal("m1", obs.MapInstanceId);
        Assert.Equal("vcmi:hero_1", obs.Hero!.HeroId);
        Assert.Equal(new GridPosition(3, 4, 0), obs.Hero.Position);
        Assert.Equal("monster-a", obs.SourceObject!.ObjectRef);
        Assert.Equal("monster", obs.SourceObject.Kind);
        Assert.Equal("150", obs.SourceObject.MonsterId);
        Assert.Equal(2, obs.SourceObject.Count);
        var call = handler.Calls.Single();
        Assert.Equal("/world/snapshot?view=player&player=0", call.Url);
        Assert.Equal("Bearer secret-token", call.Auth);

        contexts.Context = new VcmiMapContext("m1", "sess-1", "Maps/X", "suspended");
        var dormant = await port.ObserveAsync(MapObservationQuery.ForChat("chat-1"));
        Assert.False(dormant.Ok);
        Assert.Equal("map_not_ready", dormant.Refusal!.Code);
    }

    [Fact]
    public async Task World_patch_port_sends_validated_ops_to_world_apply_and_maps_receipt()
    {
        var handler = new StubHandler
        {
            Respond = (_, _) => Json("""
            {"ok":true,"status":"committed","receipt":{"receiptId":"world:req-1","requestId":"req-1","revision":5},
             "revision":5,"events":[{"seq":3,"revision":5,"type":"object.spawned","objectKey":"monster-b"}],
             "results":[{"objectKey":"monster-b"}]}
            """),
        };
        var (client, _) = Client(handler);
        var port = new VcmiWorldPatchApplyPort(client);
        var request = new WorldPatchValidatedRequest("req-1", "apply_world_patch", "world_sim", "chat-1", "m1",
            new[] { new JsonObject { ["op"] = "remove_object", ["objectKey"] = "monster-a" } }, "sha256:intent", 4);
        var ctx = new OperationContext("op-1", OperationSource.Tool, CampaignId: "c1", ChatId: "chat-1",
            MapInstanceId: "m1", ChatSessionId: "sess-1");
        var result = await port.ApplyWorldPatchAsync(request, ctx);
        Assert.True(result.Ok, result.Refusal?.Message);
        Assert.Equal("world:req-1", result.Value!.ReceiptId);
        Assert.Equal(5, result.Value.Revision);
        Assert.Equal(new[] { "object.spawned" }, result.Value.Events);
        var call = handler.Calls.Single();
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("/world/apply", call.Url);
        var body = JsonNode.Parse(call.Body!)!.AsObject();
        Assert.Equal("req-1", body["requestId"]!.GetValue<string>());
        Assert.Equal(1, body["protocolVersion"]!.GetValue<int>());
        Assert.Equal(4, body["expectedRevision"]!.GetValue<int>());
        Assert.Equal("remove_object", body["ops"]![0]!["op"]!.GetValue<string>());

        var mismatch = await port.ApplyWorldPatchAsync(request,
            new OperationContext("op-2", OperationSource.Tool, MapInstanceId: "m-other"));
        Assert.False(mismatch.Ok);
        Assert.Equal("scope_mismatch", mismatch.Refusal!.Code);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Map_outcome_cleared_removes_object_and_non_mutating_outcomes_do_not_call_vcmi()
    {
        var handler = new StubHandler
        {
            Respond = (_, _) => Json("""{"ok":true,"status":"committed","receipt":{"receiptId":"world:req-out"},"revision":6}"""),
        };
        var (client, _) = Client(handler);
        var port = new VcmiMapOutcomePort(client);
        var ctx = new OperationContext("req-out", OperationSource.Tool, MapInstanceId: "m1");
        var cleared = await port.ApplyOutcomeAsync(new MapOutcome("m1", "cleared", "monster-a", EncounterId: "enc-1"), ctx);
        Assert.True(cleared.Ok, cleared.Refusal?.Message);
        Assert.True(cleared.Value!.Applied);
        var body = JsonNode.Parse(handler.Calls.Single().Body!)!.AsObject();
        Assert.Equal("remove_object", body["ops"]![0]!["op"]!.GetValue<string>());
        Assert.Equal("monster-a", body["ops"]![0]!["objectKey"]!.GetValue<string>());

        var fled = await port.ApplyOutcomeAsync(new MapOutcome("m1", "fled", "monster-a"), ctx);
        Assert.True(fled.Ok, fled.Refusal?.Message);
        Assert.False(fled.Value!.Applied);
        Assert.Single(handler.Calls);

        var missingRef = await port.ApplyOutcomeAsync(new MapOutcome("m1", "defeated", null), ctx);
        Assert.False(missingRef.Ok);
        Assert.Equal("invalid_outcome", missingRef.Refusal!.Code);

        var badScope = await port.ApplyOutcomeAsync(new MapOutcome("m2", "cleared", "monster-a"), ctx);
        Assert.False(badScope.Ok);
        Assert.Equal("scope_mismatch", badScope.Refusal!.Code);
    }

    [Fact]
    public async Task Hero_respawn_template_pick_tick_gate_and_loadability_follow_w9_w12_contracts()
    {
        var handler = new StubHandler
        {
            Respond = (_, _) => Json("""{"ok":true,"status":"committed","receipt":{"receiptId":"world:respawn-1"},"revision":7}"""),
        };
        var (client, _) = Client(handler);
        var respawn = new VcmiHeroRespawnPort(client);
        var ctx = new OperationContext("respawn-req", OperationSource.Tool, CampaignId: "camp-1", MapInstanceId: "m1");
        var respawned = await respawn.RespawnHeroAsync("camp-1", "sess-1", "m1", "defeat-1", ctx);
        Assert.True(respawned.Ok, respawned.Refusal?.Message);
        Assert.Equal("world:respawn-1", respawned.Value);
        var op = JsonNode.Parse(handler.Calls.Single().Body!)!.AsObject()["ops"]![0]!.AsObject();
        Assert.Equal("respawn_hero", op["op"]!.GetValue<string>());
        var badCampaign = await respawn.RespawnHeroAsync("camp-2", null, null, "defeat-1", ctx);
        Assert.False(badCampaign.Ok);
        Assert.Equal("scope_mismatch", badCampaign.Refusal!.Code);

        var provisioner = new VcmiTemplateProvisioner(new[] { "tmpl-a", "tmpl-b", "tmpl-c" });
        var pickCtx = new OperationContext("pick-1", OperationSource.Tool, ChatId: "chat-1", CampaignId: "camp-1");
        var pick = await new VcmiMapTemplatePickPort(provisioner).PickTemplateAsync(
            new MapTemplatePickRequest("chat-1", "camp-1", "Maps/X"), pickCtx);
        Assert.True(pick.Ok, pick.Refusal?.Message);
        Assert.Contains(pick.Value!.TemplateRef, provisioner.Templates);
        var pickAgain = await new VcmiMapTemplatePickPort(provisioner).PickTemplateAsync(
            new MapTemplatePickRequest("chat-1", "camp-1", "Maps/X"), pickCtx);
        Assert.Equal(pick.Value.TemplateRef, pickAgain.Value!.TemplateRef);
        var explicitPick = provisioner.Pick(new MapTemplatePickRequest("chat-1", "camp-1", "Maps/X", "tmpl-b"));
        Assert.Equal("tmpl-b", explicitPick.Value!.TemplateRef);
        var unknown = provisioner.Pick(new MapTemplatePickRequest("chat-1", "camp-1", "Maps/X", "tmpl-z"));
        Assert.False(unknown.Ok);
        Assert.Equal("unknown_template", unknown.Refusal!.Code);
        var badScope = await new VcmiMapTemplatePickPort(provisioner).PickTemplateAsync(
            new MapTemplatePickRequest("chat-1", "camp-2", "Maps/X"), pickCtx);
        Assert.False(badScope.Ok);
        Assert.Equal("scope_mismatch", badScope.Refusal!.Code);

        var active = new HashSet<string> { "m1" };
        var gate = new VcmiRuntimeTickGate(id => id is not null && active.Contains(id));
        Assert.True(gate.CanTick("m1"));
        Assert.False(gate.CanTick("m2"));
        Assert.False(gate.CanTick(null));
        Assert.False(gate.GateView("m2", "sess-1")["tickable"]!.GetValue<bool>());

        var report = VcmiBridgeLoadability.Report();
        Assert.Equal(1, report["protocolVersion"]!.GetValue<int>());
        Assert.Equal("Keepverse.VcmiBridge.VcmiBridgeStartup", report["hostingStartup"]!.GetValue<string>());
        Assert.Contains("vcmi_battle", report["d6DroppedActions"]!.AsArray().Select(n => n!.GetValue<string>()));
    }
}
