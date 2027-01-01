using System.Text.Json.Nodes;
using FusionRpg.Contracts;
using FusionRpg.Core.GameFlow;
using FusionRpg.Data.Kernel;
using Keepverse.VcmiBridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Keepverse.VcmiBridge.Tests;

public class VcmiBridgeStartupCompositionTests : IAsyncLifetime
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "gk-vcmi-startup-" + Guid.NewGuid().ToString("N"));
    DataKernel _kernel = null!;
    GameFlowStore _flow = null!;
    WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _kernel = new DataKernel(new DataKernelOptions { Path = Path.Combine(_dir, "host.db") });
        _flow = new GameFlowStore(_kernel);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_flow);
        new VcmiBridgeStartup().Configure(builder.WebHost);
        _app = builder.Build();
        await Task.CompletedTask;
    }
    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _kernel.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task Hosting_startup_registers_all_w9_ports_platform_context_and_tick_gate()
    {
        Assert.NotNull(_app.Services.GetRequiredService<VcmiWorldClient>());
        Assert.NotNull(_app.Services.GetRequiredService<IVcmiMapContextSource>());
        Assert.NotNull(_app.Services.GetRequiredService<MapObservationPort>());
        Assert.NotNull(_app.Services.GetRequiredService<MapOutcomePort>());
        Assert.NotNull(_app.Services.GetRequiredService<WorldPatchApplyPort>());
        Assert.NotNull(_app.Services.GetRequiredService<HeroRespawnPort>());
        Assert.NotNull(_app.Services.GetRequiredService<MapTemplatePickPort>());
        Assert.NotNull(_app.Services.GetRequiredService<VcmiTemplateProvisioner>());
        Assert.NotNull(_app.Services.GetRequiredService<VcmiRuntimeTickGate>());
        Assert.NotNull(_app.Services.GetRequiredService<VcmiWorldProjectionCore>());

        _flow.ApplyCommands(new GameFlowCommand[]
        {
            new GameFlowCommand.CreateCampaign("camp-1"),
            new GameFlowCommand.ActivateCampaign("camp-1"),
            new GameFlowCommand.CreateChatSession("sess-1", "camp-1", new ChatRef("chat-1")),
            new GameFlowCommand.CreateMapInstance("m1", "camp-1", "Maps/X"),
        }, new GameFlowCommitOptions { RequestId = "setup" });
        // Create a map instance and bind it to the chat session via canonical commands.
        var state = _flow.GetState();
        Assert.NotNull(state);

        var contexts = _app.Services.GetRequiredService<IVcmiMapContextSource>();
        var chatResolved = await contexts.ResolveAsync(MapObservationQuery.ForChat("chat-1"));
        Assert.True(chatResolved.Ok, chatResolved.Refusal?.Message);
        Assert.Equal("Maps/X", chatResolved.Value!.MapRef);
        var missing = await contexts.ResolveAsync(MapObservationQuery.ForChat("chat-missing"));
        Assert.False(missing.Ok);
        Assert.Equal("map_context_unavailable", missing.Refusal!.Code);

        var resolved = await contexts.ResolveAsync(MapObservationQuery.ForMapInstance("m1"));
        Assert.True(resolved.Ok, resolved.Refusal?.Message);
        Assert.Equal("Maps/X", resolved.Value!.MapRef);
        Assert.Equal("defined", resolved.Value.State);
        var tickGate = _app.Services.GetRequiredService<VcmiRuntimeTickGate>();
        Assert.False(tickGate.CanTick("m1"));
        var gate = _app.Services.GetRequiredService<VcmiRuntimeTickGate>();
        Assert.False(gate.CanTick("no-map"));
        Assert.False(gate.CanTick(null));
        var report = VcmiBridgeLoadability.Report();
        Assert.Contains("MapObservationPort", report["ports"]!.AsArray().Select(n => n!.GetValue<string>()));
    }
}
