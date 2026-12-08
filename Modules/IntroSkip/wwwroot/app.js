const boolFields = [
  'enable', 'showUiToggle', 'cutHls', 'cutMp4', 'cutOnlyAudioVerified', 'injectSkipMarkers',
  'skipOpening', 'skipEnding', 'skipRecap', 'leavePostCredits',
  'waitOnFirstPlay', 'useAniSkip', 'useAudioFingerprint',
  'preferAudioOverAniSkip', 'preAnalyzeOnSeasonOpen'
];
const numFields = ['boundaryPaddingSeconds', 'transitionDurationSeconds', 'waitTimeoutSeconds', 'preAnalyzeNextEpisodes'];
let allRecords = [];

function fmtTime(sec) {
  const s = Math.max(0, Math.round(sec));
  const m = Math.floor(s / 60);
  const r = s % 60;
  return `${m}:${String(r).padStart(2, '0')}`;
}

function esc(s) {
  return String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
}

async function api(url, body) {
  const opts = body !== undefined
    ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }
    : { method: 'GET' };
  const r = await fetch(url, opts);
  return r.json();
}

async function loadStatus() {
  const data = await api('/introskip/api/status');
  const conf = data.conf || {};
  for (const f of boolFields) {
    const el = document.getElementById('c_' + f);
    if (el) el.checked = !!conf[f];
  }
  for (const f of numFields) {
    const el = document.getElementById('c_' + f);
    if (el && conf[f] !== undefined) el.value = conf[f];
  }
  const modeEl = document.getElementById('c_mode');
  if (modeEl && conf.mode) modeEl.value = conf.mode;
  const styleEl = document.getElementById('c_transitionStyle');
  if (styleEl && conf.transitionStyle) styleEl.value = conf.transitionStyle;

  const jobs = data.activeJobs || [];
  const jobsCard = document.getElementById('jobsCard');
  const jobsList = document.getElementById('jobsList');
  if (jobs.length > 0) {
    jobsCard.style.display = '';
    jobsList.innerHTML = jobs.map(j =>
      `<div class="job-chip">${esc(j.title)} S${j.season}E${j.episode} · <b>${esc(j.state)}</b> ${esc(j.detail || '')}</div>`
    ).join('');
  } else {
    jobsCard.style.display = 'none';
  }

  allRecords = data.records || [];
  renderRecords();
}

function renderRecords() {
  const q = (document.getElementById('searchInput').value || '').trim().toLowerCase();
  const list = q
    ? allRecords.filter(r =>
        (r.title || '').toLowerCase().includes(q) ||
        (r.plugin || '').toLowerCase().includes(q) ||
        (r.key || '').toLowerCase().includes(q))
    : allRecords;

  document.getElementById('recCount').textContent = list.length;
  const tbody = document.getElementById('recBody');

  if (list.length === 0) {
    tbody.innerHTML = '<tr><td colspan="6" class="muted">Пока нет проанализированных серий</td></tr>';
    return;
  }

  tbody.innerHTML = list.map(r => {
    const ivHtml = (r.intervals || []).length > 0
      ? r.intervals.map(iv =>
          `<span class="badge ${esc(iv.type)}">${esc(iv.type.toUpperCase())} ${fmtTime(iv.start)}–${fmtTime(iv.end)} (${esc(iv.source)}${iv.confidence ? ' ' + Math.round(iv.confidence * 100) + '%' : ''})</span>`
        ).join('')
      : '<span class="muted">—</span>';

    const statusBadge = r.disabled
      ? '<span class="badge">disabled</span>'
      : `<span class="badge ${esc(r.status)}">${esc(r.status)}</span>`;

    return `<tr>
      <td><b>${esc(r.title || r.showKey)}</b><div class="muted">${esc(r.voice || '')}</div></td>
      <td>S${r.season}E${r.episode}</td>
      <td>${esc(r.plugin)}</td>
      <td>${ivHtml}</td>
      <td>${statusBadge}</td>
      <td>
        <button class="btn sm" onclick="toggleDisable('${esc(r.key)}', ${!r.disabled})">${r.disabled ? 'Вкл' : 'Выкл'}</button>
        <button class="btn sm" onclick="reanalyze('${esc(r.key)}')">Повтор</button>
        <button class="btn sm danger" onclick="delRecord('${esc(r.key)}')">×</button>
      </td>
    </tr>`;
  }).join('');
}

window.toggleDisable = async (key, disabled) => {
  await api('/introskip/api/record/save', { key, disabled });
  await loadStatus();
};

window.reanalyze = async (key) => {
  await api('/introskip/api/record/reanalyze', { key });
  await loadStatus();
};

window.delRecord = async (key) => {
  await api('/introskip/api/record/delete', { key });
  await loadStatus();
};

document.getElementById('btnSaveConf').addEventListener('click', async () => {
  const patch = {
    mode: document.getElementById('c_mode').value,
    transitionStyle: document.getElementById('c_transitionStyle').value
  };
  for (const f of boolFields) patch[f] = document.getElementById('c_' + f).checked;
  for (const f of numFields) patch[f] = Number(document.getElementById('c_' + f).value);
  await api('/introskip/api/config', patch);
  const msg = document.getElementById('saveMsg');
  msg.textContent = 'Сохранено';
  setTimeout(() => { msg.textContent = ''; }, 2000);
});

document.getElementById('btnRefresh').addEventListener('click', loadStatus);
document.getElementById('btnClear').addEventListener('click', async () => {
  if (!confirm('Очистить весь кэш найденных интервалов?')) return;
  await api('/introskip/api/clear', {});
  await loadStatus();
});
document.getElementById('searchInput').addEventListener('input', renderRecords);

loadStatus();
setInterval(loadStatus, 5000);
