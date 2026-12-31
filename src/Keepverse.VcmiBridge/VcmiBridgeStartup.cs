using Keepverse.VcmiBridge;

[assembly: HostingStartup(typeof(VcmiBridgeStartup))]

namespace Keepverse.VcmiBridge;

/// <summary>
/// How the bridge attaches itself: ASP.NET Core's hosting-startup contract. Installed under
/// <c>bridges/Keepverse.VcmiBridge/</c> it is loaded by FusionRpg.Server, which knows nothing about VCMI;
/// removed, the server runs the same and the boards keep their placeholder art.
/// </summary>
public sealed class VcmiBridgeStartup : IHostingStartup
{
    const string Prefix = "/assets/vcmi";

    public void Configure(IWebHostBuilder builder) =>
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, Route>());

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
