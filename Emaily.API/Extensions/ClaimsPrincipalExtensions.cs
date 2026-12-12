using System.Security.Claims;

namespace Emaily.API.Extensions;

public static class ClaimsPrincipalExtensions
{
    public static Guid GetUserId(this ClaimsPrincipal principal)
    {
        string? IdString = principal.GetUserIdString();
        return IdString != null ? Guid.Parse(IdString) : Guid.Empty;
    }
    public static string? GetUserIdString(this ClaimsPrincipal principal)
        => principal.FindFirstValue(ClaimTypes.NameIdentifier);

    public static string? GetUserEmail(this ClaimsPrincipal principal)
        => principal.FindFirstValue(ClaimTypes.Email);

    public static string? GetUserName(this ClaimsPrincipal principal)
        => principal.FindFirstValue(ClaimTypes.Name);
}