using System.Text.Json.Nodes;
using FusionRpg.Contracts;
using FusionRpg.Core.GameFlow;
using FusionRpg.Data.Kernel;
using Keepverse.VcmiBridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Keepverse.VcmiBridge.Tests;

public class VcmiBridgeStartupCompositionTests : IAsyncLifetime
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "gk-vcmi-startup-" + Guid.NewGuid().ToString("N"));
    DataKernel _kernel = null!;
    GameFlowStore _flow = null!;
    WebApplication _app = null!;
    readonly FakeActionGateway _fakeGateway = new();

    sealed class FakeActionGateway : ActionGatewayPort
    {
        public ActionGatewayContext? LastContext { get; private set; }
        public ActionProposal<WorldPatchActionRequest, WorldPatchApplyResult>? LastProposal { get; private set; }
        public Task<MutationResult<TResult>> ExecuteAsync<TArgs, TResult>(ActionProposal<TArgs, TResult> proposal, ActionGatewayContext context)
        {
            LastContext = context;
            if (proposal is ActionProposal<WorldPatchActionRequest, WorldPatchApplyResult> wp)
            {
                LastProposal = wp;
                var result = (TResult)(object)new WorldPatchApplyResult("world:req-1", 9, null, new[] { "object.spawned" });
                return Task.FromResult(MutationResult<TResult>.Committed(result,
                    new ReceiptRef("world:req-1", context.RequestId, "intent", null)));
            }
            return Task.FromResult(MutationResult<TResult>.Refused(new Refusal("invalid_request", "unexpected action")));
        }
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _kernel = new DataKernel(new DataKernelOptions { Path = Path.Combine(_dir, "host.db") });
        _flow = new GameFlowStore(_kernel);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_flow);
        builder.Services.AddSingleton<ActionGatewayPort>(_fakeGateway);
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
        Assert.NotNull(_app.Services.GetRequiredService<IVcmiWorldProjectionPort>());
        Assert.NotNull(_app.Services.GetRequiredService<IVcmiWorldGatewayPort>());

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

        // WorldSim producer via the HostingStartup-composed projection + ActionGatewayPort adapter.
        var projectionPort = _app.Services.GetRequiredService<IVcmiWorldProjectionPort>();
        var gatewayPort = _app.Services.GetRequiredService<IVcmiWorldGatewayPort>();
        var produced = await VcmiWorldSimProducerCore.ApplyWorldSimEventsAsync(
            new JsonArray(new JsonObject
            {
                ["type"] = "zone.respawn.ready",
                ["payload"] = new JsonObject { ["zoneId"] = "zone-1", ["respawnAtMinute"] = 2 },
            }), "chat-1", "sess-1", "tick-1", gatewayPort, projectionPort);
        Assert.True(produced["ok"]!.GetValue<bool>(), produced.ToJsonString());
        // Client has no configured VCMI world endpoint in the test, so projection refusal is reported per zone.
        Assert.False(produced["applied"]![0]!["ok"]!.GetValue<bool>());
        Assert.NotEqual("world_gateway_unavailable", produced["applied"]![0]!["code"]!.GetValue<string>());

        var gatewayChain = _app.Services.GetRequiredService<IVcmiWorldGatewayPort>();
        var chainResult = await gatewayChain.ExecuteProposalAsync(new JsonObject
        {
            ["requestId"] = "req-1", ["action"] = "apply_world_patch", ["source"] = "world_sim",
            ["payload"] = new JsonObject { ["chatId"] = "chat-1", ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove_object", ["objectKey"] = "m1" }) },
        }, "sess-1");
        Assert.True(chainResult["ok"]!.GetValue<bool>(), chainResult.ToJsonString());
        Assert.Equal("chat-1", _fakeGateway.LastContext!.ChatId);
        Assert.Equal("sess-1", _fakeGateway.LastContext.ChatSessionId);
        Assert.Equal("camp-1", _fakeGateway.LastContext.CampaignId);
        Assert.Equal("m1", _fakeGateway.LastContext.MapInstanceId);
        Assert.Equal("req-1", _fakeGateway.LastProposal!.ProposalId);
        Assert.False(gate.CanTick(null));
        var report = VcmiBridgeLoadability.Report();
        Assert.Contains("MapObservationPort", report["ports"]!.AsArray().Select(n => n!.GetValue<string>()));
    }
}
