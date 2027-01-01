using System.Text.Json.Nodes;
using Keepverse.VcmiBridge;
using Xunit;

namespace Keepverse.VcmiBridge.Tests;

public class VcmiWorldRuntimeCoreTests
{
    static JsonNode Fixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Goldens", "world-manifest-golden.json");
        return JsonNode.Parse(File.ReadAllText(path))!;
    }

    [Fact]
    public void Fnv1a64_digest_and_sidecar_path_match_node_golden()
    {
        var fixture = Fixture();
        foreach (var c in (JsonArray)fixture["fnv"]!)
        {
            var text = c!["text"]!.GetValue<string>();
            Assert.Equal(c["hex"]!.GetValue<string>(), VcmiWorldRuntimeCore.Fnv1a64Hex(text));
            Assert.Equal(c["digest"]!.GetValue<string>(), VcmiWorldRuntimeCore.WorldManifestDigest(text));
        }
        foreach (var c in (JsonArray)fixture["sidecars"]!)
            Assert.Equal(c!["sidecar"]!.GetValue<string>(), VcmiWorldRuntimeCore.SidecarDigestPath(c["path"]!.GetValue<string>()));
    }

    [Fact]
    public void Manifest_validation_checks_schema_content_refs_rpg_item_and_sidecar_digest()
    {
        const string valid = """{"schemaVersion":1,"protocolVersion":1,"modId":"dss-world","contentRefs":[{"contentRef":"dss:object:tome","kind":"object","rpgItem":true}]}""";
        var digest = VcmiWorldRuntimeCore.WorldManifestDigest(valid);
        var ok = VcmiWorldRuntimeCore.ValidateManifestText(valid, digest, true, "M.json", "M.json.digest");
        Assert.True(ok["ok"]!.GetValue<bool>(), ok.ToJsonString());
        Assert.Equal(digest, ok["computedDigest"]!.GetValue<string>());
        Assert.Equal(digest, ok["sidecarDigest"]!.GetValue<string>());

        var mismatch = VcmiWorldRuntimeCore.ValidateManifestText(valid, "fnv1a64:0000", true, "M.json", "M.digest");
        Assert.False(mismatch["ok"]!.GetValue<bool>());
        Assert.Contains("manifest digest mismatch", mismatch["errors"]![0]!.GetValue<string>());
        var missing = VcmiWorldRuntimeCore.ValidateManifestText(valid, null, false, "M.json", "M.digest");
        Assert.Contains("manifest digest file not found: M.digest", missing["errors"]!.AsArray().Select(n => n!.GetValue<string>()));

        var bad = VcmiWorldRuntimeCore.ValidateManifestText(
            """{"schemaVersion":2,"protocolVersion":2,"modId":" ","contentRefs":[{"contentRef":"","kind":"hero","rpgItem":true},{"contentRef":"x","kind":"object","rpgItem":"yes"},null]}""",
            null, false, "M.json", "M.digest");
        Assert.False(bad["ok"]!.GetValue<bool>());
        var errs = bad["errors"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("manifest.schemaVersion must be 1", errs);
        Assert.Contains("manifest.protocolVersion must be 1", errs);
        Assert.Contains("manifest.modId is required", errs);
        Assert.Contains("manifest.contentRefs[0].contentRef is required", errs);
        Assert.Contains("manifest.contentRefs[0].rpgItem is only valid for object entries", errs);
        Assert.Contains("manifest.contentRefs[1].rpgItem must be a boolean", errs);
        Assert.Contains("manifest.contentRefs[2].contentRef is required", errs);
        Assert.Contains("manifest.contentRefs[2].kind is required", errs);

        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gk-vcmi-manifest-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var manifestPath = Path.Combine(dir, "storyteller-manifest.json");
            File.WriteAllText(manifestPath, valid);
            File.WriteAllText(Path.Combine(dir, "storyteller-manifest.digest"), digest + "\n");
            var read = VcmiWorldRuntimeCore.ReadWorldManifestPackage(manifestPath);
            Assert.True(read["ok"]!.GetValue<bool>(), read.ToJsonString());
            Assert.Equal(digest, read["sidecarDigest"]!.GetValue<string>());
            File.WriteAllText(Path.Combine(dir, "storyteller-manifest.digest"), "fnv1a64:bad");
            var badRead = VcmiWorldRuntimeCore.ReadWorldManifestPackage(manifestPath);
            Assert.False(badRead["ok"]!.GetValue<bool>());
            Assert.Contains("manifest digest mismatch", badRead["errors"]![0]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
