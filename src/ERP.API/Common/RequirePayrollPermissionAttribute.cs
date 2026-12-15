using System.Security.Claims;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Common;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequirePayrollPermissionAttribute : Attribute, IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        if (http.User.Identity?.IsAuthenticated != true)
        {
            context.Result = new UnauthorizedResult();
            return;
        }
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? http.User.FindFirstValue("sub"), out var id) ||
            !Guid.TryParse(http.User.FindFirstValue("tenant_id"), out var tenantId))
        {
            context.Result = new ForbidResult();
            return;
        }
        var db = http.RequestServices.GetRequiredService<ErpDbContext>();
        if (!await db.Users.AnyAsync(u => u.Id == id && u.TenantAccountId == tenantId && u.CanManagePayroll, http.RequestAborted))
            context.Result = new ForbidResult();
    }
}
