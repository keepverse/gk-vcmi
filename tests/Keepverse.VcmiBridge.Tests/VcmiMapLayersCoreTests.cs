using System.Text.Json.Nodes;
using Keepverse.VcmiBridge;
using Xunit;

namespace Keepverse.VcmiBridge.Tests;

public class VcmiMapLayersCoreTests
{
    static JsonNode Fixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Goldens", "vcmi-layers-golden.json");
        return JsonNode.Parse(File.ReadAllText(path))!;
    }
    static JsonObject? O(JsonNode? n) => n as JsonObject;
    static void Same(JsonNode? expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"expected {expected?.ToJsonString()} actual {actual?.ToJsonString()}");

    [Fact]
    public void Terrain_tags_seeds_bands_hero_band_and_qi_frames_match_node_golden()
    {
        var fixture = Fixture();
        foreach (var c in (JsonArray)fixture["terrainTags"]!)
        {
            var actual = new JsonArray(VcmiMapLayersCore.TerrainTagsForVcmiTerrain(c!["terrain"]).Select(t => (JsonNode?)t).ToArray());
            Same(c["tags"], actual);
        }
        foreach (var c in (JsonArray)fixture["seeds"]!)
            Assert.Equal(c!["seed"]!.GetValue<uint>(), VcmiMapLayersCore.QiMapSeed(O(c["snap"]), c["level"]!.GetValue<int>()));
        foreach (var c in (JsonArray)fixture["bands"]!)
        {
            var actual = VcmiMapLayersCore.QiFieldBandAt(O(c!["snap"]), c["tile"]);
            if (c["band"] is null) Assert.Null(actual);
            else Assert.Equal(c["band"]!.GetValue<string>(), actual);
        }
        foreach (var c in (JsonArray)fixture["heroBands"]!)
        {
            var actual = VcmiMapLayersCore.HeroQiFieldBand(O(c!["snap"]));
            if (c["band"] is null) Assert.Null(actual);
            else Assert.Equal(c["band"]!.GetValue<string>(), actual);
        }
        foreach (var c in (JsonArray)fixture["frames"]!)
        {
            var input = (JsonObject)c!["input"]!;
            var actual = VcmiMapLayersCore.ComputeQiLayerFrame(input);
            Same(c["result"], actual);
        }
    }

    [Fact]
    public void Marked_loot_tile_pick_and_snapshot_presence_match_node_golden()
    {
        var fixture = Fixture();
        foreach (var c in (JsonArray)fixture["loot"]!)
        {
            var actual = VcmiMarkedLootCore.PickKeepverseLootTile(O(c!["snapshot"]));
            if (c["tile"] is null) Assert.Null(actual);
            else Same(c["tile"], actual);
        }
        foreach (var c in (JsonArray)fixture["lootHas"]!)
            Assert.Equal(c!["has"]!.GetValue<bool>(), VcmiMarkedLootCore.SnapshotHasMarkedLoot(O(c["snapshot"])));
        Assert.Equal("dss:object:tome-of-earth", VcmiMarkedLootCore.KeepverseMarkedLootContentRef);
    }
    [Fact]
    public void Qi_layer_manifest_catalog_and_six_band_legend_match_bridge_contract()
    {
        var manifest = VcmiMapLayersCore.QiLayerManifest;
        Assert.Equal("qi", manifest["id"]!.GetValue<string>());
        Assert.Equal(1, manifest["version"]!.GetValue<int>());
        Assert.Equal("cultivation", manifest["ownerSystem"]!.GetValue<string>());
        Assert.Equal("qi-field", manifest["sourceId"]!.GetValue<string>());
        Assert.Equal("bands", manifest["render"]!.GetValue<string>());
        Assert.True(manifest["defaultVisible"]!.GetValue<bool>());
        var legendBands = manifest["legend"]!.AsArray().Select(n => n!["band"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "absent", "barren", "thin", "ordinary", "rich", "blessed" }, legendBands);
        Assert.All(manifest["legend"]!.AsArray(), n => Assert.StartsWith("qi.density.", n!["labelKey"]!.GetValue<string>()));
        var catalog = VcmiMapLayersCore.MapLayerCatalog;
        Assert.Single(catalog);
        Assert.True(JsonNode.DeepEquals(manifest, catalog[0]));
    }

}
