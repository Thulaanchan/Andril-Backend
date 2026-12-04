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
                    var photoProcessorApproved = context.ApplicationServices?
                        .GetService<Andril.Common.Accounts.Profiles.IProfileImageInspector>()?.IsApprovedAndConfigured == true;
                    using var notificationScope = context.ApplicationServices?.CreateScope();
                    var notificationRepo = notificationScope?.ServiceProvider
                        .GetService<Andril.Communication.Interfaces.INotificationRepository>();
                    var notificationsPersistenceEnabled = notificationRepo is not null
                        && notificationRepo is not Andril.Communication.Notifications.DenyAllNotificationRepository;
                    operation.Description = controller.ControllerTypeInfo.AsType() switch
                    {
                        var type when type == typeof(ProfilePhotosController) =>
                            photoProcessorApproved
                                ? "Processes and stores verified private profile JPEG media using the approved image normalizer."
                                : "Unavailable with the current photo-processing registration. Requests that reach the readiness check return 503.",
                        var type when type == typeof(NotificationsController) =>
                            notificationsPersistenceEnabled
                                ? "Lists and updates module-scoped notifications backed by verified PostgreSQL notification storage."
                                : "Unavailable with the current fail-closed notification authorization and storage registrations.",
                        _ => operation.Description
                    };
                    if (controller.ControllerTypeInfo.AsType() == typeof(ProfilePhotosController))
                    {
                        // These handlers read Request.Body and return File directly, so inference
                        // alone cannot describe their existing binary transport contract.
                        if (controller.ActionName == nameof(ProfilePhotosController.Post))
                            operation.RequestBody = new OpenApiRequestBody
                            {
                                Required = true,
                                Content = new Dictionary<string, OpenApiMediaType>
                                {
                                    ["application/octet-stream"] = new()
                                    { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } }
                                }
                            };
                        if (controller.ActionName == nameof(ProfilePhotosController.Content))
                        {
                            operation.Responses ??= new OpenApiResponses();
                            operation.Responses["200"] = new OpenApiResponse
                            {
                                Description = "Authorized private JPEG bytes; current readiness gate still applies.",
                                Content = new Dictionary<string, OpenApiMediaType>
                                {
                                    ["image/jpeg"] = new()
                                    { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } }
                                }
                            };
                        }
                    }
                }

                return Task.CompletedTask;
            });
        });
        return services;
    }
}
