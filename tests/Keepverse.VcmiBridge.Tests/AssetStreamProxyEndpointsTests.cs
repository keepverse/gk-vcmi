using Keepverse.VcmiBridge;
using Xunit;

namespace Keepverse.VcmiBridge.Tests;

// Cache placement is the bridge's whole persistence contract: player-owned
// bytes on the player's machine, never shipped. These tests pin the env
// precedence and the hashed file naming the proxy has always used.
[Collection("environment")] // both suites set the process-wide cache variables
public class AssetStreamProxyEndpointsTests : IDisposable
{
    string? _cacheEnv;
    string? _dataEnv;

    public AssetStreamProxyEndpointsTests()
    {
        _cacheEnv = Environment.GetEnvironmentVariable("FUSIONRPG_ASSET_CACHE");
        _dataEnv = Environment.GetEnvironmentVariable("FUSIONRPG_DATA");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("FUSIONRPG_ASSET_CACHE", _cacheEnv);
        Environment.SetEnvironmentVariable("FUSIONRPG_DATA", _dataEnv);
    }

    void ClearEnv()
    {
        Environment.SetEnvironmentVariable("FUSIONRPG_ASSET_CACHE", null);
        Environment.SetEnvironmentVariable("FUSIONRPG_DATA", null);
    }

    [Fact]
    public void CacheRoot_prefers_explicit_cache_env()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gk-vcmi-test-cache");
        Environment.SetEnvironmentVariable("FUSIONRPG_ASSET_CACHE", dir);
        Environment.SetEnvironmentVariable("FUSIONRPG_DATA", Path.Combine(Path.GetTempPath(), "gk-vcmi-test-data"));

        Assert.Equal(dir, AssetStreamProxyEndpoints.CacheRoot());
    }

    [Fact]
    public void CacheRoot_falls_back_to_data_dir_asset_cache()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "gk-vcmi-test-data");
        ClearEnv();
        Environment.SetEnvironmentVariable("FUSIONRPG_DATA", dataDir);

        Assert.Equal(Path.Combine(dataDir, "asset-cache"), AssetStreamProxyEndpoints.CacheRoot());
    }

    [Fact]
    public void CacheRoot_falls_back_to_beside_executable()
    {
        ClearEnv();

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "asset-cache"), AssetStreamProxyEndpoints.CacheRoot());
    }

    [Theory]
    [InlineData("/catalog", ".bin")]
    [InlineData("/images/CMBKGRMT.BMP.png", ".png")]
    [InlineData("/creatures/griffin/frames.json", ".json")]
    [InlineData("/creatures/griffin/frames.JSON", ".json")]
    public void CacheFileFor_maps_extension_case_insensitively(string restPath, string ext)
    {
        var dir = Path.Combine(Path.GetTempPath(), "gk-vcmi-test-cache");
        Environment.SetEnvironmentVariable("FUSIONRPG_ASSET_CACHE", dir);
        Environment.SetEnvironmentVariable("FUSIONRPG_DATA", null);

        var file = AssetStreamProxyEndpoints.CacheFileFor(restPath);

        Assert.Equal(dir, Path.GetDirectoryName(file));
        Assert.EndsWith(ext, file, StringComparison.Ordinal);
        // 64 hex chars of SHA-256 keep the cache flat regardless of rest depth.
        Assert.Equal(64 + ext.Length, Path.GetFileName(file)!.Length);
    }

    [Fact]
    public void CacheFileFor_is_stable_and_path_sensitive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gk-vcmi-test-cache");
        Environment.SetEnvironmentVariable("FUSIONRPG_ASSET_CACHE", dir);
        Environment.SetEnvironmentVariable("FUSIONRPG_DATA", null);

        var a1 = AssetStreamProxyEndpoints.CacheFileFor("/creatures/griffin/frames.json");
        var a2 = AssetStreamProxyEndpoints.CacheFileFor("/creatures/griffin/frames.json");
        var b = AssetStreamProxyEndpoints.CacheFileFor("/creatures/archer/frames.json");

        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
    }
}
