using System.Text;
using System.Text.Json.Nodes;

namespace Keepverse.VcmiBridge;

/// <summary>
/// W12 T12.4 VCMI world runtime manifest digest/preflight core ported from
/// bridge v1/world-runtime.mjs: FNV-1a 64-bit digest, sidecar path rule,
/// manifest schema/contentRefs validation, sidecar digest match. Filesystem
/// read/launch/port/token host remains host shell; tokens never logged.
/// </summary>
public static class VcmiWorldRuntimeCore
{
    public const int WorldProtocolVersion = 1;

    public static string Fnv1a64Hex(string text)
    {
        unchecked
        {
            ulong hash = 1469598103934665603UL;
            foreach (var b in Encoding.UTF8.GetBytes(text ?? ""))
            {
                hash ^= b;
                hash *= 1099511628211UL;
            }
            return hash.ToString("x16");
        }
    }

    public static string WorldManifestDigest(string text) => $"fnv1a64:{Fnv1a64Hex(text)}";

    public static string SidecarDigestPath(string? manifestPath)
    {
        var path = manifestPath ?? "";
        if (path.EndsWith("storyteller-manifest.json", StringComparison.OrdinalIgnoreCase))
            return path[..^"storyteller-manifest.json".Length] + "storyteller-manifest.digest";
        return $"{path}.digest";
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool IsOne(JsonNode? n) => n is JsonValue v
        && ((v.TryGetValue<int>(out var i) && i == 1) || (v.TryGetValue<long>(out var l) && l == 1)
            || (v.TryGetValue<double>(out var d) && d == 1));

    public static JsonObject ValidateManifestText(
        string manifestText, string? sidecarDigest, bool sidecarExists,
        string manifestPath, string sidecarPath)
    {
        var errors = new JsonArray();
        JsonNode? manifest = null;
        var parsedOk = true;
        try { manifest = JsonNode.Parse(manifestText); }
        catch (Exception ex) { parsedOk = false; errors.Add($"manifest is not valid JSON: {ex.Message}"); }
        var computedDigest = WorldManifestDigest(manifestText);
        if (parsedOk)
        {
            var m = manifest as JsonObject;
            if (!(m is not null && IsOne(m["schemaVersion"]))) errors.Add("manifest.schemaVersion must be 1");
            if (!(m is not null && IsOne(m["protocolVersion"]))) errors.Add($"manifest.protocolVersion must be {WorldProtocolVersion}");
            if (Str(m?["modId"]) is not { Length: > 0 } || Str(m?["modId"])!.Trim().Length == 0)
                errors.Add("manifest.modId is required");
            JsonArray? refs = m?["contentRefs"] as JsonArray;
            if (refs is null || refs.Count == 0) errors.Add("manifest.contentRefs must be a non-empty array");
            if (refs is not null)
                for (var index = 0; index < refs.Count; index++)
                {
                    var entry = refs[index] as JsonObject;
                    if (entry is null || Str(entry["contentRef"]) is not { Length: > 0 } || Str(entry["contentRef"])!.Trim().Length == 0)
                        errors.Add($"manifest.contentRefs[{index}].contentRef is required");
                    if (entry is null || Str(entry["kind"]) is not { Length: > 0 } || Str(entry["kind"])!.Trim().Length == 0)
                        errors.Add($"manifest.contentRefs[{index}].kind is required");
                    if (entry is not null && entry.ContainsKey("rpgItem") && entry["rpgItem"] is not null)
                    {
                        var item = entry["rpgItem"];
                        if (!(item is JsonValue bv && bv.TryGetValue<bool>(out var flag)))
                            errors.Add($"manifest.contentRefs[{index}].rpgItem must be a boolean");
                        else if (flag && Str(entry["kind"]) != "object")
                            errors.Add($"manifest.contentRefs[{index}].rpgItem is only valid for object entries");
                    }
                }
        }
        string? storedSidecar = null;
        if (!sidecarExists)
            errors.Add($"manifest digest file not found: {sidecarPath}");
        else
        {
            storedSidecar = sidecarDigest?.Trim();
            if (!string.IsNullOrEmpty(storedSidecar) && storedSidecar != computedDigest)
                errors.Add($"manifest digest mismatch: sidecar {storedSidecar} != manifest {computedDigest}");
        }
        return new JsonObject
        {
            ["ok"] = errors.Count == 0,
            ["manifestPath"] = manifestPath,
            ["sidecarPath"] = sidecarPath,
            ["manifest"] = manifest is null ? null : JsonNode.Parse(manifest.ToJsonString()),
            ["manifestText"] = manifestText,
            ["computedDigest"] = computedDigest,
            ["sidecarDigest"] = storedSidecar,
            ["errors"] = errors,
        };
    }

    /// <summary>Host file read wrapper (deterministic validation above; absolute path via host fs).</summary>
    public static JsonObject ReadWorldManifestPackage(string? manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
            return new JsonObject
            {
                ["ok"] = false, ["manifestPath"] = null, ["errors"] = new JsonArray("manifest path is not configured"),
                ["computedDigest"] = "",
            };
        var absolutePath = Path.GetFullPath(manifestPath);
        if (!File.Exists(absolutePath))
            return new JsonObject
            {
                ["ok"] = false, ["manifestPath"] = absolutePath,
                ["errors"] = new JsonArray($"manifest not found: {absolutePath}"), ["computedDigest"] = "",
            };
        string manifestText;
        try { manifestText = File.ReadAllText(absolutePath); }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["ok"] = false, ["manifestPath"] = absolutePath,
                ["errors"] = new JsonArray($"manifest unreadable: {ex.Message}"), ["computedDigest"] = "",
            };
        }
        var sidecarPath = SidecarDigestPath(absolutePath);
        string? sidecar = null;
        var exists = File.Exists(sidecarPath);
        if (exists)
        {
            try { sidecar = File.ReadAllText(sidecarPath); }
            catch (Exception ex)
            {
                var result = ValidateManifestText(manifestText, sidecar, false, absolutePath, sidecarPath);
                ((JsonArray)result["errors"]!).Add($"manifest digest unreadable: {ex.Message}");
                result["ok"] = false;
                return result;
            }
        }
        return ValidateManifestText(manifestText, sidecar, exists, absolutePath, sidecarPath);
    }
}
