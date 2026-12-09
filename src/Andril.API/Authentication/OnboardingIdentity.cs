using Andril.Common.Accounts.Onboarding;

namespace Andril.API.Authentication;

internal sealed record ConfirmedIdentityFeature(Guid Subject);

// Explicitly composed routes outside the existing prefixes use the same
// verifier, request quota and no-store boundary. HTTP callers cannot set metadata.
internal sealed record ConfirmedIdentityRequired;

public sealed class OnboardingIdentity(IHttpContextAccessor accessor) : IOnboardingIdentity
{
    public bool IsConfirmedFor(Guid subject) => subject != Guid.Empty
        && accessor.HttpContext?.Features.Get<ConfirmedIdentityFeature>()?.Subject == subject;
}

internal static class IdentityProtectedRoutes
{
    internal static bool Contains(HttpContext context) => Contains(context.Request.Path)
        || context.GetEndpoint()?.Metadata.GetMetadata<ConfirmedIdentityRequired>() is not null;

    internal static bool IsOnboarding(PathString path) =>
        path.StartsWithSegments("/api/v1/onboarding", StringComparison.OrdinalIgnoreCase);

    internal static bool Contains(PathString path) => IsOnboarding(path)
        || path.StartsWithSegments("/api/v1/account", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/v1/notifications", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/v1/economy", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/v1/hobbies", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/v1/admin", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/v1/social", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/v1/groups", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/v1/learning", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/v1/ai", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/home", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/classrooms", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/cvs", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/portfolios", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/diary", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/activities", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/xp", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/disclosure", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/people", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/learning/mentorship-offers", StringComparison.OrdinalIgnoreCase);
}
