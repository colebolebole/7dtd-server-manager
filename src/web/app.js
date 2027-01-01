'use strict';
// The panel: signing in, and one page for each thing to manage.
const root = document.getElementById('app');
const ROLES = [[1, 'Moderator'], [2, 'Manager'], [3, 'Admin']];
const roleName = r => (ROLES.find(x => x[0] === r) || [0, ''])[1];
let me = null, state = null, lines = [], end = 0, timer = 0, page = null, map = null;
let parts = {};      // pieces of the page that change as the state does

document.addEventListener('signedout', () => { if (me && me.user) { me.user = null; start(); } });

async function start() {
  clearTimeout(timer);
  if (map) { map.stop(); map = null; }
  page = null; state = null; lines = []; end = 0;
  try { me = await api('/api/me'); } catch (e) { root.replaceChildren(el('main', { className: 'sign' }, el('h1', {}, 'Server Manager'), el('p', {}, e.message), el('button', { className: 'primary', onclick: start }, 'Try again'))); return; }
  if (me.setup) setupPage(); else if (!me.user) loginPage(); else panel();
}

function signForm(title, text, fields, button, send) {
  const error = el('p', { className: 'error', role: 'alert' }), go = el('button', { className: 'primary' }, button);
  const inputs = Object.fromEntries(fields.map(f => [f.name, el('input', { id: f.name, type: f.type || 'text', value: f.value || '', autocomplete: f.auto, required: true, autocapitalize: 'none' })]));
  const form = el('form', {}, fields.map(f => el('div', { className: 'field' }, el('label', { htmlFor: f.name }, f.label), inputs[f.name], f.note ? el('p', { className: 'muted' }, f.note) : null)), error, go);
  form.onsubmit = async e => {
    e.preventDefault(); go.disabled = true; error.textContent = '';
    try { await send(Object.fromEntries(Object.entries(inputs).map(([k, i]) => [k, i.value]))); history.replaceState(null, '', '/'); start(); }
    catch (x) { error.textContent = x.message; go.disabled = false; }
  };
  root.replaceChildren(el('main', { className: 'sign' }, el('h1', {}, title), text ? el('p', {}, text) : null, form, me.map ? el('p', {}, el('a', { href: '/map' }, 'See the map without signing in')) : null));
  (Object.values(inputs).find(i => !i.value) || go).focus();
}
function setupPage() {
  const code = (location.hash.match(/^#code=([\w-]+)/) || [])[1] || '';
  signForm('Create your account', 'This is the first account for this panel. It can do everything, including adding other people.', [
    { name: 'code', label: 'Setup code', value: code, auto: 'off', note: 'On the Web tab of Server Manager, on the server PC.' },
    { name: 'name', label: 'User name', auto: 'username' },
    { name: 'password', label: 'Password', type: 'password', auto: 'new-password', note: 'At least 8 characters. The connection is not encrypted, so do not reuse one from somewhere else.' },
    { name: 'again', label: 'Password again', type: 'password', auto: 'new-password' }], 'Create account', async v => {
    if (v.password !== v.again) throw new Error('The two passwords are not the same.');
    await api('/api/setup', v);
  });
}
function loginPage() {
  signForm('Server Manager', '', [{ name: 'name', label: 'User name', auto: 'username' }, { name: 'password', label: 'Password', type: 'password', auto: 'current-password' }], 'Sign in', v => api('/api/login', v));
}

// ---------------------------------------------------------------- the frame around every page
const PAGES = [['Overview', 1, overview], ['Console', 2, consolePage], ['Players', 1, playersPage], ['Admins', 2, adminsPage], ['Map', 1, mapPage], ['Settings', 2, settingsPage], ['Mods', 2, modsPage], ['Backups', 2, backupsPage], ['Users', 3, usersPage], ['Account', 1, accountPage]];
function panel() {
  const nav = el('nav', { ariaLabel: 'Pages' }, PAGES.filter(p => me.role >= p[1]).map(p => el('button', { onclick: () => open(p[0]), id: 'nav-' + p[0] }, p[0])));
  const act = (text, action, primary) => el('button', { className: primary ? 'primary' : '', disabled: true, onclick: action }, text);
  parts = { dot: el('span', { className: 'dot' }), state: el('strong', {}, 'Checking'), sub: el('span', { className: 'muted' }),
    start: act('Start', startServer, true), restart: act('Restart', restartServer), stop: act('Stop', stopServer) };
  parts.main = el('main', {});
  root.replaceChildren(el('div', { className: 'frame' }, el('header', {}, parts.dot, el('div', { className: 'who' }, parts.state, parts.sub), me.role >= 2 ? el('div', { className: 'row' }, parts.start, parts.restart, parts.stop) : null), nav, parts.main));
  open((PAGES.find(p => p[0].toLowerCase() === location.hash.slice(1) && me.role >= p[1]) || PAGES[0])[0]);
  refresh();
}
function open(name) {
  page = name;
  if (map) { map.stop(); map = null; }
  history.replaceState(null, '', '#' + name.toLowerCase());
  for (const b of document.querySelectorAll('nav button')) if (b.id === 'nav-' + name) { b.setAttribute('aria-current', 'page'); b.scrollIntoView({ block: 'nearest', inline: 'nearest' }); } else b.removeAttribute('aria-current');
  parts.update = null;
  parts.main.className = name === 'Map' || name === 'Console' ? 'fill' : '';
  parts.main.replaceChildren(el('h1', {}, name));
  Promise.resolve(PAGES.find(p => p[0] === name)[2](parts.main)).catch(e => { if (page === name) parts.main.append(el('p', { className: 'error' }, e.message)); });
  if (state && parts.update) parts.update();
}
async function refresh() {
  clearTimeout(timer);
  if (!me.user) return;
  if (!document.hidden) {
    try {
      const s = await api('/api/state?since=' + end);
      if (s.end < end) lines = [];
      lines = lines.concat(s.lines).slice(-2000); end = s.end; state = s;
      const local = !s.busy, color = s.busy || s.running && !s.ready ? 'wait' : s.ready ? 'up' : '';
      parts.dot.className = 'dot ' + color; parts.state.textContent = s.state;
      parts.sub.textContent = s.title + (s.players ? '  |  ' + s.players.length + ' of ' + s.max + ' players' : '');
      parts.start.disabled = !local || s.running; parts.stop.disabled = parts.restart.disabled = !local || !s.running;
      if (parts.update) parts.update();
    } catch (e) {
      if (e.status === 401) return;
      parts.state.textContent = e.offline ? 'No connection' : 'Problem'; parts.sub.textContent = e.message; parts.dot.className = 'dot';
    }
  }
  timer = setTimeout(refresh, 2000);
}
document.addEventListener('visibilitychange', () => { if (!document.hidden && me && me.user) refresh(); });

async function act(body, done) { await api('/api/do', body); if (done) say(done); refresh(); }
const tryAct = (body, done) => act(body, done).catch(e => say(e.message, true));
function confirmAct(title, text, button, body, done) { return ask(title, text, [], button, () => act(body, done)); }

function startServer() {
  const open = state.issues.find(i => i.startsWith('Anyone can join'));
  if (open) confirmAct('Start the server?', open, 'Start anyway', { action: 'start' }, 'Starting'); else tryAct({ action: 'start' }, 'Starting');
}
function stopServer() {
  if (state.commands) confirmAct('Stop the server?', 'Anyone playing will be disconnected. The world is saved first.', 'Stop', { action: 'stop' }, 'Stopping');
  else confirmAct('Force the server to close?', 'It is not accepting commands, so it cannot be asked to save first. Anything not saved yet will be lost.', 'Force it to close', { action: 'stop', force: true }, 'Closing');
}
function restartServer() {
  if (!state.commands) { say('The server is not accepting commands yet, so it cannot be restarted safely.', true); return; }
  confirmAct('Restart the server?', 'Anyone playing will be disconnected. The world is saved first.', 'Restart', { action: 'restart' }, 'Restarting');
}

// Rows are only rebuilt when they change, so buttons do not vanish under the mouse.
function table(heads, empty) {
  const body = el('tbody', {}), t = el('div', { className: 'table' }, el('table', {}, el('thead', {}, el('tr', {}, heads.map(h => el('th', { scope: 'col' }, h)))), body));
  let key = null;
  t.fill = (rows, draw, extra) => {
    const k = JSON.stringify([rows, extra]);
    if (k === key) return;
    key = k;
    body.replaceChildren(...(rows.length ? rows.map(r => el('tr', {}, draw(r).map((c, i) => el('td', { 'data-head': heads[i] }, c)))) : [el('tr', {}, el('td', { colSpan: heads.length, className: 'muted' }, empty))]));
  };
  return t;
}
const buttons = (...b) => el('div', { className: 'row' }, b.flat());
const button = (text, onclick, disabled) => el('button', { onclick, disabled: !!disabled }, text);

// ---------------------------------------------------------------- pages
function overview(main) {
  const issues = el('div', {}), facts = el('dl', { className: 'facts' }), activity = el('p', { className: 'muted lines' });
  const text = el('input', { ariaLabel: 'Message to everyone on the server', placeholder: 'Message to everyone on the server', required: true }), send = el('button', {}, 'Send message');
  const form = el('form', { className: 'row grow' }, text, send);
  form.onsubmit = e => { e.preventDefault(); act({ action: 'say', text: text.value }, 'Sent').then(() => { text.value = ''; }).catch(x => say(x.message, true)); };
  const acts = [['Save world', 'save', 1], ['Skip to day', 'day', 2], ['Skip to night', 'night', 2], ['Send airdrop', 'airdrop', 2]].filter(a => me.role >= a[2]).map(a => button(a[0], () => tryAct({ action: a[1] }, 'Done'), true));
  main.append(issues, facts, el('h2', {}, 'In-game actions'), form, buttons(...acts), el('h2', {}, 'Recent activity'), activity);
  parts.update = () => {
    const key = JSON.stringify([state.issues, state.facts]);
    if (key !== facts.key) { facts.key = key; issues.replaceChildren(...state.issues.map(i => el('p', { className: 'issue' }, i))); facts.replaceChildren(...state.facts.flatMap(f => [el('dt', {}, f[0]), el('dd', {}, f[1])])); }
    activity.textContent = state.activity.length ? state.activity.join('\n') : 'Nothing yet.';
    for (const b of [...acts, send]) b.disabled = !state.commands;
  };
}

const typed = [];
function consolePage(main) {
  const out = el('pre', { className: 'console', tabIndex: 0, ariaLabel: 'Server log' }), text = el('input', { ariaLabel: 'Command', placeholder: 'Command, for example: help', autocomplete: 'off', autocapitalize: 'none', spellcheck: false }), send = el('button', { className: 'primary' }, 'Send');
  const form = el('form', { className: 'row grow' }, text, send);
  let at = typed.length, shown = -1;
  form.onsubmit = async e => {
    e.preventDefault();
    const c = text.value.trim();
    if (!c) return;
    if (/^(shutdown|sd)\b/i.test(c) && !await ask('Shut the server down?', '', [], 'Shut down')) return;
    try { await act({ action: 'command', text: c }); typed.push(c); at = typed.length; text.value = ''; } catch (x) { say(x.message, true); }
  };
  text.onkeydown = e => { if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return; e.preventDefault(); at = Math.max(0, Math.min(typed.length, at + (e.key === 'ArrowUp' ? -1 : 1))); text.value = typed[at] || ''; };
  main.append(out, form);
  parts.update = () => {
    send.disabled = !state.commands;
    if (shown === end) return;
    const bottom = shown < 0 || out.scrollTop + out.clientHeight >= out.scrollHeight - 30;
    shown = end; out.textContent = lines.join('\n');
    if (bottom) out.scrollTop = out.scrollHeight;
  };
}

async function playersPage(main) {
  const online = table(['Name', 'Level', 'Ping', 'Deaths', 'Zombie kills', 'ID', ''], 'Nobody is online.'), bans = table(['Name', 'ID', 'Detail', ''], 'Nobody is banned.');
  main.append(online, el('h2', {}, 'Bans'), bans);
  parts.update = () => online.fill(state.players || [], p => [p.name, p.level, p.ping, p.deaths, p.zombies, p.steam, buttons(
    button('Kick', () => ask('Kick ' + p.name, '', [{ name: 'reason', label: 'Reason (shown to the player)', required: false }], 'Kick', v => act({ action: 'kick', id: p.id, name: p.name, reason: v.reason }, 'Kicked ' + p.name))),
    button('Ban', () => ask('Ban ' + p.name, '', [{ name: 'days', label: 'Days to ban for', type: 'number', value: '7' }], 'Ban', v => act({ action: 'ban', id: p.id, name: p.name, days: v.days }, 'Banned ' + p.name)).then(v => { if (v) setTimeout(loadBans, 2500); })))]);
  const loadBans = async () => { const a = await api('/api/access'); bans.fill(a.bans, b => [b.name, b.id, b.detail, button('Lift ban', () => confirmAct('Lift the ban on ' + (b.name || b.id) + '?', '', 'Lift ban', { action: 'unban', id: b.id }, 'Done').then(v => { if (v) setTimeout(loadBans, 2500); }))]); };
  await loadBans();
}

async function adminsPage(main) {
  const list = table(['Name', 'ID', 'Level', ''], 'There are no admins yet.');
  const fill = async () => { const a = await api('/api/access'); list.fill(a.admins, x => [x.name, x.id, x.level, buttons(x.id.startsWith('Steam_') ? button('Change', () => edit(x)) : null, button('Remove', () => confirmAct('Remove admin rights from ' + (x.name || x.id) + '?', '', 'Remove', { action: 'removeAdmin', id: x.id }, 'Removed').then(fill)))]); };
  const edit = x => ask(x ? 'Change ' + (x.name || x.id) : 'Add an in-game admin', 'Level 0 can use every command. Higher numbers can use fewer, and 1000 is a normal player.', [
    { name: 'id', label: 'Steam ID or profile link', value: x ? x.id : '' }, { name: 'name', label: 'Name (optional)', value: x ? x.name : '', required: false }, { name: 'level', label: 'Level', type: 'number', value: x ? x.level : '0' }],
    'Save', v => act({ action: 'addAdmin', id: v.id, name: v.name, level: v.level }, 'Saved')).then(fill);
  main.append(el('p', { className: 'muted' }, 'People who can use admin commands in the game. Accounts for this web panel are on the Users page.'), list, buttons(el('button', { className: 'primary', onclick: () => edit(null) }, 'Add admin')));
  await fill();
}

function mapPage(main) { const host = el('div', { className: 'map-host' }); main.append(host); map = makeMap(host, el('a', { href: '/map' }, 'Full page')); }

async function settingsPage(main) {
  const items = await api('/api/config');
  if (page !== 'Settings') return;
  const changes = new Map(), status = el('span', { className: 'muted' }), save = el('button', { className: 'primary', disabled: true }, 'Save'), find = el('input', { type: 'search', placeholder: 'Find a setting', ariaLabel: 'Find a setting' });
  const count = () => { save.disabled = !changes.size; status.textContent = changes.size ? changes.size + (changes.size === 1 ? ' unsaved change' : ' unsaved changes') : 'Changes take effect the next time the server starts.'; };
  const set = (i, v) => { if (!i.secret && v === i.value) changes.delete(i.name); else changes.set(i.name, v); count(); };
  const box = el('div', {}), rows = [];
  for (const g of [...new Set(items.map(i => i.group))].sort((a, b) => order(a) - order(b))) {
    const head = el('h2', {}, g); box.append(head);
    for (const i of items.filter(x => x.group === g)) {
      const id = 'cfg-' + i.name;
      let input, more = null;
      if (i.value === 'true' || i.value === 'false') input = el('input', { id, type: 'checkbox', checked: i.value === 'true', onchange: e => set(i, e.target.checked ? 'true' : 'false') });
      else if (i.choices) { input = el('select', { id, onchange: e => set(i, e.target.value) }, i.choices.map(c => el('option', { value: c[0] }, c[1]))); input.value = i.value; }
      else input = el('input', { id, value: i.value, type: i.secret ? 'password' : 'text', autocomplete: i.secret ? 'new-password' : 'off', placeholder: i.secret ? (i.set ? 'Set. Type to change it' : 'Not set') : '', oninput: e => { if (i.secret && !e.target.value) { changes.delete(i.name); count(); } else set(i, e.target.value); } });
      if (i.secret && i.set) more = button('Remove password', e => { input.value = ''; input.placeholder = 'Will be removed'; set(i, ''); e.target.disabled = true; });
      const row = el('div', { className: 'setting' }, el('label', { htmlFor: id, title: i.name }, i.label), el('div', {}, input, more), el('p', { className: 'muted' }, i.note));
      rows.push([row, (i.name + i.label + i.note).toLowerCase(), head]); box.append(row);
    }
  }
  find.oninput = () => {
    const q = find.value.trim().toLowerCase(), heads = new Set();
    for (const [r, t, h] of rows) { r.hidden = !t.includes(q) && !t.includes(q.replace(/ /g, '')); if (!r.hidden) heads.add(h); }
    for (const [, , h] of rows) h.hidden = !heads.has(h);
  };
  save.onclick = async () => {
    const warn = [];
    if (changes.get('EACEnabled') === 'false') warn.push('Easy Anti-Cheat will be off, so cheaters are not blocked from joining.');
    if (changes.get('TelnetPassword')) warn.push('With a Telnet password set, the server accepts remote commands from other PCs over an unencrypted connection. This panel does not need one.');
    const send = () => api('/api/config', { changes: Object.fromEntries(changes) });
    try { if (warn.length) { if (!await ask('Save these settings?', warn.join(' '), [], 'Save', send)) return; } else await send(); say(state && state.running ? 'Saved. Restart the server to use the new settings.' : 'Saved'); if (page === 'Settings') open('Settings'); }
    catch (e) { say(e.message, true); }
  };
  main.append(el('div', { className: 'sticky row' }, find, save, button('Discard changes', () => open('Settings')), status), box);
  count();
}
const order = g => ['Server', 'World', 'Players and land claims', 'Zombies, animals and performance'].indexOf(g) + 1 || 9;

// Sends a file, saying how far along it is.
function upload(path, file, progress) {
  return new Promise((done, fail) => {
    const x = new XMLHttpRequest();
    x.open('POST', path); x.setRequestHeader('X-Panel', '1'); x.responseType = 'json';
    x.upload.onprogress = e => progress(e.loaded / e.total);
    x.onload = () => x.status === 200 ? done() : fail(new Error(x.response && x.response.error || 'That did not work.'));
    x.onerror = () => fail(new Error('The upload was cut off. Check that the server is stopped and you are still signed in, then try again.'));
    x.send(file);
  });
}
let sending = '';   // progress of a mod upload; it goes on if you open another page
addEventListener('beforeunload', e => { if (sending) e.preventDefault(); });

async function modsPage(main) {
  const list = table(['State', 'Mod', 'Version', 'Author', 'Description', ''], 'There are no mods.');
  let mods = [];
  const fill = async () => { mods = await api('/api/mods'); draw(); };
  const file = el('input', { type: 'file', accept: '.zip', hidden: true, ariaLabel: 'Mod zip file' }), progress = el('p', { className: 'muted', role: 'status' });
  const install = el('button', { className: 'primary', onclick: () => file.click() }, 'Install from zip');
  file.onchange = async () => {
    const f = file.files[0];
    file.value = '';
    if (!f || !await ask('Install ' + f.name + '?', 'Mods run code on the server PC, so only install ones you trust.', [], 'Install')) return;
    sending = 'Uploading'; draw();
    try {
      await upload('/api/mods/install?name=' + encodeURIComponent(f.name), f, p => { sending = p < 1 ? 'Uploading ' + f.name + ', ' + Math.floor(p * 100) + '%' : 'Installing ' + f.name; if (parts.update) parts.update(); });
      say('Installed ' + f.name);
    } catch (e) { say(e.message, true); }
    sending = '';
    if (page === 'Mods') open('Mods');
  };
  const draw = () => {
    const off = !!(state && (state.running || state.busy) || sending);
    install.disabled = off; progress.textContent = sending;
    list.fill(mods, m => [m.on ? 'On' : 'Off', m.title, m.version, m.author, m.description, buttons(
      button(m.on ? 'Turn off' : 'Turn on', () => confirmAct((m.on ? 'Turn off ' : 'Turn on ') + m.title + '?', m.on && m.folder === '0_TFP_Harmony' ? 'Many other mods need Harmony.' : '', m.on ? 'Turn off' : 'Turn on', { action: m.on ? 'modOff' : 'modOn', folder: m.folder, on: m.on }, 'Done').then(fill), off),
      button('Delete', () => confirmAct('Delete ' + m.title + '?', 'It moves to the Recycle Bin on the server PC.' + (/^(0_)?TFP_/.test(m.folder) ? ' This one comes with the game, and other mods may need it. Updating with Steam brings it back.' : ''), 'Delete', { action: 'modDelete', folder: m.folder, on: m.on }, 'Deleted').then(fill), off))], off);
  };
  main.append(el('p', { className: 'muted' }, 'Stop the server to change mods. Turning a mod off moves it to the Mods_Disabled folder, and deleting one moves it to the Recycle Bin on the server PC.' + (me.role < 3 ? ' Only an Admin can install mods.' : '')), list,
    buttons(me.role >= 3 ? [install, file] : [], button('Refresh', () => open('Mods'))), progress);
  parts.update = draw;
  await fill();
}

async function backupsPage(main) {
  const list = table(['Made', 'Type', 'Size', 'File'], 'There are no backups yet.'), go = el('button', { className: 'primary', onclick: () => tryAct({ action: 'backup' }, 'Backing up') }, 'Back up now');
  const fill = async () => list.fill(await api('/api/backups'), b => [b.when, b.kind, b.size, b.name]);
  let was = false;
  main.append(el('p', { className: 'muted' }, 'Each backup holds all saved games, generated worlds and server settings. Restore them in the app on the server PC.'), list, buttons(go));
  parts.update = () => { go.disabled = state.busy; if (was && !state.busy) fill().catch(() => {}); was = state.busy; };
  await fill();
}

async function usersPage(main) {
  const list = table(['User name', 'Role', ''], ''), call = b => api('/api/users', b);
  const fill = async () => list.fill(await api('/api/users'), u => [u.name + (u.name === me.user ? ' (you)' : ''), roleName(u.role), buttons(
    button('Change role', () => ask('Role for ' + u.name, '', [{ name: 'role', label: 'Role', options: ROLES, value: String(u.role) }], 'Save', v => call({ action: 'role', name: u.name, role: +v.role })).then(v => { if (v && u.name === me.user) start(); else return fill(); })),
    button('Set password', () => ask('New password for ' + u.name, 'They are signed out and need the new password to get back in.', [{ name: 'password', label: 'New password', type: 'password', auto: 'new-password' }], 'Save', v => call({ action: 'password', name: u.name, password: v.password })).then(v => { if (v) say('Saved'); })),
    button('Delete', () => ask('Delete ' + u.name + '?', 'They are signed out at once.', [], 'Delete', () => call({ action: 'delete', name: u.name })).then(v => { if (v && u.name === me.user) start(); else return fill(); })))]);
  main.append(list, buttons(el('button', { className: 'primary', onclick: () => ask('Add a user', 'Tell them the password yourself. They can change it on their Account page.', [
    { name: 'name', label: 'User name' }, { name: 'password', label: 'Password (at least 8 characters)', type: 'password', auto: 'new-password' }, { name: 'role', label: 'Role', options: ROLES, value: '1' }], 'Add user', v => call({ action: 'add', name: v.name, password: v.password, role: +v.role })).then(fill) }, 'Add user')),
    el('h2', {}, 'What each role can do'), el('dl', { className: 'facts' },
      el('dt', {}, 'Moderator'), el('dd', {}, 'See the status and players, kick and ban, send messages, save the world, and rename, re-icon or hide places on the map.'),
      el('dt', {}, 'Manager'), el('dd', {}, 'Everything a Moderator can, plus start and stop the server, the console, in-game admins, settings, mods and backups.'),
      el('dt', {}, 'Admin'), el('dd', {}, 'Everything, including adding, changing and deleting map markers, installing mods, and adding and removing users.')));
  await fill();
}

function accountPage(main) {
  const error = el('p', { className: 'error', role: 'alert' }), f = (id, label, auto) => [el('label', { htmlFor: id }, label), el('input', { id, type: 'password', autocomplete: auto, required: true })];
  const a = f('old', 'Current password', 'current-password'), b = f('new', 'New password (at least 8 characters)', 'new-password'), c = f('again', 'New password again', 'new-password');
  const form = el('form', { className: 'narrow' }, [a, b, c].map(x => el('div', { className: 'field' }, x)), error, el('button', { className: 'primary' }, 'Change password'));
  form.onsubmit = async e => {
    e.preventDefault(); error.textContent = '';
    if (b[1].value !== c[1].value) { error.textContent = 'The two new passwords are not the same.'; return; }
    try { await api('/api/password', { old: a[1].value, password: b[1].value }); form.reset(); say('Password changed'); } catch (x) { error.textContent = x.message; }
  };
  main.append(el('p', {}, 'Signed in as ', el('strong', {}, me.user), ', ' + roleName(me.role) + '.'), buttons(button('Sign out', async () => { try { await api('/api/logout', {}); } catch (e) { say(e.message, true); return; } start(); })), el('h2', {}, 'Change your password'), form);
}

start();
