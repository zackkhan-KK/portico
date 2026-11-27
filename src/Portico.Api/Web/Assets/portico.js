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
