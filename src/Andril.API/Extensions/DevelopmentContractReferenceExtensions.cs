namespace Andril.API.Extensions;

/// <summary>
/// Development-only contract reference. The existing Program loopback middleware
/// protects both Swagger UIs and all /openapi paths. No business routes are enabled.
/// </summary>
internal static class DevelopmentContractReferenceExtensions
{
    private static readonly (string File, string Label)[] Contracts =
    [
        ("andril-api.v1.yaml", "Application / Admin — contract reference"),
        ("shared-groups.v1.yaml", "Shared Groups — contract reference"),
        ("social-matching.v1.yaml", "Social Matching — contract reference"),
        ("social-questionnaire.v1.yaml", "Social Questionnaire — contract reference"),
        ("social-received-likes.v1.yaml", "Social Received Likes — contract reference"),
        ("learning-catalogue.v1.json", "Learning Catalogue — contract reference")
    ];

    internal static void MapDevelopmentContractReference(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment()) return;

        foreach (var file in Contracts.Select(contract => contract.File).Append("api-inventory.v1.json"))
        {
            var resource = $"Andril.ContractReference.{file}";
            var contentType = file.EndsWith(".json", StringComparison.Ordinal)
                ? "application/json"
                : "application/yaml";
            app.MapGet($"/openapi/contracts/{file}", (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var stream = typeof(DevelopmentContractReferenceExtensions).Assembly
                    .GetManifestResourceStream(resource);
                return stream is null ? Results.NotFound() : Results.Stream(stream, contentType);
            }).AllowAnonymous().ExcludeFromDescription();
        }

        // Register the nested runtime UI before the broader reference prefix.
        app.UseSwaggerUI(options =>
        {
            options.RoutePrefix = "swagger/runtime";
            options.DocumentTitle = "ANDRIL — registered runtime APIs";
            options.SwaggerEndpoint("/openapi/v1.json", "Registered runtime operations");
        });

        app.UseSwaggerUI(options =>
        {
            options.RoutePrefix = "swagger";
            options.DocumentTitle = "ANDRIL — contract reference (read-only)";
            foreach (var (file, label) in Contracts)
                options.SwaggerEndpoint($"/openapi/contracts/{file}", label);
            options.SwaggerEndpoint("/openapi/v1.json", "Registered runtime operations — execute at /swagger/runtime");
            options.SupportedSubmitMethods();
        });
    }
}
