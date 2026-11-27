// The only script on the page. Everything works without it; it only improves the error flow.
//  - After a failed post, move focus to the error summary so a screen reader announces it first.
//  - A link in the summary moves focus to its field (a bare #fragment scrolls but does not focus).
(function () {
  'use strict';

  // The summary (failed post) or the notice (form changed under the visitor), whichever is on the page.
  var first = document.getElementById('error-summary') || document.getElementById('form-notice');
  if (first) first.focus();

  // A form marked data-once is sent once. After the first submit its button says it is busy (aria-disabled, NOT disabled: a disabled button
  // drops keyboard focus and a screen reader loses its place) and a second submit is blocked, so a double click cannot send the form twice.
  // The page the server answers with is a new page, so nothing needs undoing, except when the browser shows this one again (Back).
  document.addEventListener('submit', function (event) {
    var form = event.target;
    if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-once')) return;
    if (form.getAttribute('data-posting') === 'true') { event.preventDefault(); return; }
    form.setAttribute('data-posting', 'true');
    var button = form.querySelector('button[type="submit"]');
    if (!button) return;
    button.setAttribute('aria-disabled', 'true');
    if (button.dataset.busy) { button.dataset.label = button.textContent; button.textContent = button.dataset.busy; }
  });
  document.addEventListener('click', function (event) {
    var button = event.target instanceof Element ? event.target.closest('button[aria-disabled="true"]') : null;
    if (button) event.preventDefault();      // a click on a busy button does nothing (the button keeps focus)
  }, true);
  window.addEventListener('pageshow', function (event) {
    if (!event.persisted) return;
    document.querySelectorAll('form[data-posting="true"]').forEach(function (form) {
      form.removeAttribute('data-posting');
      var button = form.querySelector('button[type="submit"]');
      if (!button) return;
      button.removeAttribute('aria-disabled');
      if (button.dataset.label) button.textContent = button.dataset.label;
    });
  });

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
