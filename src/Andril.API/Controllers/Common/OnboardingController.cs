using Andril.Common.Accounts.Onboarding;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.API.Controllers.Common;

[ApiController]
[Authorize]
[Route("api/v1/onboarding")]
public sealed class OnboardingController(
    IOnboardingStatusService onboarding,
    IModuleHomeAdmissionService? admission = null) : ControllerBase
{
    [HttpGet("status")]
    [ProducesResponseType<OnboardingStatus>(StatusCodes.Status200OK)]
    public async Task<ActionResult<OnboardingStatus>> Get(CancellationToken cancellationToken) =>
        Ok(await onboarding.GetAsync(cancellationToken));

    [HttpGet("modules/{module}/admission")]
    [ProducesResponseType<ModuleHomeAdmissionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ModuleHomeAdmissionResponse>> GetModuleAdmission(
        string module,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!ModuleNames.IsValid(module) || admission is null)
            return BadRequest();

        var result = await admission.EvaluateAsync(module, cancellationToken);
        var response = new ModuleHomeAdmissionResponse(
            result.Module,
            result.Admitted,
            result.Admitted,
            result.Admitted,
            result.NextStep,
            result.BlockingDependency);
        return Ok(response);
    }
}
