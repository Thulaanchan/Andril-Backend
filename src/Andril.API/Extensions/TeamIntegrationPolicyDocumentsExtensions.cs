namespace Andril.API.Extensions;

/// <summary>Synthetic policy notices for local TeamIntegration acceptance only.</summary>
public static class TeamIntegrationPolicyDocumentsExtensions
{
    public static WebApplication MapTeamIntegrationPolicyDocuments(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment() ||
            !app.Configuration.GetValue<bool>("Andril:TeamIntegration:Enabled"))
            return app;

        var documents = new Dictionary<string, (string Title, string Body)>(StringComparer.Ordinal)
        {
            ["terms"] = ("Synthetic Terms and Conditions", "Use this isolated test service with synthetic identities and test data only."),
            ["privacy"] = ("Synthetic Privacy Policy", "This test environment stores synthetic account, profile and activity data for integration verification."),
            ["community-guidelines"] = ("Synthetic Community Guidelines", "Use respectful synthetic content. Do not submit real personal information or real safety incidents.")
        };

        app.MapGet("/team-integration/policies/{document}", (string document) =>
        {
            if (!documents.TryGetValue(document, out var policy))
                return Results.NotFound();
            var html = $"<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>{policy.Title}</title><main><h1>{policy.Title}</h1><p>TEAM INTEGRATION TEST DOCUMENT — NOT AN APPROVED PRODUCTION POLICY.</p><p>{policy.Body}</p></main></html>";
            return Results.Content(html, "text/html; charset=utf-8");
        }).AllowAnonymous().ExcludeFromDescription();
        return app;
    }
}
