/*
  Staff console script: sign-in (password, then TOTP code) and the split-view review queue.

  It only calls the existing same-origin API (/api/auth/staff/*, /api/staff/submissions*) with the session cookie,
  so every read and write goes through the API's role gate, row-level security and audit. It holds no copy of the
  transition table, the role rule, the form labels or the scan rule: decision buttons come from `allowed_decisions`,
  answer labels from `answers`, the download name from `download_name`, and whether a file can be downloaded from
  `downloadable`, all in the detail response.

  Everything dynamic is built with textContent and DOM nodes, never innerHTML, and there are no inline handlers
  (the page's Content-Security-Policy forbids them).

  States: every data surface has loading, empty, error and populated, and each says in words what happened and what
  to do. A status code, an error code or a server message never reaches the screen: the words here are fixed and
  chosen by status or code.

  Focus and announcements (WCAG 2.4.3, 3.3.1, 4.1.3): an explicit choice (click, Enter) moves focus to the heading
  of what opened; browsing with arrows moves nothing but the selection. A re-render after Reload, Try again, Clear
  filter or Show more puts focus where the reader was working. Outcomes are announced through two live regions that
  exist from the first paint (#list-status and #announce).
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

  // What a refused download says, chosen by the API's error code and never taken from its message.
  var DOWNLOAD_REFUSAL = {
    document_not_clean: 'This file has not passed the virus scan, so it can\'t be downloaded. Nothing was changed.',
    downloads_unavailable: 'File downloads aren\'t switched on yet. Nothing was changed. Ask an administrator to switch them on.',
    document_missing: 'This file is no longer in storage. Nothing was changed. Tell an administrator so it can be restored.',
    not_found: 'We couldn\'t find that file on this application. Nothing was changed. Reload the application and try again.',
  };
  var DOWNLOAD_REFUSAL_OTHER = 'We couldn\'t download this file. Nothing was changed. Try again; if it keeps happening, contact your administrator.';

  var SITE = document.body.getAttribute('data-site') || '';

  // ---- small helpers --------------------------------------------------------------------------

  function $(id) { return document.getElementById(id); }

  /** h('p', {class: 'x'}, 'text', childNode, [more]): a DOM node, text via textContent only. */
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

  function setTitle(part) {
    document.title = part ? part + ' - ' + SITE : SITE;
  }

  /**
   * One request. Never throws for an HTTP status: the caller reads { status, code, data, etag }.
   * network is true when the server could not be reached at all.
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
        var etag = res.headers.get('ETag');
        return res.json().then(
          function (data) { return result(res.status, data, etag); },
          function () { return result(res.status, null, etag); }
        );
      },
      function (err) {
        if (err && err.name === 'AbortError') throw err;
        return { status: 0, network: true, data: null, code: null, etag: null };
      }
    );
  }

  function result(status, data, etag) {
    return { status: status, data: data, etag: etag, code: data && data.error ? data.error.code : null, network: false };
  }

  /** A polite announcement that is read even when the same words were said before. */
  function announceIn(region, text) {
    region.textContent = '';
    if (!text) return;
    setTimeout(function () { region.textContent = text; }, 60);
  }

  // ---- sign out (every console page) ---------------------------------------------------------

  function signOutControl() {
    var button = $('sign-out');
    if (!button) return;
    button.addEventListener('click', function () {
      button.disabled = true;
      api('/api/auth/staff/logout', { method: 'POST' }).then(function (r) {
        if (r.status === 204 || r.status === 401) { location.assign('/staff/sign-in'); return; }
        button.disabled = false;
        var region = $('announce');
        if (region) {
          region.className = 'notice';
          region.textContent = "We couldn't sign you out. You are still signed in. Try again.";
        }
      });
    });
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
    var fields = [email, password, code];
    var baseTitle = document.title;

    function clear() {
      messages.replaceChildren();
      fields.forEach(function (f) {
        f.removeAttribute('aria-invalid');
        if (f.getAttribute('aria-describedby') === 'signin-alert') f.removeAttribute('aria-describedby');
        else if ((f.getAttribute('aria-describedby') || '').indexOf('signin-alert') !== -1)
          f.setAttribute('aria-describedby', f.getAttribute('aria-describedby').replace(/\s*signin-alert/, ''));
      });
    }

    /**
     * An error the reader can find and act on: an alert with an id that takes focus, a link to the field it is
     * about, and the field itself pointing at it (aria-describedby) and marked invalid.
     */
    function say(text, field) {
      clear();
      var alert = h('div', { class: 'error-summary', role: 'alert', id: 'signin-alert', tabindex: '-1' }, h('p', null, text));
      if (field) {
        var label = (document.querySelector('label[for="' + field.id + '"]') || {}).textContent || 'field';
        var link = h('a', { href: '#' + field.id }, 'Go to ' + label.toLowerCase());
        link.addEventListener('click', function (e) { e.preventDefault(); field.focus(); });
        alert.append(h('p', null, link));
        field.setAttribute('aria-invalid', 'true');
        field.setAttribute('aria-describedby', ((field.getAttribute('aria-describedby') || '') + ' signin-alert').trim());
      }
      messages.append(alert);
      alert.focus();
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
      document.title = baseTitle;
      (field || email).focus();
    }

    function unexpected(r) {
      if (r.network) return "We couldn't reach the server. You are not signed in. Check your connection and try again.";
      if (r.status === 429) return 'Too many sign-in attempts. You are not signed in. Wait a few minutes, then try again.';
      return 'Something went wrong on our side. You are not signed in. Try again in a moment; if it keeps happening, contact your administrator.';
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
          document.title = 'Verification code - ' + SITE;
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
    var listStatus = $('list-status');
    var filterSelect = $('status-filter');

    var rows = [];
    var nextCursor = null;
    var params = new URLSearchParams(location.search);
    var filter = STATUS_LABEL[params.get('status')] ? params.get('status') : '';
    var selectedId = root.getAttribute('data-selected') || idFromPath();
    var current = null;            // the detail response on screen, with its ETag
    var detailRequest = null;      // AbortController of the detail load in flight
    var listRequest = null;        // AbortController of the list load in flight
    var moveTimer = null;
    var draft = null;              // { id, status, note }: an unsent decision, kept across a refusal and a reload

    filterSelect.value = filter;

    function idFromPath() {
      var m = /^\/staff\/submissions\/([^/]+)$/.exec(location.pathname);
      return m ? decodeURIComponent(m[1]) : '';
    }

    /** The address for a selection, carrying the filter so a copied link opens the same view. */
    function pathFor(id) {
      return '/staff/submissions' + (id ? '/' + encodeURIComponent(id) : '') + (filter ? '?status=' + encodeURIComponent(filter) : '');
    }

    function endSession() {
      var back = location.pathname.indexOf('/staff/') === 0 ? location.pathname : '/staff/submissions';
      location.replace('/staff/sign-in?next=' + encodeURIComponent(back) + '&reason=ended');
    }

    /** What the reader just did came out like this: said aloud, and shown when it matters to a sighted reader too. */
    function say(text, visible) {
      announce.className = visible && text ? 'notice' : 'visually-hidden';
      announceIn(announce, text);
    }

    function displayName(item) {
      return item.business_name || 'Application ' + (item.reference || String(item.id).slice(0, 8));
    }

    function badge(status) {
      return h('span', { class: 'status' }, STATUS_LABEL[status] || humanize(status));
    }

    function rowLinks() { return Array.prototype.slice.call(list.querySelectorAll('a.row-link')); }

    function rowLink(id) { return list.querySelector('a.row-link[data-id="' + id + '"]'); }

    // ---- the list -------------------------------------------------------------------------

    /**
     * focusAfter: where focus goes once the list is drawn, for a re-render the reader asked for
     * ('first' row, 'select' the status filter, or a row id). Nothing moves focus on the first load.
     */
    function loadList(append, focusAfter) {
      // A newer load (a changed filter, a retry) replaces any older one still in flight; a slow older answer
      // must never overwrite a newer one, or the table would disagree with the filter shown above it.
      if (listRequest) listRequest.abort();
      var request = (listRequest = new AbortController());
      list.setAttribute('aria-busy', 'true');
      if (!append) {
        list.replaceChildren(h('p', { class: 'state' }, 'Loading applications…'));
        announceIn(listStatus, 'Loading applications');
      }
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
        announceIn(listStatus, listSummary());
        var links = rowLinks();
        if (append) {
          if (links[firstNew]) { setTabStop(links[firstNew]); links[firstNew].focus(); }
        } else if (focusAfter === 'first' && links[0]) {
          setTabStop(links[0]); links[0].focus();
        } else if (focusAfter === 'select') {
          filterSelect.focus();
        }
      }, function () { /* replaced by a newer load */ });
    }

    function listSummary() {
      if (rows.length === 0) return filter ? 'No applications are ' + STATUS_LABEL[filter].toLowerCase() + '.' : 'No applications yet.';
      var more = nextCursor ? ', more available' : '';
      return rows.length + (rows.length === 1 ? ' application' : ' applications') + (filter ? ', filtered by ' + STATUS_LABEL[filter].toLowerCase() : '') + more + '.';
    }

    function renderListError(r, append) {
      var what = r.status === 403
        ? "Your role can't view applications. Ask an administrator for access."
        : "We couldn't load the applications. Nothing was changed. " +
          (r.network ? 'Check your connection and try again.' : 'Try again; if it keeps happening, contact your administrator.');
      var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' }, h('p', null, what));
      if (r.status !== 403) {
        var retry = h('button', { class: 'button', type: 'button' }, 'Try again');
        retry.addEventListener('click', function () { loadList(append, append ? null : 'first'); });
        alert.append(h('div', { class: 'actions' }, retry));
      }
      if (append && rows.length) {
        // A failed "Show more" keeps every row already on screen; the alert sits beside them.
        var existing = list.querySelector('.error-summary');
        if (existing) existing.remove();
        list.append(alert);
        alert.focus();
      } else {
        list.replaceChildren(alert);
        announceIn(listStatus, "We couldn't load the applications.");
      }
    }

    function renderList() {
      if (rows.length === 0) {
        if (filter) {
          var clear = h('button', { class: 'button button--secondary', type: 'button' }, 'Clear filter');
          clear.addEventListener('click', function () { filter = ''; filterSelect.value = ''; syncUrl(); loadList(false, 'select'); });
          list.replaceChildren(h('div', { class: 'state' },
            h('p', null, 'No applications are ' + STATUS_LABEL[filter].toLowerCase() + '.'),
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
        var link = h('a', { class: 'row-link', href: pathFor(item.id), 'data-id': item.id, tabindex: '-1' }, displayName(item));
        var sub = [item.reference, humanize(item.form_key)].filter(Boolean).join(' · ');
        tbody.append(h('tr', { 'data-id': item.id },
          h('th', { scope: 'row' }, link, h('span', { class: 'row-sub' }, sub)),
          h('td', null, badge(item.status)),
          h('td', null, when(item.submitted_at, false))));
      });

      var table = h('table', { class: 'queue' },
        h('caption', null, 'Applications, newest first'),
        h('colgroup', null, h('col', { class: 'c-business' }), h('col', { class: 'c-status' }), h('col', { class: 'c-when' })),
        h('thead', null, h('tr', null,
          h('th', { scope: 'col' }, 'Business'),
          h('th', { scope: 'col' }, 'Status'),
          h('th', { scope: 'col' }, 'Submitted'))),
        tbody);
      var nodes = [table];
      if (nextCursor) {
        var more = h('button', { class: 'button button--secondary', type: 'button' }, 'Show more applications');
        more.addEventListener('click', function () { loadList(true); });
        nodes.push(h('p', { class: 'more' }, more));
      }
      list.replaceChildren.apply(list, nodes);
      markCurrent();
      syncTabStops();
    }

    /** One tab stop in the list (the selected row, else the first); arrows and j/k move within it. */
    function setTabStop(link) {
      rowLinks().forEach(function (a) { a.tabIndex = a === link ? 0 : -1; });
    }

    function syncTabStops() {
      var chosen = list.querySelector('a.row-link[aria-current="true"]') || rowLinks()[0];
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

    function syncUrl() {
      history.replaceState(history.state, '', pathFor(selectedId));
    }

    list.addEventListener('click', function (e) {
      var link = e.target.closest && e.target.closest('a.row-link');
      if (!link || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
      e.preventDefault();
      setTabStop(link);
      select(link.getAttribute('data-id'), { push: true, explicit: true });   // click and Enter are a choice
    });

    list.addEventListener('keydown', function (e) {
      var link = e.target.closest && e.target.closest('a.row-link');
      if (!link || e.ctrlKey || e.metaKey || e.altKey) return;
      var links = rowLinks();
      var i = links.indexOf(link);
      var to;
      if (e.key === 'ArrowDown' || e.key === 'j') to = Math.min(i + 1, links.length - 1);
      else if (e.key === 'ArrowUp' || e.key === 'k') to = Math.max(i - 1, 0);
      else if (e.key === 'Home') to = 0;
      else if (e.key === 'End') to = links.length - 1;
      else return;
      e.preventDefault();
      var target = links[to];
      if (target === link) return;
      // Browsing: focus stays in the list and the detail pane follows. One load for the row the reader settles on,
      // not one per row passed: each load is an audited read.
      var id = target.getAttribute('data-id');
      if (!confirmLeave()) return;
      setTabStop(target);
      target.focus();
      selectedId = id;
      markCurrent();
      clearTimeout(moveTimer);
      moveTimer = setTimeout(function () { select(id, { push: false, explicit: false, confirmed: true }); }, 150);
    });

    filterSelect.addEventListener('change', function () {
      filter = filterSelect.value;
      syncUrl();
      loadList(false);
    });

    // ---- selecting and the detail pane -------------------------------------------------------

    /** An unsent decision is a draft. Leaving it for another application asks first. */
    function hasOpenDraft() { return !!body.querySelector('.decision-form'); }

    function confirmLeave() {
      if (!hasOpenDraft()) return true;
      return window.confirm('You have a decision you have not sent. Leave it and open another application?');
    }

    function select(id, opts) {
      clearTimeout(moveTimer);
      if (id !== (current && current.id) && !opts.confirmed && !confirmLeave()) {
        selectedId = current ? current.id : selectedId;
        markCurrent();
        return;
      }
      selectedId = id;
      markCurrent();
      var url = pathFor(id);
      if (location.pathname + location.search !== url) (opts.push ? history.pushState : history.replaceState).call(history, { id: id }, '', url);
      say('', false);
      return loadDetail(id, { focus: opts.explicit ? 'title' : null });
    }

    function showIdle() {
      selectedId = '';
      current = null;
      draft = null;
      if (detailRequest) detailRequest.abort();
      markCurrent();
      say('', false);
      setTitle('Applications');
      body.replaceChildren(h('p', { class: 'state' }, 'Select an application from the list to review it.'));
    }

    window.addEventListener('popstate', function () {
      var id = idFromPath();
      params = new URLSearchParams(location.search);
      var wanted = STATUS_LABEL[params.get('status')] ? params.get('status') : '';
      if (wanted !== filter) { filter = wanted; filterSelect.value = wanted; loadList(false); }
      if (id) { selectedId = id; markCurrent(); loadDetail(id, { focus: null }); } else showIdle();
    });

    /**
     * Load one application into the pane.
     *   opts.silent  refresh in place after a decision: no loading state, and a failure leaves the old content
     *   opts.focus   'title' moves focus to the heading; 'form' to a restored decision's note; null leaves it
     * Resolves true when the application is on screen.
     */
    function loadDetail(id, opts) {
      opts = opts || {};
      if (detailRequest) detailRequest.abort();
      var request = (detailRequest = new AbortController());
      if (!opts.silent) {
        detail.setAttribute('aria-busy', 'true');
        body.replaceChildren(h('p', { class: 'state' }, 'Loading application…'));
        announceIn(announce, 'Loading application…');
        announce.className = 'visually-hidden';
      }
      return api('/api/staff/submissions/' + encodeURIComponent(id), { signal: request.signal }).then(
        function (r) {
          if (selectedId !== id) return false;   // the reader has moved on
          detail.setAttribute('aria-busy', 'false');
          if (r.status === 401) { endSession(); return false; }
          if (r.status === 404) { renderNotFound(); return false; }
          if (r.status !== 200 || !r.data) {
            if (!opts.silent) renderDetailError(id, r);
            return false;
          }
          current = r.data;
          current.etag = r.etag || '"' + r.data.version + '"';
          renderDetail(current);
          syncRow(current);
          setTitle(displayName(current) + ' - Applications');
          if (!opts.silent) announceIn(announce, 'Showing ' + displayName(current) + ', ' + (STATUS_LABEL[current.status] || current.status) + '.');
          var restored = restoreDraft(current);
          if (opts.focus === 'title' || (opts.focus === 'form' && !restored)) focusTitle();
          return true;
        },
        function () { return false; /* aborted by a newer selection */ }
      );
    }

    /** An explicit choice puts the reader at the top of what opened, with it scrolled into view. */
    function focusTitle() {
      var title = $('detail-title');
      if (!title) return;
      title.focus();
      if (title.scrollIntoView) title.scrollIntoView({ block: 'start' });
    }

    function renderNotFound() {
      current = null;
      setTitle('Application not found - Applications');
      body.replaceChildren(
        h('h2', { id: 'detail-title', tabindex: '-1' }, 'Application not found'),
        h('p', null, "We couldn't find that application. It may have been removed, or the link may be wrong."),
        h('p', null, h('a', { href: '/staff/submissions', id: 'to-list' }, 'Back to the applications list')));
      $('to-list').addEventListener('click', function (e) { e.preventDefault(); history.pushState({}, '', pathFor('')); showIdle(); });
    }

    function renderDetailError(id, r) {
      current = null;
      var text = r.status === 403
        ? "Your role can't view this application. Ask an administrator for access."
        : "We couldn't load this application. Nothing was changed. " +
          (r.network ? 'Check your connection and try again.' : 'Try again; if it keeps happening, contact your administrator.');
      var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' }, h('p', null, text));
      if (r.status !== 403) {
        var retry = h('button', { class: 'button', type: 'button' }, 'Try again');
        retry.addEventListener('click', function () { loadDetail(id, { focus: 'title' }); });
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
      var back = h('a', { href: '/staff/submissions' }, 'Back to the list');
      back.addEventListener('click', function (e) {
        e.preventDefault();
        var link = rowLink(d.id);
        if (link) { setTabStop(link); link.focus(); if (link.scrollIntoView) link.scrollIntoView({ block: 'center' }); }
      });
      body.replaceChildren(
        h('p', { class: 'back-to-list' }, back),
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
      var answers = d.answers || [];
      var content = answers.length
        ? h('dl', { class: 'facts' }, answers.reduce(function (acc, a) { acc.push(h('dt', null, a.label), h('dd', null, a.value)); return acc; }, []))
        : h('p', null, 'No answers were recorded.');
      return h('section', { 'aria-labelledby': 'h-application' }, h('h3', { id: 'h-application' }, 'Application'), content);
    }

    function documentsSection(d) {
      var docs = d.documents || [];
      var content = docs.length === 0
        ? h('p', null, 'No documents were attached.')
        : h('ul', { class: 'docs', 'aria-labelledby': 'h-documents' }, docs.map(function (doc) { return documentItem(d, doc); }));
      return h('section', { 'aria-labelledby': 'h-documents' }, h('h3', { id: 'h-documents' }, 'Documents'), content);
    }

    function documentItem(d, doc) {
      var item = h('li');
      var action;
      if (doc.downloadable) {
        // A real link with words, so a screen reader hears the file's name and the link works as a link.
        var href = '/api/staff/submissions/' + encodeURIComponent(d.id) + '/documents/' + encodeURIComponent(doc.id) + '/download';
        action = h('a', { href: href, class: 'doc-download' }, 'Download', h('span', { class: 'visually-hidden' }, ' ' + doc.download_name));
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
     * replacing the page with an error body. Nothing is ever opened inline. The saved name is the server's cleaned
     * download_name, never the raw filename.
     */
    function download(doc, href, item) {
      var old = item.querySelector('.error-summary');
      if (old) old.remove();
      function refuse(text) {
        var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' }, h('p', null, text));
        item.append(alert);
        alert.focus();
        announceIn(announce, 'Download failed.');
      }
      announce.className = 'notice';
      announceIn(announce, 'Downloading ' + doc.download_name + '…');
      fetch(href, { credentials: 'same-origin', cache: 'no-store' }).then(function (res) {
        if (res.status === 401) return endSession();
        if (res.ok) {
          return res.blob().then(function (blob) {
            var url = URL.createObjectURL(blob);
            var a = h('a', { href: url, download: doc.download_name });
            document.body.append(a);
            a.click();
            a.remove();
            setTimeout(function () { URL.revokeObjectURL(url); }, 4000);
            announce.className = 'notice';
            announceIn(announce, 'Downloaded ' + doc.download_name + '.');
          });
        }
        return res.json().then(
          function (data) { refuse(DOWNLOAD_REFUSAL[data && data.error && data.error.code] || DOWNLOAD_REFUSAL_OTHER); },
          function () { refuse(DOWNLOAD_REFUSAL_OTHER); });
      }, function () {
        refuse("We couldn't reach the server to download this file. Nothing was changed. Check your connection and try again.");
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
        var button = h('button', { class: status === 'accepted' ? 'button' : 'button button--secondary', type: 'button', 'data-decision': status }, label);
        button.addEventListener('click', function () { openDecision(d, status, button, ''); });
        actions.append(button);
      });
      section.append(actions, h('div', { id: 'decision-slot' }));
      return section;
    }

    /** After a refusal and a reload, the reader's unsent decision and note come back, if it is still possible. */
    function restoreDraft(d) {
      if (!draft || draft.id !== d.id) return false;
      if ((d.allowed_decisions || []).indexOf(draft.status) === -1) { draft = null; return false; }
      var trigger = document.querySelector('[data-decision="' + draft.status + '"]');
      openDecision(d, draft.status, trigger, draft.note, true);
      return true;
    }

    function openDecision(d, status, trigger, text, restored) {
      var actions = $('decision-actions');
      var slot = $('decision-slot');
      actions.hidden = true;
      slot.replaceChildren();
      draft = { id: d.id, status: status, note: text || '' };

      var note = h('textarea', { id: 'decision-note', rows: '4', maxlength: '2000', 'aria-describedby': 'decision-note-hint' });
      note.value = text || '';
      note.addEventListener('input', function () { draft.note = note.value; });
      var confirm = h('button', { class: 'button', type: 'submit' }, 'Confirm decision');
      var cancel = h('button', { class: 'button button--secondary', type: 'button' }, 'Cancel');
      var form = h('form', { class: 'decision-form', 'aria-labelledby': 'decision-form-title', novalidate: true },
        h('h4', { id: 'decision-form-title' }, DECISION[status].button),
        restored ? h('p', { class: 'hint' }, 'Your note was kept from before. Check it, then confirm.') : null,
        h('p', { class: 'hint' }, 'The application will be marked “' + STATUS_LABEL[status] + '”.'),
        h('div', { class: 'field' },
          h('label', { for: 'decision-note' }, 'Note (optional)'),
          note,
          h('p', { id: 'decision-note-hint', class: 'hint' }, 'Only staff can see this note. It is kept in the application history.')),
        h('div', { class: 'actions' }, confirm, cancel));
      slot.append(form);
      note.focus();

      function close() {
        draft = null;
        slot.replaceChildren();
        actions.hidden = false;
        var back = trigger && document.body.contains(trigger) ? trigger : document.querySelector('[data-decision="' + status + '"]');
        if (back) back.focus();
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
        // The version is the ETag the server sent with the page the reader is looking at.
        api('/api/staff/submissions/' + encodeURIComponent(d.id), { method: 'PATCH', ifMatch: d.etag, body: payload }).then(function (r) {
          if (r.status === 401) return endSession();
          if (r.status === 200) {
            draft = null;
            return loadDetail(d.id, { silent: true, focus: 'title' }).then(function (ok) {
              if (ok) {
                // After focus has settled on the heading, so the announcement is not cut off by the move.
                setTimeout(function () { say('Decision recorded: ' + STATUS_LABEL[status] + '.', true); }, 300);
              } else {
                savedButNotRefreshed(d, status);
              }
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
      var existing = slot.querySelector('.error-summary');
      if (existing) existing.remove();
    }

    /** The decision went through but the page could not be refreshed: say so, because "nothing changed" would be false. */
    function savedButNotRefreshed(d, status) {
      say('', false);
      var button = h('button', { class: 'button', type: 'button' }, 'Reload application');
      button.addEventListener('click', function () { loadDetail(d.id, { focus: 'title' }); });
      var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' },
        h('p', null, "Your decision was saved, but we couldn't refresh the page. Reload to see it."),
        h('div', { class: 'actions' }, button));
      body.prepend(alert);
      alert.focus();
    }

    /** A refused decision: what happened, that nothing was saved, and what to do next. The note is kept. */
    function refuse(slot, form, d, r) {
      var text;
      var reload = true;
      var keepForm = false;
      if (r.status === 412) {
        text = 'Someone else changed this application while you were reading it. Your decision wasn\'t saved. Reload the application to see the latest version, then decide again. Your note will be kept.';
      } else if (r.status === 409) {
        text = 'This application can\'t be changed to that status any more. Your decision wasn\'t saved. Reload the application to see where it stands now. Your note will be kept.';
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
      var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' }, h('p', null, text));
      if (reload) {
        var button = h('button', { class: 'button', type: 'button' }, 'Reload application');
        // The draft stays in `draft`, and the reload puts it back in the form.
        button.addEventListener('click', function () { say('', false); loadDetail(d.id, { focus: 'form' }); });
        alert.append(h('div', { class: 'actions' }, button));
      }
      if (keepForm) slot.insertBefore(alert, form); else slot.replaceChildren(alert);
      alert.focus();
    }

    // ---- start -------------------------------------------------------------------------------

    setTitle(selectedId ? 'Application - Applications' : 'Applications');
    loadList(false).then(function () { if (selectedId) markCurrent(); });
    if (selectedId) loadDetail(selectedId, { focus: null });
  }

  signOutControl();
  if ($('signin')) signIn();
  else if ($('queue')) queue();
})();
