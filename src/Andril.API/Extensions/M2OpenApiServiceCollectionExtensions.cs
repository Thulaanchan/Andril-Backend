using Andril.API.Controllers.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.OpenApi;

namespace Andril.API.Extensions;

internal static class M2OpenApiServiceCollectionExtensions
{
    internal static IServiceCollection AddM2RuntimeOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                const string scheme = "supabaseBearer";
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes[scheme] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    Description = "Supabase user access token. Account and onboarding operations also require a confirmed identity."
                };
                document.Security =
                [
                    new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(scheme, document)] = [] }
                ];
                return Task.CompletedTask;
            });
            options.AddOperationTransformer((operation, context, _) =>
            {
                var action = context.Description.ActionDescriptor;
                if (action.EndpointMetadata.OfType<IAllowAnonymous>().Any())
                    operation.Security = [];

                if (action is ControllerActionDescriptor controller)
                {
                    operation.Description = controller.ControllerTypeInfo.AsType() switch
                    {
                        var type when type == typeof(ProfilePhotosController) =>
                            "Unavailable with the current photo-processing registration. Requests that reach the readiness check return 503.",
                        var type when type == typeof(NotificationsController) =>
                            "Unavailable with the current fail-closed notification authorization and storage registrations.",
                        _ => operation.Description
                    };
                }

                return Task.CompletedTask;
            });
        });
        return services;
    }
}
