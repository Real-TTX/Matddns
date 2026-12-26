/* Matddns: the behaviour only this app has. Plain JavaScript, no build step.
   The shell, the theme, dialogs (data-confirm), forms, validation, tabs and the dependent fields (data-show-if) are the toolkit's: wwwroot/matui/matui.js.
   Every behaviour here is switched on by a data-* attribute, so several of the same control can live on one page. */
(function () {
  'use strict';

  var script = document.currentScript; // needed for data-sw; only available while the script is first executed
  var $ = function (sel, root) { return (root || document).querySelector(sel); };
  var $$ = function (sel, root) { return Array.prototype.slice.call((root || document).querySelectorAll(sel)); };

  function icon(name) {
    return '<svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#mat-i-' + name + '"></use></svg>';
  }

  // ------------------------------------------------------------------ times: without a configured time zone (data-times="browser") the page shows them in the browser's own
  // The server writes them in UTC. "4 min ago" is right everywhere; a date, a time of the day and the full time in the title are written anew.

  var browserTimes = document.documentElement.getAttribute('data-times') === 'browser';

  function two(n) { return (n < 10 ? '0' : '') + n; }

  function showTime(el) {
    var t = new Date(el.getAttribute('datetime'));
    if (isNaN(t)) { return; }
    var date = t.getFullYear() + '-' + two(t.getMonth() + 1) + '-' + two(t.getDate());
    var clock = two(t.getHours()) + ':' + two(t.getMinutes());
    var full = date + ' ' + clock + ':' + two(t.getSeconds());
    var offset = -t.getTimezoneOffset();
    var minutes = Math.abs(offset);
    var text = el.textContent;
    el.title = full + ' UTC' + (offset ? (offset < 0 ? '-' : '+') + two(Math.floor(minutes / 60)) + ':' + two(minutes % 60) : '');
    if (/^\d{4}-\d\d-\d\d \d\d:\d\d$/.test(text)) { el.textContent = date + ' ' + clock; }
    else if (/^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d$/.test(text)) { el.textContent = full; }
    else if (/^\d\d:\d\d$/.test(text)) { el.textContent = clock; }
  }

  function showTimes(root) { if (browserTimes) { $$('time[datetime]', root).forEach(showTime); } }
  showTimes();

  // ------------------------------------------------------------------ DynDNS provider presets: <select data-url-preset="#field"> with data-url on its options

  document.addEventListener('change', function (e) {
    var select = e.target.closest('select[data-url-preset]');
    if (!select) { return; }
    var target = $(select.getAttribute('data-url-preset'));
    var url = select.options[select.selectedIndex].getAttribute('data-url');
    if (target && url !== null) { target.value = url; target.dispatchEvent(new Event('input', { bubbles: true })); }
  });

  // ------------------------------------------------------------------ the sources of a rule in their order (data-failover)
  // The rows are the form: each has a hidden input, so moving a row changes what is posted. Nothing is saved before Save. The type of the chosen record
  // (data-type on its option) decides which address of a source counts and whether a row asks for the target of a CNAME.

  $$('[data-failover]').forEach(function (box) {
    var list = $('[data-failover-list]', box);
    var add = $('[data-failover-add]', box);
    var record = $(box.getAttribute('data-failover-record'));
    var status = $('[data-failover-status]', box);
    var added = 0;

    function rows() { return $$('[data-failover-row]', list); }
    function nameOf(row) { return row.getAttribute('data-name'); }

    function addressOf(row, type) {
      var v4 = row.getAttribute('data-ipv4'), v6 = row.getAttribute('data-ipv6');
      return (type === 'A' ? v4 : type === 'AAAA' ? v6 : v4 || v6) || 'No address';
    }

    function show() {
      var option = record.options[record.selectedIndex];
      var type = (option && option.getAttribute('data-type')) || 'A';
      var all = rows();
      all.forEach(function (row, i) {
        $('[data-failover-index]', row).textContent = i + 1;
        $('[data-failover-ip]', row).textContent = addressOf(row, type);
        $('[data-failover-target]', row).hidden = type !== 'CNAME';
        $('[name="CnameTargets"]', row).required = type === 'CNAME';
        $('[data-failover-move="-1"]', row).disabled = i === 0;
        $('[data-failover-move="1"]', row).disabled = i === all.length - 1;
      });
      list.hidden = all.length === 0;
      add.required = all.length === 0;
      // a source stands in the list once; when none is left there is nothing to add
      var used = all.map(function (row) { return $('[name="SourceEntryIdsInOrder"]', row).value; });
      var left = 0;
      $$('option[value]:not([value=""])', add).forEach(function (o) {
        o.hidden = o.disabled = used.indexOf(o.value) !== -1;
        if (!o.disabled) { left++; }
      });
      add.closest('.mat-field').hidden = left === 0 && all.length > 0;
    }

    function say(row, text) { status.textContent = nameOf(row) + ' ' + text; }

    add.addEventListener('change', function () {
      var option = add.options[add.selectedIndex];
      if (!option.value) { return; }
      var row = $('[data-failover-row]', $('[data-failover-template]', box).content).cloneNode(true);
      var name = option.getAttribute('data-name');
      ['data-name', 'data-ipv4', 'data-ipv6'].forEach(function (a) { row.setAttribute(a, option.getAttribute(a) || ''); });
      $('[name="SourceEntryIdsInOrder"]', row).value = option.value;
      $('[data-failover-name]', row).textContent = name;
      var target = $('[name="CnameTargets"]', row);
      target.id = 'target-new-' + (++added);
      $('[data-failover-target] > label', row).setAttribute('for', target.id);
      $('[data-failover-target] > label', row).textContent = 'Target for ' + name;
      $('[data-failover-move="-1"]', row).setAttribute('aria-label', 'Move ' + name + ' up');
      $('[data-failover-move="1"]', row).setAttribute('aria-label', 'Move ' + name + ' down');
      $('[data-failover-remove]', row).setAttribute('aria-label', 'Remove ' + name);
      list.appendChild(row);
      add.value = '';
      show();
      say(row, 'added.');
      if (target.required) { target.focus(); }
    });

    list.addEventListener('click', function (e) {
      var button = e.target.closest('button');
      var row = button && button.closest('[data-failover-row]');
      if (!row) { return; }
      if (button.hasAttribute('data-failover-remove')) {
        var next = row.nextElementSibling || row.previousElementSibling;
        say(row, 'removed.');
        row.remove();
        show();
        (next ? $('[data-failover-remove]', next) : add).focus(); // the focus stays in the list (A11Y-09)
        return;
      }
      var up = button.getAttribute('data-failover-move') === '-1';
      if (up) { list.insertBefore(row, row.previousElementSibling); } else { list.insertBefore(row.nextElementSibling, row); }
      show();
      say(row, 'is now number ' + (rows().indexOf(row) + 1) + '.');
      (button.disabled ? $('[data-failover-move="' + (up ? '1' : '-1') + '"]', row) : button).focus();
    });

    record.addEventListener('change', show);
    show();
  });

  // ------------------------------------------------------------------ a page that comes back after a form was sent
  // The first refused field gets the focus (FORM-24), like the script of the toolkit does for its own errors; the result of a test (data-attention) stands
  // above the buttons of a long form and is brought into view.

  var refused = $('form [aria-invalid="true"]');
  if (refused) { refused.focus(); }
  $$('[data-attention]').forEach(function (el) { el.scrollIntoView({ block: 'center' }); });

  // ------------------------------------------------------------------ tabs that belong to the address: data-tabs-query="tab" on the tab group
  // The current tab is in view (the strip scrolls on a phone) and in the address, so a reload or a shared link opens it again.

  $$('[data-tabs-query]').forEach(function (group) {
    var strip = $('[role="tablist"]', group);
    function follow() {
      var tab = $('[role="tab"][aria-selected="true"]', strip);
      tab.scrollIntoView({ block: 'nearest', inline: 'center' });
      return tab;
    }
    new MutationObserver(function () {
      history.replaceState(history.state, '', '?' + group.getAttribute('data-tabs-query') + '=' + follow().id.replace('tab-', ''));
    }).observe(strip, { subtree: true, attributeFilter: ['aria-selected'] });
    follow();
  });

  // ------------------------------------------------------------------ loading state: a submitted button shows a spinner and ignores a second press

  var connection = { offline: false, timer: null };

  function resetLoading() {
    $$('.is-loading').forEach(function (b) { b.classList.remove('is-loading'); b.removeAttribute('aria-busy'); });
    $$('form').forEach(function (f) { f.__busy = false; });
  }
  // Coming back through the back/forward cache restores the page as it was: undo any "loading" state.
  window.addEventListener('pageshow', function (e) { if (e.persisted) { resetLoading(); checkConnection(); } });

  // Runs after the toolkit's own handlers (confirm, validation), so a form they stopped is not marked as loading.
  document.addEventListener('submit', function (e) {
    if (e.defaultPrevented) { return; }
    var form = e.target;
    if (form.__busy) { e.preventDefault(); return; } // a second press while the first request is still running
    if (connection.offline) {
      // Nothing can be saved without a connection; keep the page (and what was typed) instead of showing a browser error.
      e.preventDefault();
      showOffline();
      return;
    }
    form.__busy = true;
    var submitter = e.submitter;
    if (submitter) { submitter.classList.add('is-loading'); submitter.setAttribute('aria-busy', 'true'); }
  });

  // ------------------------------------------------------------------ connection: the offline notice, reconnecting and stale data

  var main = $('#main');
  var page = $('.mat-page');
  var reconnectMode = (main && main.getAttribute('data-reconnect')) || 'keep'; // "reload": show fresh data once the server is back
  var offlineCopy = $('meta[name="offline-copy"]'); // the service worker served the last saved dashboard

  function offlineText() {
    var lead = navigator.onLine ? 'Matddns can’t be reached.' : 'You’re offline.';
    if (offlineCopy) {
      var saved = new Date(offlineCopy.getAttribute('content'));
      var when = isNaN(saved) ? '' : ' (saved ' + saved.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) + ')';
      return lead + ' Showing the last known state' + when + '.';
    }
    return lead + ' Changes can’t be saved until the connection is back.';
  }

  function hideOffline() { $$('[data-offline-alert]').forEach(function (el) { el.remove(); }); }

  function showOffline() {
    if (!page) { // a page without the shell (sign-in): a toast
      if (window.MatUi) { window.MatUi.toast(offlineText(), { tone: 'warning', timeout: 8000 }); }
      return;
    }
    var alert = $('[data-offline-alert]');
    if (!alert) {
      alert = document.createElement('div');
      alert.className = 'mat-alert mat-alert--warning';
      alert.setAttribute('role', 'alert');
      alert.setAttribute('data-offline-alert', '');
      alert.innerHTML = icon('alert') + '<div class="mat-alert__body"><span class="mat-alert__title"></span>' +
        '<div class="mat-alert__actions"><button type="button" class="mat-btn mat-btn--secondary mat-btn--sm" data-retry>' + icon('refresh') + '<span>Retry</span></button></div></div>';
      page.insertBefore(alert, page.firstChild);
    }
    $('.mat-alert__title', alert).textContent = offlineText();
  }

  document.addEventListener('click', function (e) {
    var retry = e.target.closest('[data-retry]');
    if (!retry) { return; }
    retry.classList.add('is-loading');
    checkConnection().then(function () { retry.classList.remove('is-loading'); });
  });

  // Asks the server itself (not just the browser's online flag): a reachable network is no proof the server is up.
  function ping() {
    var controller = window.AbortController ? new AbortController() : null;
    var timeout = setTimeout(function () { if (controller) { controller.abort(); } }, 5000);
    return fetch('/healthz', { cache: 'no-store', credentials: 'same-origin', signal: controller ? controller.signal : undefined })
      .then(function (r) { return r.ok; })
      .catch(function () { return false; })
      .then(function (ok) { clearTimeout(timeout); return ok; });
  }

  function setOffline(offline) {
    if (connection.offline === offline) { if (offline && !$('[data-offline-alert]')) { showOffline(); } return; } // no change: don't rebuild the notice on every check
    connection.offline = offline;
    clearInterval(connection.timer);
    connection.timer = setInterval(checkConnection, offline ? 5000 : 30000); // check faster while the server is away
    if (offline) { showOffline(); return; }
    hideOffline();
    if (window.MatUi) { window.MatUi.toast('Back online.', { tone: 'success', timeout: 3000 }); }
    // Recovered. Read-only pages are reloaded so no stale data stays on screen; forms keep what the user typed.
    if (reconnectMode === 'reload' || offlineCopy) { location.reload(); }
  }

  function checkConnection() { return ping().then(function (ok) { setOffline(!ok); }); }

  window.addEventListener('offline', function () { setOffline(true); });
  window.addEventListener('online', checkConnection);
  document.addEventListener('visibilitychange', function () { if (!document.hidden) { checkConnection(); } });
  connection.timer = setInterval(function () { if (!document.hidden) { checkConnection(); } }, 30000);
  if (offlineCopy || !navigator.onLine) { setOffline(true); }

  // ------------------------------------------------------------------ the live feed: /live (server-sent events), while Settings -> Log: Live log is on
  // data-live="state" (the dashboard) reads the page again when something changed, without a reload; data-live="log" (the Log page) puts every new entry
  // on top of the table. A page whose feed is not connected falls back to data-autorefresh.

  var liveMode = main && main.getAttribute('data-live');
  var live = { connected: false, source: null, paused: false, waiting: 0, dirty: false, timer: null };

  function showLiveState() {
    $$('[data-live-state]').forEach(function (el) {
      el.hidden = !live.connected && !live.paused;
      el.className = live.paused ? 'mat-pill' : 'mat-pill mat-pill--ok md-live';
      el.textContent = live.paused ? 'Paused' : 'Live';
    });
    $$('[data-live-toggle]').forEach(function (b) {
      b.hidden = !live.connected && !live.paused;
      var label = live.paused ? 'Resume' : 'Pause';
      b.setAttribute('aria-label', label);
      b.setAttribute('data-tip', label);
      b.innerHTML = icon(live.paused ? 'play' : 'pause');
    });
  }

  function startLive() {
    if (!liveMode || !window.EventSource || live.source) { return; }
    var es = new EventSource('/live' + (liveMode === 'log' ? '?log=1' : ''));
    live.source = es;
    es.onopen = function () { live.connected = true; showLiveState(); };
    es.onerror = function () {
      live.connected = false;
      showLiveState();
      // closed for good (204: the live log is off, or the session ended): the browser does not try again, the page reloads by the clock instead
      if (es.readyState === 2) { live.source = null; }
    };
    es.addEventListener('state', function () { if (liveMode === 'state') { scheduleSoftRefresh(); } });
    es.addEventListener('log', function (e) { if (liveMode === 'log') { onLogEntry(JSON.parse(e.data)); } });
  }

  function scheduleSoftRefresh() {
    clearTimeout(live.timer);
    live.timer = setTimeout(softRefresh, 700); // several changes of one pass come as one refresh
  }

  // Reads the page again and puts its content (and the counts of the menu) in place: no flash, the scroll position stays.
  function softRefresh() {
    if (document.hidden || connection.offline || $('dialog[open]') || $('.mat-menu:not([hidden])')) { live.dirty = true; return; }
    live.dirty = false;
    fetch(location.href, { credentials: 'same-origin', cache: 'no-store' })
      .then(function (r) { return r.ok && !r.redirected ? r.text() : null; })
      .then(function (html) {
        if (!html) { return; }
        var doc = new DOMParser().parseFromString(html, 'text/html');
        var fresh = doc.getElementById('main');
        var freshNav = doc.querySelector('.mat-nav__list');
        var nav = $('.mat-nav__list');
        if (!fresh || !main) { return; }
        main.innerHTML = fresh.innerHTML;
        showTimes(main);
        if (freshNav && nav) { nav.innerHTML = freshNav.innerHTML; }
        showLiveState();
        if (window.MatUi && window.MatUi.refresh) { window.MatUi.refresh(main); }
      })
      .catch(function () { /* the next change or the connection check tries again */ });
  }

  document.addEventListener('visibilitychange', function () { if (!document.hidden && live.dirty) { softRefresh(); } });

  var LEVEL_PILLS = { Error: 'mat-pill mat-pill--error', Warn: 'mat-pill mat-pill--warn', Update: 'mat-pill mat-pill--accent', Info: 'mat-pill mat-pill--info' };

  function cell(label, content, cls) {
    var td = document.createElement('td');
    td.setAttribute('data-label', label);
    if (cls) { td.className = cls; }
    td.append(content);
    return td;
  }

  function element(tag, cls, text) {
    var el = document.createElement(tag);
    if (cls) { el.className = cls; }
    el.textContent = text;
    return el;
  }

  // A new entry of the log: on top of the table while it shows the newest entries unfiltered; otherwise counted, and shown with the next reload.
  function onLogEntry(entry) {
    var table = $('[data-live-table]');
    if (live.paused || !table) {
      live.waiting++;
      $$('[data-live-waiting]').forEach(function (el) { el.hidden = false; el.textContent = live.waiting === 1 ? '1 new entry' : live.waiting + ' new entries'; });
      return;
    }
    var row = document.createElement('tr');
    row.className = 'md-row-new';
    var time = element('time', '', entry.shown);
    time.setAttribute('datetime', entry.time);
    if (browserTimes) { showTime(time); }
    var sender = entry.sender;
    if (entry.href) { sender = element('a', '', entry.sender); sender.setAttribute('href', entry.href); }
    row.appendChild(cell('Time', time, 'mat-mono mat-nowrap'));
    row.appendChild(cell('Level', element('span', LEVEL_PILLS[entry.level] || 'mat-pill mat-pill--plain', entry.level)));
    var from = cell('Sender', sender, 'md-log-sender');
    from.title = entry.sender;
    row.appendChild(from);
    row.appendChild(cell('Message', element('span', 'md-log-message', entry.text), 'mat-table__primary'));
    var body = table.tBodies[0];
    body.insertBefore(row, body.firstChild);
    var max = parseInt(table.getAttribute('data-live-table'), 10) || 50;
    while (body.rows.length > max) { body.deleteRow(body.rows.length - 1); }
  }

  document.addEventListener('click', function (e) {
    var toggle = e.target.closest('[data-live-toggle]');
    if (!toggle) { return; }
    live.paused = !live.paused;
    showLiveState();
    if (!live.paused && live.waiting > 0) { location.reload(); }
  });

  // An empty log page has no table yet: the first entry reloads it.
  if (liveMode === 'log' && !$('[data-live-table]') && !$('[data-live-filtered]')) {
    onLogEntry = function () { location.reload(); };
  }

  startLive();
  showLiveState();

  // ------------------------------------------------------------------ pages that keep themselves current

  var auto = $('[data-autorefresh]');
  var every = auto ? parseInt(auto.getAttribute('data-autorefresh'), 10) : 0;
  if (every > 0) {
    var lastLoad = Date.now();
    var refresh = function () {
      if (document.hidden || connection.offline || $('dialog[open]') || live.connected) { return; }
      location.reload();
    };
    setInterval(function () { if (Date.now() - lastLoad >= every) { refresh(); } }, 5000);
    // returning to a tab or an app that was in the background: don't show what was current minutes ago
    document.addEventListener('visibilitychange', function () { if (!document.hidden && Date.now() - lastLoad >= every) { refresh(); } });
  }

  // ------------------------------------------------------------------ install as an app / service worker

  var installPrompt = null;
  window.addEventListener('beforeinstallprompt', function (e) {
    e.preventDefault();
    installPrompt = e;
    $$('[data-install]').forEach(function (el) { el.hidden = false; });
  });
  window.addEventListener('appinstalled', function () {
    installPrompt = null;
    $$('[data-install]').forEach(function (el) { el.hidden = true; });
  });
  document.addEventListener('click', function (e) {
    if (!e.target.closest('[data-install]') || !installPrompt) { return; }
    installPrompt.prompt();
    installPrompt.userChoice.then(function () { installPrompt = null; $$('[data-install]').forEach(function (el) { el.hidden = true; }); });
  });

  var swUrl = script && script.getAttribute('data-sw');
  if (swUrl && 'serviceWorker' in navigator && window.isSecureContext) { // service workers need HTTPS (or localhost)
    window.addEventListener('load', function () { navigator.serviceWorker.register(swUrl).catch(function () { /* the app works without it */ }); });
  }
})();
