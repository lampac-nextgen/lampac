(function(){
  var appState = { profiles: [], routes: [], smart: {}, canvas: {} };
  var bindings = [];
  var providers = [];
  var statusInfo = {};
  var generatedConfig = '';
  var selectedNodeId = null;
  var zoom = 1, panX = 24, panY = 24;
  var dragState = null;
  var wireDraft = null;
  var panState = null;

  function toast(msg, isErr) {
    var el = document.getElementById('toast');
    el.textContent = msg;
    el.style.borderColor = isErr ? 'var(--red)' : 'var(--accent)';
    el.classList.add('show');
    clearTimeout(el._t);
    el._t = setTimeout(function(){ el.classList.remove('show'); }, 3200);
  }

  async function api(url, method, body) {
    var opts = { method: method || 'GET', headers: {} };
    if (body !== undefined) {
      opts.headers['Content-Type'] = 'application/json';
      opts.body = JSON.stringify(body);
    }
    var r = await fetch(url, opts);
    var data = await r.json();
    if (!r.ok) throw new Error(data.error || ('HTTP ' + r.status));
    return data;
  }

  function esc(s) {
    return String(s == null ? '' : s).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');
  }

  // Tabs
  document.querySelectorAll('.tab').forEach(function(btn){
    btn.addEventListener('click', function(){
      document.querySelectorAll('.tab').forEach(function(b){ b.classList.remove('active'); });
      document.querySelectorAll('.view').forEach(function(v){ v.classList.remove('active'); });
      btn.classList.add('active');
      document.getElementById('view-' + btn.dataset.tab).classList.add('active');
      if (btn.dataset.tab === 'logs') loadLogs();
      if (btn.dataset.tab === 'configs') syncTextEditors();
      if (btn.dataset.tab === 'flow') renderCanvas();
    });
  });

  async function loadOverview() {
    try {
      var data = await api('/singbox/api/overview');
      appState = data.state || appState;
      bindings = data.bindings || [];
      providers = data.providers || [];
      statusInfo = data.status || {};
      generatedConfig = data.generatedConfig || '';
      renderAll();
    } catch (e) {
      toast('Ошибка загрузки: ' + e.message, true);
    }
  }

  function renderAll() {
    renderStatus();
    renderCanvas();
    renderProfiles();
    renderSmartPolicy();
    renderBindings();
    syncTextEditors();
    if (selectedNodeId) renderInspector(selectedNodeId);
  }

  function renderStatus() {
    var dot = document.getElementById('status-dot');
    var pill = document.getElementById('status-pill');
    dot.className = 'brand-dot' + (statusInfo.running ? ' on' : '');
    if (statusInfo.running) {
      var modeLabel = statusInfo.mode === 'external'
        ? 'External sing-box'
        : (statusInfo.processRunning ? ('PID ' + statusInfo.pid) : (statusInfo.mode || 'Standby'));
      var ka = statusInfo.keepalive || {};
      var kaLabel = ka.enabled ? (' · KA ' + (ka.unhealthy && ka.unhealthy.length ? (ka.unhealthy.length + ' down') : 'ok')) : '';
      pill.textContent = modeLabel + ' · :' + statusInfo.routerPort + kaLabel;
    } else {
      pill.textContent = statusInfo.lastError ? ('Stopped: ' + statusInfo.lastError) : 'Stopped';
    }
  }

  // === Visual Flow Graph (n8n-style) ===
  function ensureNodePositions() {
    appState.canvas = appState.canvas || {};
    var sy = 70;
    appState.routes.forEach(function(r){
      var key = 'rule:' + r.id;
      if (!appState.canvas[key]) appState.canvas[key] = { x: 40, y: sy };
      sy += 120;
    });
    if (!appState.canvas['smart']) appState.canvas['smart'] = { x: 380, y: Math.max(120, Math.min(240, sy / 2)) };
    var oy = 60;
    if (!appState.canvas['out:direct']) appState.canvas['out:direct'] = { x: 740, y: oy };
    oy += 115;
    appState.profiles.forEach(function(p){
      var key = 'out:' + p.id;
      if (!appState.canvas[key]) appState.canvas[key] = { x: 740, y: oy };
      oy += 115;
    });
  }

  function autoLayout() {
    appState.canvas = {};
    ensureNodePositions();
    renderCanvas();
    saveCanvasPositions();
  }

  function applyStageTransform() {
    var st = document.getElementById('canvas-stage');
    st.style.transform = 'translate(' + panX + 'px,' + panY + 'px) scale(' + zoom + ')';
  }

  function getNodeList() {
    ensureNodePositions();
    var nodes = [];
    appState.routes.forEach(function(r){
      nodes.push({
        id: 'rule:' + r.id,
        kind: 'source',
        title: r.pattern || '(без шаблона)',
        badge: r.matchType,
        disabled: !r.enabled,
        metaLeft: 'Режим: ' + r.mode,
        metaRight: r.proxyStreams ? 'HTTP + Stream' : 'HTTP',
        hasIn: false,
        hasOut: true,
        data: r
      });
    });

    nodes.push({
      id: 'smart',
      kind: 'smart',
      title: 'Smart Router',
      badge: appState.smart.globalSmartMode ? 'GLOBAL' : 'AUTO',
      disabled: !appState.smart.enable,
      metaLeft: 'Direct: ' + (appState.smart.includeDirect ? 'ON' : 'OFF'),
      metaRight: 'Geo-404: ' + (appState.smart.comparative404Detection ? 'ON' : 'OFF'),
      hasIn: true,
      hasOut: true,
      data: appState.smart
    });

    nodes.push({
      id: 'out:direct',
      kind: 'direct',
      title: 'Direct (без VPN)',
      badge: 'DIRECT',
      disabled: false,
      metaLeft: 'Локальный выход',
      metaRight: appState.smart.preferDirect ? 'Приоритет' : 'Опция',
      hasIn: true,
      hasOut: false,
      data: { id: 'direct' }
    });

    appState.profiles.forEach(function(p){
      var srv = (p.outbound && p.outbound.server) ? (p.outbound.server + ':' + (p.outbound.server_port || '')) : 'custom';
      nodes.push({
        id: 'out:' + p.id,
        kind: 'outbound',
        title: p.name || p.id,
        badge: p.protocol || 'vpn',
        disabled: !p.enabled,
        metaLeft: srv,
        metaRight: p.lastPingMs != null ? (p.lastPingMs + ' ms') : (p.lastError ? 'error' : '—'),
        hasIn: true,
        hasOut: false,
        data: p
      });
    });

    return nodes;
  }

  function getEdgeList() {
    var edges = [];
    appState.routes.forEach(function(r){
      if (!r.enabled) return;
      var from = 'rule:' + r.id;
      if (r.mode === 'smart')
        edges.push({ id: 'r:' + r.id + ':smart', from: from, to: 'smart', cls: 'edge-smart', kind: 'rule', ruleId: r.id });
      else if (r.mode === 'direct')
        edges.push({ id: 'r:' + r.id + ':direct', from: from, to: 'out:direct', cls: 'edge-direct', kind: 'rule', ruleId: r.id });
      else if (r.mode === 'outbound' && r.outboundId)
        edges.push({ id: 'r:' + r.id + ':' + r.outboundId, from: from, to: 'out:' + r.outboundId, cls: 'edge-pinned', kind: 'rule', ruleId: r.id });
    });

    if (appState.smart.enable) {
      if (appState.smart.includeDirect)
        edges.push({ id: 'smart:direct', from: 'smart', to: 'out:direct', cls: 'edge-direct', kind: 'smart-direct' });
      appState.profiles.forEach(function(p){
        if (p.enabled)
          edges.push({ id: 'smart:' + p.id, from: 'smart', to: 'out:' + p.id, cls: 'edge-pool', kind: 'smart-vpn', profileId: p.id });
      });
    }
    return edges;
  }

  function bezierPath(x1, y1, x2, y2) {
    var dx = Math.max(60, Math.abs(x2 - x1) * 0.52);
    return 'M' + x1 + ',' + y1 + ' C' + (x1 + dx) + ',' + y1 + ' ' + (x2 - dx) + ',' + y2 + ' ' + x2 + ',' + y2;
  }

  function renderEdges() {
    var svg = document.getElementById('edges-svg');
    var edges = getEdgeList();
    var out = '';
    edges.forEach(function(e){
      var a = appState.canvas[e.from];
      var b = appState.canvas[e.to];
      if (!a || !b) return;
      var elA = document.querySelector('[data-node-id="' + CSS.escape(e.from) + '"]');
      var elB = document.querySelector('[data-node-id="' + CSS.escape(e.to) + '"]');
      var hA = elA ? elA.offsetHeight : 82;
      var hB = elB ? elB.offsetHeight : 82;
      var wA = elA ? elA.offsetWidth : 232;
      var d = bezierPath(a.x + wA, a.y + hA / 2, b.x, b.y + hB / 2);
      out += '<path class="edge-path ' + e.cls + '" data-edge-id="' + esc(e.id) + '" data-edge-kind="' + esc(e.kind) + '" data-rule-id="' + esc(e.ruleId || '') + '" data-profile-id="' + esc(e.profileId || '') + '" d="' + d + '" />';
    });
    if (wireDraft) {
      out += '<path class="edge-draft" d="' + bezierPath(wireDraft.x1, wireDraft.y1, wireDraft.x2, wireDraft.y2) + '" />';
    }
    svg.innerHTML = out;
    svg.querySelectorAll('.edge-path').forEach(function(p){
      p.addEventListener('click', function(ev){
        ev.stopPropagation();
        var kind = p.dataset.edgeKind;
        if (kind === 'rule') {
          var r = appState.routes.find(function(x){ return x.id === p.dataset.ruleId; });
          if (r) { r.mode = 'direct'; r.outboundId = null; renderCanvas(); toast('Связь сброшена на direct (нажмите «Сохранить»)'); }
        } else if (kind === 'smart-direct') {
          appState.smart.includeDirect = false;
          renderAll();
          toast('Direct исключён из Smart Router');
        } else if (kind === 'smart-vpn') {
          var pr = appState.profiles.find(function(x){ return x.id === p.dataset.profileId; });
          if (pr) { pr.enabled = false; renderAll(); toast(pr.name + ' выключен'); }
        }
      });
    });
  }

  function renderCanvas() {
    applyStageTransform();
    var layer = document.getElementById('nodes-layer');
    var nodes = getNodeList();
    layer.innerHTML = '';

    nodes.forEach(function(n){
      var pos = appState.canvas[n.id] || { x: 40, y: 40 };
      var div = document.createElement('div');
      div.className = 'node node-' + n.kind + (n.disabled ? ' disabled' : '') + (selectedNodeId === n.id ? ' selected' : '');
      div.dataset.nodeId = n.id;
      div.style.left = pos.x + 'px';
      div.style.top = pos.y + 'px';

      var html = '<div class="node-head"><span>' + esc(n.title) + '</span><span class="node-badge">' + esc(n.badge) + '</span></div>';
      html += '<div class="node-body"><div class="node-meta"><span>' + esc(n.metaLeft) + '</span><span>' + esc(n.metaRight) + '</span></div></div>';
      if (n.hasIn) html += '<div class="port port-in" data-port="in" data-node-id="' + esc(n.id) + '" title="Вход"></div>';
      if (n.hasOut) html += '<div class="port port-out" data-port="out" data-node-id="' + esc(n.id) + '" title="Тяните к цели"></div>';
      div.innerHTML = html;

      div.addEventListener('mousedown', function(ev){
        if (ev.target.classList.contains('port')) return;
        ev.stopPropagation();
        selectedNodeId = n.id;
        renderInspector(n.id);
        document.querySelectorAll('.node').forEach(function(el){ el.classList.toggle('selected', el.dataset.nodeId === n.id); });
        dragState = {
          nodeId: n.id,
          startX: ev.clientX,
          startY: ev.clientY,
          origX: pos.x,
          origY: pos.y,
          moved: false
        };
      });

      var outPort = div.querySelector('.port-out');
      if (outPort) {
        outPort.addEventListener('mousedown', function(ev){
          ev.stopPropagation();
          var x1 = pos.x + div.offsetWidth;
          var y1 = pos.y + div.offsetHeight / 2;
          wireDraft = { from: n.id, x1: x1, y1: y1, x2: x1, y2: y1 };
          renderEdges();
        });
      }

      var inPort = div.querySelector('.port-in');
      if (inPort) {
        inPort.addEventListener('mouseup', function(ev){
          if (!wireDraft) return;
          ev.stopPropagation();
          connectNodes(wireDraft.from, n.id);
          wireDraft = null;
          renderAll();
        });
      }

      layer.appendChild(div);
    });

    renderEdges();
  }

  function connectNodes(fromId, toId) {
    if (fromId === toId) return;
    if (fromId.startsWith('rule:')) {
      var ruleId = fromId.slice(5);
      var r = appState.routes.find(function(x){ return x.id === ruleId; });
      if (!r) return;
      r.enabled = true;
      if (toId === 'smart') {
        r.mode = 'smart';
        r.outboundId = null;
        toast(r.pattern + ' → Smart Router');
      } else if (toId === 'out:direct') {
        r.mode = 'direct';
        r.outboundId = null;
        toast(r.pattern + ' → Direct');
      } else if (toId.startsWith('out:')) {
        r.mode = 'outbound';
        r.outboundId = toId.slice(4);
        toast(r.pattern + ' → ' + r.outboundId);
      }
    } else if (fromId === 'smart') {
      if (toId === 'out:direct') {
        appState.smart.includeDirect = true;
        toast('Direct включён в Smart Router');
      } else if (toId.startsWith('out:')) {
        var pid = toId.slice(4);
        var p = appState.profiles.find(function(x){ return x.id === pid; });
        if (p) { p.enabled = true; toast(p.name + ' включён в Smart Router'); }
      }
    }
  }

  var canvasWrap = document.getElementById('canvas-wrap');
  canvasWrap.addEventListener('mousedown', function(ev){
    if (ev.target.closest('.node') || ev.target.closest('.canvas-toolbar')) return;
    panState = { startX: ev.clientX, startY: ev.clientY, origX: panX, origY: panY };
    canvasWrap.classList.add('panning');
  });

  window.addEventListener('mousemove', function(ev){
    if (dragState) {
      var dx = (ev.clientX - dragState.startX) / zoom;
      var dy = (ev.clientY - dragState.startY) / zoom;
      if (Math.abs(dx) > 2 || Math.abs(dy) > 2) dragState.moved = true;
      var nx = Math.round((dragState.origX + dx) / 10) * 10;
      var ny = Math.round((dragState.origY + dy) / 10) * 10;
      appState.canvas[dragState.nodeId] = { x: nx, y: ny };
      var el = document.querySelector('[data-node-id="' + CSS.escape(dragState.nodeId) + '"]');
      if (el) { el.style.left = nx + 'px'; el.style.top = ny + 'px'; }
      renderEdges();
    } else if (wireDraft) {
      var rect = canvasWrap.getBoundingClientRect();
      wireDraft.x2 = (ev.clientX - rect.left - panX) / zoom;
      wireDraft.y2 = (ev.clientY - rect.top - panY) / zoom;
      renderEdges();
    } else if (panState) {
      panX = panState.origX + (ev.clientX - panState.startX);
      panY = panState.origY + (ev.clientY - panState.startY);
      applyStageTransform();
    }
  });

  window.addEventListener('mouseup', function(){
    if (dragState) {
      var moved = dragState.moved;
      dragState = null;
      if (moved) saveCanvasPositions();
    }
    if (wireDraft) { wireDraft = null; renderEdges(); }
    if (panState) { panState = null; canvasWrap.classList.remove('panning'); }
  });

  canvasWrap.addEventListener('wheel', function(ev){
    ev.preventDefault();
    var delta = ev.deltaY < 0 ? 0.1 : -0.1;
    zoom = Math.max(0.45, Math.min(1.8, Math.round((zoom + delta) * 100) / 100));
    applyStageTransform();
  }, { passive: false });

  async function saveCanvasPositions() {
    try { await api('/singbox/api/canvas', 'POST', appState.canvas); } catch (e) {}
  }

  // Inspector
  function renderInspector(nodeId) {
    var box = document.getElementById('inspector-body');
    if (nodeId === 'smart') {
      box.innerHTML =
        '<div class="field"><label>Smart Router</label><p style="margin:0;font-size:12px;color:var(--muted)">Проходит по всем включённым VPN (+ Direct при включении), отсеивает geo-404 и заголовки отказа, привязывает лучший к домену до первой ошибки.</p></div>' +
        '<label class="check"><input id="ins-sm-en" type="checkbox" ' + (appState.smart.enable ? 'checked' : '') + '/> Активен</label>' +
        '<label class="check"><input id="ins-sm-gl" type="checkbox" ' + (appState.smart.globalSmartMode ? 'checked' : '') + '/> Глобальный режим</label>' +
        '<label class="check"><input id="ins-sm-dir" type="checkbox" ' + (appState.smart.includeDirect ? 'checked' : '') + '/> Включить Direct</label>' +
        '<label class="check"><input id="ins-sm-pdir" type="checkbox" ' + (appState.smart.preferDirect ? 'checked' : '') + '/> Предпочитать Direct</label>' +
        '<label class="check"><input id="ins-sm-404" type="checkbox" ' + (appState.smart.comparative404Detection ? 'checked' : '') + '/> Сравнительная детекция 404</label>';
      ['ins-sm-en','ins-sm-gl','ins-sm-dir','ins-sm-pdir','ins-sm-404'].forEach(function(id){
        document.getElementById(id).addEventListener('change', function(){
          appState.smart.enable = document.getElementById('ins-sm-en').checked;
          appState.smart.globalSmartMode = document.getElementById('ins-sm-gl').checked;
          appState.smart.includeDirect = document.getElementById('ins-sm-dir').checked;
          appState.smart.preferDirect = document.getElementById('ins-sm-pdir').checked;
          appState.smart.comparative404Detection = document.getElementById('ins-sm-404').checked;
          renderAll();
        });
      });
      return;
    }

    if (nodeId === 'out:direct') {
      box.innerHTML =
        '<p style="margin:0;color:var(--muted);font-size:13px">Прямое соединение сервера Lampac без VPN.</p>' +
        '<button id="ins-test-direct" class="btn">Проверить внешний IP (Direct)</button><div id="ins-direct-res" class="mono"></div>';
      document.getElementById('ins-test-direct').addEventListener('click', async function(){
        var r = await api('/singbox/api/profiles/direct/test', 'POST', {});
        document.getElementById('ins-direct-res').textContent = r.ok ? (r.ip + ' · ' + r.latencyMs + ' ms') : ('Ошибка: ' + r.error);
      });
      return;
    }

    if (nodeId.startsWith('rule:')) {
      var r = appState.routes.find(function(x){ return x.id === nodeId.slice(5); });
      if (!r) return;
      var provOpts = providers.map(function(p){ return '<option value="' + esc(p) + '">'; }).join('');
      var vpnOpts = '<option value="">— выберите —</option>' + appState.profiles.map(function(p){
        return '<option value="' + esc(p.id) + '"' + (r.outboundId === p.id ? ' selected' : '') + '>' + esc(p.name) + ' (' + esc(p.protocol) + ')</option>';
      }).join('');

      box.innerHTML =
        '<div class="field"><label>Тип сопоставления</label><select id="ins-r-type" class="select">' +
          '<option value="provider"' + (r.matchType==='provider'?' selected':'') + '>Источник (провайдер Lampac)</option>' +
          '<option value="domain"' + (r.matchType==='domain'?' selected':'') + '>Домен (*.example.com)</option>' +
          '<option value="regex"' + (r.matchType==='regex'?' selected':'') + '>Regex по URL</option>' +
          '<option value="default"' + (r.matchType==='default'?' selected':'') + '>По умолчанию (*)</option>' +
        '</select></div>' +
        '<div class="field"><label>Источник / шаблон</label><input id="ins-r-pat" class="input" list="prov-dl" value="' + esc(r.pattern) + '" /><datalist id="prov-dl">' + provOpts + '</datalist></div>' +
        '<div class="field"><label>Режим маршрутизации</label><select id="ins-r-mode" class="select">' +
          '<option value="smart"' + (r.mode==='smart'?' selected':'') + '>Smart Router (автоподбор)</option>' +
          '<option value="outbound"' + (r.mode==='outbound'?' selected':'') + '>Конкретный VPN</option>' +
          '<option value="direct"' + (r.mode==='direct'?' selected':'') + '>Direct (без VPN)</option>' +
        '</select></div>' +
        '<div class="field"><label>Целевой VPN (если выбран «Конкретный VPN»)</label><select id="ins-r-out" class="select">' + vpnOpts + '</select></div>' +
        '<label class="check"><input id="ins-r-en" type="checkbox" ' + (r.enabled?'checked':'') + '/> Правило активно</label>' +
        '<label class="check"><input id="ins-r-st" type="checkbox" ' + (r.proxyStreams?'checked':'') + '/> Проксировать видеопотоки (streamproxy)</label>' +
        '<button id="ins-r-del" class="btn btn-danger">Удалить узел</button>';

      function syncRule(){
        r.matchType = document.getElementById('ins-r-type').value;
        r.pattern = document.getElementById('ins-r-pat').value.trim();
        r.mode = document.getElementById('ins-r-mode').value;
        r.outboundId = document.getElementById('ins-r-out').value || null;
        r.enabled = document.getElementById('ins-r-en').checked;
        r.proxyStreams = document.getElementById('ins-r-st').checked;
        renderCanvas();
      }
      ['ins-r-type','ins-r-pat','ins-r-mode','ins-r-out','ins-r-en','ins-r-st'].forEach(function(id){
        document.getElementById(id).addEventListener('change', syncRule);
      });
      document.getElementById('ins-r-del').addEventListener('click', function(){
        appState.routes = appState.routes.filter(function(x){ return x.id !== r.id; });
        selectedNodeId = null;
        box.innerHTML = '';
        renderCanvas();
      });
      return;
    }

    if (nodeId.startsWith('out:')) {
      var p = appState.profiles.find(function(x){ return x.id === nodeId.slice(4); });
      if (!p) return;
      box.innerHTML =
        '<div class="field"><label>Название</label><input id="ins-p-name" class="input" value="' + esc(p.name) + '" /></div>' +
        '<div class="field"><label>Приоритет (меньше = выше)</label><input id="ins-p-prio" type="number" class="input" value="' + esc(p.priority) + '" /></div>' +
        '<label class="check"><input id="ins-p-en" type="checkbox" ' + (p.enabled?'checked':'') + '/> Включён</label>' +
        '<div class="field"><label>sing-box Outbound JSON</label><textarea id="ins-p-json" rows="12" class="textarea">' + esc(JSON.stringify(p.outbound || {}, null, 2)) + '</textarea></div>' +
        '<div class="row">' +
          '<button id="ins-p-test" class="btn btn-sm">Тест IP / пинг</button>' +
          '<button id="ins-p-del" class="btn btn-danger btn-sm">Удалить</button>' +
        '</div>' +
        '<div id="ins-p-res" class="mono" style="color:var(--muted)">' + esc(p.lastExternalIp ? (p.lastExternalIp + ' · ' + p.lastPingMs + ' ms') : (p.lastError || '')) + '</div>';

      function syncProf(){
        p.name = document.getElementById('ins-p-name').value.trim() || p.id;
        p.priority = Number(document.getElementById('ins-p-prio').value) || 100;
        p.enabled = document.getElementById('ins-p-en').checked;
        try {
          p.outbound = JSON.parse(document.getElementById('ins-p-json').value);
          p.protocol = p.outbound.type || p.protocol;
        } catch (e) { toast('Ошибка JSON outbound: ' + e.message, true); }
        renderAll();
      }
      ['ins-p-name','ins-p-prio','ins-p-en','ins-p-json'].forEach(function(id){
        document.getElementById(id).addEventListener('change', syncProf);
      });
      document.getElementById('ins-p-test').addEventListener('click', async function(){
        document.getElementById('ins-p-res').textContent = 'Проверка…';
        var r = await api('/singbox/api/profiles/' + encodeURIComponent(p.id) + '/test', 'POST', {});
        document.getElementById('ins-p-res').textContent = r.ok ? (r.ip + ' · ' + r.latencyMs + ' ms') : ('Ошибка: ' + r.error);
        await loadOverview();
      });
      document.getElementById('ins-p-del').addEventListener('click', async function(){
        await api('/singbox/api/profiles/' + encodeURIComponent(p.id) + '/delete', 'POST');
        selectedNodeId = null;
        box.innerHTML = '';
        toast('VPN удалён');
        await loadOverview();
      });
    }
  }

  // === Profiles Table ===
  function renderProfiles() {
    var tb = document.getElementById('profiles-tbody');
    if (!appState.profiles.length) {
      tb.innerHTML = '<tr><td colspan="7" style="color:var(--muted)">VPN-профилей пока нет. Нажмите «+ Импорт URI / подписки / JSON».</td></tr>';
      return;
    }
    tb.innerHTML = appState.profiles.map(function(p){
      var srv = (p.outbound && p.outbound.server) ? (p.outbound.server + ':' + (p.outbound.server_port || '')) : 'custom';
      var ping = p.lastPingMs != null ? ('<span class="chip chip-ok">' + p.lastPingMs + ' ms · ' + esc(p.lastExternalIp || '') + '</span>')
        : (p.lastError ? ('<span class="chip chip-err">' + esc(p.lastError) + '</span>') : '<span class="chip">не проверялся</span>');
      return '<tr>' +
        '<td><strong>' + esc(p.name) + '</strong><div class="mono" style="color:var(--muted)">' + esc(p.id) + '</div></td>' +
        '<td><span class="chip">' + esc(p.protocol) + '</span></td>' +
        '<td class="mono">' + esc(srv) + '</td>' +
        '<td>' + esc(p.priority) + '</td>' +
        '<td>' + ping + '</td>' +
        '<td>' + (p.enabled ? '<span class="chip chip-ok">ON</span>' : '<span class="chip">OFF</span>') + '</td>' +
        '<td class="row">' +
          '<button class="btn btn-sm" data-p-test="' + esc(p.id) + '">Тест</button>' +
          '<button class="btn btn-sm" data-p-toggle="' + esc(p.id) + '">' + (p.enabled ? 'Выкл' : 'Вкл') + '</button>' +
          '<button class="btn btn-sm btn-danger" data-p-del="' + esc(p.id) + '">Удалить</button>' +
        '</td></tr>';
    }).join('');

    tb.querySelectorAll('[data-p-test]').forEach(function(b){
      b.addEventListener('click', async function(){
        b.disabled = true;
        var res = await api('/singbox/api/profiles/' + encodeURIComponent(b.dataset.pTest) + '/test', 'POST', {});
        toast(res.ok ? (res.id + ': ' + res.ip + ' (' + res.latencyMs + ' ms)') : (res.id + ': ' + res.error), !res.ok);
        await loadOverview();
      });
    });
    tb.querySelectorAll('[data-p-toggle]').forEach(function(b){
      b.addEventListener('click', async function(){
        var p = appState.profiles.find(function(x){ return x.id === b.dataset.pToggle; });
        if (!p) return;
        p.enabled = !p.enabled;
        await saveFullState();
      });
    });
    tb.querySelectorAll('[data-p-del]').forEach(function(b){
      b.addEventListener('click', async function(){
        await api('/singbox/api/profiles/' + encodeURIComponent(b.dataset.pDel) + '/delete', 'POST');
        toast('Профиль удалён');
        await loadOverview();
      });
    });
  }

  // === Smart Policy & Bindings ===
  function renderSmartPolicy() {
    var s = appState.smart || {};
    document.getElementById('sm-enable').checked = !!s.enable;
    document.getElementById('sm-global').checked = !!s.globalSmartMode;
    document.getElementById('sm-direct').checked = !!s.includeDirect;
    document.getElementById('sm-prefer-direct').checked = !!s.preferDirect;
    document.getElementById('sm-geo404').checked = !!s.comparative404Detection;
    document.getElementById('sm-timeout').value = s.probeTimeoutMs || 6000;
    document.getElementById('sm-cooldown').value = s.cooldownSeconds || 120;
    document.getElementById('sm-reprobe').value = s.reprobeIntervalMinutes || 60;
    document.getElementById('sm-statuses').value = (s.denyStatusCodes || []).join(', ');
    document.getElementById('sm-headers').value = (s.denyHeaders || []).map(function(h){
      return h.contains ? (h.name + ': ' + h.contains) : h.name;
    }).join('\n');

    var k = appState.keepalive || {};
    document.getElementById('ka-enable').checked = k.enable !== false;
    document.getElementById('ka-restart').checked = k.restartProcessOnAllFailed !== false;
    document.getElementById('ka-interval').value = k.intervalSeconds || 30;
    document.getElementById('ka-threshold').value = k.failThreshold || 2;
    document.getElementById('ka-wg').value = k.wireguardKeepaliveSeconds != null ? k.wireguardKeepaliveSeconds : 15;
    document.getElementById('ka-url').value = k.probeUrl || 'http://connectivitycheck.gstatic.com/generate_204';

    var kaStatus = (statusInfo && statusInfo.keepalive) || {};
    var kaMeta = document.getElementById('ka-meta');
    if (kaMeta) {
      var parts = ['Проверок: ' + (kaStatus.totalChecks || 0), 'Авто-рестартов: ' + (kaStatus.autoRestarts || 0)];
      if (kaStatus.unhealthy && kaStatus.unhealthy.length) {
        parts.push('Упали: ' + kaStatus.unhealthy.map(function(u){ return u.id + ' (' + u.consecutiveFailures + 'x)'; }).join(', '));
      }
      kaMeta.textContent = parts.join(' · ');
    }
  }

  function readSmartPolicyFromForm() {
    var s = appState.smart;
    s.enable = document.getElementById('sm-enable').checked;
    s.globalSmartMode = document.getElementById('sm-global').checked;
    s.includeDirect = document.getElementById('sm-direct').checked;
    s.preferDirect = document.getElementById('sm-prefer-direct').checked;
    s.comparative404Detection = document.getElementById('sm-geo404').checked;
    s.probeTimeoutMs = Number(document.getElementById('sm-timeout').value) || 6000;
    s.cooldownSeconds = Number(document.getElementById('sm-cooldown').value) || 120;
    s.reprobeIntervalMinutes = Number(document.getElementById('sm-reprobe').value) || 60;
    s.denyStatusCodes = document.getElementById('sm-statuses').value.split(',').map(function(x){ return Number(x.trim()); }).filter(function(n){ return n > 0; });
    s.denyHeaders = document.getElementById('sm-headers').value.split('\n').map(function(line){
      var t = line.trim();
      if (!t) return null;
      var i = t.indexOf(':');
      return i > 0 ? { name: t.slice(0, i).trim(), contains: t.slice(i + 1).trim() } : { name: t, contains: '' };
    }).filter(Boolean);

    appState.keepalive = appState.keepalive || {};
    appState.keepalive.enable = document.getElementById('ka-enable').checked;
    appState.keepalive.restartProcessOnAllFailed = document.getElementById('ka-restart').checked;
    appState.keepalive.intervalSeconds = Number(document.getElementById('ka-interval').value) || 30;
    appState.keepalive.failThreshold = Number(document.getElementById('ka-threshold').value) || 2;
    appState.keepalive.wireguardKeepaliveSeconds = Number(document.getElementById('ka-wg').value);
    if (isNaN(appState.keepalive.wireguardKeepaliveSeconds)) appState.keepalive.wireguardKeepaliveSeconds = 15;
    appState.keepalive.probeUrl = document.getElementById('ka-url').value.trim() || 'http://connectivitycheck.gstatic.com/generate_204';
  }

  function renderProbeChips(probes) {
    return (probes || []).map(function(p){
      if (p.available) return '<span class="chip chip-ok">' + esc(p.outboundId) + ' · ' + esc(p.statusCode) + ' · ' + p.latencyMs + 'ms</span>';
      if (p.softBlocked404) return '<span class="chip chip-warn" title="' + esc(p.reason) + '">' + esc(p.outboundId) + ' · geo-404</span>';
      return '<span class="chip chip-err" title="' + esc(p.reason) + '">' + esc(p.outboundId) + ' · ' + esc(p.statusCode || 'err') + '</span>';
    }).join(' ');
  }

  function renderBindings() {
    var tb = document.getElementById('bindings-tbody');
    if (!bindings.length) {
      tb.innerHTML = '<tr><td colspan="5" style="color:var(--muted)">Привязок пока нет. Проверьте URL выше или включите Smart-правило.</td></tr>';
      return;
    }
    tb.innerHTML = bindings.map(function(b){
      var act = b.activeOutboundId
        ? ('<span class="chip chip-ok">' + esc(b.activeOutboundId) + (b.pinnedManually ? ' (pin)' : '') + '</span>')
        : '<span class="chip chip-err">нет рабочего</span>';
      return '<tr>' +
        '<td class="mono">' + esc(b.domain) + '</td>' +
        '<td>' + act + '</td>' +
        '<td style="display:flex;flex-wrap:wrap;gap:5px">' + renderProbeChips(b.probes) + '</td>' +
        '<td class="mono" style="color:var(--muted)">' + (b.failCount || 0) + (b.lastError ? (' · ' + esc(b.lastError)) : '') + '</td>' +
        '<td class="row">' +
          '<button class="btn btn-sm" data-b-probe="' + esc(b.domain) + '">Перепроверить</button>' +
          '<button class="btn btn-sm btn-danger" data-b-del="' + esc(b.domain) + '">Сбросить</button>' +
        '</td></tr>';
    }).join('');

    tb.querySelectorAll('[data-b-probe]').forEach(function(btn){
      btn.addEventListener('click', async function(){
        btn.disabled = true;
        var res = await api('/singbox/api/bindings/probe', 'POST', { domain: btn.dataset.bProbe });
        bindings = res.bindings || bindings;
        renderBindings();
        toast('Проверено: ' + res.binding.domain + ' → ' + (res.binding.activeOutboundId || 'none'));
      });
    });
    tb.querySelectorAll('[data-b-del]').forEach(function(btn){
      btn.addEventListener('click', async function(){
        var res = await api('/singbox/api/bindings/' + encodeURIComponent(btn.dataset.bDel) + '/delete', 'POST');
        bindings = res.bindings || [];
        renderBindings();
      });
    });
  }

  // === Text Editors ===
  function syncTextEditors() {
    document.getElementById('txt-state-json').value = JSON.stringify(appState, null, 2);
    document.getElementById('txt-singbox-json').value = appState.customConfigJson || generatedConfig || '';
  }

  async function saveFullState() {
    readSmartPolicyFromForm();
    try {
      var res = await api('/singbox/api/state', 'POST', appState);
      toast(res.ok ? 'Сохранено и применено в sing-box' : ('Сохранено, но sing-box: ' + res.error), !res.ok);
      await loadOverview();
    } catch (e) {
      toast('Ошибка сохранения: ' + e.message, true);
    }
  }

  async function loadLogs() {
    try {
      var res = await api('/singbox/api/logs');
      statusInfo = res.status || statusInfo;
      renderStatus();
      document.getElementById('logs-box').textContent = (res.logs || []).join('\n') || '(логов пока нет)';
    } catch (e) {}
  }

  // Buttons wiring
  document.getElementById('btn-save-all').addEventListener('click', saveFullState);
  document.getElementById('btn-auto-layout').addEventListener('click', autoLayout);
  var kaBtn = document.getElementById('btn-keepalive-check');
  if (kaBtn) {
    kaBtn.addEventListener('click', async function(){
      kaBtn.disabled = true;
      try {
        await api('/singbox/api/keepalive/check', 'POST', {});
        toast('Keepalive-проверка выполнена');
        await loadOverview();
      } catch (e) {
        toast('Ошибка keepalive: ' + e.message, true);
      } finally {
        kaBtn.disabled = false;
      }
    });
  }
  document.getElementById('btn-zoom-in').addEventListener('click', function(){ zoom = Math.min(1.8, zoom + 0.15); applyStageTransform(); });
  document.getElementById('btn-zoom-out').addEventListener('click', function(){ zoom = Math.max(0.45, zoom - 0.15); applyStageTransform(); });
  document.getElementById('btn-zoom-reset').addEventListener('click', function(){ zoom = 1; panX = 24; panY = 24; applyStageTransform(); });

  document.getElementById('btn-add-source').addEventListener('click', function(){
    var id = 'rule-' + Date.now().toString(36);
    var nr = { id: id, enabled: true, matchType: 'provider', pattern: providers[0] || 'Rezka', mode: 'smart', outboundId: null, smartPool: [], proxyStreams: true };
    appState.routes.push(nr);
    appState.canvas['rule:' + id] = { x: 40, y: 70 + (appState.routes.length - 1) * 115 };
    selectedNodeId = 'rule:' + id;
    renderCanvas();
    renderInspector(selectedNodeId);
  });

  function openImportModal() { document.getElementById('modal-import').classList.add('open'); }
  function closeImportModal() { document.getElementById('modal-import').classList.remove('open'); }
  document.getElementById('btn-add-vpn').addEventListener('click', openImportModal);
  document.getElementById('btn-open-import').addEventListener('click', openImportModal);
  document.getElementById('btn-close-import').addEventListener('click', closeImportModal);

  document.getElementById('btn-do-import').addEventListener('click', async function(){
    var text = document.getElementById('imp-text').value.trim();
    var sub = document.getElementById('imp-sub').value.trim();
    var replace = document.getElementById('imp-replace').checked;
    try {
      var res = await api('/singbox/api/profiles/import', 'POST', { text: text, subscriptionUrl: sub, replaceBySubscription: replace });
      closeImportModal();
      document.getElementById('imp-text').value = '';
      toast('Импортировано профилей: ' + res.imported);
      await loadOverview();
    } catch (e) {
      toast('Ошибка импорта: ' + e.message, true);
    }
  });

  document.getElementById('btn-test-all').addEventListener('click', async function(){
    toast('Проверка всех VPN…');
    try {
      await api('/singbox/api/profiles/test-all', 'POST', {});
      toast('Проверка завершена');
      await loadOverview();
    } catch (e) { toast(e.message, true); }
  });

  document.getElementById('btn-run-probe').addEventListener('click', async function(){
    var val = document.getElementById('probe-url-input').value.trim();
    if (!val) return;
    var payload = val.includes('://') ? { url: val } : { domain: val };
    toast('Запуск проверки по всем VPN…');
    try {
      var res = await api('/singbox/api/bindings/probe', 'POST', payload);
      bindings = res.bindings || bindings;
      renderBindings();
      document.getElementById('probe-preview').innerHTML =
        '<div style="display:flex;flex-wrap:wrap;gap:6px">' + renderProbeChips(res.binding.probes) + '</div>';
      toast('Выбран: ' + (res.binding.activeOutboundId || 'нет рабочего'));
    } catch (e) { toast(e.message, true); }
  });

  document.getElementById('btn-refresh-bindings').addEventListener('click', loadOverview);
  document.getElementById('btn-clear-bindings').addEventListener('click', async function(){
    await api('/singbox/api/bindings/clear', 'POST');
    bindings = [];
    renderBindings();
    toast('Привязки очищены');
  });

  document.getElementById('btn-apply-state-json').addEventListener('click', async function(){
    try {
      var parsed = JSON.parse(document.getElementById('txt-state-json').value);
      var res = await api('/singbox/api/state', 'POST', parsed);
      toast(res.ok ? 'state.json применён' : res.error, !res.ok);
      await loadOverview();
    } catch (e) { toast('Ошибка JSON: ' + e.message, true); }
  });

  document.getElementById('btn-apply-custom-cfg').addEventListener('click', async function(){
    try {
      var raw = document.getElementById('txt-singbox-json').value;
      var res = await api('/singbox/api/config/custom', 'POST', { json: raw });
      toast(res.ok ? 'Custom config.json применён' : res.error, !res.ok);
      await loadOverview();
    } catch (e) { toast(e.message, true); }
  });

  document.getElementById('btn-clear-custom-cfg').addEventListener('click', async function(){
    var res = await api('/singbox/api/config/custom', 'POST', { json: '' });
    toast('Включена автогенерация config.json');
    await loadOverview();
  });

  document.getElementById('btn-refresh-logs').addEventListener('click', loadLogs);
  document.getElementById('btn-restart-proc').addEventListener('click', async function(){
    var res = await api('/singbox/api/process/restart', 'POST');
    toast(res.ok ? 'sing-box перезапущен' : res.error, !res.ok);
    await loadLogs();
  });

  loadOverview();
})();
