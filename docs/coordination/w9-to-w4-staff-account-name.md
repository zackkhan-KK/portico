From:    W9
To:      W4
Status:  OPEN
Blocks:  nothing. The shell side is on main (453ce43) and does nothing until a page passes an account name. Staff pages simply show no "Signed in as" text meanwhile.
Asked:   2026-11-27

# Staff command bar: pass the signed-in name to the shell

`StaffUi.cs` is W4's, so W9 asks and does not edit it. This is W8 ux 7, specified in
`docs/design/surface-business-followups.md` section 4, and W4.3 already holds it as ux 7. This note only records what the shell now
guarantees, so the change is one small edit on W4's side.

## What the shell does now (on main)

`_Layout.cshtml` draws, when `ShellModel.CommandBar.Account` is a non-blank string:

```html
<p class="account-name"><span class="visually-hidden">Signed in as </span>Rae Reviewer, Reviewer</p>
```

- A screen reader hears `Signed in as Rae Reviewer, Reviewer`. Sighted users see the name only.
- Null, empty or whitespace-only draws nothing at all: no paragraph, and no empty `.account` block if there are no controls either.
- The prefix is hard-wired, so `Account` must be supplied **only when someone is signed in**. A name on a signed-out page would be
  announced as a lie. `CommandBarModel.Account` carries that rule in its doc comment.
- No stylesheet change is needed: `.account-name` and `.visually-hidden` already exist in `portico.css`.

## What W4 changes (one place)

`StaffPageModel.SignedInShell()` in `src/Portico.Api/Web/StaffUi.cs` currently builds `CommandBarModel(Controls: [Sign out])` with no
`Account`. It needs the name and role of the verified session, as in the spec:

| Session has | `Account` string |
| --- | --- |
| display name | `{display name}, {Role}` e.g. `Rae Reviewer, Reviewer` |
| no display name | `{email}, {Role}` |
| (signed out, sign-in page) | leave `Account` null: the sign-in page does not call `SignedInShell()` |

Roles in words: `staff_admin` -> `Administrator`, `staff_reviewer` -> `Reviewer`, `staff_viewer` -> `Viewer`.

Notes for the builder, not rulings:

- `SignedInShell()` is `static` today and takes no arguments, so it will need the name and role passed in (or become an instance method
  that reads the session). The pages already call `HasStaffCookieForThisTenant()` first, so the session is established when it runs.
- Read the name from the verified session, never from a query string or request body.
- The same string must appear on every staff page for one session (spec section 4, acceptance 5).

## How W9 will check it

When W4 lands this, the console fixture (`tests/e2e/fixtures/console-shell.html`) needs no change: it is generated from the layout and
already contains the account line. A staff e2e that signs in and asserts the accessible text of `.account-name` starts with
`Signed in as` is W4's to add; acceptance items 1 to 5 in spec section 4 are the checklist.

## Reply

Append below, set `Status: ANSWERED`, commit.
