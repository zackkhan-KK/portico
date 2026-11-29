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
  // Without script the form and the list stay hidden and the page says it needs script (no dead form, no "Loading" that never ends).
  // The script is running, so reveal them.
  if (form) form.hidden = false;
  var section = document.getElementById('exports-section');
  if (section) section.hidden = false;
  var pollTimer = null;
  var resume = null;       // a poll that waited for the tab to be visible again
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

  // Fail closed: the API always sends expires_at for a complete export, so a missing or unreadable one is treated as expired (no link).
  // This is the browser's clock; the download endpoint decides the hour on its own (export_download_open, 410 export_expired).
  function expired(x) { var t = x.expires_at ? new Date(x.expires_at).getTime() : NaN; return !isFinite(t) || t <= Date.now(); }
  /** Download only for an administrator, only when complete, and only before it expires. */
  function downloadable(x) { return admin && x.status === 'complete' && !expired(x); }

  function render(items) {
    listEl.setAttribute('aria-busy', 'false');
    if (!items.length) {
      listEl.replaceChildren(el('p', { class: 'state', text: admin ? 'No export has been requested yet. Use the form above to request one.' : 'No export has been requested yet.' }));
      return;
    }
    var ul = el('ul', { class: 'exports' });
    items.forEach(function (x) {
      var line = el('li', {});
      // What the row calls the download is what is downloaded: ONE ZIP holding two CSV files (decision 8; W9 surface-export 3.1).
      line.appendChild(el('strong', { text: 'Full export (ZIP of two CSV files)' }));
      // A complete export past its hour is Expired, for EVERY role (E3, 9b-8): never "Ready" of any kind, and no link. Who can do something
      // about it is said: an administrator requests a new one; anyone else is told an administrator can (W9 surface-export section 4 row 12).
      var gone = x.status === 'complete' && expired(x);
      // Someone who cannot download (a viewer or reviewer) reads "Ready" and why there is no link, not "Ready to download" with nothing to click (E3).
      var ready = x.status === 'complete' && !admin && !gone;
      var stateWords = gone ? (admin ? 'Expired. Request a new one.' : 'Expired. An administrator can request a new one.') : ready ? 'Ready' : word(x.status);
      line.appendChild(document.createTextNode(' · ' + stateWords));
      if (x.created_at) line.appendChild(el('span', { class: 'meta', text: ' · requested ' + when(x.created_at) }));
      // row_count is the total of both files (decision 9): a record is a business or an application, never a "row".
      if (x.status === 'complete' && !gone && typeof x.row_count === 'number') line.appendChild(el('span', { class: 'meta', text: ' · ' + x.row_count + (x.row_count === 1 ? ' record' : ' records') }));
      if (x.status === 'failed') line.appendChild(el('span', { class: 'meta', text: ' · ' + failureWord(x.failure_code) + '; request a new one' }));
      if (ready && x.expires_at) line.appendChild(el('span', { class: 'meta', text: ' · available until ' + when(x.expires_at) + '. An administrator can download it.' }));
      if (downloadable(x)) {
        if (x.expires_at) line.appendChild(el('span', { class: 'meta', text: ' · available until ' + when(x.expires_at) }));
        // A plain link (a new tab or a modified click goes to it as it is), but an ordinary click is read here: a refusal is said in words
        // on this page, never shown as the API's raw JSON.
        line.appendChild(el('span', {}, document.createTextNode(' · '), el('a', { href: '/api/staff/exports/' + encodeURIComponent(x.id) + '/download', 'data-download': '1', text: 'Download export (ZIP)' })));
      }
      ul.appendChild(line);
    });
    listEl.replaceChildren(ul);
  }

  /** How long, said the way a person says it: seconds under a minute, whole minutes (rounded up) under an hour, hours above. */
  function waitWords(s) {
    if (s < 60) return s + (s === 1 ? ' second' : ' seconds');
    if (s < 3600) { var m = Math.ceil(s / 60); return m + (m === 1 ? ' minute' : ' minutes'); }
    var h = Math.ceil(s / 3600);
    return h + (h === 1 ? ' hour' : ' hours');
  }

  /** noFollow: re-read the list only; do not start following an export that is still in progress (the follow just ended). */
  function load(quiet, noFollow) {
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
      if (running && !noFollow) follow('/api/staff/exports/' + encodeURIComponent(running.id), 5);
    });
  }

  // A tab nobody is looking at does not poll: the poll that came due waits, and runs as soon as the tab is visible again.
  document.addEventListener('visibilitychange', function () {
    if (document.hidden || !resume) return;
    var go = resume;
    resume = null;
    go();
  });

  /**
   * Polls one export at its own address, every Retry-After seconds, until it is complete or failed; then re-reads the list.
   * It stops for good when the answer says it will never help: 403 (not allowed), 404 (gone) and 410 (expired) do not change by asking again.
   */
  function follow(url, seconds) {
    clearTimeout(pollTimer);
    pollTimer = setTimeout(function () { poll(url, seconds); }, seconds * 1000);
  }

  function poll(url, seconds) {
    if (leaving) return;
    if (document.hidden) { resume = function () { poll(url, seconds); }; return; }
    api(url).then(function (r) {
      var s = r.res ? r.res.status : 0;
      if (s === 401) return endSession();
      if (s === 403 || s === 404 || s === 410) {
        say('This export can no longer be followed here. The list below shows where things stand.');
        return load(true, true);
      }
      if (s === 200 && r.data) {
        if (open(r.data)) return follow(url, retryAfter(r.res, seconds));
        say(r.data.status === 'complete' ? 'The export is ready to download.' : 'The export failed: ' + failureWord(r.data.failure_code) + '. Request a new one.');
        return load(true);
      }
      follow(url, Math.min(30, seconds * 2));          // a failed poll (a network error, a 5xx) waits longer, and keeps trying
    });
  }

  // ---- download: a refusal is said on this page, not shown as the API's JSON ---------------------------------------------------------

  var DOWNLOAD_REFUSAL = {
    export_open_limit: 'This export has been opened as many times as it allows. Request a new export.',
    export_expired: 'This export has expired. Request a new one.',
    forbidden: 'Only an administrator can download an export, and the request must come from this site. Nothing was downloaded.',
    not_found: "We couldn't find that export. It may have been removed. Reload this page to see the list as it is now.",
    retry_later: 'That was asked too often. Wait a moment, then try again.',
  };
  function fileName(res) {
    var m = /filename="?([^";]+)"?/i.exec(res.headers.get('Content-Disposition') || '');
    return m ? m[1] : 'export.zip';   // the server names the file (portico-export-{id}.zip); this is only the fallback, and it is a ZIP's
  }
  function download(url) {
    say('Preparing the download…');
    fetch(url, { credentials: 'same-origin', cache: 'no-store' }).then(function (res) {
      var type = res.headers.get('Content-Type') || '';
      if (res.status === 200 && type.indexOf('application/json') !== 0) {
        return res.blob().then(function (blob) {
          var objectUrl = URL.createObjectURL(blob);
          var link = el('a', { href: objectUrl, download: fileName(res) });
          document.body.appendChild(link);
          link.click();
          link.remove();
          setTimeout(function () { URL.revokeObjectURL(objectUrl); }, 4000);
          say('The download started.');
        });
      }
      if (res.status === 401) return endSession();
      return res.json().then(function (d) { return d; }, function () { return null; }).then(function (d) {
        var code = d && d.error && d.error.code;
        say('');
        showAlert(Object.prototype.hasOwnProperty.call(DOWNLOAD_REFUSAL, code) ? DOWNLOAD_REFUSAL[code] : "We couldn't download this export. Nothing was changed. Try again in a moment.");
      });
    }, function () {
      say('');
      showAlert("We couldn't reach the server, so the download did not start. Check your connection, then try again.");
    });
  }
  listEl.addEventListener('click', function (e) {
    var link = e.target instanceof Element ? e.target.closest('a[data-download]') : null;
    if (!link || e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;   // a new tab or window goes to the link itself
    e.preventDefault();
    download(link.getAttribute('href'));
  });

  if (form) form.addEventListener('submit', function (e) {
    e.preventDefault();
    alertSlot.replaceChildren();
    var button = form.querySelector('button[type=submit]');
    // aria-disabled, not disabled: a disabled button drops keyboard focus. A second submit while one is going out is blocked here.
    if (button.getAttribute('aria-disabled') === 'true') return;
    button.setAttribute('aria-disabled', 'true');
    say('Requesting the export…');
    api('/api/staff/exports', { method: 'POST', body: '{}' }).then(function (r) {
      button.removeAttribute('aria-disabled');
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
        return showAlert('Too many exports have been requested recently' + (wait ? '; try again in about ' + waitWords(wait) : '') + '. Nothing new was started.');
      }
      if (s === 403 || code === 'forbidden') return showAlert("This didn't go through: only an administrator can request an export, and the request must come from this site. Nothing was started.");
      if (s === 0) return showAlert("We couldn't reach the server, so we can't tell whether the export was requested. Check the list below before you try again.");
      return showAlert("We couldn't request the export. Nothing was started. Try again in a moment.");
    });
  });

  load(false);
})();
