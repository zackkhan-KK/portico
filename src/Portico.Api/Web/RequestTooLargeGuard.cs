// STUB for the red run (finding 7). Replaced by the real guard in the next commit.
using Microsoft.AspNetCore.Mvc.Filters;

namespace Portico.Api.Web;

[AttributeUsage(AttributeTargets.Class)]
public sealed class RequestTooLargeGuardAttribute(long limitBytes) : Attribute, IAuthorizationFilter, IOrderedFilter
{
    public int Order => 950;
    public long LimitBytes { get; } = limitBytes;
    public void OnAuthorization(AuthorizationFilterContext context) { }
}
