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

  var ICON_SKIP = '<svg style="width:1.05em;height:1.05em;vertical-align:middle;margin-left:0.4em;flex-shrink:0" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M4 6v12l8.5-6L4 6zm9 0v12l8.5-6L13 6zM20 6h2v12h-2V6z"/></svg>';
  var ICON_PLAY = '<svg style="width:1.05em;height:1.05em;vertical-align:middle;margin-left:0.4em;flex-shrink:0" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M8 5v14l11-7L8 5z"/></svg>';

  function formatButtonHtml() {
    return 'Интро' + (state.enabled ? ICON_SKIP : ICON_PLAY);
  }

  function refreshAllButtons() {
    var html = formatButtonHtml();
    $('.introskip-mode-btn span').html(html);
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

  function toggleSkip() {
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
      if ($bar.find('.introskip-mode-btn').length) {
        $bar.find('.introskip-mode-btn span').html(formatButtonHtml());
        return;
      }

      var $btn = $('<div class="simple-button simple-button--filter selector introskip-mode-btn"><span style="display:inline-flex;align-items:center"></span></div>');
      $btn.find('span').html(formatButtonHtml());
      $btn.on('hover:enter', function () {
        toggleSkip();
      });

      var $search = $bar.find('.filter--search');
      if ($search.length) $btn.insertBefore($search);
      else $bar.append($btn);

      try {
        var enabled = Lampa.Controller.enabled();
        if (enabled && enabled.name === 'content' && typeof Lampa.Controller.collectionAppend === 'function') {
          Lampa.Controller.collectionAppend($btn);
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
