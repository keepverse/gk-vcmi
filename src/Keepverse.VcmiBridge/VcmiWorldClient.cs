using System.Text;
using System.Text.Json.Nodes;

namespace Keepverse.VcmiBridge;

public sealed record VcmiWorldResponse(
    bool Ok, int Status, JsonObject? Body, bool ResyncRequired, string? TransportError);

/// <summary>
/// Authenticated HTTP client for the VCMI World Runtime API (/world/health,
/// /world/snapshot, /world/events, /world/apply). Tokens stay inside the bridge
/// process and are never logged; transport failures map to structured errors.
/// </summary>
public sealed class VcmiWorldClient
{
    public const int DefaultProtocolVersion = 1;
    public string BaseUrl { get; }
    public int ProtocolVersion { get; }
    readonly string _token;
    readonly string? _simToken;
    readonly HttpClient _http;
    readonly TimeSpan _timeout;

    public VcmiWorldClient(string baseUrl, string token, HttpClient? http = null, string? simToken = null,
        int protocolVersion = DefaultProtocolVersion, TimeSpan? timeout = null)
    {
        BaseUrl = (baseUrl ?? "").TrimEnd('/');
        _token = token ?? "";
        _simToken = simToken;
        _http = http ?? new HttpClient();
        _timeout = timeout ?? TimeSpan.FromSeconds(8);
        ProtocolVersion = protocolVersion;
    }

    public bool Enabled => BaseUrl.Length > 0 && _token.Length > 0;
    public bool SimulationScopeConfigured => !string.IsNullOrEmpty(_simToken);

    public async Task<VcmiWorldResponse> RequestAsync(string pathname, string method = "GET",
        string? tokenOverride = null, JsonNode? body = null, CancellationToken cancellationToken = default)
    {
        if (!Enabled)
            return new VcmiWorldResponse(false, 0,
                new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "world_not_configured", ["message"] = "VCMI World API is not configured" } },
                false, "world_not_configured");
        using var request = new HttpRequestMessage(new HttpMethod(method), BaseUrl + pathname);
        request.Headers.TryAddWithoutValidation("accept", "application/json");
        request.Headers.TryAddWithoutValidation("authorization", $"Bearer {tokenOverride ?? _token}");
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            JsonObject? parsed = null;
            if (text.Length > 0)
            {
                try { parsed = JsonNode.Parse(text) as JsonObject; }
                catch
                {
                    parsed = new JsonObject
                    {
                        ["ok"] = false,
                        ["error"] = new JsonObject { ["code"] = "invalid_response", ["message"] = $"World API returned non-JSON ({(int)response.StatusCode})" },
                    };
                }
            }
            var ok = response.IsSuccessStatusCode && parsed is not null
                && !(parsed["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var pb) && !pb);
            var resync = (parsed?["resyncRequired"] is JsonValue rv && rv.TryGetValue<bool>(out var rb) && rb)
                || (parsed?["error"] is JsonObject err && err["code"] is JsonValue cv && cv.TryGetValue<string>(out var code) && code == "resync_required");
            return new VcmiWorldResponse(ok, (int)response.StatusCode, parsed, resync, null);
        }
        catch (Exception ex)
        {
            return new VcmiWorldResponse(false, 0,
                new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "world_unavailable", ["message"] = ex.Message } },
                false, ex.Message);
        }
    }

    public Task<VcmiWorldResponse> HealthAsync(CancellationToken ct = default) =>
        RequestAsync("/world/health", cancellationToken: ct);

    public Task<VcmiWorldResponse> SnapshotAsync(string view = "player", int player = 0, CancellationToken ct = default)
    {
        var token = view == "simulation" ? _simToken : _token;
        if (string.IsNullOrEmpty(token))
            return Task.FromResult(new VcmiWorldResponse(false, 0,
                new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "forbidden_scope", ["message"] = "Simulation token is not configured" } }, false, null));
        var query = view == "simulation" ? "view=simulation" : $"view=player&player={player}";
        return RequestAsync($"/world/snapshot?{query}", tokenOverride: token, cancellationToken: ct);
    }

    public Task<VcmiWorldResponse> EventsAsync(int after = 0, string view = "player", int player = 0, CancellationToken ct = default)
    {
        var token = view == "simulation" ? _simToken : _token;
        if (string.IsNullOrEmpty(token))
            return Task.FromResult(new VcmiWorldResponse(false, 0,
                new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "forbidden_scope", ["message"] = "Simulation token is not configured" } }, false, null));
        var query = view == "simulation" ? "view=simulation" : $"view=player&player={player}";
        return RequestAsync($"/world/events?after={after}&{query}", tokenOverride: token, cancellationToken: ct);
    }

    public Task<VcmiWorldResponse> ApplyAsync(string requestId, JsonArray ops, long? expectedRevision = null, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["requestId"] = requestId,
            ["protocolVersion"] = ProtocolVersion,
        };
        if (expectedRevision.HasValue) body["expectedRevision"] = expectedRevision.Value;
        body["ops"] = JsonNode.Parse(ops.ToJsonString());
        return RequestAsync("/world/apply", "POST", body: body, cancellationToken: ct);
    }
}
