// The one action on the staff business page: send a claim invitation. A call to W1.1c's endpoint, nothing more; the role gate, the
// throttle, the token and the mail are all the endpoint's. Every outcome is said in words, a failure takes focus, and "sent" is said in a
// live region that was on the page from its first paint.
(function () {
  'use strict';
  var root = document.getElementById('business');
  var button = document.getElementById('send-invitation');
  if (!root || !button) return;
  var status = document.getElementById('invite-status');
  var slot = document.getElementById('invite-alert');
  var id = root.getAttribute('data-id');
  var email = (document.getElementById('contact-email') || {}).textContent || 'the contact email';
  var timer = null;

  // A busy button is aria-disabled, never disabled: a disabled button drops keyboard focus, and the reader loses their place.
  function busy(on) { if (on) button.setAttribute('aria-disabled', 'true'); else button.removeAttribute('aria-disabled'); }

  function say(text) {
    clearTimeout(timer);
    status.textContent = '';
    if (text) timer = setTimeout(function () { status.textContent = text; }, 60);
  }

  function fail(text) {
    say('');
    slot.replaceChildren();
    var alert = document.createElement('div');
    alert.className = 'error-summary';
    alert.setAttribute('role', 'alert');
    alert.tabIndex = -1;
    var p = document.createElement('p');
    p.textContent = text;
    alert.appendChild(p);
    slot.appendChild(alert);
    alert.focus();
  }

  function minutes(res) {
    var s = parseInt(res.headers.get('Retry-After') || '', 10);
    return isFinite(s) && s > 0 ? Math.max(1, Math.ceil(s / 60)) : null;
  }

  button.addEventListener('click', function () {
    if (button.getAttribute('aria-disabled') === 'true') return;       // the click is blocked while an invitation is going out
    slot.replaceChildren();
    say('Making the invitation…');
    busy(true);
    fetch('/api/staff/businesses/' + encodeURIComponent(id) + '/claim-invitations', {
      method: 'POST',
      credentials: 'same-origin',
      cache: 'no-store',
      headers: { 'Content-Type': 'application/json', Accept: 'application/json' },
      body: '{}'
    }).then(function (res) {
      if (res.status === 401) { location.replace('/staff/sign-in?next=' + encodeURIComponent(location.pathname) + '&reason=ended'); return; }
      if (res.status === 202) {
        return res.json().then(function (d) { return d && d.expires_at; }, function () { return null; }).then(function (expires) {
          var until = expires ? ' The link works until ' + new Date(expires).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) + '.' : '';
          // Say only what happened. The mailer decides: the file outbox writes the link to a file (nothing was emailed); only a mailer that
          // sends email may say so. The page names the registered mailer's delivery in data-delivery.
          var to = email.trim();
          var delivery = root.getAttribute('data-delivery');
          var what = delivery === 'email' ? 'Invitation emailed to ' + to + '.'
            : delivery === 'outbox' ? 'The invitation link for ' + to + ' is ready in the outbox. It has not been emailed: whoever looks after the outbox passes it on.'
            : 'The invitation for ' + to + ' was handed to the mailer. Ask the owner to check that it arrived.';
          say(what + until + ' A new link can be made in about 10 minutes.');
          // Not re-enabled at once: the endpoint allows one invitation per business per 10 minutes, so the button would only be refused.
          setTimeout(function () { busy(false); }, 10 * 60 * 1000);
        });
      }
      busy(false);
      if (res.status === 429) {
        var m = minutes(res);
        return fail('An invitation was sent to this business recently, so another cannot go yet' + (m ? ': try again in about ' + m + ' minute' + (m === 1 ? '' : 's') : '') + '. The link already sent still works. Nothing new was sent.');
      }
      if (res.status === 403) return fail("Your role can't send invitations. Ask a reviewer or an administrator. Nothing was sent.");
      if (res.status === 404) return fail('No invitation can be sent for this record: it may already be claimed, or it has no contact email. Nothing was sent.');
      return fail("We couldn't make the invitation. Nothing was made. Try again in a moment.");
    }, function () {
      busy(false);
      fail("We couldn't reach the server, so we can't tell whether the invitation was made. Check your connection. Before you try again, look in the outbox (or ask the owner whether a link arrived): a new invitation replaces the last link.");
    });
  });
})();
