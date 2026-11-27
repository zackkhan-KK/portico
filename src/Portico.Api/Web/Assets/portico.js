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
//   too big /   the file or the set that will be refused, with what to do about it, before the visitor submits
//   too many
//   uploading   a status while the browser sends the files, and the button says so (it is restored if the
//               visitor comes back to the page with the Back button)
(function () {
  'use strict';

  function size(bytes) {
    if (bytes >= 1048576) return (bytes % 1048576 === 0 ? bytes / 1048576 : (bytes / 1048576).toFixed(1)) + ' MB';
    return Math.max(1, Math.round(bytes / 1024)) + ' KB';
  }

  function plural(n, noun) { return n + ' ' + noun + (n === 1 ? '' : 's'); }

  document.addEventListener('change', function (event) {
    var input = event.target;
    if (!(input instanceof HTMLInputElement) || input.type !== 'file') return;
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
      if (file.size === 0) { text += ': this file is empty. Choose a file with content.'; item.className = 'file-bad'; problems++; }
      else if (maxBytes && file.size > maxBytes) { text += ': larger than ' + size(maxBytes) + '. Choose a smaller file.'; item.className = 'file-bad'; problems++; }
      item.textContent = text;
      list.appendChild(item);
    });

    if (files.length === 0) status.textContent = '';
    else if (maxFiles && files.length > maxFiles) status.textContent = 'You chose ' + plural(files.length, 'file') + '. You can attach up to ' + plural(maxFiles, 'file') + '. Remove some.';
    else if (problems > 0) status.textContent = 'Fix the problems listed before you submit.';
    else status.textContent = plural(files.length, 'file') + ' chosen.';
  });

  document.addEventListener('submit', function (event) {
    var form = event.target;
    if (!(form instanceof HTMLFormElement)) return;
    var chosen = 0;
    form.querySelectorAll('input[type="file"]').forEach(function (input) {
      chosen += input.files.length;
      var status = document.getElementById(input.id + '-status');
      if (status && input.files.length > 0) status.textContent = 'Uploading ' + plural(input.files.length, 'file') + '. Keep this page open.';
    });
    if (chosen === 0) return;
    var button = form.querySelector('button[type="submit"]');
    if (button) { button.dataset.label = button.textContent; button.textContent = 'Uploading...'; button.disabled = true; button.setAttribute('aria-busy', 'true'); }
  });

  window.addEventListener('pageshow', function (event) {
    if (!event.persisted) return;
    document.querySelectorAll('button[aria-busy="true"]').forEach(function (button) {
      button.textContent = button.dataset.label || 'Submit';
      button.disabled = false;
      button.removeAttribute('aria-busy');
    });
  });
})();
