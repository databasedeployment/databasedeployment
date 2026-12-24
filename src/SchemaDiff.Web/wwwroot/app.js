'use strict';

const $ = (id) => document.getElementById(id);
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) =>
  ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

// The language choice is a per browser convenience. Storage may be blocked, so every access is guarded.
function readSetting(key) { try { return localStorage.getItem(key); } catch { return null; } }
function writeSetting(key, value) { try { localStorage.setItem(key, value); } catch { /* not stored */ } }

let LANG = readSetting('lang') === 'tr' ? 'tr' : 'en';
const t = (key, vars) => translate(LANG, key, vars);

// Connections live in memory only. A password typed into the dialog is never written to browser storage.
const state = {
  source: null,
  target: null,
  editing: null,

  // The comparison of this tab. The server keeps it in a session until the tab closes.
  runId: null,
  events: null,
  result: null,
  loading: null,

  // Tree state. Keys of objects are "Type|schema|name".
  checked: new Set(),
  expanded: new Set(),
  collapsed: new Set(),
  selected: null,
  view: 'tree',

  // Script and execution.
  script: null,
  scriptTab: 'deploy',
  execEvents: null,
  executing: false,

  // Definitions panel.
  detail: null,
  detailSeq: 0,
  hunks: [],
  hunkIndex: -1,
};

const num = (n) => (n ?? 0).toLocaleString(LANG === 'tr' ? 'tr-TR' : 'en-US');
const typeLabel = (label) => uiLabel(label, LANG);

// What the backend supports on this machine: the authentication methods it accepts and the store for
// saved passwords (null when passwords cannot be saved). Null until the answer arrives.
let capabilities = null;

// ================= i18n =================

function applyI18n() {
  document.documentElement.lang = LANG;
  document.title = t('pageTitle');
  for (const el of document.querySelectorAll('[data-i18n]')) el.textContent = t(el.dataset.i18n);
  for (const el of document.querySelectorAll('[data-i18n-title]')) el.title = t(el.dataset.i18nTitle);
  for (const el of document.querySelectorAll('[data-i18n-ph]')) el.placeholder = t(el.dataset.i18nPh);
  for (const el of document.querySelectorAll('[data-i18n-aria]')) el.setAttribute('aria-label', t(el.dataset.i18nAria));
  $('langLabel').textContent = LANG === 'en' ? 'TR' : 'EN';
}

// ================= connect dialog =================

function openConnect(which) {
  state.editing = which;
  const existing = state[which];

  $('connTitle').dataset.i18n = which === 'source' ? 'connectSource' : 'connectTarget';
  $('connTitle').textContent = t($('connTitle').dataset.i18n);
  $('cServer').value = existing?.server ?? '';
  $('cAuth').value = supportedAuth(existing?.authentication);
  $('cUser').value = existing?.userName ?? '';
  $('cPass').value = existing?.password ?? '';
  $('cRemember').checked = existing?.rememberPassword ?? false;
  $('cEncrypt').value = String(existing?.encrypt ?? false);
  $('cTrust').value = String(existing?.trustServerCertificate ?? true);
  setDatabaseOptions(existing?.database);
  $('cDatabase').dataset.recentId = existing?.id ?? '';
  setConnStatus(null);

  dbLoadedSig = null;   // a new dialog always lists the databases again on first use
  dbLoadingSig = null;  // and ignores what the previous one still waits for
  connTestSeq++;
  syncAuthRows();
  loadRecent();

  $('connScrim').hidden = false;
  $('connDialog').hidden = false;
  $('cServer').focus();
  if (existing) maybeLoadDatabases();
}

function closeConnect() {
  $('connScrim').hidden = true;
  $('connDialog').hidden = true;
  state.editing = null;
}

function syncAuthRows() {
  const isSql = $('cAuth').value === 'SqlLogin';
  for (const id of ['rowUser', 'rowPass']) $(id).classList.toggle('hidden', !isSql);

  // Without a secret store the password is not saved, so the dialog does not offer it.
  const canRemember = Boolean(capabilities?.secretStore);
  $('rowRemember').classList.toggle('hidden', !isSql || !canRemember);
  if (!canRemember) $('cRemember').checked = false;
  $('cRemember').title = canRemember ? capabilities.secretStore : '';
}

// ================= capabilities =================

// Windows Authentication is only offered when the backend runs on Windows. The options the backend
// does not accept are taken out of the drop-down.
async function loadCapabilities() {
  try {
    const response = await fetch('/api/connections/capabilities');
    if (response.ok) capabilities = await response.json();
  } catch {
    capabilities = null;
  }
  if (!capabilities) return;

  for (const option of [...$('cAuth').options]) {
    if (!capabilities.authenticationMethods.includes(option.value)) option.remove();
  }
  $('cAuth').value = supportedAuth($('cAuth').value);
  syncAuthRows();
}

// The given method when this machine supports it, otherwise the first supported one.
function supportedAuth(method) {
  const methods = capabilities?.authenticationMethods ?? ['Windows', 'SqlLogin'];
  return methods.includes(method) ? method : methods[0];
}

function setDatabaseOptions(database) {
  $('cDatabase').innerHTML = database
    ? `<option value="${esc(database)}">${esc(database)}</option>`
    : `<option value="">${esc(t('listFirst'))}</option>`;
}

function readDialogConnection() {
  return {
    server: $('cServer').value.trim(),
    database: $('cDatabase').value || null,
    authentication: $('cAuth').value,
    userName: $('cUser').value.trim() || null,
    password: $('cPass').value || null,
    rememberPassword: $('cRemember').checked,
    encrypt: $('cEncrypt').value === 'true',
    trustServerCertificate: $('cTrust').value === 'true',
    id: $('cDatabase').dataset.recentId || null,
  };
}

async function loadRecent() {
  const list = $('recentList');
  try {
    const items = await (await fetch('/api/connections/recent')).json();
    if (!items.length) { list.innerHTML = `<p class="hint">${esc(t('none'))}</p>`; return; }

    list.innerHTML = items.map((r) => `
      <div class="recent-item" data-id="${esc(r.id)}">
        <div class="recent-main">
          <div class="recent-label">${esc(r.label)}</div>
          <div class="recent-sub">${esc(r.authentication === 'SqlLogin' ? (r.userName ?? 'SQL') : 'Windows')}${r.hasStoredPassword ? esc(t('pwSaved')) : ''}</div>
        </div>
        <button class="recent-x" data-forget="${esc(r.id)}" title="${esc(t('forgetConnection'))}" aria-label="${esc(t('forgetConnection'))}">✕</button>
      </div>`).join('');

    for (const el of list.querySelectorAll('.recent-item')) {
      el.addEventListener('click', (e) => {
        if (e.target.dataset.forget) return;
        applyRecent(items.find((i) => i.id === el.dataset.id));
      });
    }
    for (const btn of list.querySelectorAll('[data-forget]')) {
      btn.addEventListener('click', async (e) => {
        e.stopPropagation();
        await fetch(`/api/connections/recent/${encodeURIComponent(btn.dataset.forget)}`, { method: 'DELETE' });
        loadRecent();
      });
    }
  } catch {
    list.innerHTML = `<p class="hint">${esc(t('listUnreadable'))}</p>`;
  }
}

function applyRecent(item) {
  if (!item) return;
  $('cServer').value = item.server;
  $('cAuth').value = supportedAuth(item.authentication);
  $('cUser').value = item.userName ?? '';
  $('cPass').value = '';                       // the saved password never reaches the browser
  $('cRemember').checked = item.hasStoredPassword;
  $('cEncrypt').value = String(item.encrypt);
  $('cTrust').value = String(item.trustServerCertificate);
  setDatabaseOptions(item.database);
  $('cDatabase').dataset.recentId = item.id;
  dbLoadedSig = null;
  syncAuthRows();
  setConnStatus(item.hasStoredPassword ? { key: 'storedPwHint' } : null);
  if (item.hasStoredPassword || item.authentication !== 'SqlLogin') maybeLoadDatabases();
}

// A status is either a message key (translated again when the language changes) or raw text from
// the server, such as a SQL Server error, which is shown as it is.
let connStatus = null;
function setConnStatus(status, kind = '') {
  connStatus = status ? { ...status, kind } : null;
  renderConnStatus();
}
function renderConnStatus() {
  const el = $('connStatus');
  if (!connStatus) { el.textContent = ''; el.className = 'conn-status'; return; }
  el.textContent = connStatus.key ? t(connStatus.key, connStatus.vars) : serverMessage(LANG, connStatus.text);
  el.className = `conn-status ${connStatus.kind}`;
}

// The list belongs to the details it was asked for. An answer that arrives after the details changed
// is dropped, the request for the new details brings its own.
async function loadDatabases(sig) {
  const connection = readDialogConnection();
  if (!connection.server) { setConnStatus({ key: 'enterServerFirst' }, 'error'); return false; }
  const outdated = () => sig !== dbLoadingSig;

  setConnStatus({ key: 'listingDatabases' });
  try {
    const response = await fetch('/api/connections/databases', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(connection),
    });
    const data = await response.json();
    if (outdated()) return false;
    if (!response.ok) {
      setConnStatus(data.error ? { text: data.error } : { key: 'couldNotList' }, 'error');
      return false;
    }

    const current = $('cDatabase').value;
    $('cDatabase').innerHTML = `<option value="">${esc(t('selectOpt'))}</option>` +
      data.map((d) => `<option value="${esc(d)}" ${d === current ? 'selected' : ''}>${esc(d)}</option>`).join('');
    setConnStatus({ key: 'databasesFound', vars: { n: data.length } }, 'ok');
    return true;
  } catch (error) {
    if (!outdated()) setConnStatus({ text: error.message }, 'error');
    return false;
  }
}

let connTestSeq = 0;
async function testConnection() {
  if (!$('cServer').value.trim()) { setConnStatus({ key: 'enterServerFirst' }, 'error'); return; }
  const seq = ++connTestSeq;
  setConnStatus({ key: 'testing' });
  try {
    const response = await fetch('/api/connections/test', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(readDialogConnection()),
    });
    const probe = await response.json();
    if (seq !== connTestSeq) return;
    if (!response.ok) { setConnStatus(probe.error ? { text: probe.error } : { key: 'couldNotConnect' }, 'error'); return; }
    if (probe.ok) {
      setConnStatus({
        key: 'connectedAs',
        vars: { server: probe.serverName, version: probe.version, login: probe.loginName },
      }, 'ok');
    } else {
      setConnStatus(probe.error ? { text: probe.error } : { key: 'couldNotConnect' }, 'error');
    }
  } catch (error) {
    if (seq === connTestSeq) setConnStatus({ text: error.message }, 'error');
  }
}

function confirmConnection() {
  const connection = readDialogConnection();
  if (!connection.server) { setConnStatus({ key: 'serverRequired' }, 'error'); return; }
  if (!connection.database) { setConnStatus({ key: 'databaseRequired' }, 'error'); return; }

  state[state.editing] = connection;
  closeConnect();
  pairChanged();
}

// The database list loads by itself once the connection details are complete, instead of through a
// separate "List" button. A signature of the details keeps it from loading the same list again.
let dbLoadedSig = null;
let dbLoadingSig = null;
function connSig() {
  const c = readDialogConnection();
  return [c.server, c.authentication, c.userName ?? '', c.password ?? '', c.encrypt, c.trustServerCertificate, c.id ?? ''].join('|');
}
function maybeLoadDatabases() {
  const c = readDialogConnection();
  if (!c.server) return;
  // A SQL login without a password would only fail, unless a saved password is picked from the list.
  if (c.authentication === 'SqlLogin' && (!c.userName || (!c.password && !c.id))) return;
  const sig = connSig();
  if (sig === dbLoadingSig || sig === dbLoadedSig) return;
  dbLoadingSig = sig;
  loadDatabases(sig)
    .then((ok) => { if (ok) dbLoadedSig = sig; })
    .finally(() => { if (dbLoadingSig === sig) dbLoadingSig = null; });
}

// ================= source and target =================

function renderEndpoints() {
  for (const which of ['source', 'target']) {
    const connection = state[which];
    const button = $(`${which}Btn`);
    const value = $(`${which}Value`);
    button.classList.toggle('unset', !connection);
    value.textContent = connection ? `${connection.server}.${connection.database}` : t('selectConnection');
  }
  // The pair stays as it is while a comparison or a script runs, both belong to the pair on screen.
  const busy = Boolean(state.loading) || state.executing;
  for (const id of ['sourceBtn', 'targetBtn', 'swapBtn']) $(id).disabled = busy;
  $('compareBtn').disabled = !(state.source && state.target) || busy;
  $('scriptBtn').disabled = !state.result || Boolean(state.loading);
  if (!state.result && !state.loading) {
    setStatus(state.source && state.target
      ? { key: 'pairReady', vars: { source: endpointLabel(state.source), target: endpointLabel(state.target) } }
      : { key: 'pickTwo' });
  }
}

const endpointLabel = (c) => `${c.server}.${c.database}`;

function swapEndpoints() {
  [state.source, state.target] = [state.target, state.source];
  pairChanged();
}

// A result belongs to the pair it was made for. Once the pair changes it is dropped, so it can
// never be mistaken for the result of the new pair.
function pairChanged() {
  if (state.result) {
    releaseSession();
    state.result = null;
    showWorkspace(false);
  }
  renderEndpoints();
}

// ================= status bar =================

// Either a message key, translated again when the language changes, or raw text from the server.
let status = { key: 'pickTwo' };
function setStatus(next, kind = '') {
  status = { ...next, kind };
  renderStatus();
}
function renderStatus() {
  const bar = $('statusbar');
  bar.textContent = status.key ? t(status.key, status.vars) : serverMessage(LANG, status.text ?? '');
  bar.className = `statusbar ${status.kind ?? ''}`;
}

// ================= comparison =================

async function compare() {
  if (!state.source || !state.target || state.loading || state.executing) return;

  state.events?.close();
  releaseSession();
  state.result = null;
  state.checked.clear();
  state.expanded.clear();
  state.collapsed.clear();
  state.selected = null;
  state.detail = null;
  state.detailSeq++;
  // The old result is taken off the screen at once. When the start fails nothing of it is left behind.
  renderAll();
  renderDetail();
  startLoading(endpointLabel(state.source), endpointLabel(state.target));

  let data;
  try {
    const response = await fetch('/api/compare', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ source: state.source, target: state.target, options: compareOptions() }),
    });
    data = await response.json();
    if (!response.ok) throw new Error(data.error ?? t('couldNotStart'));
  } catch (error) {
    stopLoading();
    setStatus({ text: error.message }, 'error');
    return;
  }

  state.runId = data.runId;
  startKeepAlive();
  setProgress({ phase: 'connecting' });
  $('cancelBtn').disabled = false;

  const events = new EventSource(`/api/runs/${data.runId}/events`);
  state.events = events;
  let done = false;

  events.addEventListener('progress', (event) => {
    if (!done) setProgress(JSON.parse(event.data));
  });

  events.addEventListener('result', (event) => {
    done = true;
    events.close();
    stopLoading();
    showResult(JSON.parse(event.data));
  });

  events.addEventListener('failed', (event) => {
    done = true;
    events.close();
    stopLoading();
    setStatus({ text: JSON.parse(event.data).error }, 'error');
  });

  // The stream also reports an error when the server ends it normally, so only an early end counts.
  events.onerror = () => {
    if (done) return;
    events.close();
    stopLoading();
    setStatus({ key: 'connectionLost' }, 'error');
  };
}

// Options of the comparison, from the settings panel.
function compareOptions() {
  return { ...settings };
}

async function cancelCompare() {
  if (!state.runId) return;
  $('cancelBtn').disabled = true;
  await fetch(`/api/runs/${state.runId}/cancel`, { method: 'POST' }).catch(() => {});
}

function showResult(result) {
  state.result = result;
  resetScript();
  // Like SSDT every difference starts selected, the script then deploys everything that differs.
  for (const change of result.changes) if (deployable(change)) state.checked.add(objKey(change));
  showWorkspace(true);
  renderEndpoints();
  fillTypeFilter();
  showView('tree');
  renderAll();
  renderDetail();
  setStatus({ key: 'resultLine', vars: resultVars(result) });
}

function resultVars(r) {
  return {
    source: r.sourceLabel, target: r.targetLabel,
    objects: num(r.sourceObjects), differences: num(r.changes.length),
    equal: num(r.equal), seconds: (r.durationMs / 1000).toFixed(1),
  };
}

function showWorkspace(on) {
  $('workspace').hidden = !on;
  $('placeholder').hidden = on;
}

// ================= progress =================

const PHASE_KEYS = {
  starting: 'startingCompare', connecting: 'phaseConnecting', extracting: 'phaseExtracting', building: 'phaseBuilding',
  comparing: 'phaseComparing', done: 'phaseDone',
};

function startLoading(source, target) {
  state.loading = { start: performance.now(), percent: 0, phase: 'starting', source, target };
  $('cancelBtn').disabled = true;   // until the server has started the run
  showWorkspace(true);
  $('loadingBox').hidden = false;
  renderEndpoints();
  renderLoading();
  clearInterval(state.loadingTimer);
  // The elapsed time is counted here, progress events may be minutes apart on a slow server.
  state.loadingTimer = setInterval(renderLoading, 250);
}

function stopLoading() {
  clearInterval(state.loadingTimer);
  state.loading = null;
  $('loadingBox').hidden = true;
  if (!state.result) showWorkspace(false);
  renderEndpoints();
}

function setProgress(data) {
  if (!state.loading) return;
  if (typeof data.percent === 'number') state.loading.percent = data.percent;
  if (data.phase) state.loading.phase = data.phase;
  renderLoading();
}

function renderLoading() {
  const l = state.loading;
  if (!l) return;
  const percent = Math.max(0, Math.min(100, l.percent));
  const seconds = Math.round((performance.now() - l.start) / 1000);
  $('loadingStep').textContent = t(PHASE_KEYS[l.phase] ?? 'phaseConnecting');
  $('loadingMeta').textContent = t('progressMeta', { percent, seconds });
  $('loadingFill').style.width = `${percent}%`;
  setStatus({ key: 'progressLine', vars: { source: l.source, target: l.target, percent } }, 'busy');
}

// ================= session lifetime =================

// The server keeps the result of this tab until the tab says it is closed. A regular touch tells it
// that the tab is still open, a browser that crashed simply stops touching.
function startKeepAlive() {
  clearInterval(state.keepAlive);
  state.keepAlive = setInterval(() => {
    if (state.runId) fetch(`/api/runs/${state.runId}/touch`, { method: 'POST' }).catch(() => {});
  }, 60_000);
}

function releaseSession() {
  if (!state.runId) return;
  navigator.sendBeacon(`/api/runs/${state.runId}/dispose`);
  state.runId = null;
  clearInterval(state.keepAlive);
}

// ================= result tree =================

// SSDT order: what is dropped, what changes, what is created. Objects that could not be read come
// last, they are never deployed and are never counted as equal.
const GROUPS = [
  { action: 'Delete', cls: 'delete', key: 'groupDelete' },
  { action: 'Change', cls: 'change', key: 'groupChange' },
  { action: 'Add', cls: 'add', key: 'groupAdd' },
  { action: 'Indeterminate', cls: 'indet', key: 'groupIndeterminate' },
];

const ACTION_ICON = { Add: '+', Change: '~', Delete: '−', Indeterminate: '?' };

// Folder order inside an object, as in the SSDT tree. Unknown folders follow alphabetically.
const CATEGORY_ORDER = ['Columns', 'Primary Key', 'Unique Constraints', 'Indexes', 'Foreign Keys',
  'Check Constraints', 'Default Constraints', 'Statistics', 'XML Indexes', 'Spatial Indexes',
  'Full-Text', 'Properties', 'Set Options', 'Permissions', 'Extended Properties', 'Database Settings'];

const objKey = (c) => `${c.objectType}|${c.schema}|${c.name}`;
const deployable = (c) => c.action !== 'Indeterminate';
const fullName = (c) => (!c.schema || c.objectType === 'Schema' ? c.name : `${c.schema}.${c.name}`);

function visibleChanges() {
  if (!state.result) return [];
  const term = $('search').value.trim().toLowerCase();
  const type = $('typeFilter').value;
  return state.result.changes.filter((c) =>
    (!type || c.objectType === type) && (!term || `${c.schema}.${c.name}`.toLowerCase().includes(term)));
}

function fillTypeFilter() {
  const types = [...new Set(state.result.changes.map((c) => c.objectType))].sort();
  const current = $('typeFilter').value;
  $('typeFilter').innerHTML = `<option value="">${esc(t('allTypes'))}</option>` +
    types.map((ty) => `<option value="${esc(ty)}" ${ty === current ? 'selected' : ''}>${esc(typeLabel(ty))}</option>`).join('');
}

// Objects that take part in a possible rename, flagged in the tree.
function renameKeys() {
  const keys = new Map();
  for (const r of state.result?.renames ?? []) {
    keys.set(`${r.objectType}|${r.removedSchema}|${r.removedName}`, `${r.addedSchema}.${r.addedName}`);
    keys.set(`${r.objectType}|${r.addedSchema}|${r.addedName}`, `${r.removedSchema}.${r.removedName}`);
  }
  return keys;
}

function renderTree() {
  const tree = $('tree');
  renderPicked();
  if (!state.result) { tree.innerHTML = ''; return; }

  const changes = visibleChanges();
  if (state.result.changes.length === 0) {
    tree.innerHTML = `<p class="missing">${esc(t('noDifferences'))}</p>`;
    return;
  }
  if (changes.length === 0) {
    tree.innerHTML = `<p class="missing">${esc(t('noMatch'))}</p>`;
    return;
  }

  const renames = renameKeys();
  let html = '';
  for (const group of GROUPS) {
    const rows = changes.filter((c) => c.action === group.action);
    if (rows.length === 0) continue;

    const groupKey = group.action;
    const open = !state.collapsed.has(groupKey);
    html += headerRow('group', group.cls, groupKey, 0, t(group.key), rows, open);
    if (!open) continue;

    for (const type of [...new Set(rows.map((c) => c.objectType))].sort()) {
      const typeRows = rows.filter((c) => c.objectType === type);
      const typeKey = `${group.action}#${type}`;
      const typeOpen = !state.collapsed.has(typeKey);
      html += headerRow('type-group', group.cls, typeKey, 1, typeLabel(type), typeRows, typeOpen);
      if (!typeOpen) continue;

      for (const change of typeRows) {
        html += objectRow(change, renames);
        if (!state.expanded.has(objKey(change))) continue;
        for (const category of orderedCategories(change.children)) {
          html += `<div class="row-cat"><span class="c-type ind-3">${esc(typeLabel(category))}</span><span></span><span></span><span></span></div>`;
          for (const child of change.children.filter((ch) => ch.category === category)) html += childRow(child);
        }
      }
    }
  }

  if (state.result.truncated)
    html += `<p class="missing">${esc(t('listLimited', { n: num(state.result.changes.length) }))}</p>`;

  const scroll = $('treeWrap').scrollTop;
  tree.innerHTML = html;
  $('treeWrap').scrollTop = scroll;
}

// A group or type header with a check box that selects every deployable object below it.
function headerRow(cls, actionCls, key, depth, label, rows, open) {
  const pickable = rows.filter(deployable);
  const picked = pickable.filter((c) => state.checked.has(objKey(c))).length;
  const box = pickable.length === 0 ? '' :
    `<input type="checkbox" class="pick" data-pick-group="${esc(key)}" ${picked === pickable.length ? 'checked' : ''}
       ${picked > 0 && picked < pickable.length ? 'data-mixed="true"' : ''} aria-label="${esc(t('selectGroup', { g: label }))}">`;
  return `<div class="${cls} ${actionCls}" data-toggle-group="${esc(key)}">
    <span class="c-type ind-${depth}"><span class="caret">${open ? '▾' : '▸'}</span>
      <span class="gname">${esc(label)}</span><span class="gcount">${num(rows.length)}</span></span>
    <span></span><span class="c-mid">${box}</span><span></span>
  </div>`;
}

function objectRow(change, renames) {
  const key = objKey(change);
  const name = esc(fullName(change));
  const expandable = change.children.length > 0;
  const open = state.expanded.has(key);
  const selected = state.selected === key ? ' selected' : '';
  const dim = deployable(change) && !state.checked.has(key) ? ' dim' : '';
  const box = deployable(change)
    ? `<input type="checkbox" class="pick" data-pick="${esc(key)}" ${state.checked.has(key) ? 'checked' : ''} aria-label="${esc(t('include', { name: fullName(change) }))}">`
    : '';
  const rename = renames.has(key)
    ? `<span class="flag rename" title="${esc(t('renameFlagTip', { other: renames.get(key) }))}">${esc(t('renameFlag'))}</span>` : '';
  const note = change.action === 'Indeterminate'
    ? `<span class="note">${esc(t('unreadableBecause', { reason: coreText(change.note ?? '', LANG) }))}</span>` : '';
  const warn = change.willBlock
    ? `<button class="warn-jump" data-risk="${esc(key)}" title="${esc(t('riskJump'))}" aria-label="${esc(t('riskJump'))}">⚠</button>` : '';

  return `<div class="row-obj${selected}${dim}" data-key="${esc(key)}" tabindex="-1">
    <span class="c-type ind-2"><span class="caret" data-expand="${esc(key)}">${expandable ? (open ? '▾' : '▸') : ''}</span></span>
    <span class="c-name">${change.action === 'Delete' ? '' : name}${change.action === 'Add' ? rename : ''}</span>
    <span class="c-mid">${box}<span class="act ${change.action}" title="${esc(t('action' + change.action))}">${ACTION_ICON[change.action]}</span></span>
    <span class="c-name">${change.action === 'Add' ? '' : name}${change.action === 'Delete' ? rename : ''}${note}${warn}</span>
  </div>`;
}

function childRow(child) {
  const name = esc(child.qualifiedName);
  const detail = child.detail ? `<span class="child-detail">${esc(coreText(child.detail, LANG))}</span>` : '';
  return `<div class="row-child">
    <span class="c-type ind-4">${esc(typeLabel(child.itemType))}</span>
    <span class="c-name">${child.action === 'Delete' ? '' : name}</span>
    <span class="c-mid"><span class="act ${child.action}">${ACTION_ICON[child.action]}</span></span>
    <span class="c-name">${child.action === 'Add' ? '' : name}${detail}</span>
  </div>`;
}

function orderedCategories(children) {
  const present = new Set(children.map((c) => c.category));
  return [...CATEGORY_ORDER.filter((c) => present.has(c)),
    ...[...present].filter((c) => !CATEGORY_ORDER.includes(c)).sort()];
}

// Group boxes are drawn checked or not, a partly selected group shows the mixed state.
function markMixedBoxes() {
  for (const box of $('tree').querySelectorAll('[data-mixed]')) box.indeterminate = true;
}

function onTreeClick(e) {
  const target = e.target;

  if (target.dataset.risk) {
    jumpToRisk(target.dataset.risk);
    return;
  }

  if (target.dataset.pickGroup !== undefined) {
    const key = target.dataset.pickGroup;
    const [action, type] = key.split('#');
    for (const c of visibleChanges())
      if (deployable(c) && c.action === action && (!type || c.objectType === type))
        target.checked ? state.checked.add(objKey(c)) : state.checked.delete(objKey(c));
    renderAll();
    return;
  }

  if (target.dataset.pick !== undefined) {
    target.checked ? state.checked.add(target.dataset.pick) : state.checked.delete(target.dataset.pick);
    renderAll();
    return;
  }

  if (target.dataset.expand) {
    toggle(state.expanded, target.dataset.expand);
    renderTree();
    markMixedBoxes();
    return;
  }

  const header = target.closest('[data-toggle-group]');
  if (header) {
    toggle(state.collapsed, header.dataset.toggleGroup);
    renderTree();
    markMixedBoxes();
    return;
  }

  const row = target.closest('.row-obj');
  if (row) selectObject(row.dataset.key);
}

const toggle = (set, key) => (set.has(key) ? set.delete(key) : set.add(key));

function selectObject(key) {
  state.selected = key;
  renderTree();
  markMixedBoxes();
  $('tree').querySelector('.row-obj.selected')?.scrollIntoView({ block: 'nearest' });
  const change = state.result?.changes.find((c) => objKey(c) === key);
  if (change) loadDetail(change);
}

// Opens an object from the risk or rename view. A filter, a search or a closed group that hides its
// row is undone first, otherwise the jump would end in a tree without a selected object.
function goToObject(key) {
  const change = state.result?.changes.find((c) => objKey(c) === key);
  if (change && !visibleChanges().includes(change)) {
    $('search').value = '';
    $('typeFilter').value = '';
  }
  if (change) {
    state.collapsed.delete(change.action);
    state.collapsed.delete(`${change.action}#${change.objectType}`);
  }
  showView('tree');
  selectObject(key);
}

// Up and down move through the objects of the tree, right and left open and close the selected one,
// space includes or leaves out the selected object.
function onTreeKey(e) {
  if (!state.result) return;
  const rows = [...$('tree').querySelectorAll('.row-obj')];
  const index = rows.findIndex((r) => r.dataset.key === state.selected);

  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault();
    const next = rows[Math.max(0, Math.min(rows.length - 1, index + (e.key === 'ArrowDown' ? 1 : -1)))];
    if (next) selectObject(next.dataset.key);
  } else if ((e.key === 'ArrowRight' || e.key === 'ArrowLeft') && state.selected) {
    e.preventDefault();
    const open = e.key === 'ArrowRight';
    if (open !== state.expanded.has(state.selected)) toggle(state.expanded, state.selected);
    renderTree();
    markMixedBoxes();
  } else if (e.key === ' ' && state.selected) {
    e.preventDefault();
    const change = state.result.changes.find((c) => objKey(c) === state.selected);
    if (change && deployable(change)) { toggle(state.checked, state.selected); renderAll(); }
  }
}

function renderPicked() {
  const deployableCount = state.result ? state.result.changes.filter(deployable).length : 0;
  $('pickedInfo').textContent = state.result
    ? t('pickedInfo', { n: num(state.checked.size), total: num(deployableCount) }) : '';
}

function selectAll(on) {
  for (const c of visibleChanges()) if (deployable(c)) on ? state.checked.add(objKey(c)) : state.checked.delete(objKey(c));
  renderAll();
}

// ================= summary, notices and renames =================

function renderSummary() {
  const r = state.result;
  if (!r) { $('summaryBar').innerHTML = ''; $('noticeBar').hidden = true; return; }
  const chip = (cls, key, n) => `<span class="chip ${cls}"><b>${num(n)}</b> ${esc(t(key))}</span>`;
  $('summaryBar').innerHTML =
    chip('delete', 'countDelete', r.deleteCount) + chip('change', 'countChange', r.changeCount) +
    chip('add', 'countAdd', r.addCount) +
    (r.indeterminateCount ? chip('indet', 'countIndeterminate', r.indeterminateCount) : '') +
    chip('equal', 'countEqual', r.equal) +
    `<span class="chip muted">${esc(t('durationChip', { seconds: (r.durationMs / 1000).toFixed(1) }))}</span>`;

  const notices = [];
  if (r.indeterminateCount)
    notices.push(`<p class="warn">${esc(t('indeterminateNotice', { n: num(r.indeterminateCount) }))}</p>`);
  if (r.renames.length)
    notices.push(`<p class="warn">${esc(t('renameNotice', { n: num(r.renames.length) }))}</p>`);
  for (const w of r.warnings) notices.push(`<p>${esc(coreText(w, LANG))}</p>`);
  $('noticeBar').innerHTML = notices.join('');
  $('noticeBar').hidden = notices.length === 0;
  $('renameCount').textContent = num(r.renames.length);
  const blocking = r.risks.filter((x) => x.willBlock).length;
  $('blockCount').textContent = num(blocking);
  $('blockCount').classList.toggle('zero', blocking === 0);
}

function renderRenames() {
  const renames = state.result?.renames ?? [];
  if (renames.length === 0) {
    $('renameWrap').innerHTML = `<p class="missing">${esc(t('noRenames'))}</p>`;
    return;
  }
  $('renameWrap').innerHTML = `<p class="hint pad">${esc(t('renamesIntro'))}</p>
    <table class="grid">
      <thead><tr><th>${esc(t('type'))}</th><th>${esc(t('renameOld'))}</th><th></th><th>${esc(t('renameNew'))}</th><th>${esc(t('renameBasis'))}</th></tr></thead>
      <tbody>${renames.map((r) => `<tr>
        <td>${esc(typeLabel(r.objectType))}</td>
        <td class="mono"><a href="#" data-goto="${esc(`${r.objectType}|${r.removedSchema}|${r.removedName}`)}">${esc(r.removedSchema)}.${esc(r.removedName)}</a></td>
        <td>→</td>
        <td class="mono"><a href="#" data-goto="${esc(`${r.objectType}|${r.addedSchema}|${r.addedName}`)}">${esc(r.addedSchema)}.${esc(r.addedName)}</a></td>
        <td>${esc(t(r.basis.startsWith('identical column') ? 'basisColumns' : 'basisBody'))}</td>
      </tr>`).join('')}</tbody>
    </table>`;
}

function showView(view) {
  state.view = view;
  for (const tab of document.querySelectorAll('.vtab')) tab.classList.toggle('active', tab.dataset.view === view);
  $('treeWrap').hidden = view !== 'tree';
  $('gridhead').hidden = view !== 'tree';
  $('renameWrap').hidden = view !== 'renames';
  $('riskWrap').hidden = view !== 'risks';
  // The definitions panel belongs to the tree, the other views get the whole height.
  $('workspace').classList.toggle('single', view !== 'tree');
  if (view === 'risks') loadGated();
}

function renderAll() {
  renderSummary();
  renderTree();
  markMixedBoxes();
  renderRenames();
  renderRisks();
}

// ================= definitions panel =================

async function loadDetail(change) {
  state.detail = { loading: true, change };
  renderDetail();

  // Moving quickly through the tree sends several requests, only the answer to the last one is drawn.
  const seq = ++state.detailSeq;
  const query = new URLSearchParams({ type: change.objectType, schema: change.schema, name: change.name });
  try {
    const response = await fetch(`/api/runs/${state.runId}/detail?${query}`);
    if (seq !== state.detailSeq) return;
    state.detail = response.ok ? { change, data: await response.json() } : { change, missing: true };
  } catch {
    if (seq !== state.detailSeq) return;
    state.detail = { change, missing: true };
  }
  if (seq === state.detailSeq) renderDetail();
}

function renderDetail() {
  const detail = state.detail;
  const body = $('defBody');
  state.hunks = [];
  state.hunkIndex = -1;

  if (!detail) {
    $('defTitle').textContent = t('objectDefinitions');
    body.innerHTML = `<p class="missing">${esc(t('selectRow'))}</p>`;
    updateDiffNav();
    return;
  }

  const change = detail.change;
  $('defTitle').textContent = `${typeLabel(change.objectType)} ${fullName(change)}`;
  if (detail.loading || detail.missing) {
    body.innerHTML = `<p class="missing">${esc(t(detail.loading ? 'loading' : 'noDefinition'))}</p>`;
    updateDiffNav();
    return;
  }

  const d = detail.data;
  if (d.sourceUnreadable || d.targetUnreadable) {
    body.innerHTML = `<div class="unreadable">
      <p><b>${esc(t('cannotCompare'))}</b></p>
      ${d.sourceUnreadable ? `<p>${esc(t('source'))}: ${esc(d.sourceUnreadable)}</p>` : ''}
      ${d.targetUnreadable ? `<p>${esc(t('target'))}: ${esc(d.targetUnreadable)}</p>` : ''}
      <p class="hint">${esc(t('cannotCompareHint'))}</p></div>`;
    updateDiffNav();
    return;
  }

  // The script is the full text. Some differences (permissions, extended properties, settings) do not
  // show in the CREATE text, both scripts then look the same while the canonical texts differ. In that
  // case the canonical text is shown, an empty diff would read as "no difference".
  const hasScript = d.sourceScript !== null || d.targetScript !== null;
  const scriptsSame = hasScript && (d.sourceScript ?? '') === (d.targetScript ?? '')
    && (d.sourceText ?? '') !== (d.targetText ?? '');
  const useScript = hasScript && !$('showCanonical').checked && !scriptsSame;
  const left = useScript ? d.sourceScript : d.sourceText;
  const right = useScript ? d.targetScript : d.targetText;
  // The source is on the left. An object to add is only there, an object to delete only on the target.
  const leftExists = change.action !== 'Delete';
  const rightExists = change.action !== 'Add';

  const rows = alignLines(leftExists ? left ?? '' : '', rightExists ? right ?? '' : '');
  state.hunks = hunkStarts(rows);
  const starts = new Set(state.hunks);
  const leftHtml = useScript && leftExists ? highlightLines((left ?? '').split('\n')) : null;
  const rightHtml = useScript && rightExists ? highlightLines((right ?? '').split('\n')) : null;

  const pane = (side, highlighted) => rows.map((row, i) => {
    const hunk = starts.has(i) ? ' hunk' : '';
    if (row[side] === null) return `<div class="dline pad${hunk}" data-row="${i}"><span class="ln"></span><span></span></div>`;
    // Seen from the deployment: a line only in the source is added to the target, a line only on the
    // target is removed from it.
    const cls = row.type === 'same' ? '' : (side === 'left' ? ' add' : ' del');
    const no = row[`${side}No`];
    const code = (highlighted ? highlighted[no - 1] : esc(row[side])) || '&nbsp;';
    return `<div class="dline${cls}${hunk}" data-row="${i}"><span class="ln">${no}</span><span class="code">${code}</span></div>`;
  }).join('');

  const side = (exists, sideKey, html) => `<div class="diff-pane">
      <div class="pane-head">${esc(t(sideKey))}${exists ? '' : ` · ${esc(t('notOnThisSide'))}`}</div>
      ${exists ? html : `<p class="missing">${esc(t('notOnThisSide'))}</p>`}</div>`;

  body.innerHTML = (scriptsSame && !$('showCanonical').checked ? `<p class="diff-hint">${esc(t('metaOnlyDiff'))}</p>` : '') +
    `<div class="diff-grid">${side(leftExists, 'source', pane('left', leftHtml))}${side(rightExists, 'target', pane('right', rightHtml))}</div>`;

  updateDiffNav();
  if (state.hunks.length) gotoHunk(0);
}

function updateDiffNav() {
  const total = state.hunks.length;
  const comparable = state.detail?.data && !state.detail.data.sourceUnreadable && !state.detail.data.targetUnreadable;
  $('diffCount').textContent = comparable
    ? (total === 0 ? t('noLineDiff') : t('diffOfTotal', { i: Math.max(1, state.hunkIndex + 1), n: total })) : '';
  $('prevDiff').disabled = total === 0;
  $('nextDiff').disabled = total === 0;
}

// Brings the block to the middle of the panel, so the lines around it are visible too.
function gotoHunk(index) {
  const total = state.hunks.length;
  if (total === 0) return;
  state.hunkIndex = ((index % total) + total) % total;
  const row = state.hunks[state.hunkIndex];
  for (const el of $('defBody').querySelectorAll('.dline.current')) el.classList.remove('current');
  for (const el of $('defBody').querySelectorAll(`.dline[data-row="${row}"]`)) {
    el.classList.add('current');
  }
  $('defBody').querySelector(`.dline[data-row="${row}"]`)?.scrollIntoView({ block: 'center' });
  updateDiffNav();
}

// ================= deployment risk =================

const RISK_KEYS = { Safe: 'riskSafe', InPlace: 'riskInPlace', BlockedIfNotEmpty: 'riskBlocked', DataLoss: 'riskDataLoss' };

function renderRisks() {
  const risks = state.result?.risks ?? [];
  if (risks.length === 0) {
    $('riskTable').innerHTML = `<p class="missing">${esc(t('noTableRisks'))}</p>`;
    return;
  }
  $('riskTable').innerHTML = `<table class="grid risks">
    <thead><tr><th>${esc(t('table'))}</th><th>${esc(t('riskLevel'))}</th><th class="num">${esc(t('targetRows'))}</th>
      <th>${esc(t('riskOutcome'))}</th><th>${esc(t('findings'))}</th></tr></thead>
    <tbody>${risks.map((r) => `<tr class="${r.willBlock ? 'blocks' : ''}" data-risk-row="${esc(`Table|${r.schema}|${r.name}`)}">
      <td class="mono"><a href="#" data-goto="${esc(`Table|${r.schema}|${r.name}`)}">${esc(r.schema)}.${esc(r.name)}</a></td>
      <td><span class="level ${r.risk}">${esc(t(RISK_KEYS[r.risk] ?? 'riskSafe'))}</span></td>
      <td class="num">${r.rows === null ? esc(t('unknownRows')) : num(r.rows)}</td>
      <td>${esc(t(r.willBlock ? (r.conditionalOnly ? 'outcomeMayFail' : 'outcomeBlocks') : 'outcomeOk'))}</td>
      <td><ul class="findings">${r.findings.map((f) => `<li><span class="level ${f.risk}"></span>
        <b>${esc(uiLabel(f.column, LANG))}</b> ${esc(coreText(f.description, LANG))}</li>`).join('')}</ul></td>
    </tr>`).join('')}</tbody></table>`;
}

function jumpToRisk(key) {
  showView('risks');
  const row = $('riskTable').querySelector(`[data-risk-row="${CSS.escape(key)}"]`);
  if (!row) return;
  row.scrollIntoView({ block: 'center' });
  row.classList.add('flash');
  setTimeout(() => row.classList.remove('flash'), 1500);
}

// The steps safe mode holds back, or with safe mode off the data loss steps the script will run.
// They come from the same builder as the script, for the current selection.
let gatedSeq = 0;
async function loadGated() {
  if (!state.result || !state.runId) return;
  const seq = ++gatedSeq;
  const safe = $('safeMode').checked;
  $('gatedList').innerHTML = `<p class="hint pad">${esc(t('loading'))}</p>`;
  const script = await requestScript(!safe, true);
  if (seq !== gatedSeq) return;   // the switch was used again, only the last answer is shown
  if (!script) { $('gatedList').innerHTML = `<p class="hint pad">${esc(t('scriptFailed'))}</p>`; return; }

  const steps = safe ? script.heldBack : script.dataLossSteps;
  const intro = safe ? t('heldBackIntro', { n: num(steps.length) }) : t('dataLossIntro', { n: num(steps.length) });
  $('gatedList').innerHTML = `<p class="hint pad">${esc(intro)}</p>` + (steps.length === 0 ? '' :
    `<table class="grid"><thead><tr><th>${esc(t('table'))}</th><th>${esc(t('column'))}</th><th>${esc(t('step'))}</th><th>SQL</th></tr></thead>
     <tbody>${steps.map((g) => `<tr><td class="mono">${esc(g.schema)}.${esc(g.table)}</td><td class="mono">${esc(uiLabel(g.column, LANG))}</td>
       <td>${esc(coreText(g.description, LANG))}</td><td class="mono sql">${esc(g.sql)}</td></tr>`).join('')}</tbody></table>`);
}

// ================= settings =================

// The comparison options of the SSDT Schema Compare dialog that SchemaDiff applies. They are kept in
// this browser, so every viewer has their own.
const OPTION_GROUPS = [
  { key: 'optGroupText', options: ['ignoreWhitespace', 'ignoreComments', 'ignoreKeywordCasing', 'ignoreSemicolons'] },
  { key: 'optGroupTables', options: ['ignoreColumnOrder', 'ignoreCollation', 'ignoreIdentitySeed', 'ignoreIdentityIncrement'] },
  { key: 'optGroupIndexes', options: ['ignoreIndexPhysical', 'ignoreFillFactor', 'ignoreIndexPadding', 'ignoreDataCompression'] },
  { key: 'optGroupModules', options: ['ignoreAnsiNulls', 'ignoreQuotedIdentifiers', 'ignoreDmlTriggerState'] },
  { key: 'optGroupNames', options: ['ignoreSystemNamedConstraints', 'caseSensitiveNames', 'caseSensitiveColumnNames'] },
];

const DEFAULT_SETTINGS = {
  ignoreWhitespace: true, ignoreComments: true, ignoreKeywordCasing: false, ignoreSemicolons: false,
  ignoreColumnOrder: false, ignoreCollation: false, ignoreIdentitySeed: false, ignoreIdentityIncrement: false,
  ignoreIndexPhysical: false, ignoreFillFactor: true, ignoreIndexPadding: false, ignoreDataCompression: false,
  ignoreAnsiNulls: true, ignoreQuotedIdentifiers: true, ignoreDmlTriggerState: false,
  ignoreSystemNamedConstraints: true, caseSensitiveNames: false, caseSensitiveColumnNames: false,
  maxQueries: 16,
};

// Unknown or broken stored values fall back to the defaults, a stale browser never sends nonsense.
function loadSettings() {
  try {
    const stored = JSON.parse(readSetting('options') ?? '{}');
    const merged = { ...DEFAULT_SETTINGS };
    for (const key of Object.keys(DEFAULT_SETTINGS))
      if (typeof stored[key] === typeof DEFAULT_SETTINGS[key]) merged[key] = stored[key];
    merged.maxQueries = Math.max(1, Math.min(64, Math.round(merged.maxQueries)));
    return merged;
  } catch {
    return { ...DEFAULT_SETTINGS };
  }
}

let settings = loadSettings();

function openSettings() {
  renderSettings(settings);
  $('settingsScrim').hidden = false;
  $('settingsDialog').hidden = false;
}

function closeSettings() {
  $('settingsScrim').hidden = true;
  $('settingsDialog').hidden = true;
}

function renderSettings(values) {
  $('settingsBody').innerHTML = OPTION_GROUPS.map((group) => `
    <fieldset class="opt-group"><legend>${esc(t(group.key))}</legend>
      ${group.options.map((o) => `<label class="check opt"><input type="checkbox" data-option="${o}" ${values[o] ? 'checked' : ''}>
        <span>${esc(t(`opt_${o}`))}</span></label>`).join('')}
    </fieldset>`).join('') + `
    <fieldset class="opt-group"><legend>${esc(t('optGroupServer'))}</legend>
      <label class="row"><span>${esc(t('opt_maxQueries'))}</span>
        <input type="number" class="input" id="optMaxQueries" min="1" max="64" value="${values.maxQueries}"></label>
    </fieldset>`;
}

function saveSettings() {
  const next = { ...settings };
  for (const box of $('settingsBody').querySelectorAll('[data-option]')) next[box.dataset.option] = box.checked;
  next.maxQueries = Math.max(1, Math.min(64, parseInt($('optMaxQueries').value, 10) || DEFAULT_SETTINGS.maxQueries));
  settings = next;
  writeSetting('options', JSON.stringify(settings));
  closeSettings();
  if (state.result) setStatus({ key: 'settingsChanged' });
}

// ================= script =================

function selectionPayload() {
  const deployableCount = state.result.changes.filter(deployable).length;
  // A truncated list cannot name every object. With everything ticked the server takes all differences.
  if (state.result.truncated && state.checked.size === deployableCount) return null;
  return [...state.checked].map((key) => {
    const [objectType, schema, ...name] = key.split('|');
    return { objectType, schema, name: name.join('|') };
  });
}

async function requestScript(allowDataLoss, includeDrops) {
  try {
    const response = await fetch(`/api/runs/${state.runId}/script`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ allowDataLoss, includeDrops, selection: selectionPayload() }),
    });
    return response.ok ? await response.json() : null;
  } catch {
    return null;
  }
}

function openScript() {
  if (!state.result) return;
  $('scriptSafe').checked = $('safeMode').checked;
  $('scriptScrim').hidden = false;
  $('scriptDialog').hidden = false;
  showScriptTab('deploy');
  generateScript();
}

function closeScript() {
  $('scriptScrim').hidden = true;
  $('scriptDialog').hidden = true;
}

// A new comparison starts with an empty dialog. The script, the messages and the outcome of the last
// run belong to the comparison before it.
function resetScript() {
  scriptSeq++;
  state.script = null;
  $('scriptInfo').innerHTML = '';
  $('scriptCode').innerHTML = '';
  $('execMessages').innerHTML = '';
  $('recompareBtn').hidden = true;
  setExecStatus(null);
}

// Changing the options quickly sends several requests, only the answer to the last one is shown.
let scriptSeq = 0;
async function generateScript() {
  const seq = ++scriptSeq;
  state.script = null;
  syncRunButtons();
  $('scriptInfo').innerHTML = `<span class="hint">${esc(t('generating'))}</span>`;
  $('scriptCode').innerHTML = '';
  const script = await requestScript(!$('scriptSafe').checked, $('scriptDrops').checked);
  if (seq !== scriptSeq) return;
  if (!script) { $('scriptInfo').innerHTML = `<span class="error">${esc(t('scriptFailed'))}</span>`; return; }
  state.script = script;
  renderScript();
}

function activeSql() {
  if (!state.script) return '';
  return state.scriptTab === 'rollback' ? state.script.rollbackSql : state.script.sql;
}

// Very large scripts are shown without highlighting, so the page stays responsive.
const HIGHLIGHT_LIMIT = 400_000;

function renderScript() {
  const s = state.script;
  if (!s) return;
  const chips = [
    `<span class="chip">${esc(t('scriptObjects', { n: num(s.includedCount) }))}</span>`,
    s.heldBack.length ? `<span class="chip change">${esc(t('scriptHeldBack', { n: num(s.heldBack.length) }))}</span>` : '',
    s.dataLossSteps.length ? `<span class="chip delete">${esc(t('scriptDataLoss', { n: num(s.dataLossSteps.length) }))}</span>` : '',
    s.blockingCount ? `<span class="chip delete">${esc(t('scriptBlocking', { n: num(s.blockingCount) }))}</span>` : '',
    s.skipped.length ? `<span class="chip">${esc(t('scriptSkipped', { n: num(s.skipped.length) }))}</span>` : '',
    s.excludedCount ? `<span class="chip">${esc(t('scriptExcluded', { n: num(s.excludedCount) }))}</span>` : '',
    s.hasStepsOutsideTransaction ? `<span class="chip">${esc(t('scriptOutsideTx'))}</span>` : '',
    s.hadDependencyCycle ? `<span class="chip change">${esc(t('scriptCycle'))}</span>` : '',
  ].join('');
  $('scriptInfo').innerHTML = s.isEmpty ? `<span class="hint">${esc(t('scriptEmpty'))}</span> ${chips}` : chips;

  const sql = activeSql();
  const lines = sql.split('\n');
  const html = sql.length <= HIGHLIGHT_LIMIT ? highlightLines(lines) : lines.map((l) => esc(l));
  $('scriptCode').innerHTML = html.map((line, i) =>
    `<div class="cline"><span class="ln">${i + 1}</span><span class="code">${line || '&nbsp;'}</span></div>`).join('');
  syncRunButtons();
}

function showScriptTab(tab) {
  state.scriptTab = tab;
  for (const b of document.querySelectorAll('.stab')) b.classList.toggle('active', b.dataset.tab === tab);
  $('scriptCode').hidden = tab === 'messages';
  $('execMessages').hidden = tab !== 'messages';
  $('scriptInfo').hidden = tab === 'messages';
  if (tab !== 'messages') renderScript();
  syncRunButtons();
}

function syncRunButtons() {
  const onScript = state.scriptTab !== 'messages';
  $('copyBtn').hidden = !onScript;
  $('downloadBtn').hidden = !onScript;
  $('copyBtn').disabled = !state.script;
  $('downloadBtn').disabled = !state.script;
  $('runBtn').hidden = !onScript || state.executing;
  $('runBtn').disabled = !state.script || state.script.isEmpty;
  $('runBtn').textContent = t(state.scriptTab === 'rollback' ? 'runRollback' : 'runOnTarget');
  $('execCancelBtn').hidden = !state.executing;
}

async function copyScript() {
  try {
    await navigator.clipboard.writeText(activeSql());
    setExecStatus({ key: 'copied' });
  } catch {
    setExecStatus({ key: 'copyFailed' }, 'error');
  }
}

function downloadScript() {
  if (!state.script) return;
  const name = state.scriptTab === 'rollback'
    ? state.script.fileName.replace(/-deploy\.sql$/, '-rollback.sql') : state.script.fileName;
  const url = URL.createObjectURL(new Blob([activeSql()], { type: 'text/plain;charset=utf-8' }));
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.click();
  URL.revokeObjectURL(url);
}

// ================= execution =================

function confirmRun() {
  if (!state.script || !state.result || state.executing) return;
  const rollback = state.scriptTab === 'rollback';
  $('confirmTarget').textContent = t(rollback ? 'confirmRollbackTarget' : 'confirmTarget', { target: state.result.targetLabel });
  $('confirmText').textContent = t(state.script.heldBack.length && !rollback ? 'confirmTextHeld' : 'confirmText',
    { n: num(state.script.heldBack.length) });
  $('confirmScrim').hidden = false;
  $('confirmDialog').hidden = false;
  $('confirmNo').focus();
}

function closeConfirm() {
  $('confirmScrim').hidden = true;
  $('confirmDialog').hidden = true;
}

async function runScript() {
  closeConfirm();
  if (!state.script || state.executing) return;
  const sql = activeSql();
  $('execMessages').innerHTML = '';
  $('recompareBtn').hidden = true;
  state.executing = true;
  $('execDot').hidden = false;
  setExecStatus({ key: 'runStarted', vars: { target: state.result.targetLabel } }, 'busy');
  showScriptTab('messages');
  renderEndpoints();

  let response;
  try {
    response = await fetch(`/api/runs/${state.runId}/execute`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sql }),
    });
  } catch (error) {
    appendMessage({ kind: 'error', text: error.message });
    endRun('runFailed', 'error');
    return;
  }
  if (!response.ok) {
    const data = await response.json().catch(() => ({}));
    appendMessage({ kind: 'error', text: data.error ?? t('runFailed') });
    endRun('runFailed', 'error');
    return;
  }

  const events = new EventSource(`/api/runs/${state.runId}/execute/events`);
  state.execEvents = events;
  let done = false;
  events.addEventListener('message', (e) => appendMessage(JSON.parse(e.data)));
  events.addEventListener('progress', (e) => {
    const p = JSON.parse(e.data);
    if (!done && p.total) setExecStatus({ key: 'runProgress', vars: { done: num(p.done), total: num(p.total) } }, 'busy');
  });
  events.addEventListener('finished', (e) => {
    done = true;
    events.close();
    const f = JSON.parse(e.data);
    finishRun(f.success ? 'runSucceeded' : f.cancelled ? 'runCancelled' : 'runFailed', f.success ? 'ok' : 'error');
  });
  events.onerror = () => {
    if (done) return;
    events.close();
    finishRun('runLost', 'error');
  };
}

function finishRun(key, kind) {
  endRun(key, kind);
  // The database has changed, the comparison on screen no longer describes it.
  $('recompareBtn').hidden = false;
}

function endRun(key, kind) {
  state.executing = false;
  $('execDot').hidden = true;
  setExecStatus({ key }, kind);
  syncRunButtons();
  renderEndpoints();
}

// Kept as a message key, so it is translated again when the language changes.
let execStatus = null;
function setExecStatus(next, kind = '') {
  execStatus = next ? { ...next, kind } : null;
  renderExecStatus();
}
function renderExecStatus() {
  $('execStatus').textContent = execStatus ? t(execStatus.key, execStatus.vars) : '';
  $('execStatus').className = `exec-status ${execStatus?.kind ?? ''}`;
}

async function cancelRun() {
  await fetch(`/api/runs/${state.runId}/execute/cancel`, { method: 'POST' }).catch(() => {});
}

// One line of the Messages tab in the SSMS form. Texts of SchemaDiff itself carry a translation key,
// messages of SQL Server are shown as they are.
function appendMessage(m) {
  const box = $('execMessages');
  let html;
  if (m.kind === 'result') {
    html = `<div class="msg-grid"><table class="grid"><thead><tr>${m.columns.map((c) => `<th>${esc(c)}</th>`).join('')}</tr></thead>
      <tbody>${m.rows.slice(0, 200).map((row) => `<tr>${row.map((v) => `<td class="mono">${v === null ? '<i>NULL</i>' : esc(v)}</td>`).join('')}</tr>`).join('')}</tbody></table>
      ${m.rows.length > 200 || m.truncated ? `<p class="hint">${esc(t('gridLimited', { n: num(Math.min(m.rows.length, 200)) }))}</p>` : ''}</div>`;
  } else {
    const text = m.translationKey && hasKey(m.translationKey) ? t(m.translationKey, m.variables ?? undefined) : m.text;
    const head = m.number && m.kind === 'error'
      ? `<div class="msg-head">${esc(t('msgHeader', { number: m.number, level: m.level ?? 0, state: m.state ?? 0, line: m.line ?? 0 }))}</div>` : '';
    html = `<div class="msg ${esc(m.kind)}">${head}${esc(text)}</div>`;
  }
  box.insertAdjacentHTML('beforeend', html);
  box.scrollTop = box.scrollHeight;
}

function recompare() {
  closeScript();
  compare();
}

// ================= splitter =================

// Dragging the bar between the tree and the definitions moves the space between them.
function startSplitDrag(e) {
  const workspace = $('workspace');
  const top = workspace.getBoundingClientRect().top;
  const move = (ev) => {
    const height = Math.max(120, Math.min(workspace.clientHeight - 140, ev.clientY - top));
    workspace.style.setProperty('--upper', `${height}px`);
  };
  const up = () => { window.removeEventListener('pointermove', move); window.removeEventListener('pointerup', up); };
  window.addEventListener('pointermove', move);
  window.addEventListener('pointerup', up);
  e.preventDefault();
}

// ================= events =================

$('sourceBtn').addEventListener('click', () => openConnect('source'));
$('targetBtn').addEventListener('click', () => openConnect('target'));
$('swapBtn').addEventListener('click', swapEndpoints);
$('compareBtn').addEventListener('click', compare);
$('cancelBtn').addEventListener('click', cancelCompare);

$('connClose').addEventListener('click', closeConnect);
$('connCancel').addEventListener('click', closeConnect);
$('connScrim').addEventListener('click', closeConnect);
$('connOk').addEventListener('click', confirmConnection);
$('connTest').addEventListener('click', testConnection);
$('cAuth').addEventListener('change', syncAuthRows);

// Load ahead when the server or the login changes, so the list is ready before the drop-down opens.
for (const id of ['cServer', 'cAuth', 'cUser', 'cPass', 'cEncrypt', 'cTrust']) $(id).addEventListener('change', maybeLoadDatabases);
$('cDatabase').addEventListener('mousedown', maybeLoadDatabases);
$('cDatabase').addEventListener('focus', maybeLoadDatabases);

$('connDialog').addEventListener('keydown', (e) => {
  if (e.key === 'Enter' && e.target.tagName === 'INPUT') { e.preventDefault(); confirmConnection(); }
});

$('tree').addEventListener('click', onTreeClick);
$('treeWrap').addEventListener('keydown', onTreeKey);
$('typeFilter').addEventListener('change', () => { renderTree(); markMixedBoxes(); });
$('search').addEventListener('input', () => { renderTree(); markMixedBoxes(); });
$('selectAllBtn').addEventListener('click', () => selectAll(true));
$('selectNoneBtn').addEventListener('click', () => selectAll(false));
for (const tab of document.querySelectorAll('.vtab')) tab.addEventListener('click', () => showView(tab.dataset.view));
$('renameWrap').addEventListener('click', (e) => {
  const key = e.target.dataset.goto;
  if (!key) return;
  e.preventDefault();
  goToObject(key);
});

$('scriptBtn').addEventListener('click', openScript);
$('scriptClose').addEventListener('click', closeScript);
$('scriptRegenerate').addEventListener('click', generateScript);
$('scriptSafe').addEventListener('change', () => { $('safeMode').checked = $('scriptSafe').checked; generateScript(); });
$('scriptDrops').addEventListener('change', generateScript);
for (const tab of document.querySelectorAll('.stab')) tab.addEventListener('click', () => showScriptTab(tab.dataset.tab));
$('copyBtn').addEventListener('click', copyScript);
$('downloadBtn').addEventListener('click', downloadScript);
$('runBtn').addEventListener('click', confirmRun);
$('confirmNo').addEventListener('click', closeConfirm);
$('confirmScrim').addEventListener('click', closeConfirm);
$('confirmYes').addEventListener('click', runScript);
$('execCancelBtn').addEventListener('click', cancelRun);
$('recompareBtn').addEventListener('click', recompare);
$('safeMode').addEventListener('change', loadGated);
$('riskWrap').addEventListener('click', (e) => {
  const key = e.target.dataset.goto;
  if (!key) return;
  e.preventDefault();
  goToObject(key);
});

$('settingsBtn').addEventListener('click', openSettings);
$('settingsClose').addEventListener('click', closeSettings);
$('settingsScrim').addEventListener('click', closeSettings);
$('settingsSave').addEventListener('click', saveSettings);
$('settingsReset').addEventListener('click', () => renderSettings(DEFAULT_SETTINGS));

document.addEventListener('keydown', (e) => {
  if (e.key !== 'Escape') return;
  if (!$('confirmDialog').hidden) closeConfirm();
  else if (!$('settingsDialog').hidden) closeSettings();
  else if (!$('scriptDialog').hidden) closeScript();
  else if (!$('connDialog').hidden) closeConnect();
});

$('prevDiff').addEventListener('click', () => gotoHunk(state.hunkIndex - 1));
$('nextDiff').addEventListener('click', () => gotoHunk(state.hunkIndex + 1));
$('showCanonical').addEventListener('change', renderDetail);
$('splitter').addEventListener('pointerdown', startSplitDrag);

// F8 and Shift+F8 jump between the differences of the open definition, like the next and previous
// difference commands of Visual Studio.
document.addEventListener('keydown', (e) => {
  if (e.key !== 'F8' || !state.hunks.length) return;
  e.preventDefault();
  gotoHunk(state.hunkIndex + (e.shiftKey ? -1 : 1));
});

window.addEventListener('pagehide', releaseSession);

$('langBtn').addEventListener('click', () => {
  LANG = LANG === 'en' ? 'tr' : 'en';
  writeSetting('lang', LANG);
  applyI18n();
  renderEndpoints();
  renderConnStatus();
  renderStatus();
  if (state.result) {
    fillTypeFilter();
    renderAll();
    renderDetail();
    setStatus({ key: 'resultLine', vars: resultVars(state.result) });
    if (state.view === 'risks') loadGated();
  }
  if (!$('settingsDialog').hidden) renderSettings(settings);
  if (state.script) renderScript();
  syncRunButtons();
  renderExecStatus();
  renderLoading();
});

applyI18n();
renderEndpoints();
loadCapabilities();
