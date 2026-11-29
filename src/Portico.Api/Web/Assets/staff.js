/*
  Staff console script: sign-in (password, then TOTP code) and the split-view review queue.

  It only calls the existing same-origin API (/api/auth/staff/*, /api/staff/*) with the session cookie, so every read
  and write goes through the API's role gate, row-level security and audit. It holds no copy of the transition table,
  the role rule, the form labels, the status words or the scan rule: decision buttons come from `allowed_decisions`,
  answers and their labels from `answers`, every status word from `status_label` / `form_statuses` / GET /api/staff/forms
  (the form's own words, never a generic one), the download name from `download_name`, and whether a file can be
  downloaded from `downloadable`.

  Everything dynamic is built with textContent and DOM nodes, never innerHTML, and there are no inline handlers (the
  page's Content-Security-Policy forbids them). A status code, an error code or a server message never reaches the
  screen: the words here are fixed and chosen by status or code.

  States: every data surface has loading, empty, error and populated, and each says in words what happened and what to do.

  Focus and announcements (WCAG 2.4.3, 3.3.1, 4.1.3): an explicit choice (click, Enter) moves focus to the heading of
  what opened; browsing with arrows moves nothing but the selection. A re-render the reader asked for (Reload, Try again,
  Clear filter, Show more) puts focus where they were working, and a failure puts focus on its alert, every time.
  Outcomes go through two live regions that exist from the first paint and sit OUTSIDE the panes (#list-status, #announce).

  Unsent work: a decision the reader has started, or a note they have typed, is never lost silently. It survives a refusal
  and a reload; if it can no longer be sent it is shown read-only to copy; leaving it (another application, back, sign out,
  closing the tab) asks first.
*/
(function () {
  'use strict';

  // The plain words for the five stored statuses, used only where a form names none of its own.
  var DEFAULT_LABEL = {
    submitted: 'Submitted',
    in_review: 'In review',
    needs_info: 'Needs more information',
    accepted: 'Accepted',
    declined: 'Declined',
  };
  var STATUS_ORDER = ['submitted', 'in_review', 'needs_info', 'accepted', 'declined'];

  /** own-property test, so "constructor" or "__proto__" in a URL is not a status. */
  function isStatus(value) { return typeof value === 'string' && Object.prototype.hasOwnProperty.call(DEFAULT_LABEL, value); }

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
    rate_limited: 'You are making requests faster than this console allows. Wait a moment, then try again. Nothing was changed.',
  };
  var DOWNLOAD_REFUSAL_OTHER = 'We couldn\'t download this file. Nothing was changed. Try again; if it keeps happening, contact your administrator.';

  var SITE = ((document.getElementById('queue') || document.getElementById('signin')) || document.body).getAttribute('data-site') || '';

  // Set by the queue: "may the reader leave this page / this application?" Asked before sign-out, back, and so on.
  var leaveGuard = function () { return true; };
  var leaving = false;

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
   * One request. Never throws for an HTTP status: the caller reads { status, code, data, etag, fields }.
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
        return { status: 0, network: true, data: null, code: null, etag: null, fields: null };
      }
    );
  }

  function result(status, data, etag) {
    var error = data && data.error ? data.error : null;
    return { status: status, data: data, etag: etag, code: error ? error.code : null, fields: error && error.fields ? error.fields : null, network: false };
  }

  /** A polite announcement that is read even when the same words were said before. */
  function announceIn(region, text) {
    // One pending message per region. A newer call, even an empty one, cancels the older, so a stale message can
    // never appear after it was cleared or after the words that replaced it.
    clearTimeout(region._announceTimer);
    region.textContent = '';
    if (!text) return;
    region._announceTimer = setTimeout(function () { region.textContent = text; }, 60);
  }

  // ---- sign out (every console page) ---------------------------------------------------------

  function signOutControl() {
    var button = $('sign-out');
    if (!button) return;
    var slot = $('signout-alert');
    button.addEventListener('click', function () {
      if (!leaveGuard('sign out')) return;
      slot.replaceChildren();
      button.disabled = true;
      api('/api/auth/staff/logout', { method: 'POST' }).then(function (r) {
        if (r.status === 204 || r.status === 401) { leaving = true; location.assign('/staff/sign-in'); return; }
        button.disabled = false;
        // Said beside the button, in the bar, and focus goes to it: the reader is still signed in and must know.
        var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' },
          h('p', null, "We couldn't sign you out. You are still signed in. Try again."));
        slot.append(alert);
        alert.focus();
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
        var wrapper = f.closest('.field');
        if (wrapper) wrapper.classList.remove('field--error');
        if (f.getAttribute('aria-describedby') === 'signin-alert') f.removeAttribute('aria-describedby');
        else if ((f.getAttribute('aria-describedby') || '').indexOf('signin-alert') !== -1)
          f.setAttribute('aria-describedby', f.getAttribute('aria-describedby').replace(/\s*signin-alert/, ''));
      });
    }

    /**
     * An error the reader can find and act on: an alert with an id that takes focus, a link to the field it is
     * about, and the field itself pointing at it (aria-describedby) and marked invalid (the shared .field--error).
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
        var wrapper = field.closest('.field');
        if (wrapper) wrapper.classList.add('field--error');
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

    // A code is one-time. The button is disabled while a verification is in flight, which stops a click or Enter, but a form can still be
    // submitted programmatically (requestSubmit, an assistive technology, an autofill). A second submit must not send a second request: it
    // would replay the code the first one is spending, and the member would be told their good code failed.
    var verifying = false;
    codeStep.addEventListener('submit', function (e) {
      e.preventDefault();
      if (verifying) return;
      clear();
      var digits = code.value.replace(/\s+/g, '');
      if (!digits) return say('Enter the 6-digit code from your authenticator app.', code);
      verifying = true;
      var done = busy(codeStep.querySelector('button[type="submit"]'), 'Verifying…');
      api('/api/auth/staff/mfa/verify', { method: 'POST', body: { code: digits } }).then(function (r) {
        if (r.status === 204) {
          leaving = true;            // stays "verifying": nothing more is sent while the page navigates away
          location.assign(next);
          return;
        }
        verifying = false;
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
    var formSelect = $('form-filter');
    var formField = $('form-field');
    var statusSelect = $('status-filter');

    var rows = [];
    var forms = [];                // [{ key, title, statuses: [{ key, label }] }] from GET /api/staff/forms
    var nextCursor = null;
    var params = new URLSearchParams(location.search);
    var filter = isStatus(params.get('status')) ? params.get('status') : '';
    var formFilter = params.get('form') || '';
    var selectedId = root.getAttribute('data-selected') || idFromPath();
    var current = null;            // the detail response on screen, with its ETag
    var detailRequest = null;      // AbortController of the detail load in flight
    var listRequest = null;        // AbortController of the list load in flight
    var moveTimer = null;
    var draft = null;              // { id, status, note }: an unsent decision, kept across a refusal and a reload

    function idFromPath() {
      var m = /^\/staff\/submissions\/([^/]+)$/.exec(location.pathname);
      return m ? decodeURIComponent(m[1]) : '';
    }

    /** The address for a selection, carrying both filters so a copied link opens the same view. */
    function pathFor(id) {
      var q = new URLSearchParams();
      if (formFilter) q.set('form', formFilter);
      if (filter) q.set('status', filter);
      var qs = q.toString();
      return '/staff/submissions' + (id ? '/' + encodeURIComponent(id) : '') + (qs ? '?' + qs : '');
    }

    function endSession() {
      var back = location.pathname.indexOf('/staff/') === 0 ? location.pathname : '/staff/submissions';
      leaving = true;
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

    // ---- the words: the form's own, never a generic one ---------------------------------------

    function formByKey(key) { return forms.filter(function (f) { return f.key === key; })[0] || null; }

    function formTitle(item) {
      return item.form_title || (formByKey(item.form_key) || {}).title || humanize(item.form_key);
    }

    /** A list item's status in its form's words. */
    function wordFor(item) { return item.status_label || DEFAULT_LABEL[item.status] || humanize(item.status); }

    /** Any status, named in the words of the application on screen. */
    function wordIn(d, status) {
      var hit = (d.form_statuses || []).filter(function (s) { return s.key === status; })[0];
      return hit ? hit.label : DEFAULT_LABEL[status] || humanize(status);
    }

    /** What the Status filter offers: the chosen form's words, or the plain ones across all forms. */
    function filterWords() {
      var out = {};
      STATUS_ORDER.forEach(function (k) { out[k] = DEFAULT_LABEL[k]; });
      var form = formByKey(formFilter);
      if (form) form.statuses.forEach(function (s) { if (isStatus(s.key)) out[s.key] = s.label; });
      return out;
    }

    function buildFilters() {
      var wasStatus = filter;
      formSelect.replaceChildren.apply(formSelect, [h('option', { value: '' }, 'All forms')].concat(
        forms.map(function (f) { return h('option', { value: f.key }, f.title); })));
      formSelect.value = formFilter;
      formField.hidden = forms.length < 2;                   // one form needs no filter
      var words = filterWords();
      statusSelect.replaceChildren.apply(statusSelect, [h('option', { value: '' }, 'All')].concat(
        STATUS_ORDER.map(function (k) { return h('option', { value: k }, words[k]); })));
      filter = wasStatus;
      statusSelect.value = filter;
    }

    function loadForms() {
      var filters = document.querySelector('.filters');
      var old = $('forms-alert');
      if (old) old.remove();
      return api('/api/staff/forms').then(function (r) {
        var failed = false;
        if (r.status === 401) { endSession(); return false; }
        if (r.status === 200 && r.data && Array.isArray(r.data.items)) {
          forms = r.data.items;
        } else {
          // Not an empty filter: say the list of forms is missing, and offer to fetch it again. The list itself still works.
          var retry = h('button', { class: 'button button--secondary', type: 'button' }, 'Try again');
          retry.addEventListener('click', function () {
            // The button the reader pressed is removed when the alert goes: put focus on the filter that now exists (or the status filter).
            loadForms().then(function (failedAgain) {
              var again = $('forms-alert');
              if (failedAgain && again) again.focus(); else (formField.hidden ? statusSelect : formSelect).focus();
            });
          });
          failed = true;
          var alert = h('div', { class: 'error-summary', id: 'forms-alert', role: 'alert', tabindex: '-1' },
            h('p', null, "We couldn't load the list of forms, so you can't filter by form yet."),
            h('div', { class: 'actions' }, retry));
          filters.insertBefore(alert, filters.firstChild);
        }
        if (formFilter && !formByKey(formFilter) && forms.length) formFilter = '';   // a form this organisation does not have
        buildFilters();
        return failed;
      });
    }

    function filterSentence() {
      var parts = [];
      if (formFilter) parts.push((formByKey(formFilter) || { title: formFilter }).title);
      if (filter) parts.push(filterWords()[filter].toLowerCase());
      return parts;
    }

    function badge(text) {
      return h('span', { class: 'status' }, text);
    }

    function rowLinks() { return Array.prototype.slice.call(list.querySelectorAll('a.row-link')); }

    function rowLink(id) { return list.querySelector('a.row-link[data-id="' + id + '"]'); }

    // ---- the list -------------------------------------------------------------------------

    /**
     * focusAfter: where focus goes once the list is drawn, for a re-render the reader asked for
     * ('first' row, or 'select' the filter). Nothing moves focus on the first load.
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
      if (formFilter) query.set('form', formFilter);
      if (append && nextCursor) query.set('cursor', nextCursor);
      return api('/api/staff/submissions?' + query.toString(), { signal: request.signal }).then(function (r) {
        if (request !== listRequest) return;
        list.setAttribute('aria-busy', 'false');
        if (r.status === 401) return endSession();
        if (r.status === 400 && r.code === 'invalid_form' && formFilter) {
          // The link named a form this organisation does not have: drop it and show everything.
          formFilter = '';
          buildFilters();
          syncUrl();
          return loadList(false, focusAfter);
        }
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
          statusSelect.focus();
        }
      }, function () { /* replaced by a newer load */ });
    }

    /** What an empty, filtered list says, as a sentence; the same words on screen and in the announcement. Empty when unfiltered. */
    function emptyWords() {
      var word = filter ? filterWords()[filter].toLowerCase() : null;
      var form = formFilter ? (formByKey(formFilter) || { title: formFilter }).title : null;
      if (word) return 'No applications are ' + word + (form ? ' in ' + form : '') + '.';
      if (form) return 'No ' + form + ' applications yet.';
      return '';
    }

    function listSummary() {
      var filtered = filterSentence();
      if (rows.length === 0) return emptyWords() || 'No applications yet.';
      var more = nextCursor ? ', more available' : '';
      return rows.length + (rows.length === 1 ? ' application' : ' applications') + (filtered.length ? ', filtered by ' + filtered.join(', ') : '') + more + '.';
    }

    function renderListError(r, append) {
      var what = r.status === 403
        ? "Your role can't view applications. Ask an administrator for access."
        : r.status === 429
          ? 'You are making requests faster than this console allows. Wait a moment, then try again. Nothing was changed.'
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
      } else {
        list.replaceChildren(alert);
        announceIn(listStatus, "We couldn't load the applications.");
      }
      alert.focus();   // every time, including a retry that fails again: the reader must land on what happened
    }

    function renderList() {
      if (rows.length === 0) {
        var filtered = filterSentence();
        if (filtered.length) {
          var clear = h('button', { class: 'button button--secondary', type: 'button' }, 'Clear filter');
          clear.addEventListener('click', function () {
            filter = ''; formFilter = '';
            buildFilters();
            syncUrl();
            loadList(false, 'select');
          });
          list.replaceChildren(h('div', { class: 'state' },
            h('p', null, emptyWords()),
            h('p', null, 'Choose a different filter, or clear the filter to see every application.'),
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
        var sub = [item.reference, formTitle(item)].filter(Boolean).join(' · ');
        tbody.append(h('tr', { 'data-id': item.id },
          h('th', { scope: 'row' }, link,
            h('span', { class: 'row-sub' }, sub),
            // On the narrowest screens the Status and Submitted columns fold into this cell (CSS hides the columns).
            h('span', { class: 'row-sub row-sub--narrow' }, wordFor(item)),
            h('span', { class: 'row-sub row-sub--narrow' }, when(item.submitted_at, false))),
          h('td', null, badge(wordFor(item))),
          h('td', null, when(item.submitted_at, false))));
      });

      var table = h('table', { class: 'queue', 'aria-describedby': 'list-hint' },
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
      history.replaceState({ id: selectedId, n: here }, '', pathFor(selectedId));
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
      if (!confirmLeave('open another application')) return;
      leaveApprovedFor = id;      // the reader agreed to leave for THIS row: opening it before the pause ends is not a second question
      setTabStop(target);
      target.focus();
      selectedId = id;
      markCurrent();
      clearTimeout(moveTimer);
      moveTimer = setTimeout(function () { select(id, { push: false, explicit: false, confirmed: true }); }, 150);
    });

    formSelect.addEventListener('change', function () {
      formFilter = formSelect.value;
      buildFilters();       // the Status words are this form's
      syncUrl();
      loadList(false);
    });

    statusSelect.addEventListener('change', function () {
      filter = statusSelect.value;
      syncUrl();
      loadList(false);
    });

    // ---- unsent work ---------------------------------------------------------------------------

    /** A decision is "open" while its form is on screen or a note has been typed. */
    function hasOpenDraft() {
      return !!draft && (draft.note.trim().length > 0 || !!body.querySelector('.decision-form'));
    }

    function confirmLeave(action) {
      if (!hasOpenDraft()) return true;
      return window.confirm('You have a decision you have not sent. Leave it and ' + action + '?');
    }
    leaveGuard = confirmLeave;
    var leaveApprovedFor = '';   // the row an arrow key has already been confirmed to leave for

    // History. Each entry the console makes carries its position n. When the reader presses Back or Forward and then declines
    // to leave an unsent decision, the way back to where they were is history.go(-delta): the stack is left exactly as it was.
    // (pushState would add an entry and cut the forward one off; replaceState would overwrite the entry they just left, so the
    // NEXT Back would skip past the list.)
    // The numbers are only names. The DISTANCE between two entries is read from `trail`, the console's entries in the order the browser
    // holds them (a push cuts off the forward entries, exactly as the browser does), so the distance stays right when the names are not
    // consecutive (back, then a new push; a reload between). The trail lives in sessionStorage, so it survives a reload of the tab.
    var TRAIL_KEY = 'portico.staff.trail';
    var trail = (function () {
      try { var saved = JSON.parse(sessionStorage.getItem(TRAIL_KEY) || 'null'); if (Array.isArray(saved)) return saved.filter(function (n) { return typeof n === 'number'; }); } catch (e) { /* no storage: a fresh trail */ }
      return [];
    })();
    var counter = trail.reduce(function (a, b) { return Math.max(a, b); }, 0);
    var restoring = false;
    var here = history.state && typeof history.state.n === 'number' && trail.indexOf(history.state.n) >= 0 ? history.state.n : -1;
    if (here < 0) { counter += 1; here = counter; trail = [here]; }
    saveTrail();
    history.replaceState({ id: selectedId, n: here }, '', location.pathname + location.search);

    function saveTrail() { try { sessionStorage.setItem(TRAIL_KEY, JSON.stringify(trail)); } catch (e) { /* not kept */ } }

    function go(push, id, url) {
      if (push) {
        trail = trail.slice(0, trail.indexOf(here) + 1);
        counter += 1; here = counter; trail.push(here);
        saveTrail();
        history.pushState({ id: id, n: here }, '', url);
      } else history.replaceState({ id: id, n: here }, '', url);
    }

    window.addEventListener('beforeunload', function (e) {
      if (!leaving && draft && draft.note.trim()) { e.preventDefault(); e.returnValue = ''; }
    });

    /** A note that can no longer be sent, shown to copy. It is on the record nowhere; saying so is the point. */
    function unsentNote(text) {
      var area = h('textarea', { id: 'unsent-note', rows: '4', readonly: true });
      area.value = text;
      return h('section', { class: 'unsent-note', 'aria-labelledby': 'h-unsent' },
        h('h3', { id: 'h-unsent' }, 'Unsent note'),
        h('div', { class: 'field' },
          h('label', { for: 'unsent-note' }, 'Your unsent note'),
          area,
          h('p', { class: 'hint' }, 'This was not saved and can no longer be sent with a decision. Copy it now if you still need it.')));
    }

    // ---- selecting and the detail pane -------------------------------------------------------

    function select(id, opts) {
      clearTimeout(moveTimer);
      var approved = opts.confirmed || leaveApprovedFor === id;
      leaveApprovedFor = '';
      if (id !== (current && current.id) && !approved && !confirmLeave('open another application')) {
        selectedId = current ? current.id : selectedId;
        markCurrent();
        return;
      }
      if (id !== (current && current.id)) draft = null;   // left on purpose, or there was none
      selectedId = id;
      markCurrent();
      var url = pathFor(id);
      if (location.pathname + location.search !== url) go(opts.push, id, url);
      say('', false);
      return loadDetail(id, { focus: opts.explicit ? 'title' : null });
    }

    /** Nothing selected. focus: where the reader should land ('list' = the first row, else the filter). */
    function showIdle(opts) {
      selectedId = '';
      current = null;
      draft = null;
      if (detailRequest) detailRequest.abort();
      detail.setAttribute('aria-busy', 'false');          // an aborted load must not leave the pane "busy" for good
      markCurrent();
      say('', false);
      setTitle('Applications');
      body.replaceChildren(h('p', { class: 'state' }, 'Select an application from the list to review it.'));
      if (opts && opts.focus) {
        var first = rowLinks()[0];
        if (first) { setTabStop(first); first.focus(); } else statusSelect.focus();
      }
    }

    window.addEventListener('popstate', function () {
      if (restoring) { restoring = false; return; }                       // our own go(): we are back where we were
      var arrived = history.state && typeof history.state.n === 'number' ? history.state.n : -1;   // an entry from before the console
      // Declined: stay where you were, by undoing the move. No entry is added, none is overwritten.
      if (!confirmLeave('go back')) {
        var delta = trail.indexOf(arrived) - trail.indexOf(here);
        if (trail.indexOf(arrived) >= 0 && delta !== 0) { restoring = true; history.go(-delta); }
        else history.replaceState({ id: selectedId, n: here }, '', pathFor(selectedId));
        return;
      }
      if (trail.indexOf(arrived) >= 0) here = arrived;
      var id = idFromPath();
      params = new URLSearchParams(location.search);
      var wantedStatus = isStatus(params.get('status')) ? params.get('status') : '';
      var wantedForm = params.get('form') || '';
      if (wantedStatus !== filter || wantedForm !== formFilter) {
        filter = wantedStatus;
        formFilter = wantedForm && formByKey(wantedForm) ? wantedForm : '';
        buildFilters();
        loadList(false);
      }
      draft = null;
      if (id) { selectedId = id; markCurrent(); loadDetail(id, { focus: null }); } else showIdle();
    });

    /**
     * Load one application into the pane.
     *   opts.silent  refresh in place after a decision: no loading state, and a failure leaves the old content
     *   opts.focus   'title' moves focus to the heading; 'form' to a restored decision's note; null leaves it
     * Resolves 'shown' (it is on screen), 'superseded' (the reader moved on, so nothing was drawn) or 'failed'.
     */
    function loadDetail(id, opts) {
      opts = opts || {};
      if (detailRequest) detailRequest.abort();
      var request = (detailRequest = new AbortController());
      if (!opts.silent) {
        detail.setAttribute('aria-busy', 'true');
        body.replaceChildren(h('p', { class: 'state' }, 'Loading application…'));
        announce.className = 'visually-hidden';
        announceIn(announce, 'Loading application…');
      }
      return api('/api/staff/submissions/' + encodeURIComponent(id), { signal: request.signal }).then(
        function (r) {
          if (selectedId !== id) return 'superseded';   // the reader has moved on
          detail.setAttribute('aria-busy', 'false');
          if (r.status === 401) { endSession(); return 'failed'; }
          if (r.status === 404) { renderNotFound(id); return 'failed'; }
          // The version the reader's decision will be checked against is the ETag the server sent. There is no
          // fallback: a response without one cannot be decided on, and saying so beats guessing.
          if (r.status !== 200 || !r.data || !r.etag) {
            if (!opts.silent) renderDetailError(id, r);
            return 'failed';
          }
          current = r.data;
          current.etag = r.etag;
          renderDetail(current);
          syncRow(current);
          setTitle(displayName(current) + ' - Applications');
          // Browsing says what is showing; choosing moves focus to the heading, which a screen reader reads itself.
          if (!opts.silent && opts.focus !== 'title') announceIn(announce, 'Showing ' + displayName(current) + ', ' + current.status_label + '.');
          var restored = restoreDraft(current);
          if (opts.focus === 'title' || (opts.focus === 'form' && !restored)) focusTitle();
          return 'shown';
        },
        function () { return 'superseded'; /* aborted by a newer selection */ }
      );
    }

    /** An explicit choice puts the reader at the top of what opened, with it scrolled into view. */
    function focusTitle() {
      var title = $('detail-title');
      if (!title) return;
      title.focus();
      if (title.scrollIntoView) title.scrollIntoView({ block: 'start' });
    }

    function renderNotFound(id) {
      current = null;
      setTitle('Application not found - Applications');
      var back = h('a', { href: '/staff/submissions', id: 'to-list' }, 'Back to the applications list');
      body.replaceChildren(
        h('h2', { id: 'detail-title', tabindex: '-1' }, 'Application not found'),
        h('p', null, "We couldn't find that application. It may have been removed, or the link may be wrong."),
        h('p', null, back),
        draft && draft.id === id && draft.note.trim() ? unsentNote(draft.note) : null);
      back.addEventListener('click', function (e) {
        e.preventDefault();
        if (!confirmLeave('go back to the list')) return;
        draft = null;
        go(true, '', pathFor(''));
        showIdle({ focus: true });
      });
      focusTitle();
    }

    function renderDetailError(id, r) {
      current = null;
      var text = r.status === 403
        ? "Your role can't view this application. Ask an administrator for access."
        : r.status === 429
          ? 'You are making requests faster than this console allows. Wait a moment, then try again. Nothing was changed.'
          : "We couldn't load this application. Nothing was changed. " +
            (r.network ? 'Check your connection and try again.' : 'Try again; if it keeps happening, contact your administrator.');
      var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' }, h('p', null, text));
      if (r.status !== 403) {
        var retry = h('button', { class: 'button', type: 'button' }, 'Try again');
        retry.addEventListener('click', function () { loadDetail(id, { focus: 'title' }); });
        alert.append(h('div', { class: 'actions' }, retry));
      }
      body.replaceChildren(alert);
      alert.focus();   // every time: a retry that fails again lands the reader on the new alert
    }

    /** Keep the list row in step with what the detail now says (after a decision or a reload). */
    function syncRow(d) {
      var item = rows.filter(function (r) { return r.id === d.id; })[0];
      if (!item) return;
      item.status = d.status;
      item.status_label = d.status_label;
      var tr = list.querySelector('tr[data-id="' + d.id + '"]');
      if (!tr) return;
      tr.querySelector('.status').textContent = d.status_label;
      var narrow = tr.querySelector('.row-sub--narrow');
      if (narrow) narrow.textContent = d.status_label;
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
        h('p', { class: 'meta' }, badge(d.status_label), ' ', d.reference ? 'Reference ' + d.reference : ''),
        facts(d),
        applicationSection(d),
        documentsSection(d),
        decisionSection(d),
        historySection(d));
    }

    function facts(d) {
      // The status is the badge above: said once.
      var dl = h('dl', { class: 'facts' },
        h('dt', null, 'Business'), h('dd', null, d.business_name || '—'),
        h('dt', null, 'Form'), h('dd', null, d.form_title + ', version ' + d.form_version),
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
      // The name shown is the server's cleaned one, never the raw filename the visitor chose.
      item.append(
        h('p', null, h('strong', null, doc.download_name), ' — ' + doc.content_type + ', ' + size(doc.byte_size)),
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
        announce.className = 'visually-hidden';
        announceIn(announce, '');
        return res.json().then(
          function (data) { refuse(DOWNLOAD_REFUSAL[data && data.error && data.error.code] || DOWNLOAD_REFUSAL_OTHER); },
          function () { refuse(DOWNLOAD_REFUSAL_OTHER); });
      }, function () {
        announce.className = 'visually-hidden';
        announceIn(announce, '');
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
              : who + ' ' + ((DECISION[e.to_status] || {}).verb || 'changed the status') + (e.from_status ? ' (was ' + wordIn(d, e.from_status).toLowerCase() + ')' : '');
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
          ? 'This application is ' + d.status_label.toLowerCase() + '. No further decisions can be made.'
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

    /**
     * After a refusal and a reload, the reader's unsent decision and note come back, if it is still possible. If the
     * decision is no longer possible the note is shown read-only to copy, never dropped silently.
     */
    function restoreDraft(d) {
      if (!draft || draft.id !== d.id) return false;
      if ((d.allowed_decisions || []).indexOf(draft.status) === -1) {
        if (draft.note.trim()) {
          var section = $('h-decision') ? $('h-decision').parentNode : null;
          if (section) section.append(unsentNote(draft.note));
        }
        draft = null;
        return false;
      }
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
      var confirmButton = h('button', { class: 'button', type: 'submit' }, 'Confirm decision');
      var cancel = h('button', { class: 'button button--secondary', type: 'button' }, 'Cancel');
      var field = h('div', { class: 'field' },
        h('label', { for: 'decision-note' }, 'Note (optional)'),
        note,
        h('p', { id: 'decision-note-hint', class: 'hint' }, 'Only staff can see this note. It is kept in the application history.'));
      // A dialog region (not modal: the page stays reachable), so it has a name and a place in the structure.
      var form = h('form', { class: 'decision-form', role: 'dialog', 'aria-modal': 'false', 'aria-labelledby': 'decision-form-title', novalidate: true },
        h('h4', { id: 'decision-form-title' }, DECISION[status].button),
        restored ? h('p', { class: 'hint' }, 'Your note was kept from before. Check it, then confirm.') : null,
        h('p', { class: 'hint' }, 'The application will be marked “' + wordIn(d, status) + '”.'),
        field,
        h('div', { class: 'actions' }, confirmButton, cancel));
      slot.append(form);
      note.focus();

      function close() {
        draft = null;
        slot.replaceChildren();
        actions.hidden = false;
        var back = trigger && document.body.contains(trigger) ? trigger : document.querySelector('[data-decision="' + status + '"]');
        if (back) back.focus();
      }
      cancel.addEventListener('click', function () {
        if (note.value.trim() && !window.confirm('Discard the note you typed?')) { note.focus(); return; }
        close();
      });
      form.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape') return;
        // Escape closes an empty decision at once, and asks before throwing away words someone typed.
        if (note.value.trim() && !window.confirm('Discard the note you typed?')) return;
        close();
      });

      form.addEventListener('submit', function (e) {
        e.preventDefault();
        removeAlert(slot);
        field.classList.remove('field--error');
        note.removeAttribute('aria-invalid');
        confirmButton.disabled = true;
        cancel.disabled = true;
        say('Saving your decision…', true);
        var payload = { status: status };
        var text = note.value.trim();
        if (text) payload.note = text;
        // The version is the ETag the server sent with the page the reader is looking at.
        api('/api/staff/submissions/' + encodeURIComponent(d.id), { method: 'PATCH', ifMatch: d.etag, body: payload }).then(function (r) {
          if (r.status === 401) {
            if (!text) return endSession();      // nothing typed: nothing to keep
            return sessionEndedWithNote(slot, text);
          }
          if (r.status === 200) {
            draft = null;
            return loadDetail(d.id, { silent: true, focus: 'title' }).then(function (outcome) {
              var words = 'Decision recorded: ' + wordIn(d, status) + '.';
              if (outcome === 'shown') {
                // After focus has settled on the heading, so the announcement is not cut off by the move.
                setTimeout(function () { say(words, true); }, 300);
              } else if (outcome === 'superseded') {
                say(words, true);   // the reader moved on: still tell them it was saved
              } else if (selectedId === d.id) {
                savedButNotRefreshed(d);
              } else {
                say(words, true);
              }
            });
          }
          say('', false);
          refuse(slot, form, d, r, { note: note, field: field });
          confirmButton.disabled = false;
          cancel.disabled = false;
        });
      });
    }

    /**
     * The session ended while a decision with a note was being sent. The page is NOT replaced: the words are shown to
     * copy (they were not saved and cannot be sent now), and a link goes to sign-in and back to this application.
     */
    function sessionEndedWithNote(slot, text) {
      draft = null;   // the note is on screen as text to copy, so leaving the page loses nothing the reader was not told about
      say('', false);
      var back = location.pathname.indexOf('/staff/') === 0 ? location.pathname : '/staff/submissions';
      var link = h('a', { href: '/staff/sign-in?next=' + encodeURIComponent(back) + '&reason=ended' }, 'Sign in again');
      var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' },
        h('p', null, "Your session ended, so your decision wasn't saved. Copy your note below if you still need it, then sign in again."),
        h('div', { class: 'actions' }, link));
      slot.replaceChildren(alert, unsentNote(text));
      alert.focus();
    }

    function removeAlert(slot) {
      var existing = slot.querySelector('.error-summary');
      if (existing) existing.remove();
    }

    /** The decision went through but the page could not be refreshed: say so, because "nothing changed" would be false. */
    function savedButNotRefreshed(d) {
      say('', false);
      var button = h('button', { class: 'button', type: 'button' }, 'Reload application');
      button.addEventListener('click', function () { loadDetail(d.id, { focus: 'title' }); });
      var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' },
        h('p', null, "Your decision was saved, but we couldn't refresh the page. Reload to see it."),
        h('div', { class: 'actions' }, button));
      body.prepend(alert);
      alert.focus();
    }

    /** A refused decision: what happened, that nothing was saved (or that we can't tell), and what to do. The note is kept. */
    function refuse(slot, form, d, r, controls) {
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
        keepForm = true;   // the words stay where they are, so they can be copied
      } else if (r.status === 404) {
        return renderNotFound(d.id);
      } else if (r.status === 400 && r.fields && Object.prototype.hasOwnProperty.call(r.fields, 'note')) {
        // The note is what is wrong: say so at the note, mark it, and put the cursor in it.
        var errorId = 'decision-note-error';
        controls.field.classList.add('field--error');
        controls.note.setAttribute('aria-invalid', 'true');
        controls.note.setAttribute('aria-describedby', 'decision-note-hint ' + errorId);
        var existing = $(errorId);
        if (existing) existing.remove();
        controls.field.append(h('p', { class: 'field-error', id: errorId }, 'Your note must be 1 to 2000 characters of plain text. Your decision wasn\'t saved.'));
        controls.note.focus();
        // The error describes the words that were sent. The moment they change it no longer describes them.
        controls.note.addEventListener('input', function clear() {
          controls.note.removeEventListener('input', clear);
          controls.field.classList.remove('field--error');
          controls.note.removeAttribute('aria-invalid');
          controls.note.setAttribute('aria-describedby', 'decision-note-hint');
          var stale = $(errorId);
          if (stale) stale.remove();
        });
        return;
      } else if (r.status === 429) {
        text = 'You are making requests faster than this console allows. Your decision wasn\'t saved. Wait a moment, then try again.';
        reload = false;
        keepForm = true;
      } else if (r.network || r.status >= 500) {
        // The server may have saved it before the answer was lost: do not say it was not.
        text = 'We couldn\'t confirm whether your decision was saved. Reload the application to check before you try again. Your note will be kept.';
      } else {
        text = 'We couldn\'t send your decision. Your decision wasn\'t saved. Reload the application and try again.';
      }
      var alert = h('div', { class: 'error-summary', role: 'alert', tabindex: '-1' }, h('p', null, text));
      if (reload) {
        var button = h('button', { class: 'button', type: 'button' }, 'Reload application');
        // The draft stays in `draft`, and the reload puts it back in the form (or shows the note to copy).
        button.addEventListener('click', function () { say('', false); loadDetail(d.id, { focus: 'form' }); });
        alert.append(h('div', { class: 'actions' }, button));
      }
      if (keepForm) slot.insertBefore(alert, form); else slot.replaceChildren(alert);
      alert.focus();
    }

    // ---- start -------------------------------------------------------------------------------

    setTitle(selectedId ? 'Application - Applications' : 'Applications');
    buildFilters();
    statusSelect.value = filter;
    loadForms().then(function () { return loadList(false); }).then(function () { if (selectedId) markCurrent(); });
    if (selectedId) loadDetail(selectedId, { focus: null });
  }

  signOutControl();
  if ($('signin')) signIn();
  else if ($('queue')) queue();
})();
