namespace Andril.API.Authentication;

public sealed class SupabaseAuthOptions
{
    public string ProjectUrl { get; set; } = "";
    public string SigningAlgorithm { get; set; } = "";
    public string Audience { get; set; } = "authenticated";
    public bool AllowLoopbackQaIssuer { get; set; }

    // Pin discovery to a hosted Supabase project. Custom domains/self-hosting need
    // a separately reviewed trust configuration; token claims never select a URL.
    public bool TryGetIssuer(out string issuer, bool isDevelopment = false)
    {
        issuer = "";
        if (SigningAlgorithm is not ("ES256" or "RS256") || Audience != "authenticated" ||
            !Uri.TryCreate(ProjectUrl, UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/")
            return false;

        if (uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            System.Text.RegularExpressions.Regex.IsMatch(uri.Host,
                "^[a-z0-9-]+\\.supabase\\.co$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
        {
            issuer = uri.GetLeftPart(UriPartial.Authority) + "/auth/v1";
            return true;
        }

        // Local self-hosted QA is an explicit Development-only exception, pinned
        // to the isolated stack's loopback gateway and asymmetric signing key.
        if (isDevelopment && AllowLoopbackQaIssuer && SigningAlgorithm == "ES256" &&
            uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && uri.Port == 15431 && !uri.IsDefaultPort)
        {
            issuer = uri.GetLeftPart(UriPartial.Authority);
            return true;
        }

        return false;
    }

    public static string AuthEndpoint(string issuer, string path, bool loopbackQa) =>
        issuer + (loopbackQa ? "/auth/v1" : "") + path;
}
