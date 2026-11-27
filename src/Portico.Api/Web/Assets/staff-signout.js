/*
  Sign out, on EVERY staff page (the review queue, a business record, the data export). It was part of the queue's script, so a page that
  did not load that script had a Sign out button that did nothing. The button and the slot beside it come from the shared shell
  (#sign-out, #signout-alert); this script is the one thing behind them.

  The queue may hold unsent work (a decision, a note): it publishes a question on window.porticoStaff.leaveGuard, and signing out asks it first.
  After a good sign-out the queue is told (window.porticoStaff.leaving) so its "leave this page?" prompt does not fire.

  A busy button is aria-disabled, never disabled: a disabled button drops keyboard focus and a screen reader loses its place. A failure is said
  beside the button, in the bar, and focus goes to it: the reader is still signed in and must know.
*/
(function () {
  'use strict';
  var button = document.getElementById('sign-out');
  if (!button) return;
  var slot = document.getElementById('signout-alert');
  var shared = (window.porticoStaff = window.porticoStaff || {});
  var busy = false;

  function failed() {
    busy = false;
    button.removeAttribute('aria-disabled');
    var alert = document.createElement('div');
    alert.className = 'error-summary';
    alert.setAttribute('role', 'alert');
    alert.setAttribute('tabindex', '-1');
    var words = document.createElement('p');
    words.textContent = "We couldn't sign you out. You are still signed in. Try again.";
    alert.appendChild(words);
    slot.appendChild(alert);
    alert.focus();
  }

  button.addEventListener('click', function () {
    if (busy) return;
    if (typeof shared.leaveGuard === 'function' && !shared.leaveGuard('sign out')) return;
    slot.replaceChildren();
    busy = true;
    button.setAttribute('aria-disabled', 'true');
    fetch('/api/auth/staff/logout', { method: 'POST', headers: { Accept: 'application/json' }, credentials: 'same-origin', cache: 'no-store' }).then(
      function (res) {
        if (res.status === 204 || res.status === 401) { shared.leaving = true; location.assign('/staff/sign-in'); return; }
        failed();
      },
      failed
    );
  });
})();
