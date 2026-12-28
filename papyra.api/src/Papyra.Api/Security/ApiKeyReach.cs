using System.Security.Claims;

namespace Papyra.Api.Security;

public static class ApiKeyReach
{
    private static readonly PathString[] SignedInOnly =
    [
        "/api/account",
        "/api/admin",
        "/api/auth",
        "/api/backups",
        "/api/capture",
        "/api/git",
        "/api/import/dayone",
        "/api/import/journal",
        "/api/instance-backup",
        "/api/jobs",
        "/api/keys",
        "/api/logs",
        "/api/notifications/destinations",
        "/api/webhooks",
    ];

    public static bool NeedsSignIn(string method, PathString path)
    {
        var reading = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        if (reading && path.StartsWithSegments("/api/auth/me")) return false;
        if (path.StartsWithSegments("/api/settings")) return !reading;
        return SignedInOnly.Any(prefix => path.StartsWithSegments(prefix));
    }

    public static ClaimsPrincipal WithoutRoles(ClaimsPrincipal user) =>
        new(user.Identities.Select(identity => new ClaimsIdentity(
            identity.Claims.Where(claim => claim.Type != ClaimTypes.Role),
            identity.AuthenticationType)));
}
