using Stowaway.Service.Access;
using Stowaway.Service.Hosting;
using Stowaway.Service.Updates;

namespace Stowaway.Service.Api;

public sealed record UpdateStatusResponse(
    string Current,
    bool Suggest,
    DateTimeOffset? CheckedAt,
    string? Error,
    ReleaseInfo? Available,
    bool CanInstall,
    InstallProgress Install);

public sealed record UpdateSettingsBody(bool Suggest);

public static class UpdateEndpoints
{
    public static RouteGroupBuilder MapUpdateEndpoints(this RouteGroupBuilder api)
    {
        var updates = api.MapGroup("/updates");

        updates.MapGet("/", (UpdateService service) => Status(service));

        // Asking GitHub, and choosing whether to be told, can't destroy, redirect or expose anything.
        updates.MapPost("/check", async (UpdateService service, CancellationToken ct) =>
            {
                await service.CheckAsync(ct);
                return Status(service);
            })
            .AllowWithoutFreshCode();

        updates.MapPut("/settings", (UpdateSettingsBody body, UpdateService service) =>
            {
                service.Save(service.Settings with { Suggest = body.Suggest });
                return Status(service);
            })
            .AllowWithoutFreshCode();

        // Installing runs a downloaded program as SYSTEM: from this computer only.
        updates.MapPost("/install", (UpdateService service, HttpContext context) =>
            {
                var error = service.StartInstall(context.User.Identity?.Name ?? "unknown");
                return error is null
                    ? Results.Accepted(value: Status(service))
                    : Results.Problem(error, statusCode: StatusCodes.Status409Conflict);
            })
            .RequireAuthorization(AccessPolicies.LocalOnly);

        return api;
    }

    private static UpdateStatusResponse Status(UpdateService service) =>
        new(service.Current, service.Settings.Suggest, service.CheckedAt, service.Error, service.Available, service.CanInstall, service.Install);
}
