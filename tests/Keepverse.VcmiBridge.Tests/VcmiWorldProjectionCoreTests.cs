using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Keepverse.VcmiBridge;
using Xunit;

namespace Keepverse.VcmiBridge.Tests;

public class VcmiWorldProjectionCoreTests
{
    sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, string, HttpResponseMessage> Respond { get; set; } = (_, _) => Json("{}");
        public List<string> Calls { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(request.RequestUri!.PathAndQuery);
            return Respond(request, body);
        }
    }
    static HttpResponseMessage Json(string raw, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(raw, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Resync_poll_resync_on_gap_apply_fence_and_hero_link_follow_projection_contract()
    {
        var handler = new Handler();
        string? mode = "ready";
        handler.Respond = (req, _) =>
        {
            if (req.RequestUri!.PathAndQuery == "/world/health")
                return Json("""{"ok":true,"protocolVersion":1,"manifestDigest":"fnv1a64:abc","state":"ready","revision":4,"lastEventSeq":2}""");
            if (req.RequestUri.PathAndQuery.StartsWith("/world/snapshot"))
                return Json("""
                {"protocolVersion":1,"manifestDigest":"fnv1a64:abc","view":"player","revision":4,"lastEventSeq":2,"mapRef":"Maps/X","resources":{"gold":10},
                 "objects":[{"objectKey":"monster-a","storyId":"monster-a","kind":"monster","position":{"x":1,"y":2,"z":0},"army":[{"creatureId":150,"count":1}]}],
                 "heroes":[{"objectKey":"vcmi:hero_1","kind":"hero","position":{"x":3,"y":4,"z":0}}],"tiles":[]}
                """);
            if (req.RequestUri.PathAndQuery.StartsWith("/world/events"))
            {
                if (mode == "gap") return Json("""{"ok":false,"error":{"code":"resync_required","message":"future cursor"}}""", HttpStatusCode.Conflict);
                if (mode == "events")
                    return Json("""{"ok":true,"events":[{"seq":3,"revision":5,"type":"object.moved","objectKey":"monster-a"}],"lastEventSeq":3}""");
                return Json("""{"ok":true,"events":[],"lastEventSeq":2}""");
            }
            return Json("{}");
        };
        var client = new VcmiWorldClient("http://127.0.0.1:8791", "world-token", new HttpClient(handler), simToken: "sim-token");
        var projection = new VcmiWorldProjectionCore(client, "fnv1a64:abc");
        var resync = await projection.ResyncAsync("s1", "chat-1");
        Assert.True(resync["ok"]!.GetValue<bool>(), resync.ToJsonString());
        Assert.Equal(4, resync["revision"]!.GetValue<int>());
        Assert.Equal(2, resync["lastEventSeq"]!.GetValue<int>());
        Assert.Contains(handler.Calls, c => c == "/world/snapshot?view=player&player=0");
        Assert.DoesNotContain(handler.Calls, c => c.Contains("simulation"));

        var observed = await projection.ToMapObservationAsync("s1", "chat-1", "m1",
            new JsonObject { ["objectKey"] = "monster-a" });
        Assert.True(observed["ok"]!.GetValue<bool>(), observed.ToJsonString());
        var obsVal = observed["value"]!.AsObject();
        Assert.Equal("Maps/X", obsVal["mapRef"]!.GetValue<string>());
        Assert.Equal("vcmi:hero_1", obsVal["hero"]!["heroId"]!.GetValue<string>());
        Assert.Equal("monster-a", obsVal["sourceObject"]!["objectRef"]!.GetValue<string>());
        Assert.Equal("150", obsVal["sourceObject"]!["monsterId"]!.GetValue<string>());
        Assert.Equal(1, obsVal["sourceObject"]!["count"]!.GetValue<int>());

        projection.SetCursor("s1", 999);
        mode = "gap";
        var resynced = await projection.PollEventsAsync("s1", "chat-1");
        Assert.True(resynced["ok"]!.GetValue<bool>(), resynced.ToJsonString());
        Assert.True(resynced["resynced"]!.GetValue<bool>());
        Assert.Equal(4, resynced["revision"]!.GetValue<int>());

        mode = "events";
        var ev = await projection.PollEventsAsync("s1", "chat-1");
        Assert.True(ev["ok"]!.GetValue<bool>(), ev.ToJsonString());
        Assert.Equal(1, ev["events"]!.AsArray().Count);
        Assert.True(ev["snapshotDirty"]!.GetValue<bool>());
        Assert.Equal(5, ev["revision"]!.GetValue<int>());
        Assert.Equal(3, ev["cursor"]!.GetValue<int>());

        projection.ApplyCommitted("s1", 6, new JsonArray(new JsonObject { ["seq"] = 4, ["revision"] = 6 }));
        Assert.Equal(6, projection.GetState("s1")["revision"]!.GetValue<int>());

        var linked = await projection.LinkHeroAsync("s1", "char-1", "chat-1", "m1");
        Assert.True(linked["ok"]!.GetValue<bool>(), linked.ToJsonString());
        Assert.Equal("vcmi:hero_1", linked["link"]!["heroObjectKey"]!.GetValue<string>());
        var relink = await projection.LinkHeroAsync("s1", "char-1", "chat-1", "m1");
        Assert.Equal("vcmi:hero_1", relink["link"]!["heroObjectKey"]!.GetValue<string>());

        projection.Fence("content_mismatch", "manifest changed");
        var fenced = await projection.EnsureSyncedAsync("s1", "chat-1");
        Assert.False(fenced["ok"]!.GetValue<bool>());
        Assert.Equal("content_mismatch", fenced["refusal"]!["code"]!.GetValue<string>());

        var mismatchProjection = new VcmiWorldProjectionCore(client, "fnv1a64:different");
        var mismatch = await mismatchProjection.ResyncAsync("s2", "chat-1");
        Assert.False(mismatch["ok"]!.GetValue<bool>());
        Assert.Equal("content_mismatch", mismatch["refusal"]!["code"]!.GetValue<string>());
    }
}
