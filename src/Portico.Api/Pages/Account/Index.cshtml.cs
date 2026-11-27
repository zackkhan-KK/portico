// GET /account: the signed-in home. The businesses on this account (once each, each with an edit link) and its latest applications.
// Row-level security decides which businesses and applications are the account's; this page asks for "all" and receives its own.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Features.Business;
using Portico.Api.Web;

namespace Portico.Api.Pages.Account;

public sealed record BusinessLine(Guid Id, string LegalName);

public sealed class IndexModel : BusinessPageModel
{
    public const int RecentApplications = 5;

    public IReadOnlyList<BusinessLine> Businesses { get; private set; } = [];
    public IReadOnlyList<BusinessRecordsEndpoints.AppItem> Applications { get; private set; } = [];
    public bool MoreApplications { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!TenantResolved) return NotFound();
        if (!await IdentifyAsync()) return ToSignIn();
        var ct = HttpContext.RequestAborted;
        Businesses = (await Db.QueryAsync<BusinessLine>("select id, legal_name from business order by legal_name, id", null, ct)).ToList();
        var (items, next) = await BusinessRecordsEndpoints.ListWithWordsAsync(Db, RecentApplications, null, null, ct);
        Applications = items;
        MoreApplications = next is not null;
        return Page();
    }
}
