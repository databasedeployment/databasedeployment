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
};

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
  syncAuthRows();
  loadRecent();

  $('connScrim').hidden = false;
  $('connDialog').hidden = false;
  $('cServer').focus();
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

async function loadDatabases() {
  const connection = readDialogConnection();
  if (!connection.server) { setConnStatus({ key: 'enterServerFirst' }, 'error'); return false; }

  setConnStatus({ key: 'listingDatabases' });
  try {
    const response = await fetch('/api/connections/databases', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(connection),
    });
    const data = await response.json();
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
    setConnStatus({ text: error.message }, 'error');
    return false;
  }
}

async function testConnection() {
  setConnStatus({ key: 'testing' });
  try {
    const response = await fetch('/api/connections/test', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(readDialogConnection()),
    });
    const probe = await response.json();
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
    setConnStatus({ text: error.message }, 'error');
  }
}

function confirmConnection() {
  const connection = readDialogConnection();
  if (!connection.server) { setConnStatus({ key: 'serverRequired' }, 'error'); return; }
  if (!connection.database) { setConnStatus({ key: 'databaseRequired' }, 'error'); return; }

  state[state.editing] = connection;
  renderEndpoints();
  closeConnect();
}

// The database list loads by itself once the connection details are complete, instead of through a
// separate "List" button. A signature of the details keeps it from loading the same list again.
let dbLoadedSig = null;
let dbLoading = false;
function connSig() {
  const c = readDialogConnection();
  return [c.server, c.authentication, c.userName ?? '', c.password ?? '', c.encrypt, c.trustServerCertificate].join('|');
}
function maybeLoadDatabases() {
  const c = readDialogConnection();
  if (!c.server) return;
  if (c.authentication === 'SqlLogin' && !c.userName) return;
  const sig = connSig();
  if (dbLoading || sig === dbLoadedSig) return;
  dbLoading = true;
  loadDatabases().then((ok) => { if (ok) dbLoadedSig = sig; }).finally(() => { dbLoading = false; });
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

  const status = $('statusbar');
  if (state.source && state.target) {
    status.textContent = t('pairReady', {
      source: `${state.source.server}.${state.source.database}`,
      target: `${state.target.server}.${state.target.database}`,
    });
  } else {
    status.textContent = t('pickTwo');
  }
}

function swapEndpoints() {
  [state.source, state.target] = [state.target, state.source];
  renderEndpoints();
}

// ================= events =================

$('sourceBtn').addEventListener('click', () => openConnect('source'));
$('targetBtn').addEventListener('click', () => openConnect('target'));
$('swapBtn').addEventListener('click', swapEndpoints);

$('connClose').addEventListener('click', closeConnect);
$('connCancel').addEventListener('click', closeConnect);
$('connScrim').addEventListener('click', closeConnect);
$('connOk').addEventListener('click', confirmConnection);
$('connTest').addEventListener('click', testConnection);
$('cAuth').addEventListener('change', syncAuthRows);

// Load ahead when the server or the login changes, so the list is ready before the drop-down opens.
for (const id of ['cServer', 'cAuth', 'cUser', 'cPass']) $(id).addEventListener('change', maybeLoadDatabases);
$('cDatabase').addEventListener('mousedown', maybeLoadDatabases);
$('cDatabase').addEventListener('focus', maybeLoadDatabases);

$('connDialog').addEventListener('keydown', (e) => {
  if (e.key === 'Escape') { e.preventDefault(); closeConnect(); }
  if (e.key === 'Enter' && e.target.tagName === 'INPUT') { e.preventDefault(); confirmConnection(); }
});

$('langBtn').addEventListener('click', () => {
  LANG = LANG === 'en' ? 'tr' : 'en';
  writeSetting('lang', LANG);
  applyI18n();
  renderEndpoints();
  renderConnStatus();
});

applyI18n();
renderEndpoints();
loadCapabilities();
