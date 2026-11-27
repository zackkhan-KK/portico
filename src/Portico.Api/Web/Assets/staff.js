/*
  Staff console script: sign-in (password, then TOTP code) and the split-view review queue.

  It only calls the existing same-origin API (/api/auth/staff/*, /api/staff/submissions*) with the session
  cookie, so every read and write goes through the API's role gate, row-level security and audit. It holds no
  copy of the transition table or the role rule: the decision buttons come from `allowed_decisions` in the
  detail response.

  Everything dynamic is built with textContent and DOM nodes, never innerHTML, and there are no inline handlers
  (the page's Content-Security-Policy forbids them).

  States: every data surface has loading, empty, error and populated, and each says in words what happened
  and what to do. A status code never reaches the screen.
*/
(function () {
  'use strict';

  var STATUS_LABEL = {
    submitted: 'Submitted',
    in_review: 'In review',
    needs_info: 'Needs more information',
    accepted: 'Accepted',
    declined: 'Declined',
  };

  // The button for each decision, and how the history reads it ("Rae Reviewer asked for more information").
  var DECISION = {
    in_review: { button: 'Start review', verb: 'started the review' },
    needs_info: { button: 'Request more information', verb: 'asked for more information' },
    accepted: { button: 'Accept', verb: 'accepted the application' },
    declined: { button: 'Decline', verb: 'declined the application' },
  };

  // A file is downloadable only when the API says so (downloadable, i.e. scan_status 'clean'); the API refuses
  // every other download itself. These are the words for each state and the reason a download is off.
  var SCAN_LABEL = {
    pending: 'Awaiting virus scan',
    clean: 'Clean',
    infected: 'Blocked',
    skipped: 'Not scanned',
  };

  var DOWNLOAD_OFF = {
    pending: 'the file is awaiting a virus scan',
    infected: 'the virus scan blocked this file',
    skipped: "this file wasn't scanned",
  };

  // ---- small helpers --------------------------------------------------------------------------

  function $(id) { return document.getElementById(id); }

  /** h('p', {class: 'x'}, 'text', childNode): a DOM node, text via textContent only. */
  function h(tag, attrs) {
    var el = document.createElement(tag);
    if (attrs) {
      Object.keys(attrs).forEach(function (k) {
        if (attrs[k] === false || attrs[k] == null) return;
        el.setAttribute(k, attrs[k] === true ? '' : attrs[k]);
      });
    }
    (function add(kids) {
      kids.forEach(function (kid) {
        if (kid == null || kid === false) return;
        if (Array.isArray(kid)) return add(kid);   // an array of children is those children, not one text node
        el.append(kid.nodeType ? kid : document.createTextNode(String(kid)));
      });
    })(Array.prototype.slice.call(arguments, 2));
    return el;
  }

  function humanize(key) {
    var s = String(key).replace(/[_-]+/g, ' ').trim();
    return s.charAt(0).toUpperCase() + s.slice(1);
  }

  function when(iso, withTime) {
    var d = new Date(iso);
    var text = isNaN(d) ? '' : d.toLocaleString(undefined, withTime ? { dateStyle: 'medium', timeStyle: 'short' } : { dateStyle: 'medium' });
    return h('time', { datetime: iso }, text);
  }

  function size(bytes) {
    if (bytes < 1024) return bytes + ' bytes';
    if (bytes < 1024 * 1024) return Math.round(bytes / 102.4) / 10 + ' KB';
    return Math.round(bytes / 104857.6) / 10 + ' MB';
  }

  function value(v) {
    if (v === null || v === undefined || v === '') return '—';
    if (typeof v === 'boolean') return v ? 'Yes' : 'No';
    if (typeof v === 'object') return JSON.stringify(v);
    return String(v);
  }

  /**
   * One request. Never throws for an HTTP status: the caller reads { status, code, data }.
   * status 0 with network true means the server could not be reached at all.
   */
  function api(path, opts) {
    opts = opts || {};
    var headers = { Accept: 'application/json' };
    if (opts.body !== undefined) headers['Content-Type'] = 'application/json';
    if (opts.ifMatch) headers['If-Match'] = opts.ifMatch;
    return fetch(path, {
      method: opts.method || 'GET',
      headers: headers,
      credentials: 'same-origin',
      cache: 'no-store',
      body: opts.body !== undefined ? JSON.stringify(opts.body) : undefined,
      signal: opts.signal,
    }).then(
      function (res) {
        return res.json().then(
          function (data) { return result(res.status, data); },
          function () { return result(res.status, null); }
        );
      },
      function (err) {
        if (err && err.name === 'AbortError') throw err;
        return { status: 0, network: true, data: null, code: null };
      }
    );
  }

  function result(status, data) {
    return { status: status, data: data, code: data && data.error ? data.error.code : null, network: false };
  }

  // ---- sign-in -------------------------------------------------------------------------------

  function signIn() {
    var root = $('signin');
    var next = root.getAttribute('data-next') || '/staff/submissions';
    var messages = $('signin-messages');
    var credentials = $('step-credentials');
    var codeStep = $('step-code');
    var email = $('email');
    var password = $('password');
    var code = $('code');

    function clear() {
      messages.replaceChildren();
      [email, password, code].forEach(function (i) { i.removeAttribute('aria-invalid'); });
    }

    // The alert is created when there is something to say, so a screen reader announces it on insertion.
    function say(text, field) {
      clear();
      messages.append(h('div', { class: 'alert', role: 'alert' }, h('p', null, text)));
      if (field) {
        field.setAttribute('aria-invalid', 'true');
        field.focus();
      }
    }

    function busy(button, label) {
      var original = button.textContent;
      button.disabled = true;
      button.textContent = label;
      return function () { button.disabled = false; button.textContent = original; };
    }

    function showCredentials(field) {
      codeStep.hidden = true;
      credentials.hidden = false;
      (field || email).focus();
    }

    function unexpected(r) {
      if (r.network) return "We couldn't reach the server. Check your connection and try again.";
      if (r.status === 429) return 'Too many sign-in attempts. Wait a few minutes, then try again.';
      return "Something went wrong on our side. You are not signed in. Try again in a moment; if it keeps happening, contact your administrator.";
    }

    credentials.addEventListener('submit', function (e) {
      e.preventDefault();
      clear();
      if (!email.value.trim()) return say('Enter your email address.', email);
      if (!password.value) return say('Enter your password.', password);
      var done = busy(credentials.querySelector('button[type="submit"]'), 'Signing in…');
      api('/api/auth/staff/login', { method: 'POST', body: { email: email.value.trim(), password: password.value } }).then(function (r) {
        done();
        if (r.status === 200 && r.data && r.data.mfa_required) {
          $('code-for').textContent = email.value.trim();
          credentials.hidden = true;
          codeStep.hidden = false;
          code.value = '';
          code.focus();
        } else if (r.status === 401) {
          say("That email and password don't match. Check them and try again.", password);
        } else if (r.status === 403 && r.code === 'mfa_enrollment_required') {
          say("Two-step verification isn't set up for this account yet. Ask your administrator to set it up, then sign in again.");
        } else {
          say(unexpected(r));
        }
      });
    });

    codeStep.addEventListener('submit', function (e) {
      e.preventDefault();
      clear();
      var digits = code.value.replace(/\s+/g, '');
      if (!digits) return say('Enter the 6-digit code from your authenticator app.', code);
      var done = busy(codeStep.querySelector('button[type="submit"]'), 'Verifying…');
      api('/api/auth/staff/mfa/verify', { method: 'POST', body: { code: digits } }).then(function (r) {
        if (r.status === 204) {
          location.assign(next);
          return;
        }
        done();
        if (r.status === 401 && r.code === 'invalid_code') {
          say("That code didn't work. Open your authenticator app, wait for a new code, and try again.", code);
        } else if (r.status === 401) {
          showCredentials(email);
          say('Your sign-in timed out. Enter your email and password again.', email);
        } else {
          say(unexpected(r));
        }
      });
    });

    $('start-over').addEventListener('click', function () {
      clear();
      password.value = '';
      showCredentials(email);
    });
  }

  // ---- the review queue ----------------------------------------------------------------------

  function queue() {
    var root = $('queue');
    var list = $('list');
    var detail = $('detail');
    var body = $('detail-body');
    var announce = $('announce');
    var filterSelect = $('status-filter');

    var rows = [];
    var nextCursor = null;
    var filter = '';
    var selectedId = root.getAttribute('data-selected') || idFromPath();
    var current = null;            // the detail response on screen
    var detailRequest = null;      // AbortController of the detail load in flight
    var listRequest = null;        // AbortController of the list load in flight
    var moveTimer = null;

    function idFromPath() {
      var m = /^\/staff\/submissions\/([^/]+)$/.exec(location.pathname);
      return m ? decodeURIComponent(m[1]) : '';
    }

    function endSession() {
      var back = location.pathname.indexOf('/staff/') === 0 ? location.pathname : '/staff/submissions';
      location.replace('/staff/sign-in?next=' + encodeURIComponent(back) + '&reason=ended');
    }

    /** Screen-reader announcement; visible only when it is the outcome of something the user just did. */
    function say(text, visible) {
      announce.className = visible && text ? 'notice' : 'visually-hidden';
      announce.textContent = text;
    }

    function displayName(item) {
      return item.business_name || 'Application ' + (item.reference || String(item.id).slice(0, 8));
    }

    function badge(status) {
      return h('span', { class: 'status' }, STATUS_LABEL[status] || humanize(status));
    }

    // ---- the list -------------------------------------------------------------------------

    function loadList(append) {
      // A newer load (a changed filter, a retry) replaces any older one still in flight; a slow older answer
      // must never overwrite a newer one, or the table would disagree with the filter shown above it.
      if (listRequest) listRequest.abort();
      var request = (listRequest = new AbortController());
      list.setAttribute('aria-busy', 'true');
      if (!append) list.replaceChildren(h('p', { class: 'state' }, 'Loading applications…'));
      var query = new URLSearchParams({ limit: '50' });
      if (filter) query.set('status', filter);
      if (append && nextCursor) query.set('cursor', nextCursor);
      return api('/api/staff/submissions?' + query.toString(), { signal: request.signal }).then(function (r) {
        if (request !== listRequest) return;
        list.setAttribute('aria-busy', 'false');
        if (r.status === 401) return endSession();
        if (r.status !== 200 || !r.data) return renderListError(r, append);
        var firstNew = append ? rows.length : 0;
        rows = append ? rows.concat(r.data.items) : r.data.items;
        nextCursor = r.data.next_cursor || null;
        renderList();
        if (append) {
          var links = list.querySelectorAll('a.row-link');
          if (links[firstNew]) { setTabStop(links[firstNew]); links[firstNew].focus(); }
        }
      }, function () { /* replaced by a newer load */ });
    }

    function renderListError(r, append) {
      var what = r.status === 403
        ? "Your role can't view applications. Ask an administrator for access."
        : "We couldn't load the applications. Nothing was changed. " +
          (r.network ? 'Check your connection and try again.' : 'Try again; if it keeps happening, contact your administrator.');
      var alert = h('div', { class: 'alert', role: 'alert' }, h('p', null, what));
      if (r.status !== 403) {
        var retry = h('button', { class: 'btn', type: 'button' }, 'Try again');
        retry.addEventListener('click', function () { loadList(append); });
        alert.append(h('div', { class: 'actions' }, retry));
      }
      list.replaceChildren(alert);
    }

    function renderList() {
      if (rows.length === 0) {
        if (filter) {
          var clear = h('button', { class: 'btn btn--secondary', type: 'button' }, 'Clear filter');
          clear.addEventListener('click', function () { filterSelect.value = ''; filter = ''; loadList(false); });
          list.replaceChildren(h('div', { class: 'state' },
            h('p', null, 'No applications are ' + (STATUS_LABEL[filter] || filter).toLowerCase() + '.'),
            h('p', null, 'Choose a different status, or clear the filter to see every application.'),
            h('div', { class: 'actions' }, clear)));
        } else {
          list.replaceChildren(h('div', { class: 'state' },
            h('p', null, h('strong', null, 'No applications yet.')),
            h('p', null, 'Applications appear here when a business submits the registration form.')));
        }
        return;
      }

      var tbody = h('tbody');
      rows.forEach(function (item) {
        var link = h('a', { class: 'row-link', href: '/staff/submissions/' + encodeURIComponent(item.id), 'data-id': item.id, tabindex: '-1' }, displayName(item));
        var sub = [item.reference, humanize(item.form_key)].filter(Boolean).join(' · ');
        tbody.append(h('tr', { 'data-id': item.id },
          h('th', { scope: 'row' }, link, h('span', { class: 'row-sub' }, sub)),
          h('td', null, badge(item.status)),
          h('td', { class: 'when' }, when(item.submitted_at, false))));
      });

      var table = h('table', { class: 'queue' },
        h('caption', null, 'Applications, newest first'),
        h('thead', null, h('tr', null,
          h('th', { scope: 'col' }, 'Business'),
          h('th', { scope: 'col' }, 'Status'),
          h('th', { scope: 'col' }, 'Submitted'))),
        tbody);
      var nodes = [table];
      if (nextCursor) {
        var more = h('button', { class: 'btn btn--secondary', type: 'button' }, 'Show more applications');
        more.addEventListener('click', function () { loadList(true); });
        nodes.push(h('p', { class: 'more' }, more));
      }
      list.replaceChildren.apply(list, nodes);
      markCurrent();
      syncTabStops();
    }

    /** One tab stop in the list (the selected row, else the first), arrows and j/k move within it. */
    function setTabStop(link) {
      list.querySelectorAll('a.row-link').forEach(function (a) { a.tabIndex = a === link ? 0 : -1; });
    }

    function syncTabStops() {
      var links = list.querySelectorAll('a.row-link');
      var chosen = list.querySelector('a.row-link[aria-current="true"]') || links[0];
      if (chosen) setTabStop(chosen);
    }

    /** Selection is aria-current on the link (read by a screen reader) and a bar on the row (seen), never colour alone. */
    function markCurrent() {
      list.querySelectorAll('tr[data-id]').forEach(function (tr) {
        var on = tr.getAttribute('data-id') === selectedId;
        tr.classList.toggle('is-selected', on);
        var a = tr.querySelector('a.row-link');
        if (on) a.setAttribute('aria-current', 'true'); else a.removeAttribute('aria-current');
      });
    }

    list.addEventListener('click', function (e) {
      var link = e.target.closest && e.target.closest('a.row-link');
      if (!link || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
      e.preventDefault();
      setTabStop(link);
      select(link.getAttribute('data-id'), true);
    });

    list.addEventListener('keydown', function (e) {
      var link = e.target.closest && e.target.closest('a.row-link');
      if (!link || e.ctrlKey || e.metaKey || e.altKey) return;
      var links = Array.prototype.slice.call(list.querySelectorAll('a.row-link'));
      var i = links.indexOf(link);
      var to;
      if (e.key === 'ArrowDown' || e.key === 'j') to = Math.min(i + 1, links.length - 1);
      else if (e.key === 'ArrowUp' || e.key === 'k') to = Math.max(i - 1, 0);
      else if (e.key === 'Home') to = 0;
      else if (e.key === 'End') to = links.length - 1;
      else return;
      e.preventDefault();
      var target = links[to];
      setTabStop(target);
      target.focus();   // focus stays in the list; the detail pane follows it
      selectedId = target.getAttribute('data-id');
      markCurrent();
      // One load for the row the reader settles on, not one per row passed: each load is an audited read.
      clearTimeout(moveTimer);
      moveTimer = setTimeout(function () { select(selectedId, false); }, 150);
    });

    filterSelect.addEventListener('change', function () {
      filter = filterSelect.value;
      loadList(false);
    });

    // ---- selecting and the detail pane -------------------------------------------------------

    function select(id, push) {
      clearTimeout(moveTimer);
      selectedId = id;
      markCurrent();
      var url = '/staff/submissions/' + encodeURIComponent(id);
      if (location.pathname !== url) (push ? history.pushState : history.replaceState).call(history, { id: id }, '', url);
      say('', false);
      return loadDetail(id, false);
    }

    function showIdle() {
      selectedId = '';
      current = null;
      if (detailRequest) detailRequest.abort();
      markCurrent();
      say('', false);
      body.replaceChildren(h('p', { class: 'state' }, 'Select an application from the list to review it.'));
    }

    window.addEventListener('popstate', function () {
      var id = idFromPath();
      if (id) { selectedId = id; markCurrent(); loadDetail(id, false); } else showIdle();
    });

    /** silent: refresh in place after a decision, with no loading state and no focus change. */
    function loadDetail(id, silent) {
      if (detailRequest) detailRequest.abort();
      var request = (detailRequest = new AbortController());
      if (!silent) {
        detail.setAttribute('aria-busy', 'true');
        body.replaceChildren(h('p', { class: 'state' }, 'Loading application…'));
      }
      return api('/api/staff/submissions/' + encodeURIComponent(id), { signal: request.signal }).then(
        function (r) {
          if (selectedId !== id) return;   // the reader has moved on
          detail.setAttribute('aria-busy', 'false');
          if (r.status === 401) return endSession();
          if (r.status === 404) return renderNotFound();
          if (r.status !== 200 || !r.data) return renderDetailError(id, r);
          current = r.data;
          renderDetail(r.data);
          syncRow(r.data);
          if (!silent) say('Showing ' + displayName(r.data) + ', ' + (STATUS_LABEL[r.data.status] || r.data.status) + '.', false);
        },
        function () { /* aborted by a newer selection */ }
      );
    }

    function renderNotFound() {
      current = null;
      body.replaceChildren(
        h('h2', { id: 'detail-title' }, 'Application not found'),
        h('p', null, "We couldn't find that application. It may have been removed, or the link may be wrong."),
        backLink());
    }

    function backLink() {
      var a = h('a', { href: '/staff/submissions' }, 'Back to the applications list');
      a.addEventListener('click', function (e) { e.preventDefault(); history.pushState({}, '', '/staff/submissions'); showIdle(); });
      return h('p', null, a);
    }

    function renderDetailError(id, r) {
      current = null;
      var text = r.status === 403
        ? "Your role can't view this application. Ask an administrator for access."
        : "We couldn't load this application. Nothing was changed. " +
          (r.network ? 'Check your connection and try again.' : 'Try again; if it keeps happening, contact your administrator.');
      var alert = h('div', { class: 'alert', role: 'alert' }, h('p', null, text));
      if (r.status !== 403) {
        var retry = h('button', { class: 'btn', type: 'button' }, 'Try again');
        retry.addEventListener('click', function () { loadDetail(id, false); });
        alert.append(h('div', { class: 'actions' }, retry));
      }
      body.replaceChildren(alert);
    }

    /** Keep the list row in step with what the detail now says (after a decision or a reload). */
    function syncRow(d) {
      var item = rows.filter(function (r) { return r.id === d.id; })[0];
      if (!item) return;
      item.status = d.status;
      var tr = list.querySelector('tr[data-id="' + d.id + '"]');
      if (tr) tr.querySelector('.status').textContent = STATUS_LABEL[d.status] || d.status;
    }

    function renderDetail(d) {
      var name = displayName(d);
      body.replaceChildren(
        h('h2', { id: 'detail-title', tabindex: '-1' }, name),
        h('p', { class: 'meta' }, badge(d.status), ' ', d.reference ? 'Reference ' + d.reference : ''),
        facts(d),
        applicationSection(d),
        documentsSection(d),
        decisionSection(d),
        historySection(d));
    }

    function facts(d) {
      var dl = h('dl', { class: 'facts' },
        h('dt', null, 'Status'), h('dd', null, STATUS_LABEL[d.status] || d.status),
        h('dt', null, 'Business'), h('dd', null, d.business_name || '—'),
        h('dt', null, 'Form'), h('dd', null, humanize(d.form_key) + ', version ' + d.form_version),
        h('dt', null, 'Submitted'), h('dd', null, when(d.submitted_at, true)),
        h('dt', null, 'Submitted by'), h('dd', null, d.submitter_email || '—'));
      if (d.reviewed_at) dl.append(h('dt', null, 'Decided'), h('dd', null, when(d.reviewed_at, true)));
      return dl;
    }

    function applicationSection(d) {
      var keys = Object.keys(d.data || {}).filter(function (k) { return k !== 'e2e'; });
      var content = keys.length
        ? h('dl', { class: 'facts' }, keys.reduce(function (acc, k) { acc.push(h('dt', null, humanize(k)), h('dd', null, value(d.data[k]))); return acc; }, []))
        : h('p', null, 'No answers were recorded.');
      return h('section', { 'aria-labelledby': 'h-application' }, h('h3', { id: 'h-application' }, 'Application'), content);
    }

    function documentsSection(d) {
      var docs = d.documents || [];
      var content;
      if (docs.length === 0) {
        content = h('p', null, 'No documents were attached.');
      } else {
        content = h('ul', { class: 'docs', 'aria-labelledby': 'h-documents' }, docs.map(function (doc) {
          return documentItem(d, doc);
        }));
      }
      return h('section', { 'aria-labelledby': 'h-documents' }, h('h3', { id: 'h-documents' }, 'Documents'), content);
    }

    function documentItem(d, doc) {
      var item = h('li');
      var action;
      if (doc.downloadable) {
        // A real link with words, so a screen reader hears the file's name and the link works as a link.
        var href = '/api/staff/submissions/' + encodeURIComponent(d.id) + '/documents/' + encodeURIComponent(doc.id) + '/download';
        action = h('a', { href: href, class: 'doc-download' }, 'Download', h('span', { class: 'visually-hidden' }, ' ' + doc.filename));
        action.addEventListener('click', function (e) { e.preventDefault(); download(doc, href, item); });
      } else {
        action = h('span', { class: 'doc-off' }, 'Download unavailable: ' + (DOWNLOAD_OFF[doc.scan_status] || 'the file has not been cleared') + '.');
      }
      item.append(
        h('p', null, h('strong', null, doc.filename), ' — ' + doc.content_type + ', ' + size(doc.byte_size)),
        h('p', null, h('span', { class: 'status' }, SCAN_LABEL[doc.scan_status] || doc.scan_status), ' ', action));
      return item;
    }

    /**
     * Fetch the file and hand it to the browser as a download, so a refusal can be said in words here instead of
     * replacing the page with an error body. Nothing is ever opened inline.
     */
    function download(doc, href, item) {
      var old = item.querySelector('.alert');
      if (old) old.remove();
      function refuse(text) {
        item.append(h('div', { class: 'alert', role: 'alert' }, h('p', null, text)));
      }
      fetch(href, { credentials: 'same-origin', cache: 'no-store' }).then(function (res) {
        if (res.status === 401) return endSession();
        if (res.ok) {
          return res.blob().then(function (blob) {
            var url = URL.createObjectURL(blob);
            var a = h('a', { href: url, download: doc.filename });
            document.body.append(a);
            a.click();
            a.remove();
            setTimeout(function () { URL.revokeObjectURL(url); }, 4000);
          });
        }
        return res.json().then(
          function (data) { refuse(data && data.error && data.error.message ? data.error.message : "We couldn't download this file. Nothing was changed. Try again."); },
          function () { refuse("We couldn't download this file. Nothing was changed. Try again."); });
      }, function () {
        refuse("We couldn't reach the server to download this file. Check your connection and try again.");
      });
    }

    function historySection(d) {
      var entries = d.audit || [];
      var content = entries.length === 0
        ? h('p', null, 'No history has been recorded for this application yet.')
        : h('ol', { class: 'history', 'aria-labelledby': 'h-history' }, entries.map(function (e) {
            var who = e.actor && e.actor.name ? e.actor.name : 'A staff member';
            var line = e.action === 'submission.created'
              ? 'Application received'
              : who + ' ' + ((DECISION[e.to_status] || {}).verb || 'changed the status') + (e.from_status ? ' (was ' + (STATUS_LABEL[e.from_status] || e.from_status).toLowerCase() + ')' : '');
            return h('li', null,
              h('p', null, h('strong', null, line), ' ', when(e.at, true)),
              e.note ? h('p', { class: 'note' }, e.note) : null);
          }));
      return h('section', { 'aria-labelledby': 'h-history' }, h('h3', { id: 'h-history' }, 'History'), content);
    }

    // ---- decisions ---------------------------------------------------------------------------

    function decisionSection(d) {
      var section = h('section', { 'aria-labelledby': 'h-decision' }, h('h3', { id: 'h-decision' }, 'Decision'));
      var allowed = d.allowed_decisions || [];
      if (allowed.length === 0) {
        section.append(h('p', null, d.status === 'accepted' || d.status === 'declined'
          ? 'This application has been ' + d.status + '. No further decisions can be made.'
          : 'You can read applications but not decide them. Ask a reviewer or an administrator to decide this one.'));
        return section;
      }
      var actions = h('div', { class: 'decision-actions', id: 'decision-actions' });
      allowed.forEach(function (status) {
        var label = (DECISION[status] || {}).button || humanize(status);
        var button = h('button', { class: status === 'accepted' ? 'btn' : 'btn btn--secondary', type: 'button', 'data-decision': status }, label);
        button.addEventListener('click', function () { openDecision(d, status, button); });
        actions.append(button);
      });
      section.append(actions, h('div', { id: 'decision-slot' }));
      return section;
    }

    function openDecision(d, status, trigger) {
      var actions = $('decision-actions');
      var slot = $('decision-slot');
      actions.hidden = true;
      slot.replaceChildren();

      var note = h('textarea', { id: 'decision-note', rows: '4', maxlength: '2000', 'aria-describedby': 'decision-note-hint' });
      var confirm = h('button', { class: 'btn', type: 'submit' }, 'Confirm decision');
      var cancel = h('button', { class: 'btn btn--secondary', type: 'button' }, 'Cancel');
      var form = h('form', { class: 'decision-form', 'aria-labelledby': 'decision-form-title', novalidate: true },
        h('h4', { id: 'decision-form-title' }, DECISION[status].button),
        h('p', { class: 'hint' }, 'The application will be marked “' + STATUS_LABEL[status] + '”.'),
        h('div', { class: 'note-field' },
          h('label', { for: 'decision-note' }, 'Note (optional)'),
          note,
          h('p', { id: 'decision-note-hint', class: 'hint' }, 'Only staff can see this note. It is kept in the application history.')),
        h('div', { class: 'actions' }, confirm, cancel));
      slot.append(form);
      note.focus();

      function close() {
        slot.replaceChildren();
        actions.hidden = false;
        trigger.focus();
      }
      cancel.addEventListener('click', close);
      form.addEventListener('keydown', function (e) { if (e.key === 'Escape') close(); });

      form.addEventListener('submit', function (e) {
        e.preventDefault();
        removeAlert(slot);
        confirm.disabled = true;
        cancel.disabled = true;
        say('Saving your decision…', true);
        var payload = { status: status };
        var text = note.value.trim();
        if (text) payload.note = text;
        api('/api/staff/submissions/' + encodeURIComponent(d.id), { method: 'PATCH', ifMatch: '"' + d.version + '"', body: payload }).then(function (r) {
          if (r.status === 401) return endSession();
          if (r.status === 200) {
            return loadDetail(d.id, true).then(function () {
              say('Decision recorded: ' + STATUS_LABEL[status] + '.', true);
              var title = $('detail-title');
              if (title) title.focus();
            });
          }
          say('', false);
          refuse(slot, form, d, r);
          confirm.disabled = false;
          cancel.disabled = false;
        });
      });
    }

    function removeAlert(slot) {
      var existing = slot.querySelector('.alert');
      if (existing) existing.remove();
    }

    /** A refused decision: what happened, that nothing was saved, and what to do next. */
    function refuse(slot, form, d, r) {
      var text;
      var reload = true;
      var keepForm = false;
      if (r.status === 412) {
        text = 'Someone else changed this application while you were reading it. Your decision wasn\'t saved. Reload the application to see the latest version, then decide again.';
      } else if (r.status === 409) {
        text = 'This application can\'t be changed to that status any more. Your decision wasn\'t saved. Reload the application to see where it stands now.';
      } else if (r.status === 403) {
        text = 'Your role doesn\'t allow decisions. Your decision wasn\'t saved. Ask an administrator if you need to decide applications.';
        reload = false;
      } else if (r.status === 404) {
        return renderNotFound();
      } else if (r.network || r.status >= 500) {
        text = 'Something went wrong on our side. Your decision wasn\'t saved. Try again in a moment; if it keeps happening, contact your administrator.';
        reload = false;
        keepForm = true;
      } else {
        text = 'We couldn\'t send your decision. Your decision wasn\'t saved. Reload the application and try again.';
      }
      var alert = h('div', { class: 'alert', role: 'alert', tabindex: '-1' }, h('p', null, text));
      if (reload) {
        var button = h('button', { class: 'btn', type: 'button' }, 'Reload application');
        button.addEventListener('click', function () { say('', false); loadDetail(d.id, false); });
        alert.append(h('div', { class: 'actions' }, button));
      }
      if (keepForm) slot.insertBefore(alert, form); else slot.replaceChildren(alert);
      alert.focus();
    }

    // ---- start -------------------------------------------------------------------------------

    loadList(false).then(function () { if (selectedId) markCurrent(); });
    if (selectedId) loadDetail(selectedId, false);
  }

  if ($('signin')) signIn();
  else if ($('queue')) queue();
})();
