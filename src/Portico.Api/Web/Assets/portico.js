// The only script on the page. Everything works without it; it only improves the error flow.
//  - After a failed post, move focus to the error summary so a screen reader announces it first.
//  - A link in the summary moves focus to its field (a bare #fragment scrolls but does not focus).
(function () {
  'use strict';

  // The summary (failed post) or the notice (form changed under the visitor), whichever is on the page.
  var first = document.getElementById('error-summary') || document.getElementById('form-notice');
  if (first) first.focus();

  document.addEventListener('click', function (event) {
    var link = event.target instanceof Element ? event.target.closest('#error-summary a[href^="#"]') : null;
    if (!link) return;
    var target = document.getElementById(link.getAttribute('href').slice(1));
    if (!target) return;
    event.preventDefault();
    target.focus();
    target.scrollIntoView({ block: 'center' });
  });
})();

// ---- the file control and its size pre-check (docs/DESIGN-DIRECTION.md section 8; docs/design/surface-upload-precheck.md) ------
// With no script the control is a plain file input: the hint says what goes there, and the server's errors, its 413 page and its confirmation
// cover the rest. This adds the states in between, as a courtesy, so that nothing too large is ever SENT. The server checks everything again
// and stays the authority; the sentences below are the server's own, word for word (AttachmentChecker), and the one size rule is its twin
// (AttachmentRules.FormatSize and FormatSizeAgainst: whole numbers, a size over its limit rounds UP, so it never reads equal to the limit).
//   chosen      the status line says how many and how much; a list shows each file with its size. The status line is the ONE live region
//               on the control (role="status", in the markup from first paint): the list and the error container are not announced again.
//   a problem   a file too large or empty, too many files, or all the files together over what one post may carry: the sentence that says
//               what is wrong and what to do is in the error container (#<id>-error, the server's own, created here when the page was
//               served without one), the input is aria-invalid and its aria-describedby lists the hint and that container, the list
//               marks each bad file. Focus never moves on a change.
//   submit      the files are rechecked from input.files (a browser can change a file between choosing and sending). If anything is
//               wrong NOTHING is posted: an error summary in the server's shape goes first in <main>, focus moves to it and the title says
//               "Error: ". Each problem goes as its field is fixed; when none is left the summary goes and focus is NOT moved.
//   uploading   a status while the browser sends the files, and the button says so. The button is aria-disabled, not
//               disabled: a disabled button drops keyboard focus to the page, an aria-disabled one keeps it, and the
//               second submit is stopped here. Restored (with the status) if the visitor comes back with Back.
(function () {
  'use strict';

  var MB = 1048576;
  var MAX_SUMMARY_ITEMS = 20;                                   // the server's own cap on the summary (FormValidator.MaxReportedErrors)

  // The size rule: under 1 MB in KB, from 1 MB in MB with one decimal and no trailing ".0"; a size OVER `limit` rounds up, otherwise to the nearest.
  function size(bytes, limit) {
    if (bytes === 0) return '0 KB';
    var up = limit !== undefined && bytes > limit;
    var kb = Math.max(1, Math.floor(up ? (bytes + 1023) / 1024 : (bytes + 512) / 1024));
    if (bytes < MB && kb < 1024) return kb + ' KB';
    var tenths = Math.floor(up ? (bytes * 10 + MB - 1) / MB : (bytes * 10 + MB / 2) / MB);
    if (tenths < 10) tenths = 10;
    return tenths % 10 === 0 ? (tenths / 10) + ' MB' : Math.floor(tenths / 10) + '.' + (tenths % 10) + ' MB';
  }

  function plural(n, noun) { return n + ' ' + noun + (n === 1 ? '' : 's'); }

  function ids(value) { return (value || '').split(/\s+/).filter(Boolean); }

  // Adds or removes one id in an element's aria-describedby, removing the attribute when nothing is left.
  function describe(input, id, on) {
    var list = ids(input.getAttribute('aria-describedby')).filter(function (x) { return x !== id; });
    if (on) list.push(id);
    if (list.length) input.setAttribute('aria-describedby', list.join(' ')); else input.removeAttribute('aria-describedby');
  }

  function fileInputs(form) { return Array.prototype.slice.call((form || document).querySelectorAll('input[type="file"]')); }

  // ---- what is wrong, computed from input.files every time ----------------------------------------------------------

  function sentences(name, sizeBytes, maxBytes) {
    return {
      large: name + ' is ' + size(sizeBytes, maxBytes) + '. Each file can be up to ' + size(maxBytes) + '. Choose a smaller file.',
      empty: name + ' is empty. Choose a file that has content.',
    };
  }

  // The whole form: one state per file input, and the total across all of them.
  function inspect(form) {
    var inputs = fileInputs(form);
    var cap = Number(form && form.dataset.maxTotal) || 0;
    var room = Math.max(0, cap - (Number(form && form.dataset.totalHeadroom) || 0));
    var sum = 0;
    var states = inputs.map(function (input) {
      var maxBytes = Number(input.dataset.maxBytes) || 0;
      var maxFiles = Number(input.dataset.maxFiles) || 0;
      var files = Array.prototype.slice.call(input.files || []);
      var bytes = 0;
      var items = files.map(function (file) {
        bytes += file.size;
        var s = sentences(file.name, file.size, maxBytes);
        if (file.size === 0) return { file: file, bad: true, sentence: s.empty };
        if (maxBytes && file.size > maxBytes) return { file: file, bad: true, sentence: s.large };
        return { file: file, bad: false };
      });
      sum += bytes;
      return { input: input, files: files, items: items, bytes: bytes, maxBytes: maxBytes, maxFiles: maxFiles, tooMany: Boolean(maxFiles) && files.length > maxFiles, total: false, problems: [] };
    });
    var over = cap > 0 && sum > room;
    var totalSentence = over ? 'The files you chose add up to ' + size(sum, room) + '. All the files together can be up to ' + size(cap) + '. Remove some files or choose smaller ones.' : '';
    states.forEach(function (st) {
      if (st.tooMany) st.problems.push({ kind: 'many', sentence: 'You chose ' + plural(st.files.length, 'file') + ' and you can attach up to ' + plural(st.maxFiles, 'file') + '. Choose up to ' + plural(st.maxFiles, 'file') + ' again.' });
      st.items.forEach(function (it) { if (it.bad) st.problems.push({ kind: 'file', sentence: it.sentence, file: it.file }); });
      if (over && st.files.length > 0) { st.total = true; st.problems.push({ kind: 'total', sentence: totalSentence }); }
      st.badFiles = st.items.filter(function (it) { return it.bad; }).length;
      st.invalid = st.problems.length > 0;
      // one status sentence, the most useful: too many, then the total, then the files
      if (st.files.length === 0) st.status = '';
      else if (st.tooMany) st.status = st.problems[0].sentence;
      else if (st.total) st.status = totalSentence;
      else if (st.badFiles > 0) st.status = st.badFiles + ' of ' + st.files.length + ' files cannot be sent. Each problem is listed below.';
      else st.status = st.files.length === 1 ? '1 file chosen.' : st.files.length + ' files chosen, ' + size(st.bytes) + ' in all.';
    });
    return { states: states, over: over, totalSentence: totalSentence };
  }

  // ---- showing it ---------------------------------------------------------------------------------------------------

  function errorContainer(input, create) {
    var existing = document.getElementById(input.id + '-error');
    if (existing || !create) return existing;
    var box = document.createElement('div');
    box.className = 'field-errors';
    box.id = input.id + '-error';
    var field = input.closest('.field');
    (field || input.parentNode).appendChild(box);
    return box;
  }

  function writeSentences(box, list) {
    box.textContent = '';
    box.hidden = false;
    list.forEach(function (text, i) {
      var p = document.createElement('p');
      p.className = 'field-error';
      if (i === 0) { var hidden = document.createElement('span'); hidden.className = 'visually-hidden'; hidden.textContent = 'Error: '; p.appendChild(hidden); }
      p.appendChild(document.createTextNode(text));
      box.appendChild(p);
    });
  }

  function showState(st) {
    var input = st.input;
    var list = document.getElementById(input.id + '-files');
    var status = document.getElementById(input.id + '-status');
    if (!list || !status) return;
    var field = input.closest('.field');

    list.textContent = '';
    st.items.forEach(function (it) {
      var item = document.createElement('li');
      if (it.bad) {
        item.className = 'file-bad';
        var hidden = document.createElement('span');
        hidden.className = 'visually-hidden';
        hidden.textContent = 'Problem: ';
        item.appendChild(hidden);
      }
      item.appendChild(document.createTextNode(it.file.name + ' (' + size(it.file.size, st.maxBytes) + ')'));
      list.appendChild(item);
    });
    status.textContent = st.status;

    var box = errorContainer(input, st.invalid);
    if (st.invalid) {
      writeSentences(box, st.problems.map(function (p) { return p.sentence; }));
      input.setAttribute('aria-invalid', 'true');
      describe(input, box.id, true);
      if (field) field.classList.add('field--error');
    } else if (st.files.length === 0 && input.getAttribute('aria-required') === 'true' && input.hasAttribute('aria-invalid')) {
      // The visitor cleared the choice, and a file is REQUIRED: nothing has fixed the problem, so the field stays invalid, with a REASON a screen
      // reader reads on the input (an invalid field with nothing said about it is worse than none).
      status.textContent = 'This field needs a file. Choose one.';
      var reason = errorContainer(input, true);
      writeSentences(reason, ['This field needs a file. Choose one.']);
      describe(input, reason.id, true);
      if (field) field.classList.add('field--error');
    } else {
      input.removeAttribute('aria-invalid');
      // A new valid choice (or, on an optional field, no choice at all) answers the problem the server or this script reported for the old one: the
      // message, the marking and the red go with it.
      if (box) { describe(input, box.id, false); box.remove(); }
      if (field) field.classList.remove('field--error');
    }
  }

  var baseTitle = null;       // the page's own title, kept while "Error: " is in front of it

  // The summary, in the shape the server's is (Pages/Register/Form.cshtml): first in <main>, before the h1.
  function summaryItems(report) {
    var items = [];
    report.states.forEach(function (st) {
      if (st.tooMany) items.push({ text: st.problems[0].sentence, href: '#' + st.input.id });
      st.items.forEach(function (it) { if (it.bad) items.push({ text: it.sentence, href: '#' + st.input.id }); });
    });
    if (report.over) {
      var biggest = report.states.reduce(function (a, b) { return b.bytes > a.bytes ? b : a; });       // the field that holds the most bytes
      items.push({ text: report.totalSentence, href: '#' + biggest.input.id });
    }
    return items;
  }

  function buildSummary(items) {
    var box = document.createElement('div');
    box.id = 'error-summary';
    box.className = 'error-summary';
    box.setAttribute('role', 'group');
    box.setAttribute('tabindex', '-1');
    box.setAttribute('aria-labelledby', 'error-summary-title');
    box.dataset.precheck = '1';
    var h = document.createElement('h2');
    h.id = 'error-summary-title';
    h.textContent = 'There is a problem';
    box.appendChild(h);
    var ul = document.createElement('ul');
    items.slice(0, MAX_SUMMARY_ITEMS).forEach(function (it) {
      var li = document.createElement('li');
      var a = document.createElement('a');
      a.href = it.href;
      a.textContent = it.text;
      li.appendChild(a);
      ul.appendChild(li);
    });
    if (items.length > MAX_SUMMARY_ITEMS) {
      var more = document.createElement('li');
      more.textContent = 'and ' + (items.length - MAX_SUMMARY_ITEMS) + ' more, marked on the form below';
      ul.appendChild(more);
    }
    box.appendChild(ul);
    return box;
  }

  function dropSummary() {
    var summary = document.getElementById('error-summary');
    if (summary && summary.dataset.precheck === '1') summary.remove();
    if (baseTitle !== null) { document.title = baseTitle; baseTitle = null; }
  }

  // Puts the summary on the page (replacing one that is there) and, if asked, moves focus to it.
  function showSummary(report, focus) {
    var items = summaryItems(report);
    if (items.length === 0) { dropSummary(); return; }
    var old = document.getElementById('error-summary');
    var fresh = buildSummary(items);
    var main = document.querySelector('main');
    if (old) old.replaceWith(fresh); else if (main) main.insertBefore(fresh, main.firstChild);
    if (baseTitle === null && !/^Error: /.test(document.title)) { baseTitle = document.title; document.title = 'Error: ' + baseTitle; }
    if (focus) fresh.focus();
  }

  // Everything is shown again from the files themselves (the total is across fields, so one change can change every field's state).
  function refresh(form) {
    var report = inspect(form);
    report.states.forEach(showState);
    var summary = document.getElementById('error-summary');
    if (summary && summary.dataset.precheck === '1') showSummary(report, false);      // keep OUR summary honest as the problems go; never move focus
    return report;
  }

  document.addEventListener('change', function (event) {
    var input = event.target;
    if (input instanceof HTMLInputElement && input.type === 'file') refresh(input.form);
  });

  function busy(button) { return button && button.getAttribute('aria-disabled') === 'true'; }

  // Nothing tells the page that a send was abandoned (the visitor pressed Stop, the connection dropped): the button would stay "Uploading" for
  // good. So after a while it is given back, with the truth. Sending again is safe: the form carries a one-time key, so a second send of the same
  // answers is the same registration, never two.
  var SENDING_PATIENCE_MS = 30000;
  var patience = null;

  function restore(button) {
    button.textContent = button.dataset.label || 'Submit';
    button.removeAttribute('aria-disabled');
    button.removeAttribute('aria-busy');
  }

  function recover(button) {
    patience = null;
    if (!busy(button)) return;
    restore(button);
    fileInputs().forEach(function (input) {
      var status = document.getElementById(input.id + '-status');
      if (status && input.files.length > 0) status.textContent = 'This is taking a long time. You can keep waiting, or choose ' + button.textContent + ' to send again: sending twice will not register you twice.';
    });
  }

  document.addEventListener('submit', function (event) {
    var form = event.target;
    if (!(form instanceof HTMLFormElement)) return;
    var button = form.querySelector('button[type="submit"]');
    if (busy(button)) { event.preventDefault(); return; }       // a second submit while the files are going

    // Recheck from the files themselves. A problem blocks the post: nothing is sent, the button stays as it was, and the summary takes focus.
    var report = refresh(form);
    if (report.states.some(function (st) { return st.invalid; })) {
      event.preventDefault();
      showSummary(report, true);
      return;
    }

    var chosen = 0;
    fileInputs(form).forEach(function (input) {
      chosen += input.files.length;
      var status = document.getElementById(input.id + '-status');
      if (status && input.files.length > 0) status.textContent = 'Uploading ' + plural(input.files.length, 'file') + '. Keep this page open.';
    });
    if (chosen === 0) return;
    if (button) {
      button.dataset.label = button.textContent;
      button.textContent = 'Uploading...';
      button.setAttribute('aria-disabled', 'true');
      button.setAttribute('aria-busy', 'true');
      if (patience) window.clearTimeout(patience);
      patience = window.setTimeout(function () { recover(button); }, SENDING_PATIENCE_MS);
    }
  });

  window.addEventListener('pageshow', function (event) {
    if (!event.persisted) return;
    if (patience) { window.clearTimeout(patience); patience = null; }
    document.querySelectorAll('button[aria-busy="true"]').forEach(restore);
    // The page came back from the browser's cache: "Uploading..." is no longer true. Say what is true.
    var seen = [];
    fileInputs().forEach(function (input) { if (seen.indexOf(input.form) < 0) { seen.push(input.form); refresh(input.form); } });
  });
})();
