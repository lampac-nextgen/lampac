(function() {
  'use strict';

  var Defined = {
    use_api: 'lampac',
    localhost: '{localhost}/sisi',
    framework: ''
  };

  var backendOrigin = '{localhost}';
  var preferenceUrl = backendOrigin + '/sisi/preferences';
  var lastSiteKey = 'sisi_last_site:' + backendOrigin;

  function backendUrl(url) {
    return typeof url === 'string' && url.indexOf(backendOrigin + '/') === 0;
  }

  var luid = Lampa.Storage.get('lampac_unic_id', '');
  if (!luid) {
    luid = Lampa.Utils.uid(8).toLowerCase();
    Lampa.Storage.set('lampac_unic_id', luid);
  }

  Lampa.Lang.add({
    lampac_sisiname: {
      ru: 'Клубничка',
      en: 'Strawberry',
      uk: 'Полуничка',
      zh: '草莓'
    }
  });

  function escapeHtml(text) {
    return $('<div></div>').text(text == null ? '' : text).html();
  }

  function escapeAttr(text) {
    return escapeHtml(text).replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }

  var network = new Lampa.Reguest();
  var preview_timer, preview_video;
  var SISI_SOURCE = 'sisi_' + Defined.use_api;
  var REQUEST_TIMEOUT = 20000;

  network.timeout(REQUEST_TIMEOUT);

  function sourceTitle(title) {
    return Lampa.Utils.capitalizeFirstLetter(title.split('.')[0]);
  }

  function isVIP(element) {
    return /vip.mp4/.test(element.video);
  }

  {rch_websoket}

  function modal(text) {
    var id = Lampa.Storage.get('sisi_unic_id', '').toLowerCase();
    var controller = Lampa.Controller.enabled().name;
    var content = sisiModalHtml(text, id);
    Lampa.Modal.open({
      title: 'Доступ ограничен',
      html: $(content),
      size: 'medium',
      onBack: function onBack() {
        Lampa.Modal.close();
        Lampa.Controller.toggle(controller);
      }
    });
  }

  var siteSettings = {};
  var siteSettingsReady = false,
    siteSettingsLoading = false,
    siteSettingsWaiters = [],
    settingsRevision = '';

  // Provider ids come from this server's menu, including its enabled variants and add-ons.
  function siteFromUrl(url) {
    if (typeof url !== 'string') return '';
    var path = backendUrl(url) ? url.slice(backendOrigin.length) : url.replace(/^https?:\/\/[^/]+/i, '');
    var id = path.replace(/^\//, '').split(/[/?#]/)[0];
    if (!id || id === 'sisi' || id === 'nexthub') return '';
    return /^[a-z0-9_-]+$/i.test(id) ? id.toLowerCase() : '';
  }

  function itemSite(item) {
    if (item._sisi_site) return item._sisi_site;
    if (item.bookmark && item.bookmark.site) return siteFromUrl('/' + item.bookmark.site);
    return item.json ? siteFromUrl(item.video) : '';
  }

  function tagSiteItems(list, site) {
    (list || []).forEach(function(item) { item._sisi_site = site || itemSite(item); });
  }
  var settingsRefreshAt = 0;
  var serverSettings = { writable: false, routes: [] };

  function routeTitle(config) {
    var id = config && config.route;
    var route = serverSettings.routes.filter(function(row) { return row.id === id; })[0];
    return route ? route.title : 'Не выбран';
  }

  function sisiColumns() {
    var columns = parseInt(Lampa.Storage.get('sisi_columns', '3'), 10);
    return columns >= 3 && columns <= 6 ? columns : 3;
  }

  function qualityMode() {
    var choice = Lampa.Storage.get('sisi_video_quality', '');
    if (/^(2160|1440|1080|720|480|360)p$/.test(choice)) return 'manual';
    if (choice === 'auto' || choice === 'max') return choice;
    var old = Lampa.Storage.get('sisi_quality_mode', 'max');
    return old === 'auto' || old === 'manual' ? old : 'max';
  }

  function acceptSettings(data) {
    if (typeof data === 'string') data = JSON.parse(data);
    var compatible = data && data.settings_api === 2;
    var capabilities = compatible && Array.isArray(data.capabilities) ? data.capabilities : [];
    serverSettings.version = compatible ? data.settings_api : 0;
    serverSettings.relayEnabled = data.relay_enabled !== false;
    serverSettings.videoModes = capabilities.indexOf('video_modes') !== -1;
    serverSettings.catalogHealth = capabilities.indexOf('catalog_health') !== -1;
    serverSettings.proxyProfiles = capabilities.indexOf('proxy_profiles') !== -1;
    serverSettings.writable = !!(compatible && data.scope === 'server' && data.can_write === true);
    serverSettings.routes = compatible && Array.isArray(data.routes) ? data.routes.filter(function(row) {
      return row && typeof row.id === 'string' && typeof row.title === 'string';
    }) : [];
    siteSettings = {};
    settingsRevision = compatible ? data.revision || '' : '';
    if (!compatible || !Array.isArray(data.sites)) return;
    data.sites.forEach(function(site) {
      if (!site || !/^[a-z0-9_-]+$/i.test(site.id) || !site.title) return;
      if (['direct', 'server', 'proxy'].indexOf(site.video_mode) === -1) site.video_mode = site.video_proxy ? 'proxy' : 'direct';
      siteSettings[site.id] = site;
    });
    if (settingsRevision && settingsRevision !== Lampa.Storage.get(statusStorageKey + ':revision', '')) {
      catalogStates = {};
      Lampa.Storage.set(statusStorageKey, catalogStates);
      Lampa.Storage.set(statusStorageKey + ':revision', settingsRevision);
    }
  }

  function settingsUrl(admin) {
    var url = preferenceUrl + (admin ? '/admin' : '');
    return ApiHttp$1.account(Lampa.Utils.addUrlComponent(url, 'rchtype=' + encodeURIComponent(rchType())));
  }

  function rchType() {
    if (typeof hostkey === 'undefined') return '';
    var registry = window.rch_nws && window.rch_nws[hostkey] || window.rch && window.rch[hostkey];
    return registry && registry.type || '';
  }

  function requestPreferences(payload, done, failed) {
    if (Api === ApiPWA$1) return failed({pwa: true});
    if (payload && !serverSettings.writable) return failed();
    if (payload) payload.settings_api = serverSettings.version;
    var net = new Lampa.Reguest();
    net.timeout(10000);
    function read(admin) {
      function reject(error) {
        if (admin) return read(false);
        if (!payload) {
          serverSettings.writable = false;
          if (error && (error.unsupported || [401, 403, 404].indexOf(error.status) !== -1)) acceptSettings({});
        }
        failed(error);
      }
      net.silent(settingsUrl(admin), function(data) {
        try {
          if (typeof data === 'string') data = JSON.parse(data);
          if (!data || data.settings_api !== 2) return reject({unsupported: true});
          if (!Array.isArray(data.sites)) return reject();
          acceptSettings(data);
        } catch (error) { return reject(); }
        done();
      }, reject, payload ? JSON.stringify(payload) : false, { dataType: 'json', headers: payload ? { 'Content-Type': 'application/json' } : {} });
    }
    read(!payload && !!window.location && window.location.origin === backendOrigin);
  }

  function ensureSiteSettings(done) {
    if (siteSettingsReady && Date.now() < settingsRefreshAt) return done();
    siteSettingsWaiters.push(done);
    if (siteSettingsLoading) return;
    siteSettingsLoading = true;

    function finish() {
      siteSettingsLoading = false;
      siteSettingsReady = true;
      settingsRefreshAt = Date.now() + 30000;
      var waiters = siteSettingsWaiters;
      siteSettingsWaiters = [];
      waiters.forEach(function(callback) { callback(); });
    }
    requestPreferences(false, finish, finish);
  }

  function saveServerSettings(update, back, onSaved) {
    requestPreferences(update, function() {
      if (onSaved) onSaved();
      menu = undefined;
      Lampa.Noty.show('Настройки сервера сохранены');
      back();
    }, function(failure) {
      var response = failure && failure.responseJSON;
      if (!response && failure && failure.responseText) {
        try { response = JSON.parse(failure.responseText); } catch (error) {}
      }
      Lampa.Noty.show(response && typeof response.error === 'string' ?
        escapeHtml(response.error) : 'Не удалось сохранить. Проверьте доступ к серверу и повторите.');
      back();
    });
  }

  var routeLabels = { direct: 'Напрямую', server: 'Встроенный прокси', proxy: 'Пользовательский прокси' };

  function catalogMode(id, config) {
    return catalogOnDevice(id) ? 'direct' : config.catalog_proxy ? 'proxy' : 'server';
  }

  function videoMode(id, config) {
    var local = config.dual_video && localMode(id, 'video');
    if (local === 'direct' || local === 'server') return local;
    return config.video_mode || 'server';
  }

  function showPreferencesError(title, error, back) {
    var item = { title: 'Не удалось загрузить настройки', subtitle: 'Проверьте подключение к Lampac и откройте раздел ещё раз.', noenter: true };
    if (error && (error.unsupported || error.status === 404)) {
      item.title = 'Требуется обновление SISI на сервере Lampac';
      item.subtitle = 'Для управления маршрутами и прокси нужен API настроек версии 2.';
    } else if (error && (error.status === 401 || error.status === 403)) {
      item.title = 'Доступ к настройкам ограничен';
      item.subtitle = 'Проверьте права доступа к вашему серверу Lampac.';
    } else if (error && error.pwa) {
      item.title = 'Настройки доступны при подключении к серверу Lampac';
      item.subtitle = 'Откройте расширение SISI с адреса вашего сервера.';
    }
    Lampa.Select.show({ title: title, items: [item], onBack: back });
  }

  function openSiteProxySettings() {
    var controller = Lampa.Controller.enabled().name;

    function close() { Lampa.Controller.toggle(controller); }

    function routesMenu() {
      var items = Object.keys(siteSettings).map(function(id) {
        var config = siteSettings[id];
        return {
          title: escapeHtml(config.title),
          subtitle: 'Список · ' + routeLabels[catalogMode(id, config)] +
            '  /  Поток · ' + routeLabels[videoMode(id, config)],
          site: id
        };
      });
      if (!items.length) items.push({ title: 'Нет доступных сайтов для настройки маршрутов', noenter: true });
      Lampa.Select.show({
        title: 'Маршруты сайтов',
        items: items,
        onBack: close,
        onSelect: function(row) { if (row.site) siteMenu(row.site); }
      });
    }

    function siteMenu(id) {
      var config = siteSettings[id] || {};
      var title = escapeHtml(config.title);
      var writable = serverSettings.writable && config.editable !== false;
      var items = [
        { title: 'Список видео', subtitle: routeLabels[catalogMode(id, config)], key: 'catalog' },
        { title: 'Видеопоток', subtitle: routeLabels[videoMode(id, config)], key: 'video' },
        { title: 'Профиль прокси', separator: true }, {
          title: 'Пользовательский прокси для сайта',
          subtitle: escapeHtml(routeTitle(config)),
          key: 'route',
          noenter: !writable
        }
      ];
      Lampa.Select.show({
        title: title,
        items: items,
        onBack: routesMenu,
        onSelect: function(row) {
          function back() { siteMenu(id); }
          if (row.noenter) return;
          if (row.key === 'route') {
            var profiles = serverSettings.routes.filter(function(route) { return route.selectable !== false; });
            if (!profiles.length) {
              Lampa.Noty.show('Добавьте прокси в разделе «Прокси сервера».');
              return back();
            }
            return Lampa.Select.show({
              title: row.title,
              items: profiles.map(function(profile) {
                return { title: escapeHtml(profile.title), value: profile.id, selected: profile.id === config.route };
              }),
              onBack: back,
              onSelect: function(profile) {
                saveServerSettings({ site: id, route: profile.value }, back);
              }
            });
          }
          if (!row.key) return;
          var list = row.key === 'catalog';
          var media = list ? 'список видео' : 'видео';
          var directAvailable = list ? canDirectCatalog(id) :
            config.video_mode === 'direct' || config.dual_video || writable;
          var inherited = list ? (config.catalog_proxy ? 'proxy' : 'server') : (config.video_mode || 'server');
          var selected = list ? catalogMode(id, config) : videoMode(id, config);
          var selectableProxy = serverSettings.routes.some(function(route) {
            return route.id === config.route && route.selectable !== false;
          });
          var choices = [{
            title: routeLabels.server,
            value: 'server',
            subtitle: 'Лампа получает ' + media + ' через сервер Lampac',
            noenter: !writable && inherited !== 'server' && (list || !config.dual_video)
          }, {
            title: routeLabels.direct,
            value: 'direct',
            subtitle: directAvailable ? 'Лампа получает ' + media + ' напрямую с сайта' :
              'Прямой запрос недоступен для этого сайта или устройства',
            noenter: !directAvailable
          }, {
            title: routeLabels.proxy,
            value: 'proxy',
            subtitle: selectableProxy ? 'Лампа получает ' + media + ' через Lampac и выбранный прокси' :
              'Сначала выберите пользовательский прокси для сайта',
            noenter: (!writable && inherited !== 'proxy') || !selectableProxy
          }];
          if (!list && !serverSettings.relayEnabled) {
            [choices[0], choices[2]].forEach(function(choice) {
              choice.noenter = true;
              choice.subtitle = 'Видеопрокси отключён владельцем Lampac';
            });
          } else if (!list && !serverSettings.videoModes && inherited !== 'server') choices[0].noenter = true;
          choices.forEach(function(choice) { choice.selected = choice.value === selected; });
          Lampa.Select.show({
            title: row.title,
            items: choices,
            onBack: back,
            onDraw: function(element, choice) {
              if (choice.noenter) element.addClass('sisi-route-unavailable').attr('aria-disabled', 'true');
            },
            onSelect: function(choice) {
              if (choice.noenter) return;
              if ((list && choice.value === 'direct') || (!list && config.dual_video && choice.value !== 'proxy')) {
                setLocalMode(id, row.key, choice.value);
                return back();
              }
              if (choice.value === inherited) {
                setLocalMode(id, row.key, '');
                return back();
              }
              var update = { site: id };
              if (list) update.catalog_proxy = choice.value === 'proxy';
              else if (serverSettings.videoModes) update.video_mode = choice.value;
              else update.video_proxy = choice.value === 'proxy';
              saveServerSettings(update, back, function() { setLocalMode(id, row.key, ''); });
            }
          });
        }
      });
    }

    requestPreferences(false, routesMenu, function(error) {
      showPreferencesError('Маршруты сайтов', error, close);
    });
  }

  function openProxyProfiles() {
    var controller = Lampa.Controller.enabled().name;

    function close() { Lampa.Controller.toggle(controller); }

    function profilesMenu() {
      var editable = serverSettings.writable && serverSettings.proxyProfiles;
      var profiles = serverSettings.routes.filter(function(route) { return route.selectable !== false; });
      var items = [];
      if (editable) items.push({ title: 'Добавить прокси', add: true });
      items.push({ title: 'Сохранённые прокси', separator: true });
      profiles.forEach(function(route) {
        items.push({ title: escapeHtml(route.title), subtitle: route.protocol ? route.protocol.toUpperCase() : 'Профиль сервера', profile: route });
      });
      if (!editable) items.push({ title: 'Изменения доступны администратору Lampac', noenter: true });
      if (!profiles.length) items.push({ title: 'Прокси ещё не добавлены', noenter: true });
      Lampa.Select.show({
        title: 'Прокси сервера',
        items: items,
        onBack: close,
        onDraw: function(element, row) {
          if (row.add) element.addClass('sisi-quick-action');
        },
        onSelect: function(row) {
          if (row.add && editable) return editProxy();
          if (row.profile) profileMenu(row.profile);
        }
      });
    }

    function profileMenu(profile) {
      var items = [{ title: 'Тип подключения', subtitle: profile.protocol ? profile.protocol.toUpperCase() : 'Профиль сервера', noenter: true }];
      if (serverSettings.writable && profile.custom) {
        items.push({ title: 'Изменить прокси', edit: true }, { title: 'Удалить прокси', remove: true });
      }
      Lampa.Select.show({
        title: escapeHtml(profile.title),
        items: items,
        onBack: profilesMenu,
        onSelect: function(row) {
          if (row.edit) return editProxy(profile);
          if (!row.remove) return;
          Lampa.Select.show({
            title: 'Удалить прокси?',
            items: [{ title: 'Удалить прокси' }, { title: 'Отмена', cancel: true, selected: true }],
            onBack: function() { profileMenu(profile); },
            onSelect: function(action) {
              if (action.cancel) return profileMenu(profile);
              saveServerSettings({ operation: 'delete_proxy', route: profile.id }, profilesMenu);
            }
          });
        }
      });
    }

    function editProxy(profile) {
      var back = profile ? function() { profileMenu(profile); } : profilesMenu;
      Lampa.Input.edit({ title: 'Имя прокси', value: profile ? profile.title : '', nosave: true, free: true }, function(title) {
        if (!title) return back();
        Lampa.Input.edit({ title: 'Адрес прокси · http:// или socks5://', value: '', password: true, nosave: true, free: true }, function(address) {
          if (!address) return back();
          Lampa.Select.show({
            title: profile ? 'Изменить прокси' : 'Добавить прокси',
            items: [
              { title: 'Сохранить прокси', subtitle: escapeHtml(title) },
              { title: 'Отмена', cancel: true, selected: true }
            ],
            onBack: back,
            onSelect: function(action) {
              if (action.cancel) return back();
              var update = { operation: profile ? 'edit_proxy' : 'add_proxy', title: title, address: address };
              if (profile) update.route = profile.id;
              saveServerSettings(update, profilesMenu);
            }
          });
        });
      });
    }
    requestPreferences(false, profilesMenu, function(error) {
      showPreferencesError('Прокси сервера', error, close);
    });
  }

  function migrateQuality() {
    var value = Lampa.Storage.get('sisi_video_quality', '');
    if (value) return;
    var oldMode = Lampa.Storage.get('sisi_quality_mode', 'max');
    var oldResolution = Lampa.Storage.get('sisi_manual_quality', '1080');
    Lampa.Storage.set('sisi_video_quality', oldMode === 'manual' ?
      (/^(2160|1440|1080|720|480|360)$/.test(oldResolution) ? String(oldResolution) + 'p' : '1080p') :
      (oldMode === 'auto' ? 'auto' : 'max'));
  }

  function registerSisiPreferences() {
    migrateQuality();
    Lampa.SettingsApi.addParam({
      component: 'sisi',
      param: { name: 'sisi_columns', type: 'select', values: { 3: '3', 4: '4', 5: '5', 6: '6' }, 'default': '3' },
      field: { name: 'Плиток в ряд' }
    });
    Lampa.SettingsApi.addParam({
      component: 'sisi',
      param: { name: 'sisi_video_quality', type: 'select', values: { auto: 'Авто', max: 'Максимальное', '2160p': '4K', '1440p': '1440p', '1080p': '1080p', '720p': '720p', '480p': '480p', '360p': '360p' }, 'default': 'max' },
      field: { name: 'Качество видео', description: 'Авто подстраивается под скорость сети. При выборе разрешения используется ближайшее доступное.' }
    });
    Lampa.SettingsApi.addParam({
      component: 'sisi',
      param: { name: 'sisi_proxy_sites', type: 'button' },
      field: { name: 'Маршруты сайтов', description: 'Как Лампа получает список видео и видеопоток.' },
      onChange: openSiteProxySettings
    });
    Lampa.SettingsApi.addParam({
      component: 'sisi',
      param: { name: 'sisi_proxy_profiles', type: 'button' },
      field: { name: 'Прокси сервера' },
      onChange: openProxyProfiles
    });
  }

  var deviceRoutesKey = 'sisi_device_routes:' + backendOrigin;
  var deviceRoutes = Lampa.Storage.get(deviceRoutesKey, {}) || {};
  var directCatalogs = { xds: 'https://www.xvideos.com', xnx: 'https://www.xnxx.com' };

  function canDirectCatalog(id) {
    return !!directCatalogs[id] && Lampa.Platform.is('android') && typeof document !== 'undefined';
  }

  function localMode(id, type) {
    return deviceRoutes[id] && deviceRoutes[id][type];
  }

  function setLocalMode(id, type, mode) {
    var settings = deviceRoutes[id] || {};
    settings[type] = mode;
    deviceRoutes[id] = settings;
    Lampa.Storage.set(deviceRoutesKey, deviceRoutes);
  }

  function catalogOnDevice(id) {
    return canDirectCatalog(id) && localMode(id, 'catalog') === 'direct';
  }

  function directCatalogPage(id, params) {
    var root = directCatalogs[id];
    var search = params.get('search');
    var page = Math.min(250, Math.max(1, parseInt(params.get('pg'), 10) || 1));
    if (search) return root + (id === 'xds' ? '/?k=' + encodeURIComponent(search) + '&p=' + page :
      '/search/' + encodeURIComponent(search) + '/' + page);
    if (id === 'xds') {
      var category = params.get('c');
      var top = params.get('sort') === 'top';
      if (category && /^\d+$/.test(category)) {
        return root + '/c/s:' + (top ? 'rating' : 'uploaddate') + '/' + category + '/' + page;
      }
      if (!top) return root + '/new/' + page;
    }
    var month = new Date();
    month.setDate(1);
    month.setMonth(month.getMonth() - 1);
    return root + '/best/' + month.getFullYear() + '-' + ('0' + (month.getMonth() + 1)).slice(-2) + '/' + page;
  }

  function parseDirectCatalog(id, html) {
    if (typeof html !== 'string' || html.length > 4000000) return null;
    var page = document.createElement('template');
    page.innerHTML = html;
    var rows = page.content.querySelectorAll('[id^="video_"],[id^="video-"]');
    var records = [],
      seen = new Set();
    Array.prototype.forEach.call(rows, function(row) {
      var link = row.querySelector('a[href^="/video"][title], a[href^="/search-video/"][title]');
      if (!link) return;
      var uri = link.getAttribute('href').slice(1);
      if (!/^(?:video[.\-][\w.-]+|search-video\/[\w.-]+)(?:\/[^?#]*)?$/.test(uri) ||
        /[\\\r\n]/.test(uri) || seen.has(uri)) return;
      var image = row.querySelector('img[data-src]');
      var picture = image ? image.getAttribute('data-src').replace(/THUMBNUM/gi, '1') : '';
      if (picture.indexOf('//') === 0) picture = 'https:' + picture;
      var cdn = id === 'xds' ? /\.xvideos-cdn\.com$/i : /\.xnxx-cdn\.com$/i;
      if (picture) {
        try {
          var imageUrl = new URL(picture);
          if (imageUrl.protocol !== 'https:' || imageUrl.username || imageUrl.password ||
            imageUrl.port || (!cdn.test(imageUrl.hostname) && !/\.xhcdn\.com$/i.test(imageUrl.hostname))) picture = '';
        } catch (error) { picture = ''; }
      }
      var name = link.getAttribute('title').trim().slice(0, 250).replace(/[<>]/g, '');
      if (!name) return;
      var time = row.querySelector('.duration');
      var quality = row.querySelector('.video-hd-mark, .video-hd');
      records.push({
        name: name,
        picture: picture,
        time: time && time.textContent.trim(),
        quality: quality && quality.textContent.trim(),
        json: true,
        related: true,
        video: backendOrigin + '/' + id + '/vidosik?uri=' + encodeURIComponent(uri),
        bookmark: { site: id, href: uri, image: picture }
      });
      seen.add(uri);
    });
    return records.length ? {
      list: records,
      total_pages: 0,
      menu: [{ title: 'Поиск', search_on: 'search_on', playlist_url: backendOrigin + '/' + id }]
    } : null;
  }

  function requestDirectCatalog(network, url, request, success, error) {
    if (request) return false;
    var id = siteFromUrl(url);
    if (!catalogOnDevice(id) || !siteSettings[id] || !menu || !menu.some(function(row) {
        return row.playlist_url.split('?')[0] === backendOrigin + '/' + id;
      }) || typeof network.native !== 'function' ||
      url.split('?')[0] !== backendOrigin + '/' + id) return false;
    var tracked = catalogSite(url);
    network.native(directCatalogPage(id, new URL(url).searchParams), function(html) {
      var data;
      try { data = parseDirectCatalog(id, html); } catch (failure) {}
      if (tracked) noteCatalog(id, !!data);
      if (data) success(data);
      else error('Лампа не смогла прочитать список с сайта. Проверьте соединение или выберите встроенный прокси.');
    }, function(failure) {
      if (tracked) noteCatalog(id, false);
      error(failure);
    }, false, { dataType: 'text', timeout: 12000 });
    return true;
  }

  function selectVideoRoutes(data, site) {
    if (!data) return data;
    var config = siteSettings[site],
      mode = localMode(site, 'video');
    var explicit = config && !config.inherited;
    // On existing installations the primary and reserve URLs come from Lampac.
    if ((mode === 'direct' && config && config.dual_video) || (explicit && config.video_mode === 'direct')) {
      return Object.assign({}, data, { qualitys_proxy: null, video_reserve: null });
    }
    if (!config || !config.dual_video || !serverSettings.relayEnabled || (mode !== 'server' && !explicit)) return data;
    if (!data.qualitys_proxy && !data.video_reserve) return data;
    return Object.assign({}, data, {
      qualitys: data.qualitys_proxy || data.qualitys,
      video: data.video_reserve || data.video,
      qualitys_proxy: null,
      video_reserve: null,
      headers_stream: null
    });
  }

  function showSourceMenu(data) {
    var sites = data.map(function(row) {
      var copy = Object.assign({}, row, { title: Utils.sourceTitle(row.title) });
      if (/\/bookmarks(?:\?|$)/.test(row.playlist_url)) {
        copy.title = 'Закладки';
        copy.quickAction = true;
      }
      if (/\/sisi\/historys(?:\?|$)/.test(row.playlist_url)) copy.quickAction = true;
      return copy;
    });
    var actions = [{ title: 'Поиск', search_all: true, quickAction: true }];
    if ({push_all} && (Defined.use_api !== 'pwa' || Lampa.Platform.is('android'))) {
      actions.push({ title: 'Все сайты', quickAction: true });
    }
    var open = true,
      moved = false,
      firstFocus;
    var visibleRows = {};

    function draw(checking) {
      visibleRows = {};
      firstFocus = undefined;
      var rows = sortSiteMenu(actions.concat(sites), checking);
      var firstSite = rows.findIndex(function(row) { return !!row.catalogState; });
      if (firstSite !== -1) rows.splice(firstSite, 0, { title: 'Источники', separator: true });
      restoreMenuSelection(rows);
      Lampa.Select.show({
        title: 'Клубничка',
        items: rows,
        onDraw: function(element, row) {
          if (row.quickAction) element.addClass('sisi-quick-action');
          if (!row.catalogState) return;
          element.addClass('sisi-catalog-' + row.catalogState);
          visibleRows[catalogSite(row.playlist_url)] = element;
        },
        onFocus: function(row) {
          var key = menuKey(row);
          if (firstFocus === undefined) firstFocus = key;
          else if (firstFocus !== key) moved = true;
        },
        onSelect: function(row) {
          open = false;
          var site = siteFromUrl(row.playlist_url);
          if (site && !row.quickAction) Lampa.Storage.set(lastSiteKey, site);
          if (row.search_all) return openSisiSearch();
          Lampa.Activity.push({
            url: row.playlist_url || '',
            title: row.playlist_url ? row.title : 'Все сайты',
            component: (row.playlist_url ? 'sisi_view_' : 'sisi_') + Defined.use_api,
            page: 1
          });
        },
        onBack: function() {
          open = false;
          Lampa.Controller.toggle('menu');
        }
      });
    }

    function update(checking, finished) {
      if (!open) return;
      if (!moved && finished) return draw(checking);
      Object.keys(visibleRows).forEach(function(id) {
        var state = catalogState(id);
        visibleRows[id].removeClass('sisi-catalog-available sisi-catalog-unknown sisi-catalog-unavailable')
          .addClass('sisi-catalog-' + state).find('.selectbox-item__subtitle').text(statusLabel(state, checking));
      });
    }

    var shouldCheck = serverSettings.catalogHealth || sites.some(function(row) {
      var id = catalogSite(row.playlist_url);
      return catalogOnDevice(id) && catalogState(id) === 'unknown';
    });
    draw(shouldCheck);
    if (shouldCheck) refreshCatalogs(sites, function() { return open; }, update);
  }

  var statusStorageKey = 'sisi_catalog_status:' + backendOrigin;
  var catalogStates = Lampa.Storage.get(statusStorageKey, {}) || {};
  var catalogStatusTTL = 60 * 60 * 1000;

  function catalogSite(url) {
    if (typeof url !== 'string' || url.indexOf(backendOrigin + '/') !== 0) return '';
    var parts = url.slice(backendOrigin.length + 1).split('?');
    var query = parts[1] || '';
    if (parts[0].indexOf('/') !== -1 || /(?:^|&)(?:search|sort|model|c|category)=/.test(query)) return '';
    if (/(?:^|&)pg=(?!1(?:&|$))/.test(query)) return '';
    return siteFromUrl(url);
  }

  function catalogRouteKey(id) {
    if (catalogOnDevice(id)) return 'direct-device';
    var setting = siteSettings[id];
    return setting && setting.catalog_proxy ? setting.route : 'server';
  }

  function noteCatalog(id, available) {
    if (!id) return;
    catalogStates[id] = { available: available, checked: Date.now(), route: catalogRouteKey(id) };
    Lampa.Storage.set(statusStorageKey, catalogStates);
  }

  function catalogState(id) {
    var state = catalogStates[id];
    if (!state || state.route !== catalogRouteKey(id) ||
      Date.now() - state.checked > catalogStatusTTL) return 'unknown';
    return state.available ? 'available' : 'unavailable';
  }

  function sortSiteMenu(items, checking) {
    var pinned = [],
      available = [],
      unknown = [],
      unavailable = [];
    items.forEach(function(item) {
      var id = catalogSite(item.playlist_url);
      if (!id) return pinned.push(item);
      var state = catalogState(id);
      var row = Object.assign({}, item);
      row.catalogState = state;
      row.subtitle = statusLabel(state, checking);
      ({ available: available, unknown: unknown, unavailable: unavailable })[state].push(row);
    });
    return pinned.concat(available, unknown, unavailable);
  }

  function statusLabel(state, checking) {
    if (state === 'available') return 'Список доступен';
    if (state === 'unavailable') return 'Список недоступен';
    return checking ? 'Проверяем список…' : 'Список не проверен';
  }

  function mergeCatalogHealth(catalog) {
    Object.keys(catalog || {}).forEach(function(id) {
      var incoming = catalog[id],
        current = catalogStates[id];
      if (!incoming || incoming.route !== catalogRouteKey(id)) return;
      if (!current || current.route !== incoming.route || incoming.checked > current.checked) {
        catalogStates[id] = incoming;
      }
    });
    Lampa.Storage.set(statusStorageKey, catalogStates);
  }

  function refreshCatalogs(sites, isOpen, update) {
    var attempts = 0;
    var direct = sites.filter(function(row) {
      var id = catalogSite(row.playlist_url);
      return catalogOnDevice(id) && catalogState(id) === 'unknown';
    });
    var localPending = direct.length;
    var serverPending = !!serverSettings.catalogHealth;
    var excluded = sites.map(function(row) { return catalogSite(row.playlist_url); }).filter(function(id) {
      return id && catalogOnDevice(id);
    });
    var healthUrl = Lampa.Utils.addUrlComponent(settingsUrl(), 'catalog_health=1');
    if (excluded.length) healthUrl = Lampa.Utils.addUrlComponent(healthUrl, 'exclude=' + encodeURIComponent(excluded.join(',')));

    function render() {
      var pending = !!(localPending || serverPending);
      update(pending, !pending);
    }

    function checkServer() {
      if (!isOpen()) return;
      var network = new Lampa.Reguest();
      network.timeout(5000);

      function finish(data) {
        if (!isOpen()) return;
        mergeCatalogHealth(data && data.catalog);
        serverPending = !!(data && data.checking) && ++attempts < Math.max(30, sites.length * 2);
        var grants = data && Array.isArray(data.probes) ? data.probes : [];
        var leases = data && data.leases || {};
        var row = sites.filter(function(site) {
          var id = catalogSite(site.playlist_url);
          return id && !catalogOnDevice(id) && grants.indexOf(id) !== -1 && typeof leases[id] === 'string';
        })[0];

        function next() {
          if (serverPending && isOpen()) setTimeout(checkServer, 1500);
        }
        render();
        if (row) {
          var probeUrl = Lampa.Utils.addUrlComponent(row.playlist_url, '_sisi_probe=' + encodeURIComponent(leases[catalogSite(row.playlist_url)]));
          Api.checkCatalog(probeUrl, next);
        } else next();
      }
      network.silent(healthUrl, function(data) {
        if (typeof data === 'string') {
          try { data = JSON.parse(data); } catch (error) { data = null; }
        }
        finish(data);
      }, function() { finish(null); }, false, { dataType: 'json' });
    }
    direct.forEach(function(row) {
      Api.checkCatalog(row.playlist_url, function() { localPending--;
        render(); });
    });
    if (serverPending) checkServer();
  }

  function playbackUrl(url) {
    if (typeof url !== 'string' || !url) return '';
    if (url.indexOf('//') === 0) url = backendOrigin.split(':')[0] + ':' + url;
    else if (url.charAt(0) === '/') url = backendOrigin + url;
    if (!/^https?:\/\//i.test(url)) return '';
    return Api.account(url.split(' or ')[0], true);
  }

  function playbackQualities(variants) {
    var result = {};
    Object.keys(variants || {}).forEach(function(label) {
      var url = playbackUrl(variants[label]);
      if (url) result[label] = url;
    });
    return result;
  }

  function qualityHeight(label) {
    var match = String(label).match(/(?:^|\s)(\d{3,4})\s*p?/i);
    if (match) return parseInt(match[1], 10);
    if (/\b8k\b/i.test(label)) return 4320;
    if (/\b4k\b/i.test(label)) return 2160;
    if (/\b(?:fhd|full hd)\b/i.test(label)) return 1080;
    if (/\bhd\b/i.test(label)) return 720;
    return 0;
  }

  function qualityDefault(qualitys) {
    if (!qualitys) return;
    var mode = qualityMode();
    if (mode === 'auto') {
      var adaptive = Object.keys(qualitys).find(function(label) { return /^(auto|авто)$/i.test(label); });
      if (adaptive) return qualitys[adaptive];
    }
    var target = mode === 'manual' ? parseInt(Lampa.Storage.get('sisi_video_quality', '') || Lampa.Storage.get('sisi_manual_quality', '1080'), 10) : mode === 'auto' ? 1080 : Infinity;
    if (mode === 'manual' && (!isFinite(target) || target <= 0)) target = 1080;
    var chosen, best = -1,
      above, lowestAbove = Infinity,
      fallback;
    for (var label in qualitys) {
      if (!Object.prototype.hasOwnProperty.call(qualitys, label) || !qualitys[label]) continue;
      if (!fallback) fallback = qualitys[label];
      var height = qualityHeight(label);
      if (height > 0 && height <= target && height > best) {
        best = height;
        chosen = qualitys[label];
      }
      if (height > target && height < lowestAbove) {
        lowestAbove = height;
        above = qualitys[label];
      }
    }
    return chosen || above || fallback;
  }

  function resolvePlaylistUrl(base, link) {
    link = String(link || '').replace(/^\s+|\s+$/g, '');
    if (/^https?:\/\//i.test(link)) return link;
    var authority = base.match(/^(https?:)\/\/([^\/?#]+)/i);
    if (!authority || !link) return '';
    if (link.indexOf('//') === 0) return authority[1] + link;
    var origin = authority[0];
    var path = base.slice(origin.length).split('#')[0].split('?')[0] || '/';
    if (link.charAt(0) === '?') return origin + path + link;
    var joined = link.charAt(0) === '/' ? link : path.slice(0, path.lastIndexOf('/') + 1) + link;
    var suffix = joined.match(/[?#].*$/);
    var parts = joined.replace(/[?#].*$/, '').split('/');
    var clean = [];
    for (var i = 0; i < parts.length; i++) {
      if (parts[i] === '..') { if (clean.length > 1) clean.pop(); } else if (parts[i] !== '.') clean.push(parts[i]);
    }
    return origin + clean.join('/') + (suffix ? suffix[0] : '');
  }

  function parseHlsVariants(text, base, site) {
    if (typeof text !== 'string' || text.replace(/^\uFEFF/, '').indexOf('#EXTM3U') !== 0) return [];
    // A direct child playlist must retain its audio. Keep complex masters intact.
    if (/#EXT-X-MEDIA:.*\bURI\s*=/.test(text) || /#EXT-X-DEFINE:/.test(text)) return [];
    var lines = text.split(/\r?\n/),
      pending, variants = [];
    for (var i = 0; i < lines.length; i++) {
      var line = lines[i].replace(/^\s+|\s+$/g, '');
      if (line.indexOf('#EXT-X-STREAM-INF:') === 0) {
        var attrs = line.slice('#EXT-X-STREAM-INF:'.length);
        var size = attrs.match(/(?:^|,)\s*RESOLUTION=(\d+)x(\d+)/i);
        var name = attrs.match(/(?:^|,)\s*NAME="([^"]+)"/i);
        var bandwidth = attrs.match(/(?:^|,)\s*BANDWIDTH=(\d+)/i);
        pending = {
          height: size ? Math.min(parseInt(size[1], 10), parseInt(size[2], 10)) : name ? qualityHeight(name[1]) : 0,
          bandwidth: bandwidth ? parseInt(bandwidth[1], 10) : 0
        };
      } else if (line && line.charAt(0) !== '#' && pending) {
        pending.url = playbackUrl(resolvePlaylistUrl(base, line));
        if (pending.url && pending.height) variants.push(pending);
        pending = null;
      }
    }
    variants.sort(function(a, b) { return b.height - a.height || b.bandwidth - a.bandwidth; });
    return variants;
  }

  var qualityRequests = [];
  var playGeneration = 0;

  function cancelQualityRequests() {
    qualityRequests.forEach(function(net) { net.clear(); });
    qualityRequests = [];
  }

  function prepareQualities(url, data, done) {
    if (!data || data.error) return done(data);
    var site = siteFromUrl(url);
    var selected = selectVideoRoutes(data, site);
    selected._sisi_site = site;
    expandMaxQualities(selected, done);
  }

  function expandMaxQualities(data, done) {
    if (!data || typeof data !== 'object') return done(data);
    var site = data._sisi_site || itemSite(data);
    var automatic = qualityMode() === 'auto';
    if (automatic && site !== 'chu') return done(data);
    var qualitys = playbackQualities(data.qualitys || (!data.video ? data : {}));
    var master;
    for (var label in qualitys) {
      if (!qualityHeight(label) && typeof qualitys[label] === 'string' && /\.m3u8(?:[?#]|$)/i.test(qualitys[label])) master = qualitys[label];
    }
    if (!master && !data.json && typeof data.video === 'string' && /\.m3u8(?:[?#]|$)/i.test(data.video)) master = playbackUrl(data.video);
    if (!master) return done(data);
    var net = new Lampa.Reguest();
    net.timeout(6000);
    qualityRequests.push(net);
    var finished = false;

    function release() {
      var index = qualityRequests.indexOf(net);
      if (index !== -1) qualityRequests.splice(index, 1);
    }

    function fallback() {
      if (finished) return;
      finished = true;
      release();
      Lampa.Noty.show('Максимальное качество не удалось определить. Для этого потока оставлен режим Авто.');
      done(data);
    }

    function unusablePlaylist(status) {
      if (finished) return;
      finished = true;
      release();
      done(Object.assign({}, data, { _sisi_stream_error: status }));
    }

    function failed(failure) {
      var status = Number(failure && failure.status);
      if (site === 'chu' && [401, 403, 404, 410].indexOf(status) !== -1) return unusablePlaylist(status);
      if (automatic) {
        if (finished) return;
        finished = true;
        release();
        return done(data);
      }
      fallback();
    }

    function loaded(text) {
      if (finished) return;
      if (site === 'chu' && (typeof text !== 'string' || text.replace(/^\uFEFF/, '').indexOf('#EXTM3U') !== 0)) {
        return unusablePlaylist('invalid');
      }
      if (automatic) {
        finished = true;
        release();
        return done(data);
      }
      var variants = parseHlsVariants(text, master, site);
      if (!variants.length) return fallback();
      var result = {},
        selected = {};
      for (var label in qualitys)
        if (qualityHeight(label)) selected[label] = qualitys[label];
      for (var key in data)
        if (Object.prototype.hasOwnProperty.call(data, key)) result[key] = data[key];
      for (var i = 0; i < variants.length; i++) {
        var name = variants[i].height + 'p';
        if (!selected[name]) selected[name] = variants[i].url;
      }
      // Auto remains available for a manual quality switch; fixed maximum comes first.
      selected.Auto = master;
      result.qualitys = selected;
      finished = true;
      release();
      done(result);
    }
    try {
      (net['native'] || net.silent).call(net, master, loaded, failed, false, { dataType: 'text', timeout: 6000, headers: data.headers_stream || data.headers || {} });
    } catch (error) { failed(error); }
  }

  // Some Pornhub CDN links already return 410 when the catalog still lists the video.
  function checkPlaylistBeforePlay(site, video, ready, gone) {
    if (site !== 'phub' || !video || !Lampa.Platform.is('android') ||
      !/\.m3u8(?:[?#]|$)/i.test(video.url)) return ready();
    var request = new Lampa.Reguest();
    if (typeof request.native !== 'function') return ready();
    qualityRequests.push(request);

    function finish(callback) {
      var index = qualityRequests.indexOf(request);
      if (index === -1) return;
      qualityRequests.splice(index, 1);
      callback();
    }
    try {
      request.timeout(4500);
      request.native(video.url, function() { finish(ready); }, function(error) {
        finish(error && Number(error.status) === 410 ? gone : ready);
      }, false, { dataType: 'text', timeout: 4500, headers: video.headers || {} });
    } catch (error) { finish(ready); }
  }

  function play(element) {
    var generation = ++playGeneration;
    cancelQualityRequests();
    if (!siteSettingsReady || Date.now() >= settingsRefreshAt) {
      return ensureSiteSettings(function() {
        if (generation === playGeneration) play(element);
      });
    }
    var controller_enabled = Lampa.Controller.enabled().name;
    if (isVIP(element)) return modal();

    if ({historySave} && !element.history_uid && element.bookmark && Lampa.Storage.field('sisi_history')) {
      network.timeout(REQUEST_TIMEOUT);
      network.silent(Api.account(Defined.localhost + '/history/add'), function(e) {}, function() {}, JSON.stringify(element), {
        headers: {
          'Content-Type': 'application/json'
        }
      });
    }

    function createVideo(data, item) {
      var qualitys = playbackQualities(data.qualitys || (item.json ? data : {}));
      var url = qualityDefault(qualitys) || playbackUrl(data.video || item.video);
      var original = data.qualitys || (item.json ? data : {});
      var selected = Object.keys(qualitys).filter(function(key) { return qualitys[key] === url; })[0];
      var alternatives = String(original[selected] || data.video || item.video || '').split(' or ');
      var config = siteSettings[itemSite(item)];
      var wantsDirect = config && (config.video_mode === 'direct' && !config.inherited ||
        config.dual_video && localMode(config.id, 'video') === 'direct');
      var reserve = wantsDirect ? '' : qualityDefault(playbackQualities(data.qualitys_proxy)) ||
        playbackUrl(data.video_reserve || alternatives[1]);
      if (!url || (item.json && !qualityDefault(qualitys))) return null;
      return {
        title: item.name,
        url: url,
        quality: qualitys,
        url_reserve: reserve,
        headers: data.headers_stream || item.headers_stream
      };
    }

    function showVideo(video, recomends) {
      if (generation !== playGeneration) return;
      if (!video) return Lampa.Noty.show(Lampa.Lang.translate('torrent_parser_nofiles'));
      Lampa.Player.play(video);
      if (recomends && recomends.length) {
        recomends.forEach(function(a) {
          a._sisi_site = itemSite(a) || itemSite(element);
          a.title = escapeHtml(Lampa.Utils.shortText(a.name, 50));
          a.icon = '<img class="size-youtube" src="' + escapeAttr(a.picture) + '" />';
          a.template = 'selectbox_icon';
          a.url = function(call) {
            function ready(data) {
              var next = createVideo(data, a);
              if (!next) {
                // Never leave a stale URL callback or a proxy fallback on the item.
                a.url = '';
                return Lampa.Noty.show(Lampa.Lang.translate('torrent_parser_nofiles'));
              }
              a.url = next.url;
              a.quality = next.quality;
              a.headers = next.headers;
              a.url_reserve = next.url_reserve;
              call();
            }
            if (a.json) Api.qualitys(a.video, ready, function() { Lampa.Noty.show(Lampa.Lang.translate('torrent_parser_nofiles')); });
            else expandMaxQualities(selectVideoRoutes(a, itemSite(a)), ready);
          };
        });
        Lampa.Player.playlist(recomends);
      } else Lampa.Player.playlist([video]);
      Lampa.Player.callback(function() {
        Lampa.Controller.toggle(controller_enabled);
      });
    }

    if (element.json) {
      Lampa.Loading.start(function() {
        playGeneration++;
        cancelQualityRequests();
        Api.clear();
        network.clear();
        Lampa.Loading.stop();
      });
      Api.qualitys(element.video, function(data) {
        if (generation !== playGeneration) return;
        if (data && data._sisi_stream_error) {
          Lampa.Loading.stop();
          var status = data._sisi_stream_error;
          Lampa.Noty.show(status === 'invalid' ?
            'Chaturbate не вернул видеоплейлист. Откройте эфир заново.' :
            'Chaturbate отклонил ссылку на эфир (HTTP ' + status + '). Откройте эфир заново.');
          return;
        }
        var video = data && !data.error && createVideo(data, element);
        checkPlaylistBeforePlay(itemSite(element), video, function() {
          if (generation !== playGeneration) return;
          Lampa.Loading.stop();
          showVideo(video, data && data.recomends || []);
        }, function() {
          if (generation !== playGeneration) return;
          Lampa.Loading.stop();
          Lampa.Noty.show('Pornhub вернул HTTP 410. Ссылка на этот ролик недоступна.');
        });
      }, function(failure) {
        if (generation !== playGeneration) return;
        Lampa.Loading.stop();
        var code = failure && (failure.status || failure.statusCode);
        Lampa.Noty.show('Не удалось получить ссылку на видео' + (code ? ' (HTTP ' + code + ')' : '') + '.');
      });
    } else expandMaxQualities(selectVideoRoutes(element, itemSite(element)), function(data) { showVideo(createVideo(data, element)); });
  }

  function fixCards(json) {
    json.forEach(function(m) {
      m.background_image = m.picture;
      m.poster = m.picture;
      m.img = m.picture;
      m.name = Lampa.Utils.capitalizeFirstLetter(m.name).replace(/\&(.*?);/g, '');
    });
  }

  function pauseMedia(media) {
    if (!media || !media.length) return;
    var pausePromise;
    try {
      pausePromise = media[0].pause();
    } catch (e) {}
    if (pausePromise !== undefined) {
      pausePromise.then(function () {}).catch(function () {});
    }
  }

  function playMedia(media) {
    if (!media) return;
    var playPromise;
    try {
      playPromise = media.play();
    } catch (e) {}
    if (playPromise !== undefined) {
      playPromise.then(function () {}).catch(function () {});
    }
  }

  function hidePreview() {
    clearTimeout(preview_timer);

    if (preview_video) {
      pauseMedia(preview_video.find('video'));
      preview_video.addClass('hide');
      preview_video = false;
    }
  }

  function preview(target, element) {
    hidePreview();
    preview_timer = setTimeout(function () {
      if (!element.preview || !Lampa.Storage.field('sisi_preview')) return;
      var video = target.find('video');
      var container = target.find('.sisi-video-preview');

      if (!video.length) {
        video = document.createElement('video');
        container = document.createElement('div');
        container.className = 'sisi-video-preview';
        container.append(video);
        target.find('.card__view').append(container);
        video.src = element.preview;
        video.addEventListener('ended', function () {
          container.classList.add('hide');
        });
        video.load();
      } else {
        video = video[0];
        container = container[0];
      }

      preview_video = $(container);
      playMedia(video);
      $(container).removeClass('hide');
    }, 1500);
  }

  function badgeResolution(value) {
    var text = String(value || '').trim();
    var pixels = /^(\d{2,5})\s*[xх×]\s*(\d{2,5})$/i.exec(text);
    if (pixels) return pixels[1] + '×' + pixels[2];
    if (/^\d{3,4}p$/i.test(text)) return text.toLowerCase();
    if (/^(?:[248]K|HD|FHD|UHD|SD)$/i.test(text)) return text.toUpperCase();
    return '';
  }

  function badgeDuration(value) {
    var text = String(value || '').trim();
    var clock = /^(\d{1,3}):([0-5]\d)(?::([0-5]\d))?$/.exec(text);
    if (clock) return Number(clock[1]) + ':' + clock[2] + (clock[3] ? ':' + clock[3] : '');
    var units = /^(?:(\d+)\s*(?:h|ч)\.?\s*)?(?:(\d+)\s*(?:m|min|мин)\.?\s*)?(?:(\d+)\s*(?:s|sec|сек)\.?)?$/i.exec(text);
    if (!text || !units) return '';
    var seconds = (+units[1] || 0) * 3600 + (+units[2] || 0) * 60 + (+units[3] || 0);
    var h = Math.floor(seconds / 3600),
      m = Math.floor(seconds / 60) % 60;

    function pad(n) { return ('0' + n).slice(-2); }
    return (units[3] === undefined ? '≈' : '') +
      (h ? h + ':' + pad(m) : String(m)) + ':' + pad(seconds % 60);
  }

  function renderCardBadges() {
    var view = this.render(true).querySelector('.card__view');
    if (!view) return;
    if (!Lampa.Storage.field('card_quality')) return;
    var nativeBadge = view.querySelector('.card__quality');
    var item = this.data;
    var live = ['chu', 'bgs', 'runetki'].indexOf(itemSite(item)) !== -1;
    var resolution = badgeResolution(item.quality) || badgeResolution(item.time);
    var duration = live ? '' : badgeDuration(item.time) || badgeDuration(item.quality);
    if (!resolution && !duration) {
      if (live && nativeBadge) nativeBadge.remove();
      return;
    }
    if (nativeBadge) nativeBadge.remove();
    var group = document.createElement('div');
    group.className = 'sisi-card-badges';

    function add(text, label) {
      if (!text) return;
      var badge = document.createElement('span');
      badge.textContent = text;
      badge.setAttribute('aria-label', label + ' ' + text);
      group.appendChild(badge);
    }
    add(resolution, 'Качество');
    add(duration, 'Длительность');
    view.appendChild(group);
  }

  function menuKey(item) {
    if (item.search_all) return 'search';
    if (!item.playlist_url) return 'all';
    return siteFromUrl(item.playlist_url) || item.playlist_url.split('?')[0].split('/').pop();
  }

  function restoreMenuSelection(items) {
    var activity = Lampa.Activity && Lampa.Activity.active && Lampa.Activity.active();
    var last = Lampa.Storage.get(lastSiteKey, '');
    if (activity && activity.component === 'sisi_view_' + Defined.use_api) {
      last = siteFromUrl(activity.url);
    } else if (activity && activity.component === 'sisi_' + Defined.use_api) {
      last = '';
    }
    items.forEach(function(item) {
      var site = siteFromUrl(item.playlist_url);
      item.selected = !!site && !item.quickAction && site === last;
    });
  }

  function menu$2(target, card_data) {
    if (!card_data.bookmark) return;
    var cm = [{
      title: !card_data.bookmark.uid ? 'Добавить в закладки' : 'Удалить из закладок'
    }];

    if (card_data.history_uid) {
      cm.push({
        title: 'Удалить из истории',
        history: true
      });
    }

    if (card_data.related) {
      cm.push({
        title: 'Похожие',
        related: true
      });
    }

    if (card_data.model) {
      cm.push({
        title: escapeHtml(card_data.model.name),
        model: true
      });
    }

    if (Lampa.Platform.is('android') && Lampa.Storage.field('player') !== 'inner') {
      cm.push({
        title: 'Плеер Lampa',
        lampaplayer: true
      });
    }

    Lampa.Select.show({
      title: 'Меню',
      items: cm,
      onSelect: function onSelect(m) {
        if (m.model) {
          Lampa.Activity.push({
            url: Defined.localhost.replace('/sisi', '') + '/' + card_data.model.uri,
            title: 'Модель - ' + card_data.model.name,
            component: 'sisi_view_' + Defined.use_api,
            page: 1
          });
        } else if (m.related) {
          Lampa.Activity.push({
            url: card_data.video + '&related=true',
            title: 'Похожие - ' + card_data.title,
            component: 'sisi_view_' + Defined.use_api,
            page: 1
          });
        } else if (m.history) {
          Api.history(card_data, function(status) {
            Lampa.Noty.show(status ? 'Сохранено' : 'Сервер не сохранил изменение');
          });
          Lampa.Controller.toggle('content');
        } else if (m.lampaplayer) {
          Lampa.Controller.toggle('content');
          play(card_data);
        } else {
          Api.bookmark(card_data, !card_data.bookmark.uid, function(status) {
            Lampa.Noty.show(status ? 'Сохранено' : 'Сервер не сохранил изменение');
          });
          Lampa.Controller.toggle('content');
        }
      },
      onBack: function onBack() {
        Lampa.Controller.toggle('content');
      }
    });
  }

  var Utils = {
    sourceTitle: sourceTitle,
    play: play,
    fixCards: fixCards,
    isVIP: isVIP,
    preview: preview,
    hidePreview: hidePreview,
    menu: menu$2
  };

  function sisiCardHandlers() {
    return {
      onMenu: function (target, card_data) {
        return Utils.menu(target, card_data);
      },
      onEnter: function (card, element) {
        Utils.hidePreview();
        Utils.play(element);
      },
      onFocus: function (target, element) {
        Utils.preview($(target), element);
      }
    };
  }

  function sisiApplyGridParams(target) {
    target.params = target.params || {};
    target.params.items = target.params.items || {};
    target.params.items.mapping = 'grid';
    target.params.items.cols = sisiColumns();
    target.params.items.view = sisiColumns();
    target.params.items.align_left = true;
    return target;
  }

  function mapPlaylistLine(line) {
    var handlers = sisiCardHandlers();

    line.url = line.url || '';
    Utils.fixCards(line.results);
    sisiApplyGridParams(line);
    line.params.items.mapping = 'line';
    var module = Lampa.Maker.module && Lampa.Maker.module('Line');
    if (module && module.remove) line.params.module = module.remove(module.MASK.base, 'More');

    line.results.forEach(function(element) {
      element.source = SISI_SOURCE;
      element.params = {
        style: { name: 'collection' },
        emit: {
          onCreate: renderCardBadges,
          onFocus: function(target) {
            handlers.onFocus(target, element);
          },
          onlyEnter: function(target, data) {
            handlers.onEnter(null, data || element);
          },
          onLong: function(target, data) {
            handlers.onMenu($(target), data || element);
          }
        }
      };
    });

    return Lampa.Utils.addSource(line, SISI_SOURCE);
  }

  function normalizeViewJson(json) {
    json.results = json.list;
    json.total_pages = json.total_pages || 30;
    delete json.list;
    Utils.fixCards(json.results);
    sisiApplyGridParams(json);

    var handlers = sisiCardHandlers();

    json.results.forEach(function (element) {
      element.source = SISI_SOURCE;
      element.params = {
        style: { name: 'collection' },
        emit: {
          onCreate: renderCardBadges,
          onFocus: function (target) {
            handlers.onFocus(target, element);
          },
          onlyEnter: function (target, data) {
            handlers.onEnter(null, data || element);
          },
          onLong: function (target, data) {
            handlers.onMenu($(target), data || element);
          }
        }
      };
    });

    return Lampa.Utils.addSource(json, SISI_SOURCE);
  }

  function processViewMenu(menu) {
    if (!Array.isArray(menu)) return;

    menu.forEach(function (m) {
      var spl = m.title.split(':');
      m.title = spl[0].trim();
      if (spl[1]) m.subtitle = Lampa.Utils.capitalizeFirstLetter(spl[1].trim().replace(/all/i, 'Любой'));

      if (m.submenu) {
        m.submenu.forEach(function (s) {
          s.title = Lampa.Utils.capitalizeFirstLetter(s.title.trim().replace(/all/i, 'Любой'));
        });
      }
    });
  }

  function catalogError(er) {
    if (er && er.sisi_search_empty) return 'По этому запросу ничего не найдено на доступных сайтах.';
    if (typeof er === 'string' && er) return escapeHtml(er.slice(0, 500));
    var code = er && (er.status || er.statusCode);
    if (code) return 'Сервер каталога вернул HTTP ' + code + '. Попробуйте позже или выберите другой сайт.';
    return 'Не удалось получить каталог. Сервер не ответил или вернул пустой список.';
  }

  function sisiShowEmpty(comp, er) {
    var bookmarks = er && er.sisi_bookmarks_empty;
    var descr = bookmarks ?
      'Выберите карточку видео, удерживайте кнопку ОК и нажмите «Добавить в закладки». Чтобы убрать видео, удерживайте ОК на его карточке и выберите «Удалить из закладок».' :
      catalogError(er);

    try {
      comp.params = comp.params || {};
      comp.params.empty = { title: bookmarks ? 'Здесь будут ваши закладки' : er && er.sisi_search_empty ? 'Результаты поиска' : 'Не удалось загрузить каталог', descr: descr };
      if (typeof comp.empty === 'function') {
        // Maker components own the scroll container and their error-screen lifecycle.
        comp.empty(er || {});
        return;
      }
      var empty = new Lampa.Empty(comp.params.empty);
      if (comp.scroll && comp.scroll.append) comp.scroll.append(empty.render(true));
      else comp.render().append(empty.render(true));
      comp.start = empty.start.bind(empty);
      comp.activity.loader(false);
      comp.activity.toggle();
    } catch (error) {
      if (comp.activity) comp.activity.loader(false);
      Lampa.Noty.show(descr);
      Lampa.Controller.toggle('menu');
    }
  }

  function sisiViewFilter(menu, object) {
    if (!menu) return;

    var items = menu.filter(function (m) {
      return !m.search_on;
    });
    var search = menu.find(function (m) {
      return m.search_on;
    });

    if (!search) search = object.params && object.params.sisiSearchStart || object.search_start;
    if (!items.length && !search) return;

    if (search) {
      Lampa.Arrays.insert(items, 0, {
        title: 'Найти',
        onSelect: function onSelect() {
          $('body').addClass('ambience--enable');
          Lampa.Input.edit(
            {
              title: 'Поиск',
              value: '',
              free: true,
              nosave: true
            },
            function (value) {
              $('body').removeClass('ambience--enable');
              Lampa.Controller.toggle('content');

              if (value) {
                searchActivity(value, search.playlist_url, 1, search);
              }
            }
          );
        }
      });
    }

    Lampa.Select.show({
      title: 'Фильтр',
      items: items,
      onBack: function onBack() {
        Lampa.Controller.toggle('content');
      },
      onSelect: function onSelect(a) {
        menu.forEach(function (m) {
          m.selected = m == a;
        });

        if (a.submenu) {
          Lampa.Select.show({
            title: a.title,
            items: a.submenu,
            onBack: function onBack() {
              sisiViewFilter(menu, object);
            },
            onSelect: function onSelect(b) {
              Lampa.Activity.push({
                title: object.title,
                url: b.playlist_url,
                component: 'sisi_view_' + Defined.use_api,
                page: 1
              });
            }
          });
        } else {
          sisiViewFilter(menu, object);
        }
      }
    });
  }

  function suspendSisiActivity() {
    Utils.hidePreview();
  }

  var menu$1;

  function ApiPWA() {
    var _this = this;

    var network = new Lampa.Reguest();
    network.timeout(REQUEST_TIMEOUT);

    this.menu = function(success, error) {
      if (menu$1) return success(menu$1);
      DotNet.invokeMethodAsync("JinEnergy", 'sisi', '').then(function(data) {
        if (data) {
          menu$1 = data;
          success(menu$1);
        } else {
          error(data && data.msg);
        }
      })["catch"](function() {
        console.log('Sisi', 'no load menu');
        error();
      });
    };

    this.view = function(params, success, error) {
      var u = this.account(Lampa.Utils.addUrlComponent(catalogUrl(params), 'pg=' + (params.page || 1)));
      DotNet.invokeMethodAsync("JinEnergy", u.path, u.query).then(function(json) {
        if (json.list) {
          tagSiteItems(json.list, siteFromUrl(params.url));
          success(normalizeViewJson(json));
        } else {
          error();
        }
      })["catch"](function() {
        console.log('Sisi', 'no load', u.path);
        error();
      });
    };

    this.bookmark = function(element, add, call) {
      call(true);
    };

    this.account = function(u, join) {
      if (join) {
        if (!backendUrl(u)) return u;
      }

      var unic_id = Lampa.Storage.get('sisi_unic_id', '');
      var uid = Lampa.Storage.get('lampac_unic_id', '');
      var email = Lampa.Storage.get('account', {}).email;

      if (u.indexOf('box_mac=') == -1) u = Lampa.Utils.addUrlComponent(u, 'box_mac=' + unic_id);

      if (email) {
        if (u.indexOf('account_email=') == -1) u = Lampa.Utils.addUrlComponent(u, 'account_email=' + encodeURIComponent(email));
      }

      if (uid) {
        if (u.indexOf('uid=') == -1) u = Lampa.Utils.addUrlComponent(u, 'uid=' + encodeURIComponent(uid));
      }

      if (u.indexOf('token=') == -1) {
        var token = '{token}';
        if (token != '') u = Lampa.Utils.addUrlComponent(u, 'token={token}');
      }

      if (join) return u;
      return {
        path: u.split('?')[0],
        query: u.split('?')[1]
      };
    };

    this.playlist = function(add_url_query, oncomplite, error, globalSearch) {
      var load = function load() {
        var targets = sisiSearchTargets(menu$1, !!add_url_query && !globalSearch);
        if (!targets.length) return error(add_url_query ? {sisi_search_empty:true} : {});
        var status = new Lampa.Status(targets.length);

        status.onComplite = function(data) {
          var items = [];
          targets.forEach(function(m) {
            if (data[m.playlist_url] && data[m.playlist_url].results.length) items.push(data[m.playlist_url]);
          });
          if (items.length) oncomplite(items);
          else error();
        };

        targets.forEach(function(m, i) {
          var url = m.playlist_url.replace(/[?&]+$/, '');
          if (add_url_query) url = Lampa.Utils.addUrlComponent(url, add_url_query.replace(/^[?&]+/, ''));
          var u = _this.account(url);

          var b = false;
          var w = setTimeout(function() {
            b = true;
            status.error();
          }, 1000 * 8);
          DotNet.invokeMethodAsync("JinEnergy", u.path, u.query).then(function(json) {
            clearTimeout(w);
            if (b) return;

            if (json.list) {
              json.title = Utils.sourceTitle(m.title);
              tagSiteItems(json.list, siteFromUrl(url));
              json.results = json.list;
              json.url = url;
              delete json.list;
              status.append(m.playlist_url, mapPlaylistLine(json));
            } else {
              status.error();
            }
          })["catch"](function() {
            console.log('Sisi', 'no load', u.path);
            clearTimeout(w);
            status.error();
          });
        });
      };

      if (menu$1) load();
      else {
        _this.menu(load, error);
      }
    };

    this.main = function(params, oncomplite, error) {
      var query = params.params && params.params.sisiSearch || params.query;
      this.playlist(query ? '?search=' + encodeURIComponent(query) : '', oncomplite, error);
    };

    this.search = function(params, oncomplite, error) {
      this.playlist('?search=' + encodeURIComponent(params.query), oncomplite, error, true);
    };

    this.qualitys = function(video_url, oncomplite, error) {
      var u = this.account(Lampa.Utils.addUrlComponent(video_url, 'json=true'));
      DotNet.invokeMethodAsync("JinEnergy", u.path, u.query).then(function(data) {
        prepareQualities(video_url, data, oncomplite);
      })["catch"](function(e) {
        console.log('Sisi', 'no load', u.path);
        error();
      });
    };

    this.clear = function() {
      network.clear();
    };
  }

  var ApiPWA$1 = new ApiPWA();

  var menu;

  function ApiHttp() {
    var _this = this;

    var network = new Lampa.Reguest();
    network.timeout(REQUEST_TIMEOUT);

    function catalogRequest(url, success, error) {
      if (backendUrl(url) && settingsRevision)
        url = Lampa.Utils.addUrlComponent(url, '_sisi_rev=' + encodeURIComponent(settingsRevision));
      if (requestDirectCatalog(network, url, false, success, error)) return;
      var site = catalogSite(url);
      var route = catalogRouteKey(site);
      network.silent(url, function(data) {
        if (route === catalogRouteKey(site) && data && Array.isArray(data.list)) noteCatalog(site, true);
        success(data);
      }, function(failure) {
        if (route === catalogRouteKey(site) && failure && failure.status) noteCatalog(site, false);
        error(failure);
      });
    }

    this.checkCatalog = function(url, done) {
      catalogRequest(this.account(Lampa.Utils.addUrlComponent(url, 'pg=1')),
        function(data) { done(!!(data && Array.isArray(data.list))); },
        function() { done(false); });
    };

    this.menu = function(success, error) {
      if (menu) return success(menu);
      var url = this.account(Defined.localhost);
      url = Lampa.Utils.addUrlComponent(url, 'rchtype=' + encodeURIComponent(rchType()));
      network.silent(url, function(data) {
        if (data.channels) {
          menu = data.channels;
          success(menu);
        } else {
          error(data.msg);
        }
      }, error);
    };

    this.view = function(params, success, error, waiting_rch) {
      var u = Lampa.Utils.addUrlComponent(catalogUrl(params), 'pg=' + (params.page || 1));
      catalogRequest(this.account(u), function(json) {
        if (json.rch) {
          if (waiting_rch) {
            error();
            return;
          }
          rchRun(json, function() {
            _this.view(params, success, error, true);
          });
        } else if (json.accsdb) {
          error();
          Lampa.Noty.show(escapeHtml(json.denymsg || json.msg), { style: 'error', time: 8000 });
        } else if (json.list) {
          tagSiteItems(json.list, siteFromUrl(params.url));
          success(normalizeViewJson(json));
        } else {
          error();
        }
      }, error);
    };

    this.bookmark = function(element, add, call) {
      var u = Defined.localhost + '/bookmark/' + (add ? 'add' : 'remove?id=' + element.bookmark.uid);
      network.silent(this.account(u), function(e) {
        call(true);
      }, function() {
        call(false);
      }, JSON.stringify(element), {
        headers: {
          'Content-Type': 'application/json'
        }
      });
    };

    this.history = function(element, call) {
      var u = Defined.localhost + '/history/remove?id=' + element.history_uid;
      network.silent(this.account(u), function(e) {
        call(true);
      }, function() {
        call(false);
      });
    };

    this.account = function(u) {
      if (!backendUrl(u)) return u;
      u = u.replace(/[?&]+$/, '');

      var unic_id = Lampa.Storage.get('sisi_unic_id', '');
      var uid = Lampa.Storage.get('lampac_unic_id', '');
      var email = Lampa.Storage.get('account', {}).email;

      if (u.indexOf('box_mac=') === -1)
        u = Lampa.Utils.addUrlComponent(u, 'box_mac=' + encodeURIComponent(unic_id));

      if (email) {
        if (u.indexOf('account_email=') === -1)
          u = Lampa.Utils.addUrlComponent(u, 'account_email=' + encodeURIComponent(email));
      }

      if (uid) {
        if (u.indexOf('uid=') === -1)
          u = Lampa.Utils.addUrlComponent(u, 'uid=' + encodeURIComponent(uid));
      }

      if (u.indexOf('token=') === -1) {
        var token = '{token}';
        if (token != '') u = Lampa.Utils.addUrlComponent(u, 'token={token}');
      }

      var profile_id = Lampa.Storage.get('lampac_profile_id', '');
      if (profile_id != '') u = Lampa.Utils.addUrlComponent(u, 'profile_id=' + encodeURIComponent(profile_id));

      if (u.indexOf('nws_id=') === -1) {
        var nws_id = Lampa.Storage.get('lampac_nws_id', '');
        if (nws_id) u = Lampa.Utils.addUrlComponent(u, 'nws_id=' + encodeURIComponent(nws_id));
      }

      return u;
    };

    this.playlist = function(add_url_query, oncomplite, error, globalSearch) {
      var load = function load() {
        var targets = sisiSearchTargets(menu, !!add_url_query && !globalSearch);
        if (!targets.length) return error(add_url_query ? { sisi_search_empty: true } : {});
        var status = new Lampa.Status(targets.length);
        var responses = 0;
        var failures = [];

        status.onComplite = function(data) {
          var items = [];
          targets.forEach(function(m) {
            if (data[m.playlist_url] && data[m.playlist_url].results.length) items.push(data[m.playlist_url]);
          });
          if (items.length) oncomplite(items);
          else error(add_url_query && responses ? { sisi_search_empty: true } : failures[0]);
        };

        targets.forEach(function(m) {
          function loadThis(retried) {
            var baseUrl = m.playlist_url.replace(/[?&]+$/, '');
            var requestUrl = add_url_query ? Lampa.Utils.addUrlComponent(baseUrl, add_url_query.replace(/^[?&]+/, '')) : baseUrl;
            catalogRequest(_this.account(requestUrl), function(json) {
              if (json.rch) {
                if (retried) return status.error();
                return rchRun(json, function() { loadThis(true); });
              }
              if (json.accsdb) {
                status.error();
                Lampa.Noty.show(escapeHtml(json.denymsg || json.msg), { style: 'error', time: 8000 });
              } else if (json.list) {
                responses++;
                json.title = Utils.sourceTitle(m.title);
                tagSiteItems(json.list, siteFromUrl(m.playlist_url));
                json.results = json.list;
                json.url = requestUrl;
                delete json.list;
                status.append(m.playlist_url, mapPlaylistLine(json));
              } else {
                status.error();
              }
            }, function(failure) {
              failures.push(failure);
              status.error();
            });
          }

          loadThis();
        });
      };

      if (menu) load();
      else {
        _this.menu(load, error);
      }
    };

    this.main = function(params, oncomplite, error) {
      var query = params.params && params.params.sisiSearch || params.query;
      this.playlist(query ? '?search=' + encodeURIComponent(query) : '', oncomplite, error);
    };

    this.search = function(params, oncomplite, error) {
      this.playlist('?search=' + encodeURIComponent(params.query), oncomplite, error, true);
    };

    this.qualitys = function(video_url, oncomplite, error, waiting_rch) {
      var lookup = this.account(Lampa.Utils.addUrlComponent(video_url, 'json=true'));
      if (backendUrl(lookup) && settingsRevision)
        lookup = Lampa.Utils.addUrlComponent(lookup, '_sisi_rev=' + encodeURIComponent(settingsRevision));
      if (lookup.indexOf(backendOrigin + '/chu/potok?') === 0) {
        lookup = Lampa.Utils.addUrlComponent(lookup, '_sisi_live=' + Date.now() + '-' + Math.random().toString(36).slice(2));
      }
      network.silent(lookup, function(json) {
        if (json.rch) {
          if (waiting_rch) {
            error();
            return;
          }
          rchRun(json, function() {
            _this.qualitys(video_url, oncomplite, error, true);
          });
        } else if (json.accsdb) {
          error();
          Lampa.Noty.show(escapeHtml(json.denymsg || json.msg), { style: 'error', time: 8000 });
        } else {
          prepareQualities(video_url, json, oncomplite);
        }
      }, error);
    };

    this.clear = function() {
      network.clear();
    };
  }

  var ApiHttp$1 = new ApiHttp();

  var Api = ApiHttp$1; //Defined.use_api == 'pwa' ? ApiPWA$1 : ApiHttp$1;

  // Lampa persists top-level Activity properties, but leaves params in memory.
  function searchActivity(query, url, page, start) {
    var parts = (url || '').split('?');
    var filters = parts.slice(1).join('?').split('&').filter(function(param) {
      return param && !/^search=/i.test(param);
    });
    Lampa.Activity.push({
      url: parts[0] + (filters.length ? '?' + filters.join('&') : ''),
      title: 'Поиск',
      component: (url ? 'sisi_view_' : 'sisi_') + Defined.use_api,
      params: {sisiSearch: query, sisiSearchStart: start},
      page: page
    });
  }

  function catalogUrl(activity) {
    var query = activity.params && activity.params.sisiSearch;
    return query ? Lampa.Utils.addUrlComponent(activity.url, 'search=' + encodeURIComponent(query)) : activity.url;
  }

  function openSisiSearch() {
    var previous = Lampa.Controller.enabled().name;
    Lampa.Input.edit({ title: 'Поиск по всем сайтам', value: '', free: true, nosave: true }, function(value) {
      var query = String(value || '').replace(/^\s+|\s+$/g, '');
      if (!query) return Lampa.Controller.toggle(previous);
      searchActivity(query, '', 1);
    });
  }

  function sisiSearchTargets(items, searching) {
    if (!searching) return items;
    return items.filter(function(item) {
      var id = siteFromUrl(item.playlist_url);
      return !!id && ['bgs', 'runetki', 'chu'].indexOf(id) === -1;
    });
  }

  // Each provider remains one horizontal row; only Right at its end fetches a page.
  function wireSisiLine(line, data) {
    var page = 1,
      loading = false,
      dead = false,
      ended = false;

    function key(item) { return item.video || item.id || item.url || item.picture; }

    function fit() {
      var viewport = line.scroll.render(true),
        width = viewport.clientWidth;
      if (!width) return;
      line.items.forEach(function(item) {
        var node = item.render(true);
        node.style.width = Math.max(100, Math.floor(width / sisiColumns()) - 16) + 'px';
        node.style.flexShrink = '0';
      });
    }

    function reveal() {
      var start = line.items.length;
      data.results.slice(start, start + sisiColumns()).forEach(function(item) { line.emit('createAndAppend', item); });
      fit();
      if (Lampa.Layer && Lampa.Layer.visible) Lampa.Layer.visible(line.scroll.render(true));
    }

    function focusNext(index) {
      if (!dead && Lampa.Controller.own(line) && line.items[index]) {
        Lampa.Controller.collectionSet(line.scroll.render(true));
        Lampa.Controller.collectionFocus(line.items[index].render(true), line.scroll.render(true));
      }
    }

    function next() {
      if (dead || loading || ended || !data.url) return;
      if (data.total_pages && page >= data.total_pages) { ended = true; return; }
      loading = true;
      Api.view({ url: data.url, page: page + 1 }, function(json) {
        loading = false;
        if (dead) return;
        page++;
        var seen = {};
        data.results.forEach(function(item) { seen[key(item)] = true; });
        var fresh = (json.results || []).filter(function(item) { var id = key(item); if (seen[id]) return false;
          seen[id] = true; return true; });
        if (json.total_pages) data.total_pages = json.total_pages;
        if (!fresh.length) { ended = true; return; }
        var start = line.items.length;
        mapPlaylistLine({ results: fresh });
        Array.prototype.push.apply(data.results, fresh);
        reveal();
        focusNext(start);
      }, function(error) {
        loading = false;
        if (!dead) Lampa.Noty.show(catalogError(error));
      });
    }
    line.use({
      onController: function(controller) {
        fit();
        var right = controller.right;
        controller.right = function() {
          if (line.active < line.items.length - 1) return right.apply(controller, arguments);
          if (line.items.length < data.results.length) {
            var index = line.items.length;
            reveal();
            focusNext(index);
          } else next();
        };
      },
      onVisible: fit,
      onPush: fit,
      onMore: next,
      onDestroy: function() { dead = true; }
    });
  }

  function Sisi(object) {
    var comp = Lampa.Maker.make('Main', object);

    comp.use({
      onCreate: function() {
        Api.main(
          object,
          function(data) {
            this.build(Lampa.Utils.addSource(data, SISI_SOURCE));
          }.bind(this),
          function(er) {
            sisiShowEmpty(this, er);
          }.bind(this)
        );
      },
      onInstance: function(line, data) {
        wireSisiLine(line, data);
      },
      onPause: suspendSisiActivity,
      onStop: suspendSisiActivity,
      onDestroy: suspendSisiActivity
    });

    return comp;
  }

  function View(object) {
    sisiApplyGridParams(object);

    var menu;
    var comp = Lampa.Maker.make('Category', object, function(module) {
      return module.toggle(module.MASK.base, 'Pagination');
    });

    comp.filter = function() {
      sisiViewFilter(menu, object);
    };

    comp.use({
      onCreate: function() {
        Api.view(
          object,
          function(data) {

            if (!data.results.length && /[?&]search=/.test(catalogUrl(object)))
              return sisiShowEmpty(this, { sisi_search_empty: true });
            if (!data.results.length && /\/bookmarks(?:\?|$)/.test(object.url)) {
              return sisiShowEmpty(this, { sisi_bookmarks_empty: true });
            }
            menu = data.menu;
            processViewMenu(menu);
            this.build(data);
          }.bind(this),
          function(er) {
            sisiShowEmpty(this, er);
          }.bind(this)
        );
      },
      onNext: function(resolve, reject) {
        Api.view(object, resolve, reject);
      },
      onRight: function() {
        comp.filter();
      },
      onPause: suspendSisiActivity,
      onStop: suspendSisiActivity,
      onDestroy: suspendSisiActivity
    });

    return comp;
  }

  var Search = {
    title: 'Клубничка',
    search: function search(params, oncomplite) {
      network.timeout(REQUEST_TIMEOUT);
      network.silent(
        ApiHttp$1.account(backendOrigin + '/rch/check/connected'),
        function (json) {
          if (json.rch) {
            rchRun(json, function () {
              Api.search(params, function (data) {
                oncomplite(Lampa.Utils.addSource(data, SISI_SOURCE));
              }, function() { oncomplite([]); });
            });
          } else {
            Api.search(params, function (data) {
              oncomplite(Lampa.Utils.addSource(data, SISI_SOURCE));
            }, function() { oncomplite([]); });
          }
        },
        function () {
          oncomplite([]);
        }
      );
    },
    onCancel: function onCancel() {
      Api.clear();
    },
    params: {
      lazy: true,
      align_left: true
    },
    onMore: function onMore(params, close) {
      close();
      searchActivity(params.query, params.data.url, 2);
    },
    onSelect: function onSelect(params, close) {
      Utils.play(params.element);
    }
  };


  // ── UI assets: CSS + HTML fragments ──
  function sisiCssHtml() {
    return [
      '<style>',
      "@charset 'UTF-8';",
      '.sisi-card-badges{position:absolute;bottom:.45em;right:.45em;display:flex;gap:.25em;z-index:2;pointer-events:none;}',
      '.sisi-card-badges span{font-size:.85em;font-weight:600;background:rgba(0,0,0,.83);color:white;border-radius:.22em;padding:.14em .35em;white-space:nowrap;}',
      '.sisi-catalog-available .selectbox-item__subtitle::before,.sisi-catalog-unavailable .selectbox-item__subtitle::before,.sisi-catalog-unknown .selectbox-item__subtitle::before{content:"";display:inline-block;inline-size:.55em;block-size:.55em;margin-inline-end:.5em;border-radius:50%;vertical-align:.08em;background:#9299a4;}',
      '.sisi-catalog-available .selectbox-item__subtitle::before{background:#59df98;}',
      '.sisi-catalog-unavailable .selectbox-item__subtitle::before{background:#ff868a;}',
      '.selectbox-item.focus[class*="sisi-catalog-"] .selectbox-item__subtitle::before{box-shadow:0 0 0 1px currentColor;}',
      '.sisi-quick-action{background:rgba(150,150,160,.16);margin-block:.25em;margin-inline:1em;padding:.85em 1em;border-radius:.55em;border:1px solid currentColor;}',
      '.sisi-quick-action .selectbox-item__title{font-weight:600;}',
      '.sisi-quick-action.focus{outline:2px solid currentColor;outline-offset:-2px;}',
      '.sisi-route-unavailable .selectbox-item__title,.sisi-route-unavailable .selectbox-item__subtitle{opacity:.72;}',
      '.sisi-route-unavailable.focus .selectbox-item__subtitle{opacity:.9;}',
      '/* ── card video preview ── */',
      '.sisi-video-preview {',
      '  position: absolute;',
      '  width: 100%;',
      '  height: 100%;',
      '  left: 0;',
      '  top: 0;',
      '  overflow: hidden;',
      '  border-radius: 1em;',
      '}',
      '.sisi-video-preview video {',
      '  position: absolute;',
      '  width: 100%;',
      '  height: 100%;',
      '  left: 0;',
      '  top: 0;',
      '  object-fit: cover;',
      '}',
      '/* ── menu PWA badge ── */',
      '.sisi-menu-pwa-badge {',
      '  position: absolute;',
      '  right: -0.3em;',
      '  bottom: -0.5em;',
      '  color: #fff;',
      '  padding: 0.2em 0.4em;',
      '  font-size: 0.6em;',
      '  border-radius: 0.5em;',
      '  font-weight: 900;',
      '  text-transform: uppercase;',
      '}',
      '</style>'
    ].join('\n');
  }

  var SISI_ICON_SVG = [
    '<svg width="200" height="243" viewBox="0 0 200 243" fill="none" xmlns="http://www.w3.org/2000/svg">',
    '  <path d="M187.714 130.727C206.862 90.1515 158.991 64.2019 100.983 64.2019C42.9759 64.2019 -4.33044 91.5669 10.875 130.727C26.0805 169.888 63.2501 235.469 100.983 234.997C138.716 234.526 168.566 171.303 187.714 130.727Z" stroke="currentColor" stroke-width="15"/>',
    '  <path d="M102.11 62.3146C109.995 39.6677 127.46 28.816 169.692 24.0979C172.514 56.1811 135.338 64.2018 102.11 62.3146Z" stroke="currentColor" stroke-width="15"/>',
    '  <path d="M90.8467 62.7863C90.2285 34.5178 66.0667 25.0419 31.7127 33.063C28.8904 65.1461 68.8826 62.7863 90.8467 62.7863Z" stroke="currentColor" stroke-width="15"/>',
    '  <path d="M100.421 58.5402C115.627 39.6677 127.447 13.7181 85.2149 9C82.3926 41.0832 83.5258 35.4214 100.421 58.5402Z" stroke="currentColor" stroke-width="15"/>',
    '  <rect x="39.0341" y="98.644" width="19.1481" height="30.1959" rx="9.57407" fill="currentColor"/>',
    '  <rect x="90.8467" y="92.0388" width="19.1481" height="30.1959" rx="9.57407" fill="currentColor"/>',
    '  <rect x="140.407" y="98.644" width="19.1481" height="30.1959" rx="9.57407" fill="currentColor"/>',
    '  <rect x="116.753" y="139.22" width="19.1481" height="30.1959" rx="9.57407" fill="currentColor"/>',
    '  <rect x="64.9404" y="139.22" width="19.1481" height="30.1959" rx="9.57407" fill="currentColor"/>',
    '  <rect x="93.0994" y="176.021" width="19.1481" height="30.1959" rx="9.57407" fill="currentColor"/>',
    '</svg>'
  ].join('\n');

  var SISI_FILTER_BUTTON = [
    '<div class="head__action head__settings selector">',
    '  <svg height="36" viewBox="0 0 38 36" fill="none" xmlns="http://www.w3.org/2000/svg">',
    '    <rect x="1.5" y="1.5" width="35" height="33" rx="1.5" stroke="currentColor" stroke-width="3"></rect>',
    '    <rect x="7" y="8" width="24" height="3" rx="1.5" fill="currentColor"></rect>',
    '    <rect x="7" y="16" width="24" height="3" rx="1.5" fill="currentColor"></rect>',
    '    <rect x="7" y="25" width="24" height="3" rx="1.5" fill="currentColor"></rect>',
    '    <circle cx="13.5" cy="17.5" r="3.5" fill="currentColor"></circle>',
    '    <circle cx="23.5" cy="26.5" r="3.5" fill="currentColor"></circle>',
    '    <circle cx="21.5" cy="9.5" r="3.5" fill="currentColor"></circle>',
    '  </svg>',
    '</div>'
  ].join('\n');

  function sisiMenuItemHtml(title) {
    return [
      '<li class="menu__item selector" data-action="sisi">',
      '  <div class="menu__ico">',
      '    ' + SISI_ICON_SVG,
      '  </div>',
      '  <div class="menu__text">' + title + '</div>',
      '</li>'
    ].join('\n');
  }

  function sisiModalHtml(text, boxMac) {
    return [
      '<div class="about">',
      '  <div>' + escapeHtml(text || 'Добавьте идентификатор устройства в init.conf') + '</div>',
      '  <div class="about__contacts">',
      '    <div>',
      '      <small>unic_id</small><br>',
      '      ' + escapeHtml(luid),
      '    </div>',
      '    <div>',
      '      <small>box_mac</small><br>',
      '      ' + escapeHtml(boxMac),
      '    </div>',
      '  </div>',
      '</div>'
    ].join('\n');
  }

  function injectSisiAssets() {
    if (window.sisi_assets_injected) return;
    window.sisi_assets_injected = true;
    $('body').append(sisiCssHtml());
  }


  function startPlugin() {
    injectSisiAssets();
    window['plugin_sisi_' + Defined.use_api + '_ready'] = true;
    var unic_id = Lampa.Storage.get('sisi_unic_id', '');

    if (!unic_id) {
      unic_id = Lampa.Utils.uid(8).toLowerCase();
      Lampa.Storage.set('sisi_unic_id', unic_id);
    }

    Lampa.Component.add('sisi_' + Defined.use_api, Sisi);
    Lampa.Component.add('sisi_view_' + Defined.use_api, View);
    // addSourceSearch();
    Lampa.Search.addSource(Search);

    function addFilter() {
      var activi;
      var timer;
      var button;

      function openFilter() {
        if (!activi) return;
        var comp = activi.activity.component;
        if (comp && typeof comp.filter === 'function') comp.filter();
      }

      var filterSvg = SISI_FILTER_BUTTON.match(/<svg[\s\S]*<\/svg>/);
      button = Lampa.Head.addIcon(filterSvg ? filterSvg[0] : '', openFilter);
      button.addClass('head__settings');
      button.hide();

      Lampa.Listener.follow('activity', function(e) {
        if (e.type == 'start') activi = e.object;
        clearTimeout(timer);
        timer = setTimeout(function() {
          if (activi) {
            if (activi.component !== 'sisi_view_' + Defined.use_api) {
              button.hide();
              activi = false;
            }
          }
        }, 1000);

        if (e.type == 'start' && e.component == 'sisi_view_' + Defined.use_api) {
          button.show();
          activi = e.object;
        }
      });
    }

    function addSettings() {
      if (window.sisi_add_param_ready) return;
      window.sisi_add_param_ready = true;
      Lampa.SettingsApi.addComponent({
        component: 'sisi',
        name: Lampa.Lang.translate('lampac_sisiname'),
        icon: SISI_ICON_SVG
      });
      registerSisiPreferences();
      Lampa.SettingsApi.addParam({
        component: 'sisi',
        param: {
          name: 'sisi_preview',
          type: 'trigger',
          values: '',
          "default": true
        },
        field: {
          name: 'Предпросмотр',
          description: 'Показывать предпросмотр при наведение на карточку'
        },
        onRender: function onRender(item) {}
      });
      if ({historySave}) Lampa.SettingsApi.addParam({
        component: 'sisi',
        param: {
          name: 'sisi_history',
          type: 'trigger',
          values: '',
          "default": true
        },
        field: {
          name: 'История',
          description: 'Сохранять историю просмотров'
        },
        onRender: function onRender(item) {}
      });
    }

    function add() {
      var button = $(sisiMenuItemHtml(Lampa.Lang.translate('lampac_sisiname')));

      if (Defined.use_api == 'pwa') {
        var pw = $('<div class="sisi-menu-pwa-badge">p</div>');
        button.find('.menu__ico').css('position', 'relative').append(pw);
      }

      button.on('hover:enter', function() {
        function showSites() {
          Api.menu(function(data) {
            ensureSiteSettings(function() { showSourceMenu(data); });
          }, function(error) {
            if (typeof error === 'string') modal(error);
            else Lampa.Noty.show(catalogError(error));
          });
        }
        if (Lampa.ParentalControl && Lampa.ParentalControl.query)
          Lampa.ParentalControl.query(showSites, function() {});
        else showSites();
      });
      $('.menu .menu__list').eq(0).append(button);
    }

    function init() {
      if (window.lampa_settings.sisi_app) {
        Api.menu(function (data) {
          data.forEach(function (a) {
            a.title = Utils.sourceTitle(a.title);

            Lampa.Menu.addButton('<img src="./img/icons/settings/more.svg">', a.title, function () {
              if (a.playlist_url) {
                Lampa.Activity.push({
                  url: a.playlist_url,
                  title: a.title,
                  component: 'sisi_view_' + Defined.use_api,
                  page: 1
                });
              } else {
                Lampa.Activity.push({
                  url: '',
                  title: Lampa.Lang.translate('lampac_sisiname'),
                  component: 'sisi_' + Defined.use_api,
                  page: 1
                });
              }
            });
          });
        });
      } else {
        add();
      }

      addFilter();
      addSettings();
    }

    if (window.appready) init();
    else {
      Lampa.Listener.follow('app', function(e) {
        if (e.type == 'ready') init();
      });
    }
  }

  if (!window['plugin_sisi_' + Defined.use_api + '_ready']) {
    startPlugin();
  }

})();
