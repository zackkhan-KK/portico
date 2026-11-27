// What a page puts in ViewData["Shell"] to get the console chrome (a rail before <main>, a command bar in the header) from the one
// shared _Layout. A page that sets nothing gets the public chrome, exactly as before. Nothing here is tenant data or a decision: it is
// only what to draw. Who may see a console page is decided by the page's own authorization, never by this model.
namespace Portico.Api.Web;

/// <param name="Rail">Destinations, drawn as nav.rail before main. Null or empty: no rail.</param>
/// <param name="CommandBar">The header's command bar. Null: none.</param>
/// <param name="LandmarkLabel">The rail's accessible name ("Staff"). A page with more than one nav needs different names.</param>
/// <param name="HeaderTitle">The line under the organisation name in the console header ("Staff review"). Null: the tenant's portal title.</param>
public sealed record ShellModel(
    IReadOnlyList<RailItem>? Rail = null,
    CommandBarModel? CommandBar = null,
    string? LandmarkLabel = null,
    string? HeaderTitle = null);

/// <summary>One destination in the rail. It is current (aria-current="page") when the request path is at or under <paramref name="Href"/>.</summary>
public sealed record RailItem(string Label, string Href);

/// <param name="Search">An optional search form, drawn as form[role=search] inside the bar. The bar itself is not a landmark role.</param>
/// <param name="Account">Who is signed in, as text beside the controls. Supply it ONLY when someone is signed in: the layout prefixes it
/// with hidden text "Signed in as ", so a name on a signed-out page would be announced as a lie. Null, empty or whitespace: nothing is drawn.</param>
/// <param name="Controls">Account controls and sign-out: a button when there is no Href, a link styled as a button when there is.</param>
public sealed record CommandBarModel(CommandSearch? Search = null, string? Account = null, IReadOnlyList<CommandControl>? Controls = null);

/// <param name="Action">Where the form goes (GET).</param>
/// <param name="Label">The visible label of the search box.</param>
public sealed record CommandSearch(string Action, string Label, string Name = "q", string? Value = null);

/// <param name="Id">The control's id, for the page's own script.</param>
/// <param name="AlertId">If set, an empty element with this id follows the control: where a failure of its action is told.</param>
public sealed record CommandControl(string Label, string? Id = null, string? Href = null, string? AlertId = null);
