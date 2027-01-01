using System.Text.Json.Nodes;

namespace Keepverse.VcmiBridge;

/// <summary>
/// W12 T12.4 player-view VCMI World projection/cursor cache ported from bridge
/// v1/world-projection.mjs. Read-only player view only (never sim token), bounded
/// event log, 409/cursor-gap resync, session fence, explicit hero link and
/// read-only RPG projection contract (autoMirror false). Host session store/UI
/// refresh remains host shell.
/// </summary>
public sealed class VcmiWorldProjectionCore
{
    const int MaxEventLog = 256;
    readonly VcmiWorldClient _client;
    readonly string? _manifestDigest;
    readonly Dictionary<string, JsonObject> _sessions = new(StringComparer.Ordinal);

    public VcmiWorldProjectionCore(VcmiWorldClient client, string? manifestDigest = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _manifestDigest = string.IsNullOrWhiteSpace(manifestDigest) ? null : manifestDigest;
    }

    static JsonNode? Clone(JsonNode? n) => n is null ? null : JsonNode.Parse(n.ToJsonString());
    static JsonObject CloneObj(JsonObject o) => (JsonObject)JsonNode.Parse(o.ToJsonString())!;
    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static int? IntOf(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Floor(d) == d) return (int)d;
        return null;
    }
    static bool IsObj(JsonNode? n) => n is JsonObject;
    static JsonObject Refusal(string code, string message) => new()
    {
        ["ok"] = false, ["refusal"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    JsonObject NewSession(string sessionId, string? chatId) => new()
    {
        ["sessionId"] = sessionId,
        ["chatId"] = chatId,
        ["snapshot"] = null,
        ["revision"] = 0,
        ["lastEventSeq"] = 0,
        ["cursor"] = 0,
        ["events"] = new JsonArray(),
        ["dirty"] = true,
        ["fenced"] = false,
        ["fenceRefusal"] = null,
        ["heroLink"] = null,
        ["lastError"] = null,
    };

    JsonObject GetSession(string? sessionId)
    {
        var key = string.IsNullOrWhiteSpace(sessionId) ? "default" : sessionId!;
        if (!_sessions.TryGetValue(key, out var state))
            _sessions[key] = state = NewSession(string.IsNullOrWhiteSpace(sessionId) ? "default" : sessionId!, null);
        return state;
    }

    public JsonObject SetChat(string? sessionId, string? chatId)
    {
        var state = GetSession(sessionId);
        if (!string.IsNullOrWhiteSpace(chatId) && Str(state["chatId"]) != chatId)
        {
            state["chatId"] = chatId;
            state["dirty"] = true;
        }
        return state;
    }

    public JsonObject GateRefusal(JsonNode? refusal)
    {
        var code = Str(refusal?["code"]) ?? "world_not_configured";
        var message = Str(refusal?["message"]) ?? "VCMI World API is not enabled";
        var result = Refusal(code, message);
        if (refusal?["details"] is JsonNode details) result["refusal"]!["details"] = Clone(details);
        return result;
    }

    public async Task<JsonObject> VerifyHealthAsync()
    {
        if (!_client.Enabled) return Refusal("world_not_configured", "VCMI World API is not enabled");
        var health = await _client.HealthAsync().ConfigureAwait(false);
        if (!health.Ok || health.Status != 200 || health.Body is null)
            return Refusal(Str(health.Body?["error"]?["code"]) ?? "world_not_ready",
                Str(health.Body?["error"]?["message"]) ?? "VCMI World API is not ready");
        var body = health.Body;
        if (IntOf(body["protocolVersion"]) != 1)
            return Refusal("content_mismatch", "VCMI World API protocol version mismatch");
        if (_manifestDigest is not null && Str(body["manifestDigest"]) != _manifestDigest)
            return Refusal("content_mismatch", "VCMI server loaded a different world manifest digest");
        var state = Str(body["state"]) ?? "";
        if (state != "ready")
            return Refusal(state == "not_managed" ? "not_managed" : "not_ready", $"VCMI World API state is {state}");
        return new JsonObject { ["ok"] = true, ["health"] = CloneObj(body) };
    }

    public async Task<JsonObject> ResyncAsync(string? sessionId = null, string? chatId = null)
    {
        var state = GetSession(sessionId);
        if (!string.IsNullOrWhiteSpace(chatId)) state["chatId"] = chatId;
        var health = await VerifyHealthAsync().ConfigureAwait(false);
        if (!(health["ok"] is JsonValue hv && hv.TryGetValue<bool>(out var ok) && ok))
        {
            state["lastError"] = Clone(health["refusal"]);
            return health;
        }
        var snapshot = await _client.SnapshotAsync("player", 0).ConfigureAwait(false);
        if (!snapshot.Ok || snapshot.Status != 200 || snapshot.Body is null)
        {
            var error = snapshot.Body?["error"];
            var denied = Refusal(Str(error?["code"]) ?? "world_snapshot_failed",
                Str(error?["message"]) ?? "World snapshot unavailable");
            state["lastError"] = Clone(denied["refusal"]);
            return denied;
        }
        var body = snapshot.Body;
        state["snapshot"] = CloneObj(body);
        state["revision"] = IntOf(body["revision"]) ?? 0;
        state["lastEventSeq"] = IntOf(body["lastEventSeq"]) ?? 0;
        state["cursor"] = IntOf(body["lastEventSeq"]) ?? 0;
        state["dirty"] = false;
        state["fenced"] = false;
        state["fenceRefusal"] = null;
        state["lastError"] = null;
        return new JsonObject
        {
            ["ok"] = true,
            ["snapshot"] = CloneObj(body),
            ["revision"] = state["revision"]!.GetValue<int>(),
            ["lastEventSeq"] = state["lastEventSeq"]!.GetValue<int>(),
        };
    }

    public async Task<JsonObject> EnsureSyncedAsync(string? sessionId = null, string? chatId = null, bool fresh = false)
    {
        var state = GetSession(sessionId);
        if (!string.IsNullOrWhiteSpace(chatId)) state["chatId"] = chatId;
        if (state["fenced"] is JsonValue fv && fv.TryGetValue<bool>(out var fenced) && fenced)
        {
            var fr = state["fenceRefusal"];
            var refused = Refusal(Str(fr?["code"]) ?? "content_mismatch", Str(fr?["message"]) ?? "World session fenced");
            if (fr?["details"] is JsonNode details) refused["refusal"]!["details"] = Clone(details);
            return refused;
        }
        var dirty = state["dirty"] is JsonValue dv && dv.TryGetValue<bool>(out var d) && d;
        if (fresh || dirty || state["snapshot"] is null)
            return await ResyncAsync(sessionId, chatId).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["snapshot"] = Clone(state["snapshot"]),
            ["revision"] = state["revision"]!.GetValue<int>(),
            ["lastEventSeq"] = state["lastEventSeq"]!.GetValue<int>(),
        };
    }

    public async Task<JsonObject> PollEventsAsync(string? sessionId = null, string? chatId = null, bool fresh = false)
    {
        var state = GetSession(sessionId);
        if (!string.IsNullOrWhiteSpace(chatId)) state["chatId"] = chatId;
        var ready = await EnsureSyncedAsync(sessionId, chatId, fresh).ConfigureAwait(false);
        if (!(ready["ok"] is JsonValue rv && rv.TryGetValue<bool>(out var rok) && rok)) return ready;
        var cursor = state["cursor"]!.GetValue<int>();
        var result = await _client.EventsAsync(cursor, "player", 0).ConfigureAwait(false);
        var errorCode = Str(result.Body?["error"]?["code"]);
        if (result.Status == 409 && (errorCode == "resync_required" || result.ResyncRequired))
        {
            var resynced = await ResyncAsync(sessionId, chatId).ConfigureAwait(false);
            if (!(resynced["ok"] is JsonValue rv2 && rv2.TryGetValue<bool>(out var ok2) && ok2)) return resynced;
            return new JsonObject
            {
                ["ok"] = true, ["resynced"] = true, ["events"] = new JsonArray(),
                ["revision"] = state["revision"]!.GetValue<int>(),
                ["lastEventSeq"] = state["lastEventSeq"]!.GetValue<int>(),
                ["cursor"] = state["cursor"]!.GetValue<int>(),
            };
        }
        if (!result.Ok || result.Status != 200 || result.Body is null)
            return Refusal(errorCode ?? "world_events_failed", Str(result.Body?["error"]?["message"]) ?? "World events unavailable");
        var body = result.Body;
        var incoming = body["events"] as JsonArray ?? new JsonArray();
        var events = state["events"] as JsonArray ?? new JsonArray();
        var seen = new HashSet<int>();
        foreach (var ev in events.OfType<JsonObject>())
            if (IntOf(ev["seq"]) is int seq) seen.Add(seq);
        foreach (var ev in incoming.OfType<JsonObject>())
        {
            if (ev.ContainsKey("seq") && IsObj(ev) && IntOf(ev["seq"]) is int seq && seen.Contains(seq)) continue;
            events.Add(CloneObj(ev));
            if (IntOf(ev["seq"]) is int addedSeq) seen.Add(addedSeq);
        }
        while (events.Count > MaxEventLog) events.RemoveAt(0);
        state["events"] = events;
        var maxSeq = cursor;
        var maxRev = state["revision"]!.GetValue<int>();
        foreach (var ev in incoming.OfType<JsonObject>())
        {
            if (IntOf(ev["seq"]) is int seq) maxSeq = Math.Max(maxSeq, seq);
            if (IntOf(ev["revision"]) is int rev) maxRev = Math.Max(maxRev, rev);
        }
        state["cursor"] = maxSeq;
        if (maxRev > state["revision"]!.GetValue<int>())
        {
            state["revision"] = maxRev;
            state["dirty"] = true;
        }
        if (IntOf(body["lastEventSeq"]) is int lastSeq) state["lastEventSeq"] = lastSeq;
        return new JsonObject
        {
            ["ok"] = true, ["resynced"] = false, ["events"] = Clone(incoming),
            ["revision"] = state["revision"]!.GetValue<int>(),
            ["lastEventSeq"] = state["lastEventSeq"]!.GetValue<int>(),
            ["cursor"] = state["cursor"]!.GetValue<int>(),
            ["snapshotDirty"] = state["dirty"]!.GetValue<bool>(),
        };
    }

    public JsonObject ApplyCommitted(string? sessionId = null, int? revision = null, JsonArray? events = null)
    {
        var state = GetSession(sessionId);
        if (revision.HasValue && revision.Value > state["revision"]!.GetValue<int>())
            state["revision"] = revision.Value;
        if (events is not null && events.Count > 0)
        {
            var existing = state["events"] as JsonArray ?? new JsonArray();
            var seen = new HashSet<int>();
            foreach (var ev in existing.OfType<JsonObject>())
                if (IntOf(ev["seq"]) is int seq) seen.Add(seq);
            foreach (var ev in events.OfType<JsonObject>())
            {
                if (IntOf(ev["seq"]) is int seq && seen.Contains(seq)) continue;
                existing.Add(CloneObj(ev));
                if (IntOf(ev["seq"]) is int addedSeq) seen.Add(addedSeq);
            }
            while (existing.Count > MaxEventLog) existing.RemoveAt(0);
            state["events"] = existing;
        }
        state["dirty"] = true;
        return new JsonObject
        {
            ["revision"] = state["revision"]!.GetValue<int>(),
            ["lastEventSeq"] = state["lastEventSeq"]!.GetValue<int>(),
            ["cursor"] = state["cursor"]!.GetValue<int>(),
        };
    }

    public void Fence(string code, string message)
    {
        foreach (var state in _sessions.Values)
        {
            state["fenced"] = true;
            state["fenceRefusal"] = new JsonObject { ["code"] = code, ["message"] = message };
        }
    }

    public int SetCursor(string? sessionId, int after)
    {
        var state = GetSession(sessionId);
        state["cursor"] = after;
        return after;
    }

    public async Task<JsonObject> ToMapObservationAsync(string? sessionId = null, string? chatId = null,
        string? mapInstanceId = null, JsonObject? interaction = null)
    {
        var synced = await EnsureSyncedAsync(sessionId, chatId).ConfigureAwait(false);
        if (!(synced["ok"] is JsonValue rv && rv.TryGetValue<bool>(out var ok) && ok)) return synced;
        var state = GetSession(sessionId);
        var snapshot = state["snapshot"] as JsonObject ?? new JsonObject();
        var hero = (snapshot["heroes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
        JsonObject? sourceObject = null;
        var wantedKey = Str(interaction?["objectKey"]) ?? Str(interaction?["storyId"]);
        if (!string.IsNullOrWhiteSpace(wantedKey) && snapshot["objects"] is JsonArray objects)
        {
            var match = objects.OfType<JsonObject>().FirstOrDefault(o =>
                Str(o["objectKey"]) == wantedKey || Str(o["storyId"]) == wantedKey);
            if (match is not null)
            {
                var monster = Str(match["kind"]) == "monster";
                sourceObject = new JsonObject
                {
                    ["objectRef"] = Str(match["storyId"]) ?? Str(match["objectKey"]) ?? "",
                    ["kind"] = Str(match["kind"]) ?? "",
                };
                if (match["position"] is JsonNode pos) sourceObject["position"] = Clone(pos);
                if (monster && match["army"] is JsonArray army && army.Count > 0 && army[0] is JsonObject stack)
                {
                    if (IntOf(stack["creatureId"]) is int cid) sourceObject["monsterId"] = cid.ToString();
                    if (IntOf(stack["count"]) is int count) sourceObject["count"] = count;
                }
            }
        }
        var value = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["mapRef"] = Str(snapshot["mapRef"]) is { Length: > 0 } mapRef ? mapRef : Str(state["chatId"]) ?? "",
            ["source"] = "vcmi",
        };
        if (!string.IsNullOrWhiteSpace(mapInstanceId)) value["mapInstanceId"] = mapInstanceId;
        if (hero is not null)
        {
            var heroObj = new JsonObject { ["heroId"] = Str(hero["storyId"]) ?? Str(hero["objectKey"]) ?? "hero:0" };
            if (hero["position"] is JsonNode hpos) heroObj["position"] = Clone(hpos);
            value["hero"] = heroObj;
        }
        if (sourceObject is not null) value["sourceObject"] = sourceObject;
        return new JsonObject
        {
            ["ok"] = true, ["value"] = value,
            ["revision"] = state["revision"]!.GetValue<int>(),
            ["lastEventSeq"] = state["lastEventSeq"]!.GetValue<int>(),
        };
    }

    public async Task<JsonObject> LinkHeroAsync(string? sessionId, string characterId, string? chatId = null, string? mapInstanceId = null)
    {
        if (string.IsNullOrWhiteSpace(characterId))
            return Refusal("invalid_request", "characterId is required for hero link");
        var state = GetSession(sessionId);
        if (!string.IsNullOrWhiteSpace(chatId)) state["chatId"] = chatId;
        var synced = await EnsureSyncedAsync(sessionId, chatId).ConfigureAwait(false);
        if (!(synced["ok"] is JsonValue rv && rv.TryGetValue<bool>(out var ok) && ok)) return synced;
        var heroes = (synced["snapshot"]?["heroes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
        if (state["heroLink"] is JsonObject existing
            && heroes.Any(h => Str(h["objectKey"]) == Str(existing["heroObjectKey"])))
        {
            return new JsonObject { ["ok"] = true, ["link"] = CloneObj(existing), ["revision"] = state["revision"]!.GetValue<int>() };
        }
        var hero = heroes.FirstOrDefault(h => !string.IsNullOrWhiteSpace(Str(h["objectKey"])));
        if (hero is null) return Refusal("hero_not_ready", "No VCMI hero in player snapshot to link");
        var link = new JsonObject
        {
            ["characterId"] = characterId.Trim(),
            ["heroObjectKey"] = Str(hero["objectKey"]),
            ["chatId"] = state["chatId"] is null ? null : Clone(state["chatId"]),
            ["mapInstanceId"] = mapInstanceId,
            ["linkedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
        };
        if (Str(hero["storyId"]) is { Length: > 0 } storyId) link["storyId"] = storyId;
        if (Str(hero["instanceName"]) is { Length: > 0 } instanceName) link["instanceName"] = instanceName;
        state["heroLink"] = CloneObj(link);
        return new JsonObject { ["ok"] = true, ["link"] = CloneObj(link), ["revision"] = state["revision"]!.GetValue<int>() };
    }

    public JsonObject GetState(string? sessionId = null)
    {
        var state = GetSession(sessionId);
        return new JsonObject
        {
            ["sessionId"] = Clone(state["sessionId"]),
            ["chatId"] = Clone(state["chatId"]),
            ["revision"] = state["revision"]!.GetValue<int>(),
            ["lastEventSeq"] = state["lastEventSeq"]!.GetValue<int>(),
            ["cursor"] = state["cursor"]!.GetValue<int>(),
            ["dirty"] = state["dirty"]!.GetValue<bool>(),
            ["fenced"] = state["fenced"]!.GetValue<bool>(),
            ["snapshot"] = Clone(state["snapshot"]),
            ["events"] = Clone(state["events"]),
            ["lastError"] = Clone(state["lastError"]),
        };
    }

    public void Reset(string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) _sessions.Clear();
        else _sessions.Remove(sessionId!);
    }
}
