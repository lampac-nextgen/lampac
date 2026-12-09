(function () {
  function esc(v) {
    return String(v == null ? '' : v)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  function fmtBytes(b) {
    if (b == null || isNaN(b)) return '—';
    var mb = b / (1024 * 1024);
    if (mb >= 1024) return (mb / 1024).toFixed(2) + ' GiB';
    return mb.toFixed(1) + ' MiB';
  }

  function fmtAgo(iso) {
    if (!iso) return '—';
    var sec = Math.max(0, Math.floor((Date.now() - Date.parse(iso)) / 1000));
    if (sec < 60) return sec + ' с назад';
    var min = Math.floor(sec / 60);
    if (min < 60) return min + ' мин назад';
    return Math.floor(min / 60) + ' ч ' + (min % 60) + ' мин назад';
  }

  var toastTimer;
  function toast(msg) {
    var el = document.getElementById('toast');
    el.textContent = msg;
    el.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { el.classList.remove('show'); }, 2600);
  }

  async function api(url, method, body) {
    var opts = { method: method || 'GET', credentials: 'same-origin', headers: {} };
    if (body !== undefined) {
      opts.headers['Content-Type'] = 'application/json';
      opts.body = JSON.stringify(body);
    }
    var r = await fetch(url, opts);
    if (!r.ok) throw new Error('HTTP ' + r.status);
    return await r.json();
  }

  function render(data) {
    var dot = document.getElementById('eco-dot');
    var st = document.getElementById('eco-state');
    dot.className = 'dot' + (data.enabled ? ' on' : '');
    st.textContent = data.enabled ? 'Активен' : 'Выключен в init.conf';

    var m = data.memory || {};
    document.getElementById('metrics-grid').innerHTML =
      '<div class="metric"><div class="metric-label">Итого (dotnet + дочерние)</div><div class="metric-val">' + esc(fmtBytes(m.totalEstimatedBytes)) + '</div><div class="metric-sub">Дочерние: ' + esc(fmtBytes(m.childProcessesBytes)) + '</div></div>' +
      '<div class="metric"><div class="metric-label">.NET Working Set</div><div class="metric-val">' + esc(fmtBytes(m.dotnetWorkingSetBytes)) + '</div><div class="metric-sub">GC Heap: ' + esc(fmtBytes(m.gcHeapBytes)) + '</div></div>' +
      '<div class="metric"><div class="metric-label">Простой Lampac</div><div class="metric-val">' + esc(Math.floor((data.idleSeconds || 0) / 60)) + ' мин</div><div class="metric-sub">Последний запрос: ' + esc(fmtAgo(data.lastActivityUtc)) + '</div></div>' +
      '<div class="metric"><div class="metric-label">Освобождено с запуска</div><div class="metric-val">' + esc(fmtBytes(m.totalFreedEstimateBytes)) + '</div><div class="metric-sub">Последний GC: ' + esc(fmtAgo(data.lastMemoryTrimUtc)) + '</div></div>';

    var subs = data.subsystems || [];
    var sleepingCount = subs.filter(function (s) { return s.sleeping; }).length;
    var runningCount = subs.filter(function (s) { return s.running; }).length;
    document.getElementById('idle-summary').textContent = 'Активно: ' + runningCount + ' · В сне: ' + sleepingCount;

    document.getElementById('subsystems-grid').innerHTML = subs.map(function (s) {
      var cls = !s.enabled ? 'chip-off' : (s.sleeping ? 'chip-sleep' : (s.running ? 'chip-run' : 'chip-off'));
      var lbl = !s.enabled ? 'Отключено' : (s.sleeping ? 'Спит' : (s.running ? 'Работает' : 'Остановлено'));
      return '<div class="sub-card">' +
        '<div class="sub-top"><span class="sub-title">' + esc(s.name || s.id) + '</span><span class="chip ' + cls + '">' + lbl + '</span></div>' +
        '<div class="sub-meta">' +
          '<div>RAM: <strong>' + esc(fmtBytes(s.memoryBytes)) + '</strong></div>' +
          '<div>Активных задач: <strong>' + esc(s.activeJobs || 0) + '</strong></div>' +
          '<div>Активность: <strong>' + esc(fmtAgo(s.lastActivityUtc)) + '</strong></div>' +
          '<div>Статус: <strong>' + esc(s.note || '—') + '</strong></div>' +
        '</div>' +
        '<div class="sub-actions">' +
          '<button class="btn btn-sm btn-warn" data-sleep="' + esc(s.id) + '"' + (!s.enabled || !s.running ? ' disabled' : '') + '>Усыпить</button>' +
          '<button class="btn btn-sm btn-primary" data-wake="' + esc(s.id) + '"' + (!s.enabled || s.running ? ' disabled' : '') + '>Разбудить</button>' +
        '</div></div>';
    }).join('');

    document.querySelectorAll('[data-sleep]').forEach(function (b) {
      b.addEventListener('click', async function () {
        b.disabled = true;
        try {
          var res = await api('/ecomode/api/sleep', 'POST', { target: b.dataset.sleep });
          render(res.status);
          toast('Усыплено: ' + (res.slept && res.slept.length ? res.slept.join(', ') : 'без изменений'));
        } catch (e) { toast('Ошибка: ' + e.message); }
      });
    });

    document.querySelectorAll('[data-wake]').forEach(function (b) {
      b.addEventListener('click', async function () {
        b.disabled = true;
        try {
          var res = await api('/ecomode/api/wake', 'POST', { target: b.dataset.wake });
          render(res.status);
          toast('Разбужено: ' + (res.woke && res.woke.length ? res.woke.join(', ') : 'без изменений'));
        } catch (e) { toast('Ошибка: ' + e.message); }
      });
    });

    var cfg = data.config || {};
    var cfgPairs = [
      ['idleMinutes (GC)', cfg.idleMinutes + ' мин'],
      ['chromiumIdleMinutes', cfg.chromiumIdleMinutes + ' мин'],
      ['firefoxIdleMinutes', cfg.firefoxIdleMinutes + ' мин'],
      ['torrServerIdleMinutes', cfg.torrServerIdleMinutes + ' мин'],
      ['wakeTorrServerOnEcho', String(!!cfg.wakeTorrServerOnEcho)],
      ['sleepOnStartup', String(!!cfg.sleepOnStartup)],
      ['compactCacheOnSleep', cfg.compactCacheOnSleep ? Math.round((cfg.compactCachePercent || 0) * 100) + '%' : 'false'],
      ['aggressiveGcOnSleep', String(!!cfg.aggressiveGcOnSleep)]
    ];
    document.getElementById('cfg-grid').innerHTML = cfgPairs.map(function (kv) {
      return '<div class="cfg-item"><span>' + esc(kv[0]) + '</span><strong>' + esc(kv[1]) + '</strong></div>';
    }).join('');

    var logs = data.logs || [];
    document.getElementById('logs-box').textContent = logs.length
      ? logs.map(function (l) {
          var t = l.timeUtc ? l.timeUtc.replace('T', ' ').replace(/\.\d+Z$/, 'Z') : '';
          return '[' + t + '] ' + l.target + ' ' + l.action + ': ' + l.detail;
        }).join('\n')
      : '(событий пока нет)';
  }

  async function refresh() {
    try {
      render(await api('/ecomode/api/status'));
    } catch (e) {
      toast('Ошибка загрузки: ' + e.message);
    }
  }

  document.getElementById('btn-refresh').addEventListener('click', refresh);
  document.getElementById('btn-gc').addEventListener('click', async function () {
    try {
      var res = await api('/ecomode/api/gc', 'POST', {});
      render(res.status);
      toast('Память сжата: ' + fmtBytes(res.freedBytes));
    } catch (e) { toast('Ошибка: ' + e.message); }
  });
  document.getElementById('btn-sleep-all').addEventListener('click', async function () {
    try {
      var res = await api('/ecomode/api/sleep', 'POST', { target: 'all' });
      render(res.status);
      toast('Усыплено: ' + (res.slept && res.slept.length ? res.slept.join(', ') : 'активных целей нет'));
    } catch (e) { toast('Ошибка: ' + e.message); }
  });
  document.getElementById('btn-wake-all').addEventListener('click', async function () {
    try {
      var res = await api('/ecomode/api/wake', 'POST', { target: 'all' });
      render(res.status);
      toast('Разбужено: ' + (res.woke && res.woke.length ? res.woke.join(', ') : 'нечего будить'));
    } catch (e) { toast('Ошибка: ' + e.message); }
  });

  refresh();
  setInterval(refresh, 15000);
})();
