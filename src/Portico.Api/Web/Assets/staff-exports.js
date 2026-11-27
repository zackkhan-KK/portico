// The export page: request a full export, see where each one stands, and download a finished one. Calls the export API (W5.1):
//   POST /api/staff/exports            202 { id, status, already_open }
//   GET  /api/staff/exports            the exports of this organisation, newest first: { items: [ { id, status, row_count, created_at, completed_at, ... } ] }
//   GET  /api/staff/exports/{id}/download   a plain link, no script involved
// The four states of the list are all said: loading, empty, error (with Try again), populated. The list is re-read every few seconds
// while any export is still queued or running, and stops when none is.
(function () {
  'use strict';
  var page = document.getElementById('exports-page');
  if (!page) return;
  var admin = page.getAttribute('data-admin') === '1';
  var listEl = document.getElementById('exports');
  var status = document.getElementById('export-status');
  var alertSlot = document.getElementById('export-alert');
  var form = document.getElementById('export-form');
  var say = (function () {
    var t = null;
    return function (text) { clearTimeout(t); status.textContent = ''; if (text) t = setTimeout(function () { status.textContent = text; }, 60); };
  })();
  var pollTimer = null;
  var leaving = false;

  var WORDS = { queued: 'Waiting to start', running: 'Being prepared', complete: 'Ready to download', failed: 'Failed', expired: 'Expired' };
  function word(s) { return Object.prototype.hasOwnProperty.call(WORDS, s) ? WORDS[s] : s; }

  function el(tag, attrs) {
    var n = document.createElement(tag);
    Object.keys(attrs || {}).forEach(function (k) { if (k === 'text') n.textContent = attrs[k]; else n.setAttribute(k, attrs[k]); });
    for (var i = 2; i < arguments.length; i++) if (arguments[i]) n.appendChild(arguments[i]);
    return n;
  }
  function when(iso) { var d = new Date(iso); return isNaN(d) ? '' : d.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }); }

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
    return fetch(path, { method: opts.method || 'GET', headers: headers, credentials: 'same-origin', cache: 'no-store', body: opts.body !== undefined ? JSON.stringify(opts.body) : undefined })
      .then(function (res) { return res.json().then(function (d) { return { res: res, data: d }; }, function () { return { res: res, data: null }; }); },
            function () { return { res: null, data: null }; });
  }

  function endSession() { leaving = true; location.replace('/staff/sign-in?next=' + encodeURIComponent('/staff/exports') + '&reason=ended'); }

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
      if (x.status === 'failed') line.appendChild(el('span', { class: 'meta', text: ' · it did not finish; request a new one' }));
      if (x.status === 'complete' && admin) line.appendChild(el('span', {}, document.createTextNode(' · '), el('a', { href: '/api/staff/exports/' + encodeURIComponent(x.id) + '/download', text: 'Download CSV' })));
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
      if (items.some(function (x) { return x.status === 'queued' || x.status === 'running'; })) pollTimer = setTimeout(function () { if (!leaving) load(true); }, 5000);
    });
  }

  if (form) form.addEventListener('submit', function (e) {
    e.preventDefault();
    alertSlot.replaceChildren();
    var button = form.querySelector('button[type=submit]');
    button.disabled = true;
    say('Requesting the export…');
    api('/api/staff/exports', { method: 'POST', body: { scope: document.getElementById('export-scope').value, format: document.getElementById('export-format').value } }).then(function (r) {
      button.disabled = false;
      var s = r.res ? r.res.status : 0;
      if (s === 401) return endSession();
      if (s === 202) {
        say(r.data && r.data.already_open ? 'An export is already being prepared, so no second one was started. It is listed below and will be ready soon.' : 'Export requested. It is queued and will be listed here as Ready to download when it is done.');
        return load(true);
      }
      say('');
      if (s === 429) {
        var after = parseInt((r.res.headers.get('Retry-After') || ''), 10);
        return showAlert('The most exports allowed in 24 hours have been requested' + (isFinite(after) && after > 0 ? '; try again in about ' + Math.max(1, Math.ceil(after / 3600)) + ' hour(s)' : '') + '. Nothing new was started.');
      }
      if (s === 403) return showAlert("Your role can't request an export. Ask an administrator. Nothing was started.");
      if (s === 0) return showAlert("We couldn't reach the server, so we can't tell whether the export was requested. Check the list below before you try again.");
      return showAlert("We couldn't request the export. Nothing was started. Try again in a moment.");
    });
  });

  load(false);
})();
