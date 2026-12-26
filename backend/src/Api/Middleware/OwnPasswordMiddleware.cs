using HRNexus.Domain.Constants;
using Microsoft.AspNetCore.Authorization;

namespace HRNexus.Api.Middleware;

/// <summary>Marks the one signed-in endpoint that works while the password is still the one somebody else set.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AllowTemporaryPasswordAttribute : Attribute;

/// <summary>
/// Refuses every endpoint that needs a signed-in person (the notification hub too) while their password is one somebody else set and
/// so knows. New endpoints are refused by default. The mark is in the access token, which is issued again when the password is changed.
/// </summary>
public class OwnPasswordMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint()?.Metadata;
        if (context.User.HasClaim(c => c.Type == AppConstants.MustChangePasswordClaim)
            && endpoint?.GetMetadata<IAuthorizeData>() is not null
            && endpoint.GetMetadata<IAllowAnonymous>() is null
            && endpoint.GetMetadata<AllowTemporaryPasswordAttribute>() is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Choose your own password first.", code = "password_change_required" });
            return;
        }
        await next(context);
    }
}
