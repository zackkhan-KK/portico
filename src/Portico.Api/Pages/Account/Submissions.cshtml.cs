// GET /account/submissions: every application the account has sent, newest first, 50 at a time, each with where it stands in THIS
// organisation's words for that form. A bad cursor is a 400 page with a way back, never an empty list.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Features.Business;
using Portico.Api.Features.Staff;
using Portico.Api.Web;

namespace Portico.Api.Pages.Account;

public sealed class SubmissionsModel : BusinessPageModel
{
    public const int PageSize = 50;

    public IReadOnlyList<BusinessRecordsEndpoints.AppItem> Applications { get; private set; } = [];
    public string? NextCursor { get; private set; }
    public bool BadCursor { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? cursor)
    {
        if (!TenantResolved) return NotFound();
        if (!await IdentifyAsync()) return ToSignIn();
        DateTime? afterAt = null;
        Guid? afterId = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!StaffBusinessesEndpoints.Cursor.TryDecode(cursor, out var decoded))
            {
                BadCursor = true;
                return PageWithStatus(StatusCodes.Status400BadRequest);
            }
            (afterAt, afterId) = (decoded.CreatedAt, decoded.Id);
        }
        var (items, next) = await BusinessRecordsEndpoints.ListWithWordsAsync(Db, PageSize, afterAt, afterId, HttpContext.RequestAborted);
        Applications = items;
        NextCursor = next;
        return Page();
    }
}
