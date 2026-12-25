using Microsoft.AspNetCore.Mvc;
using ExitLink.Application.Settings;

namespace ExitLink.Web.Endpoints;

public static class GatewayEndpoints
{
    public static IEndpointRouteBuilder MapGatewayEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/gateway")
            .RequireAuthorization()
            .WithTags("gateway");

        group.MapGet("", async (IGatewayConfigService svc, CancellationToken ct) => Results.Ok(await svc.GetAsync(ct)));

        group.MapPut("", async (
            [FromBody] GatewayConfigDto dto,
            IGatewayConfigService svc,
            CancellationToken ct) =>
        {
            await svc.UpdateAsync(dto, ct);
            return Results.Ok(await svc.GetAsync(ct));
        });

        group.MapPost("/generate-keypair", async (IGatewayConfigService svc, CancellationToken ct) =>
        {
            var kp = await svc.GenerateKeypairAsync(ct);
            return Results.Ok(new { kp.PrivateKey, kp.PublicKey });
        });

        group.MapPost("/reset-template", async (IGatewayConfigService svc, CancellationToken ct) =>
        {
            var content = await svc.ResetTemplateToDefaultAsync(ct);
            return Results.Ok(new { bytes = content.Length });
        });

        return endpoints;
    }
}
