(function () {
  'use strict';

  if (window.lampac_introskip_plugin) return;
  window.lampac_introskip_plugin = true;

  var API_BASE = '{localhost}';
  var TOKEN = '{token}';
  var STORAGE_KEY = 'lampac_introskip_enabled_v1';

  var state = {
    enabled: true,
    serverEnabled: true
  };

  try {
    var cached = Lampa.Storage.get(STORAGE_KEY, null);
    if (typeof cached === 'boolean') state.enabled = cached;
  } catch (e) {}

  function getUid() {
    var uid = Lampa.Storage.get('lampac_unic_id', '');
    if (!uid) {
      uid = Lampa.Utils.uid(8).toLowerCase();
      Lampa.Storage.set('lampac_unic_id', uid);
    }
    return uid;
  }

  function account(url) {
    url = url + '';
    if (url.indexOf('account_email=') === -1) {
      var email = Lampa.Storage.get('account_email');
      if (email) url = Lampa.Utils.addUrlComponent(url, 'account_email=' + encodeURIComponent(email));
    }
    if (url.indexOf('uid=') === -1) {
      var uid = getUid();
      if (uid) url = Lampa.Utils.addUrlComponent(url, 'uid=' + encodeURIComponent(uid));
    }
    if (url.indexOf('token=') === -1 && TOKEN && TOKEN !== '{token}') {
      url = Lampa.Utils.addUrlComponent(url, 'token=' + encodeURIComponent(TOKEN));
    }
    return url;
  }

  function notify(msg) {
    if (window.Lampa && Lampa.Noty && Lampa.Noty.show) Lampa.Noty.show(msg);
  }

  var ICON_SKIP = '<svg style="margin-left:0.55em;flex-shrink:0;pointer-events:none" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polygon points="3 5 11.5 12 3 19 3 5"/><polygon points="12 5 20.5 12 12 19 12 5"/><line x1="21.5" y1="5" x2="21.5" y2="19"/></svg>';
  var ICON_PLAY = '<svg style="margin-left:0.55em;flex-shrink:0;pointer-events:none" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polygon points="6 4 20 12 6 20 6 4"/></svg>';

  function renderButtonContent($btn) {
    var nextState = state.enabled ? '1' : '0';
    if ($btn.attr('data-intro-state') === nextState) return;
    $btn.attr('data-intro-state', nextState);
    $btn.html('<span style="pointer-events:none">Интро</span>' + (state.enabled ? ICON_SKIP : ICON_PLAY));
  }

  function refreshAllButtons() {
    $('.introskip-mode-btn').each(function () {
      renderButtonContent($(this));
    });
  }

  function applyServerPayload(json) {
    if (!json || typeof json !== 'object') return;
    if (typeof json.enabled === 'boolean') state.enabled = json.enabled;
    if (typeof json.serverEnabled === 'boolean') state.serverEnabled = json.serverEnabled;
    try { Lampa.Storage.set(STORAGE_KEY, state.enabled); } catch (e) {}
    refreshAllButtons();
  }

  function fetchPref() {
    var net = new Lampa.Reguest();
    net.silent(
      account(API_BASE + '/introskip/api/client-pref'),
      function (resp) {
        try {
          var json = typeof resp === 'string' ? JSON.parse(resp) : resp;
          applyServerPayload(json);
        } catch (e) {}
      },
      function () {}
    );
  }

  var lastToggleAt = 0;
  function toggleSkip() {
    var now = Date.now();
    if (now - lastToggleAt < 180) return;
    lastToggleAt = now;

    var next = !state.enabled;
    state.enabled = next;
    try { Lampa.Storage.set(STORAGE_KEY, next); } catch (e) {}
    refreshAllButtons();

    var net = new Lampa.Reguest();
    net.native(
      account(API_BASE + '/introskip/api/client-pref'),
      function (resp) {
        try {
          var json = typeof resp === 'string' ? JSON.parse(resp) : resp;
          applyServerPayload(json);
          notify(state.enabled ? 'Автопропуск: включён' : 'Автопропуск: выключен (кнопка в плеере активна)');
        } catch (e) {}
      },
      function () {
        notify('IntroSkip: не удалось сохранить на сервере');
      },
      JSON.stringify({ uid: getUid(), enabled: next }),
      {
        dataType: 'json',
        type: 'POST',
        timeout: 10000,
        headers: { 'Content-Type': 'application/json' }
      }
    );
  }

  function injectFilterButton(container) {
    if (!state.serverEnabled) return;
    var $root = container ? $(container) : $('.activity--active');
    if (!$root.length) return;

    var $filters = $root.find('.torrent-filter');
    if (!$filters.length) return;

    $filters.each(function () {
      var $bar = $(this);
      var $existing = $bar.find('.introskip-mode-btn');
      if ($existing.length) {
        renderButtonContent($existing);
        return;
      }

      var $btn = $('<div class="simple-button simple-button--filter selector introskip-mode-btn" style="cursor:pointer;user-select:none"></div>');
      renderButtonContent($btn);
      $btn.on('hover:enter', function () {
        toggleSkip();
      });
      $btn.on('click', function () {
        toggleSkip();
      });

      var $search = $bar.find('.filter--search');
      if ($search.length) $btn.insertBefore($search);
      else $bar.append($btn);

      try {
        var enabled = Lampa.Controller.enabled();
        if (enabled && enabled.name === 'content') {
          if (typeof Lampa.Controller.collectionAppend === 'function') {
            Lampa.Controller.collectionAppend($btn);
          } else if (typeof Lampa.Controller.enable === 'function') {
            Lampa.Controller.enable('content');
          }
        }
      } catch (e) {}
    });
  }

  var injectTimer = null;
  function scheduleInject() {
    if (injectTimer) clearTimeout(injectTimer);
    injectTimer = setTimeout(function () {
      injectTimer = null;
      injectFilterButton();
    }, 80);
  }

  function start() {
    fetchPref();

    if (Lampa.Listener && Lampa.Listener.follow) {
      Lampa.Listener.follow('activity', function (e) {
        if (e.type === 'start' || e.type === 'active' || e.type === 'build') {
          scheduleInject();
        }
      });
    }

    if (typeof MutationObserver !== 'undefined' && document.body) {
      var observer = new MutationObserver(function (mutations) {
        for (var i = 0; i < mutations.length; i++) {
          if (mutations[i].addedNodes && mutations[i].addedNodes.length > 0) {
            scheduleInject();
            return;
          }
        }
      });
      observer.observe(document.body, { childList: true, subtree: true });
    }

    scheduleInject();
  }

  if (window.appready) start();
  else if (Lampa.Listener && Lampa.Listener.follow) {
    Lampa.Listener.follow('app', function (e) {
      if (e.type === 'ready') start();
    });
  } else {
    start();
  }
})();
