using FusionRpg.Contracts;
using FusionRpg.Data.Kernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: HostingStartup(typeof(Keepverse.VcmiBridge.VcmiBridgeStartup))]

namespace Keepverse.VcmiBridge;

/// <summary>
/// How the bridge attaches itself: ASP.NET Core's hosting-startup contract. Installed under
/// <c>bridges/Keepverse.VcmiBridge/</c> it is loaded by FusionRpg.Server, which knows nothing about VCMI;
/// removed, the server runs the same and the boards keep their placeholder art.
/// Registers the W12 W9 bridge ports over the host's canonical GameFlow/DataKernel services
/// (optional: unresolved VCMI world client stays disabled/refuses cleanly).
/// </summary>
public sealed class VcmiBridgeStartup : IHostingStartup
{
    const string Prefix = "/assets/vcmi";

    public void Configure(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, Route>();
            services.AddSingleton(sp => VcmiBridgeHostComposition.CreateWorldClientFromEnvironment());
            services.AddSingleton<IVcmiMapContextSource, GameFlowMapContextSource>();
            services.AddSingleton<MapObservationPort, VcmiMapObservationPort>();
            services.AddSingleton<MapOutcomePort, VcmiMapOutcomePort>();
            services.AddSingleton<WorldPatchApplyPort, VcmiWorldPatchApplyPort>();
            services.AddSingleton<HeroRespawnPort, VcmiHeroRespawnPort>();
            services.AddSingleton(sp => VcmiBridgeHostComposition.CreateTemplateProvisionerFromEnvironment());
            services.AddSingleton<MapTemplatePickPort, VcmiMapTemplatePickPort>();
            services.AddSingleton(sp => VcmiBridgeHostComposition.CreateTickGate(sp.GetRequiredService<GameFlowStore>()));
            services.AddSingleton(sp => new VcmiWorldProjectionCore(
                sp.GetRequiredService<VcmiWorldClient>(),
                Environment.GetEnvironmentVariable("STORY_TELLER_WORLD_MANIFEST_DIGEST")));
            services.AddSingleton<IVcmiWorldProjectionPort>(sp =>
                new VcmiWorldProjectionAdapter(sp.GetRequiredService<VcmiWorldProjectionCore>()));
            services.AddSingleton<IVcmiWorldGatewayPort>(sp =>
                new VcmiActionGatewayPort(sp.GetService<ActionGatewayPort>(), sp.GetRequiredService<GameFlowStore>()));
        });
    }

    /// <summary>Answers the bridge's own prefix ahead of the host's pipeline; everything else passes.</summary>
    sealed class Route : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.MapWhen(
                ctx => HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Path.StartsWithSegments(Prefix),
                branch => branch.Run(async ctx =>
                {
                    ctx.Request.Path.StartsWithSegments(Prefix, out var rest);
                    var result = await AssetStreamProxyEndpoints.ServeAsync(rest.Value!.TrimStart('/'), ctx);
                    await result.ExecuteAsync(ctx);
                }));
            next(app);
        };
    }
}
