// The export page: request a full export, watch it, and download it. Built to the W5.1 contract (API reviewer approved at w5.1 47d9510):
//   POST /api/staff/exports            body {}            202 { id, status, already_open } + Location + Retry-After: 5
//   GET  <Location>                    the one export     { id, status, ..., failure_code?, expires_at? }
//   GET  /api/staff/exports            latest 5, any staff role                      { items: [] } when empty
//   GET  /api/staff/exports/{id}/download   a plain link, admin only, only when status is complete and expires_at is in the future
// Errors are read from error.code: 429 retry_later (show the Retry-After wait), 403 forbidden (not an admin, or not from this site), 401
// (sign in). The list is read on load so a refresh resumes what is in progress. The API does not yet say how many opens a download has
// left, so the link is not hidden at the open cap: a 429 export_open_limit, a 410 export_expired and the rest are the API's, shown plainly
// on the (same-tab) navigation. All four states of the list are said: loading, empty, error (with Try again), populated.
(function () {
  'use strict';
  var page = document.getElementById('exports-page');
  if (!page) return;
  var admin = page.getAttribute('data-admin') === '1';
  var listEl = document.getElementById('exports');
  var status = document.getElementById('export-status');
  var alertSlot = document.getElementById('export-alert');
  var form = document.getElementById('export-form');
  var pollTimer = null;
  var leaving = false;
  var announceTimer = null;

  // One pending announcement; a newer call, even an empty one, cancels the older.
  function say(text) {
    clearTimeout(announceTimer);
    status.textContent = '';
    if (text) announceTimer = setTimeout(function () { status.textContent = text; }, 60);
  }

  var WORDS = { queued: 'Waiting to start', running: 'Being prepared', complete: 'Ready to download', failed: 'Failed' };
  var FAILURES = { object_missing: 'the file could not be stored', timeout: 'it took too long', abandoned: 'it was never started' };
  function word(s) { return Object.prototype.hasOwnProperty.call(WORDS, s) ? WORDS[s] : s; }
  function failureWord(code) { return code && Object.prototype.hasOwnProperty.call(FAILURES, code) ? FAILURES[code] : 'it did not finish'; }
  function open(x) { return x.status === 'queued' || x.status === 'running'; }

  function el(tag, attrs) {
    var n = document.createElement(tag);
    Object.keys(attrs || {}).forEach(function (k) { if (k === 'text') n.textContent = attrs[k]; else n.setAttribute(k, attrs[k]); });
    for (var i = 2; i < arguments.length; i++) if (arguments[i]) n.appendChild(arguments[i]);
    return n;
  }
  function when(iso) { var d = new Date(iso); return isNaN(d) ? '' : d.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }); }
  function retryAfter(res, fallback) { var s = parseInt(res && res.headers.get('Retry-After') || '', 10); return isFinite(s) && s > 0 ? s : fallback; }

  function showAlert(text, retry) {
    alertSlot.replaceChildren();
    var a = el('div', { class: 'error-summary', role: 'alert', tabindex: '-1' }, el('p', { text: text }));
    if (retry) { var b = el('button', { type: 'button', class: 'button', text: 'Try again' }); b.addEventListener('click', retry); a.appendChild(el('div', { class: 'actions' }, b)); }
    alertSlot.appendChild(a);
    a.focus();
  }

  function api(path, opts) {
    opts = opts || {};
    var headers = { Accept: 'application/json' };
    if (opts.body !== undefined) headers['Content-Type'] = 'application/json';
    return fetch(path, { method: opts.method || 'GET', headers: headers, credentials: 'same-origin', cache: 'no-store', body: opts.body })
      .then(function (res) { return res.json().then(function (d) { return { res: res, data: d }; }, function () { return { res: res, data: null }; }); },
            function () { return { res: null, data: null }; });
  }
  function codeOf(r) { return r.data && r.data.error && r.data.error.code; }
  function endSession() { leaving = true; location.replace('/staff/sign-in?next=' + encodeURIComponent('/staff/exports') + '&reason=ended'); }

  /** Download only for an administrator, only when complete, and only before it expires. */
  function downloadable(x) { return admin && x.status === 'complete' && (!x.expires_at || new Date(x.expires_at).getTime() > Date.now()); }

  function render(items) {
    listEl.setAttribute('aria-busy', 'false');
    if (!items.length) {
      listEl.replaceChildren(el('p', { class: 'state', text: admin ? 'No export has been requested yet. Use the form above to request one.' : 'No export has been requested yet.' }));
      return;
    }
    var ul = el('ul', { class: 'exports' });
    items.forEach(function (x) {
      var line = el('li', {});
      line.appendChild(el('strong', { text: 'Full export (CSV)' }));
      line.appendChild(document.createTextNode(' · ' + word(x.status)));
      if (x.created_at) line.appendChild(el('span', { class: 'meta', text: ' · requested ' + when(x.created_at) }));
      if (x.status === 'complete' && typeof x.row_count === 'number') line.appendChild(el('span', { class: 'meta', text: ' · ' + x.row_count + ' rows' }));
      if (x.status === 'failed') line.appendChild(el('span', { class: 'meta', text: ' · ' + failureWord(x.failure_code) + '; request a new one' }));
      if (x.status === 'complete' && admin && !downloadable(x)) line.appendChild(el('span', { class: 'meta', text: ' · expired: request a new one' }));
      if (downloadable(x)) {
        if (x.expires_at) line.appendChild(el('span', { class: 'meta', text: ' · available until ' + when(x.expires_at) }));
        // A plain link: it works with no script, and an error from the API renders as the API's own page in this tab.
        line.appendChild(el('span', {}, document.createTextNode(' · '), el('a', { href: '/api/staff/exports/' + encodeURIComponent(x.id) + '/download', text: 'Download CSV' })));
      }
      ul.appendChild(line);
    });
    listEl.replaceChildren(ul);
  }

  function load(quiet) {
    if (!quiet) { listEl.setAttribute('aria-busy', 'true'); listEl.replaceChildren(el('p', { class: 'state state--loading', text: 'Loading exports…' })); }
    clearTimeout(pollTimer);
    return api('/api/staff/exports').then(function (r) {
      if (r.res && r.res.status === 401) return endSession();
      var items = r.data && (Array.isArray(r.data) ? r.data : r.data.items);
      if (!r.res || r.res.status !== 200 || !Array.isArray(items)) {
        listEl.setAttribute('aria-busy', 'false');
        if (quiet) return;      // a failed background refresh leaves what is on screen
        listEl.replaceChildren();
        return showAlert("We couldn't load the exports. Nothing was changed.", function () { alertSlot.replaceChildren(); load(false); });
      }
      render(items);
      // Resume: an export still in progress (from this page load or an earlier one) is followed to its end.
      var running = items.filter(open)[0];
      if (running) follow('/api/staff/exports/' + encodeURIComponent(running.id), 5);
    });
  }

  /** Polls one export at its own address, every Retry-After seconds, until it is complete or failed; then re-reads the list. */
  function follow(url, seconds) {
    clearTimeout(pollTimer);
    pollTimer = setTimeout(function () {
      if (leaving) return;
      api(url).then(function (r) {
        if (r.res && r.res.status === 401) return endSession();
        if (r.res && r.res.status === 200 && r.data) {
          if (open(r.data)) return follow(url, retryAfter(r.res, seconds));
          say(r.data.status === 'complete' ? 'The export is ready to download.' : 'The export failed: ' + failureWord(r.data.failure_code) + '. Request a new one.');
          return load(true);
        }
        follow(url, Math.min(30, seconds * 2));          // a failed poll waits longer, and keeps trying
      });
    }, seconds * 1000);
  }

  if (form) form.addEventListener('submit', function (e) {
    e.preventDefault();
    alertSlot.replaceChildren();
    var button = form.querySelector('button[type=submit]');
    button.disabled = true;
    say('Requesting the export…');
    api('/api/staff/exports', { method: 'POST', body: '{}' }).then(function (r) {
      button.disabled = false;
      var s = r.res ? r.res.status : 0;
      if (s === 401) return endSession();
      if (s === 202) {
        say(r.data && r.data.already_open ? 'An export is already in progress, so no second one was started. It is listed below.' : 'Export requested. It is queued and will be listed here as Ready to download when it is done.');
        var where = (r.res.headers.get('Location') || '') || (r.data && r.data.id ? '/api/staff/exports/' + encodeURIComponent(r.data.id) : '');
        return load(true).then(function () { if (where) follow(where, retryAfter(r.res, 5)); });
      }
      say('');
      var code = codeOf(r);
      if (s === 429 || code === 'retry_later') {
        var wait = retryAfter(r.res, 0);
        return showAlert('Too many exports have been requested recently' + (wait ? '; try again in about ' + (wait >= 3600 ? Math.ceil(wait / 3600) + ' hour(s)' : wait >= 60 ? Math.ceil(wait / 60) + ' minute(s)' : wait + ' second(s)') : '') + '. Nothing new was started.');
      }
      if (s === 403 || code === 'forbidden') return showAlert("This didn't go through: only an administrator can request an export, and the request must come from this site. Nothing was started.");
      if (s === 0) return showAlert("We couldn't reach the server, so we can't tell whether the export was requested. Check the list below before you try again.");
      return showAlert("We couldn't request the export. Nothing was started. Try again in a moment.");
    });
  });

  load(false);
})();
