(function () {
  'use strict';

  if (window.lampac_introskip_plugin) return;
  window.lampac_introskip_plugin = true;

  var API_BASE = '{localhost}';
  var TOKEN = '{token}';
  var STORAGE_KEY = 'lampac_introskip_pref_v1';

  var state = {
    mode: 'both',
    transitionStyle: 'card',
    skipOpening: true,
    skipEnding: true,
    isCustom: false,
    serverDefault: {
      mode: 'both',
      transitionStyle: 'card',
      skipOpening: true,
      skipEnding: true
    }
  };

  try {
    var cached = Lampa.Storage.get(STORAGE_KEY, null);
    if (cached && typeof cached === 'object') {
      if (cached.mode) state.mode = cached.mode;
      if (cached.transitionStyle) state.transitionStyle = cached.transitionStyle;
      if (typeof cached.skipOpening === 'boolean') state.skipOpening = cached.skipOpening;
      if (typeof cached.skipEnding === 'boolean') state.skipEnding = cached.skipEnding;
      if (typeof cached.isCustom === 'boolean') state.isCustom = cached.isCustom;
    }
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

  function styleShortName(style) {
    if (style === 'blur') return 'Блюр';
    if (style === 'card') return 'Заглушка';
    return 'Стык';
  }

  function modeShortName(mode) {
    if (mode === 'off') return 'Выкл';
    if (mode === 'markers') return 'Кнопка';
    if (mode === 'cut') return 'Вырезка';
    return 'Авто';
  }

  function formatButtonLabel() {
    if (state.mode === 'off') return 'Скип: Выкл';
    if (state.mode === 'markers') return 'Скип: Кнопка';
    return 'Скип: ' + modeShortName(state.mode) + ' · ' + styleShortName(state.transitionStyle);
  }

  function refreshAllButtons() {
    var label = formatButtonLabel();
    $('.introskip-mode-btn span').text(label);
  }

  function saveLocalState() {
    try {
      Lampa.Storage.set(STORAGE_KEY, {
        mode: state.mode,
        transitionStyle: state.transitionStyle,
        skipOpening: state.skipOpening,
        skipEnding: state.skipEnding,
        isCustom: state.isCustom
      });
    } catch (e) {}
  }

  function applyServerPayload(json) {
    if (!json || typeof json !== 'object') return;
    if (json.mode) state.mode = json.mode;
    if (json.transitionStyle) state.transitionStyle = json.transitionStyle;
    if (typeof json.skipOpening === 'boolean') state.skipOpening = json.skipOpening;
    if (typeof json.skipEnding === 'boolean') state.skipEnding = json.skipEnding;
    if (typeof json.isCustom === 'boolean') state.isCustom = json.isCustom;
    if (json.serverDefault && typeof json.serverDefault === 'object') {
      state.serverDefault = json.serverDefault;
    }
    saveLocalState();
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

  function pushPref(payload, toastText) {
    var body = Object.assign({ uid: getUid() }, payload);
    var net = new Lampa.Reguest();
    net.native(
      account(API_BASE + '/introskip/api/client-pref'),
      function (resp) {
        try {
          var json = typeof resp === 'string' ? JSON.parse(resp) : resp;
          applyServerPayload(json);
          if (toastText) notify(toastText);
        } catch (e) {}
      },
      function () {
        notify('IntroSkip: не удалось сохранить на сервере');
      },
      JSON.stringify(body),
      {
        dataType: 'json',
        type: 'POST',
        timeout: 10000,
        headers: { 'Content-Type': 'application/json' }
      }
    );
  }

  function openModeMenu() {
    var lastController = Lampa.Controller.enabled().name || 'content';

    var items = [
      {
        title: 'Авто: вырезка + кнопка в плеере',
        subtitle: 'Режим both · работает в Lampa и VLC',
        selected: state.mode === 'both' && state.isCustom,
        action: 'mode',
        value: 'both'
      },
      {
        title: 'Только вырезка потока (VLC / ТВ)',
        subtitle: 'Режим cut · без кнопки в Lampa',
        selected: state.mode === 'cut',
        action: 'mode',
        value: 'cut'
      },
      {
        title: 'Только кнопка в плеере Lampa',
        subtitle: 'Режим markers · поток не изменяется',
        selected: state.mode === 'markers',
        action: 'mode',
        value: 'markers'
      },
      {
        title: 'Выключить пропуск',
        subtitle: 'Режим off · смотреть полностью с OP/ED',
        selected: state.mode === 'off',
        action: 'mode',
        value: 'off'
      },
      {
        title: 'Оверлей: блюр-перемотка + иконка ⏭',
        subtitle: '2с ускоренного размытого видео без звука',
        selected: state.transitionStyle === 'blur',
        action: 'style',
        value: 'blur'
      },
      {
        title: 'Оверлей: тёмная заглушка + иконка ⏭',
        subtitle: '2с карточка пропуска (почти 0 CPU)',
        selected: state.transitionStyle === 'card',
        action: 'style',
        value: 'card'
      },
      {
        title: 'Оверлей: грубый стык (без вставки)',
        subtitle: 'Мгновенная склейка по сегментам',
        selected: state.transitionStyle === 'hard',
        action: 'style',
        value: 'hard'
      },
      {
        title: 'Пропускать: опенинги + эндинги',
        subtitle: 'OP + ED',
        selected: state.skipOpening && state.skipEnding,
        action: 'parts',
        skipOpening: true,
        skipEnding: true
      },
      {
        title: 'Пропускать: только опенинги',
        subtitle: 'Только OP',
        selected: state.skipOpening && !state.skipEnding,
        action: 'parts',
        skipOpening: true,
        skipEnding: false
      },
      {
        title: 'Пропускать: только эндинги',
        subtitle: 'Только ED',
        selected: !state.skipOpening && state.skipEnding,
        action: 'parts',
        skipOpening: false,
        skipEnding: true
      },
      {
        title: 'Сбросить на настройки сервера',
        subtitle: 'По умолчанию: ' + modeShortName(state.serverDefault.mode) + ' · ' + styleShortName(state.serverDefault.transitionStyle),
        selected: !state.isCustom,
        action: 'reset'
      }
    ];

    Lampa.Select.show({
      title: 'IntroSkip — ' + formatButtonLabel(),
      items: items,
      onSelect: function (item) {
        Lampa.Select.close();
        if (!item) {
          Lampa.Controller.toggle(lastController);
          return;
        }

        if (item.action === 'reset') {
          state.isCustom = false;
          pushPref({ reset: true }, 'IntroSkip: настройки сервера');
        } else if (item.action === 'mode') {
          state.mode = item.value;
          state.isCustom = true;
          saveLocalState();
          refreshAllButtons();
          pushPref(
            {
              mode: state.mode,
              transitionStyle: state.transitionStyle,
              skipOpening: state.skipOpening,
              skipEnding: state.skipEnding
            },
            'IntroSkip: ' + formatButtonLabel()
          );
        } else if (item.action === 'style') {
          state.transitionStyle = item.value;
          state.isCustom = true;
          saveLocalState();
          refreshAllButtons();
          pushPref(
            {
              mode: state.mode,
              transitionStyle: state.transitionStyle,
              skipOpening: state.skipOpening,
              skipEnding: state.skipEnding
            },
            'IntroSkip: оверлей — ' + styleShortName(state.transitionStyle)
          );
        } else if (item.action === 'parts') {
          state.skipOpening = !!item.skipOpening;
          state.skipEnding = !!item.skipEnding;
          state.isCustom = true;
          saveLocalState();
          pushPref(
            {
              mode: state.mode,
              transitionStyle: state.transitionStyle,
              skipOpening: state.skipOpening,
              skipEnding: state.skipEnding
            },
            'IntroSkip: ' + item.subtitle
          );
        }

        Lampa.Controller.toggle(lastController);
      },
      onBack: function () {
        Lampa.Controller.toggle(lastController);
      }
    });
  }

  function injectFilterButton(container) {
    var $root = container ? $(container) : $('.activity--active');
    if (!$root.length) return;

    var $filters = $root.find('.torrent-filter');
    if (!$filters.length) return;

    $filters.each(function () {
      var $bar = $(this);
      if ($bar.find('.introskip-mode-btn').length) {
        $bar.find('.introskip-mode-btn span').text(formatButtonLabel());
        return;
      }

      var $btn = $('<div class="simple-button simple-button--filter selector introskip-mode-btn"><span></span></div>');
      $btn.find('span').text(formatButtonLabel());
      $btn.on('hover:enter', function () {
        openModeMenu();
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

  function registerSettings() {
    if (!Lampa.SettingsApi || !Lampa.SettingsApi.addParam) return;
    Lampa.SettingsApi.addParam({
      component: 'player',
      param: {
        name: 'introskip_open_menu',
        type: 'button'
      },
      field: {
        name: 'IntroSkip — пропуск опенингов',
        description: 'Переключить режим пропуска (вырезка / кнопка / выкл) и стиль оверлея'
      },
      onChange: function () {
        openModeMenu();
      }
    });
  }

  function start() {
    fetchPref();
    registerSettings();

    if (Lampa.Listener && Lampa.Listener.follow) {
      Lampa.Listener.follow('activity', function (e) {
        if (e.type === 'start' || e.type === 'active' || e.type === 'build') {
          scheduleInject();
        }
      });
    }

    if (Lampa.Player && Lampa.Player.listener && Lampa.Player.listener.follow) {
      Lampa.Player.listener.follow('create', function (e) {
        if (!e || !e.data) return;
        if (state.mode === 'off' || state.mode === 'cut') {
          if (e.data.segments && Array.isArray(e.data.segments.skip)) {
            e.data.segments.skip = [];
          }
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
