using System.Text.Json.Nodes;
using Keepverse.VcmiBridge;
using Xunit;

namespace Keepverse.VcmiBridge.Tests;

public class VcmiToolCoresTests
{
    [Fact]
    public async Task Defeat_outcome_and_world_proposal_tools_validate_shapes_and_route_trimmed_proposals()
    {
        JsonObject? seen = null;
        var defeat = await VcmiDefeatOutcomeToolCore.ProposeAsync(new JsonObject
        {
            ["requestId"] = " r1 ", ["chatId"] = " c1 ", ["defeatEventId"] = " d1 ",
            ["outcome"] = "respawn_hero", ["actor"] = "fixture", ["reason"] = "ok",
        }, (p, _) => { seen = p; return Task.FromResult(new JsonObject { ["ok"] = true, ["status"] = "committed" }); }, "sess-1");
        Assert.True(defeat["ok"]!.GetValue<bool>());
        Assert.Equal("propose_defeat_outcome", defeat["tool"]!.GetValue<string>());
        Assert.Equal("fixture", defeat["proposedBy"]!.GetValue<string>());
        Assert.Equal("r1", seen!["requestId"]!.GetValue<string>());
        Assert.Equal("respawn_hero", seen["outcome"]!.GetValue<string>());
        var badDefeat = await VcmiDefeatOutcomeToolCore.ProposeAsync(new JsonObject
        {
            ["requestId"] = "r1", ["chatId"] = "c1", ["defeatEventId"] = "d1", ["outcome"] = "end_session", ["extra"] = 1,
        }, (_, _) => Task.FromResult(new JsonObject { ["ok"] = true }));
        Assert.False(badDefeat["ok"]!.GetValue<bool>());
        Assert.Equal("invalid_field", badDefeat["refusal"]!["code"]!.GetValue<string>());
        var badOutcome = await VcmiDefeatOutcomeToolCore.ProposeAsync(new JsonObject
        {
            ["requestId"] = "r1", ["chatId"] = "c1", ["defeatEventId"] = "d1", ["outcome"] = "bad",
        }, (_, _) => Task.FromResult(new JsonObject { ["ok"] = true }));
        Assert.Equal("invalid_outcome", badOutcome["refusal"]!["code"]!.GetValue<string>());

        JsonObject? proposal = null;
        var world = await VcmiWorldProposalToolCore.ProposeAsync(new JsonObject
        {
            ["requestId"] = " w1 ", ["chatId"] = " c1 ", ["expectedRevision"] = 3,
            ["tool"] = "propose_world_patch", ["actor"] = "gm",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove_object", ["objectKey"] = "m1" }),
        }, (p, _) => { proposal = p; return Task.FromResult(new JsonObject { ["ok"] = true }); }, "sess-1");
        Assert.True(world["ok"]!.GetValue<bool>());
        Assert.Equal("propose_world_patch", world["tool"]!.GetValue<string>());
        Assert.Equal("gm", world["proposedBy"]!.GetValue<string>());
        Assert.Equal("apply_world_patch", proposal!["action"]!.GetValue<string>());
        Assert.Equal("world_sim", proposal["source"]!.GetValue<string>());
        Assert.Equal(3, proposal["expectedRevision"]!.GetValue<int>());
        Assert.Equal("w1", proposal["requestId"]!.GetValue<string>());
        var forbidden = await VcmiWorldProposalToolCore.ProposeAsync(new JsonObject
        {
            ["requestId"] = "w1", ["chatId"] = "c1",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "grant_resources" }),
        }, (_, _) => Task.FromResult(new JsonObject { ["ok"] = true }));
        Assert.Equal("unsupported_operation", forbidden["refusal"]!["code"]!.GetValue<string>());
        var fixtureActor = await VcmiWorldProposalToolCore.ProposeAsync(new JsonObject
        {
            ["requestId"] = "w1", ["chatId"] = "c1", ["actor"] = "fixture",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove_object", ["objectKey"] = "m1" }),
        }, (_, _) => Task.FromResult(new JsonObject { ["ok"] = true }));
        Assert.Equal("invalid_field", fixtureActor["refusal"]!["code"]!.GetValue<string>());
    }

    sealed class Projection : IVcmiWorldProjectionPort
    {
        public int Resyncs;
        public JsonObject Snapshot = new()
        {
            ["objects"] = new JsonArray(new JsonObject { ["storyId"] = "keepverse-marked-loot", ["position"] = new JsonObject { ["x"] = 1, ["y"] = 1, ["z"] = 0 } }),
            ["tiles"] = new JsonArray(
                new JsonObject { ["x"] = 2, ["y"] = 1, ["z"] = 0, ["terrain"] = "grass" },
                new JsonObject { ["x"] = 3, ["y"] = 1, ["z"] = 0, ["terrain"] = "water" }),
        };
        public Task<JsonObject> EnsureSyncedAsync(string? sessionId, string? chatId) =>
            Task.FromResult(new JsonObject { ["ok"] = true });
        public Task<JsonObject> ResyncAsync(string? sessionId, string? chatId)
        {
            Resyncs++;
            return Task.FromResult(new JsonObject { ["ok"] = true, ["snapshot"] = (JsonNode)Snapshot.DeepClone() });
        }
    }
    sealed class Gateway : IVcmiWorldGatewayPort
    {
        public List<JsonObject> Proposals { get; } = new();
        public Func<JsonObject, JsonObject> Respond { get; set; } = _ => new JsonObject { ["ok"] = true };
        public Task<JsonObject> ExecuteProposalAsync(JsonObject proposal, string? sessionId)
        {
            Proposals.Add((JsonObject)proposal.DeepClone());
            return Task.FromResult(Respond(proposal));
        }
    }

    [Fact]
    public async Task World_sim_producer_spawns_respawn_objects_once_and_reports_refusals()
    {
        Assert.Equal("respawn", VcmiWorldSimProducerCore.SanitizeStoryId("---"));
        Assert.Equal("respawn-zone-1-5", VcmiWorldSimProducerCore.SanitizeStoryId("respawn zone 1 5"));
        Assert.Equal(64, VcmiWorldSimProducerCore.SanitizeStoryId(new string('a', 80)).Length);

        var projection = new Projection();
        var gateway = new Gateway();
        var events = new JsonArray(
            new JsonObject { ["type"] = "other", ["payload"] = new JsonObject { ["zoneId"] = "z0" } },
            new JsonObject { ["type"] = "zone.respawn.ready", ["payload"] = new JsonObject { ["zoneId"] = "zone-1", ["respawnAtMinute"] = 5 } },
            new JsonObject { ["type"] = "zone.respawn.ready", ["payload"] = new JsonObject { ["zoneId"] = "zone-2", ["respawnAtMinute"] = 5 } });
        var result = await VcmiWorldSimProducerCore.ApplyWorldSimEventsAsync(
            events, "chat-1", "sess-1", "tick-1", gateway, projection);
        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        var applied = result["applied"]!.AsArray();
        Assert.Equal(2, applied.Count);
        Assert.True(applied[0]!["ok"]!.GetValue<bool>());
        Assert.Equal("respawn-zone-1-5", applied[0]!["storyId"]!.GetValue<string>());
        var tile = applied[0]!["position"]!;
        Assert.Equal(2, tile["x"]!.GetValue<int>());
        Assert.Equal(1, tile["y"]!.GetValue<int>());
        Assert.Equal(1, projection.Resyncs);
        Assert.Equal(2, gateway.Proposals.Count);
        var proposal = gateway.Proposals[0];
        Assert.Equal("world-sim:tick-1:respawn-zone-1-5", proposal["requestId"]!.GetValue<string>());
        var op = proposal["payload"]!["ops"]![0]!.AsObject();
        Assert.Equal("spawn_object", op["op"]!.GetValue<string>());
        Assert.Equal(VcmiWorldSimProducerCore.DefaultRespawnContentRef, op["contentRef"]!.GetValue<string>());

        // A refused gateway result is reported per zone without throwing; missing chatId refuses whole call.
        gateway.Respond = _ => new JsonObject { ["ok"] = false, ["refusal"] = new JsonObject { ["code"] = "denied", ["message"] = "no" } };
        var refused = await VcmiWorldSimProducerCore.ApplyWorldSimEventsAsync(
            new JsonArray(new JsonObject { ["type"] = "zone.respawn.ready", ["payload"] = new JsonObject { ["zoneId"] = "z3" } }),
            "chat-1", null, null, gateway, projection);
        Assert.False(refused["applied"]![0]!["ok"]!.GetValue<bool>());
        Assert.Equal("denied", refused["applied"]![0]!["code"]!.GetValue<string>());
        var noChat = await VcmiWorldSimProducerCore.ApplyWorldSimEventsAsync(new JsonArray(), " ", null, null, gateway, projection);
        Assert.Equal("chat_id_required", noChat["error"]!.GetValue<string>());
    }
}
