namespace Andril.API.Extensions;

internal static class RestrictedCorsConfiguration
{
    internal static string[] ReadAllowedOrigins(IConfiguration configuration, bool isDevelopment)
    {
        var origins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        if (origins.Distinct(StringComparer.Ordinal).Count() != origins.Length)
            throw new InvalidOperationException("Duplicate CORS origins are not allowed.");

        foreach (var origin in origins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || string.IsNullOrWhiteSpace(uri.Host)
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
                || uri.AbsolutePath != "/" || uri.GetLeftPart(UriPartial.Authority) != origin
                || (uri.Scheme != Uri.UriSchemeHttps
                    && !(isDevelopment && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "localhost")))
                throw new InvalidOperationException("CORS origins must be explicit HTTPS origins (or Development localhost HTTP).");
        }

        return origins;
    }
}
