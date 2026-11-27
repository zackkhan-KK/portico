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

// ---- the file control (docs/DESIGN-DIRECTION.md section 8: its states) ----------------------------------------
// With no script the control is a plain file input: the hint says what goes there, and the server's errors and
// confirmation cover failed and done. This adds the states in between, as a courtesy; the server checks everything again.
//   chosen      a list of the files, each with its size, and a count in a polite live region
//   too big /   the file or the set that will be refused, with what to do about it, before the visitor submits.
//   too many    The problem is also on the INPUT: aria-invalid="true", and the status element is added to
//               aria-describedby, so a screen reader that lands on the input hears it. Both are cleared when the
//               choice is fixed (and so is a problem the server showed for the previous choice).
//   uploading   a status while the browser sends the files, and the button says so. The button is aria-disabled, not
//               disabled: a disabled button drops keyboard focus to the page, an aria-disabled one keeps it, and the
//               second submit is stopped here. Restored (with the status) if the visitor comes back with Back.
(function () {
  'use strict';

  function size(bytes) {
    if (bytes >= 1048576) return (bytes % 1048576 === 0 ? bytes / 1048576 : (bytes / 1048576).toFixed(1)) + ' MB';
    return Math.max(1, Math.round(bytes / 1024)) + ' KB';
  }

  function plural(n, noun) { return n + ' ' + noun + (n === 1 ? '' : 's'); }

  function ids(value) { return (value || '').split(/\s+/).filter(Boolean); }

  // Adds or removes one id in an element's aria-describedby, removing the attribute when nothing is left.
  function describe(input, id, on) {
    var list = ids(input.getAttribute('aria-describedby')).filter(function (x) { return x !== id; });
    if (on) list.push(id);
    if (list.length) input.setAttribute('aria-describedby', list.join(' ')); else input.removeAttribute('aria-describedby');
  }

  function render(input) {
    var list = document.getElementById(input.id + '-files');
    var status = document.getElementById(input.id + '-status');
    if (!list || !status) return;
    var maxBytes = Number(input.dataset.maxBytes) || 0;
    var maxFiles = Number(input.dataset.maxFiles) || 0;
    var files = Array.prototype.slice.call(input.files);
    var problems = 0;

    list.textContent = '';
    files.forEach(function (file) {
      var item = document.createElement('li');
      var text = file.name + ' (' + size(file.size) + ')';
      if (file.size === 0) { text += ': this file is empty. Choose a file that has content.'; item.className = 'file-bad'; problems++; }
      else if (maxBytes && file.size > maxBytes) { text += ': larger than ' + size(maxBytes) + '. Choose a smaller file.'; item.className = 'file-bad'; problems++; }
      item.textContent = text;
      list.appendChild(item);
    });

    var tooMany = maxFiles && files.length > maxFiles;
    if (files.length === 0) status.textContent = '';
    else if (tooMany) status.textContent = 'You chose ' + plural(files.length, 'file') + '. You can attach up to ' + plural(maxFiles, 'file') + '. Choose up to ' + plural(maxFiles, 'file') + ' again.';
    else if (problems > 0) status.textContent = 'Fix the problems listed before you submit.';
    else status.textContent = plural(files.length, 'file') + ' chosen.';

    var invalid = Boolean(tooMany) || problems > 0;
    var serverError = document.getElementById(input.id + '-error');
    var field = input.closest('.field');
    if (invalid) {
      input.setAttribute('aria-invalid', 'true');
      describe(input, status.id, true);
      if (field) field.classList.add('field--error');
    } else if (files.length === 0 && input.getAttribute('aria-required') === 'true' && input.hasAttribute('aria-invalid')) {
      // The visitor cleared the choice, and a file is REQUIRED: nothing has fixed the problem, so the field stays invalid, and it keeps a REASON a
      // screen reader reads on the input (an invalid field with nothing said about it is worse than none).
      status.textContent = 'This field needs a file. Choose one.';
      describe(input, status.id, true);
    } else {
      input.removeAttribute('aria-invalid');
      describe(input, status.id, false);
      // A new valid choice (or, on an optional field, no choice at all) answers the problem the server reported for the old one: the message, the
      // marking and the red go with it.
      if (serverError) { describe(input, serverError.id, false); serverError.hidden = true; }
      if (field) field.classList.remove('field--error');
    }
  }

  document.addEventListener('change', function (event) {
    var input = event.target;
    if (input instanceof HTMLInputElement && input.type === 'file') render(input);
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
    document.querySelectorAll('input[type="file"]').forEach(function (input) {
      var status = document.getElementById(input.id + '-status');
      if (status && input.files.length > 0) status.textContent = 'This is taking a long time. You can keep waiting, or choose ' + button.textContent + ' to send again: sending twice will not register you twice.';
    });
  }

  document.addEventListener('submit', function (event) {
    var form = event.target;
    if (!(form instanceof HTMLFormElement)) return;
    var button = form.querySelector('button[type="submit"]');
    if (busy(button)) { event.preventDefault(); return; }       // a second submit while the files are going
    var chosen = 0;
    form.querySelectorAll('input[type="file"]').forEach(function (input) {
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
    document.querySelectorAll('input[type="file"]').forEach(render);
  });
})();
