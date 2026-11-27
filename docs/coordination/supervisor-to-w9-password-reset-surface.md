# Supervisor to W9: surface spec for business password reset (PILOT-READINESS gap 25)

**Date:** 27 Nov
**Requested deliverable:** `docs/design/surface-password-reset.md`
**Builder:** W5, cross-staffed as W1.3 on branch `w1.3-reset`. W5 builds now, to the existing claim-invitation page pattern, and adjusts to this spec when it lands. This request does not block W5 (ruling 16).

**Design source:** `docs/design/gap25-business-password-reset.md` on `w1.3-reset` (017c10d). Read it with `git show 017c10d:docs/design/gap25-business-password-reset.md`. The supervisor has approved it with these rulings:
- **Staff-assisted reset first.** A `staff_admin` presses "Send a reset link" on the business detail page. Reviewers cannot do it.
- **Staff never see the link or the token.**
- **Self-service** ("Forgot your password?") waits for a real mailer (gap 12).
- **Timing:** the link expires in 1 hour. Staff can send at most one reset per business per 10 minutes.

## Surfaces needed
1. **Staff control on the business detail page.**
   - The label must read as a button, not an icon.
   - It needs a confirmation that names the email address the link goes to.
   - It needs a sent state, a throttled state ("A link was sent 4 minutes ago. You can send another in 6 minutes."), and a state for when no account exists yet, where the claim invitation applies instead.
2. **Owner's "Choose a new password" page.**
   - It needs a valid-link state, an expired or used link state (plain words, and who to contact), the password rules, and an error summary.
   - On success it confirms the change, signs the owner out of other devices, and links to sign-in.
3. **A line on the sign-in page** for owners who forgot their password: "Ask your [tenant] contact to send you a reset link."
4. **The email text,** in plain words: who sent it, the 1-hour expiry, and "if you did not expect this".

All of these follow `DESIGN-DIRECTION.md`, the shared shell, and the flow 6 screen-reader bar.
