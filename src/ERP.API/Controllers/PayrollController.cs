using ERP.API.Common;
using Microsoft.AspNetCore.Mvc;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/payroll")]
[RequirePayrollPermission]
public sealed class PayrollController : ControllerBase
{
    [HttpGet("access")]
    public IActionResult Access() => NoContent();
}
