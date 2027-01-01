'use strict';
// Shared helpers, and the map itself. Used by the panel and by the page with only the map.

// Text always goes in as text, never as HTML, because names come from players.
function el(tag, props, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v === null || v === undefined) continue;
    if (k in e) e[k] = v; else e.setAttribute(k, v);
  }
  e.append(...kids.flat().filter(k => k !== null && k !== undefined && k !== false));
  return e;
}
async function api(path, body) {
  let r;
  try {
    r = await fetch(path, body === undefined ? {} : { method: 'POST', headers: { 'X-Panel': '1', 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
  } catch (e) { const x = new Error('Cannot reach the server PC. Is Server Manager still open there?'); x.offline = true; throw x; }
  const j = await r.json().catch(() => ({}));
  if (!r.ok) { const x = new Error(j.error || 'That did not work.'); x.status = r.status; if (r.status === 401) document.dispatchEvent(new Event('signedout')); throw x; }
  return j;
}
let sayTimer;
function say(text, bad) {
  let t = document.getElementById('toast');
  if (!t) document.body.append(t = el('div', { id: 'toast', role: 'status' }));
  t.textContent = text; t.className = bad ? 'bad show' : 'show';
  clearTimeout(sayTimer); sayTimer = setTimeout(() => { t.className = ''; }, bad ? 7000 : 3000);
}
// Asks in a small window. Gives back the form's values, or null if cancelled. 'send' may refuse by throwing.
function ask(title, text, fields, button, send) {
  return new Promise(done => {
    const error = el('p', { className: 'error', role: 'alert' });
    const inputs = (fields || []).map(f => [f.name, f.options ? el('select', { id: 'ask-' + f.name }, f.options.map(o => el('option', { value: o[0] }, o[1])))
      : el('input', { id: 'ask-' + f.name, type: f.type || 'text', value: f.value || '', required: f.required !== false, autocomplete: f.auto || 'off' }), f]);
    for (const [, i, f] of inputs) if (f.options && f.value) i.value = f.value;
    const ok = el('button', { className: 'primary' }, button || 'OK');
    const form = el('form', { method: 'dialog' }, el('h2', {}, title), text ? el('p', {}, text) : null,
      inputs.map(([, i, f]) => el('div', { className: 'field' }, el('label', { htmlFor: i.id }, f.label), i)), error,
      el('div', { className: 'row end' }, el('button', { type: 'button', onclick: () => d.close() }, 'Cancel'), ok));
    const d = el('dialog', {}, form);
    let result = null;
    form.onsubmit = async e => {
      e.preventDefault();
      const v = Object.fromEntries(inputs.map(([n, i]) => [n, i.value]));
      ok.disabled = true; error.textContent = '';
      try { if (send) await send(v); result = v; d.close(); }
      catch (x) { error.textContent = x.message; ok.disabled = false; }
    };
    d.onclose = () => { d.remove(); done(result); };
    document.body.append(d); d.showModal();
  });
}

const THINGS = [['Zombies', '#E5484D'], ['Animals', '#F59E42'], ['Vehicles', '#3FC7D9'], ['Airdrops, backpacks', '#B57BEE']];

function makeMap(host, extra, ready) {
  let info = null, live = {}, picture = null, shapes = {}, labels = {}, stopped = false;
  let scale = 0.1, left = 0, top = 0, fitted = true;       // pixels per block, and the map position of the corner
  let pick = null, chosen = null, queued = false;
  const on = { markers: true, traders: true, buildings: true, grid: false, players: true, offline: false, claims: true, t0: true, t1: false, t2: true, t3: true, names: 'notable' };
  // The choices in the menu are kept in this browser, and shared by the panel and the page with only the map.
  const NAMES = [['none', 'None'], ['traders', 'Traders'], ['notable', 'Tier 3 and up'], ['all', 'All that fit']];
  try {
    const old = JSON.parse(localStorage.getItem('map-layers')) || {};
    for (const k in on) if (k === 'names' ? NAMES.some(n => n[0] === old[k]) : typeof old[k] === 'boolean') on[k] = old[k];
  } catch (e) { /* Nothing kept, or the browser does not allow it. */ }
  function choose(key, value) {
    on[key] = value; draw();
    try { localStorage.setItem('map-layers', JSON.stringify(on)); } catch (e) { /* Still works until the page closes. */ }
  }

  const canvas = el('canvas', { tabIndex: 0, role: 'img', ariaLabel: 'World map. Arrow keys move it, plus and minus zoom.' });
  const ctx = canvas.getContext('2d');
  const status = el('p', { className: 'map-status' }, 'Loading the map...');
  const where = el('span', { className: 'muted map-where' }, 'Drag to move, scroll or pinch to zoom');
  const card = el('div', { className: 'map-card', hidden: true });
  const layers = el('div', { className: 'map-layers' });
  const title = el('strong', {}, '');
  const add = el('button', { hidden: true, onclick: () => setPick(pick ? null : newMarker, 'Choose the spot for the new marker') }, 'Add marker');
  const box = el('div', { className: 'map-box' }, canvas, status, card);
  host.append(el('div', { className: 'map-bar' }, title, add,
    el('button', { onclick: () => zoom(1 / 1.5) }, 'Zoom out'), el('button', { onclick: () => zoom(1.5) }, 'Zoom in'), el('button', { onclick: fit }, 'Whole map'),
    el('button', { className: 'only-small', onclick: () => layers.classList.toggle('open') }, 'Layers'), extra),
    el('div', { className: 'map-main' }, box, layers), where);

  // ---------------------------------------------- loading
  async function load() {
    try {
      const i = await api('/api/map/info');
      if (i.loading) { status.hidden = false; status.textContent = 'Drawing the map. Large worlds take up to a minute.'; setTimeout(load, 1500); return; }
      if (!picture || info.picture !== i.picture) {
        const p = new Image();
        p.src = '/map.jpg?v=' + encodeURIComponent(i.picture);
        await p.decode();
        picture = p;
        info = i; fitted = true;
      }
      info = i;
      shapes = Object.fromEntries(i.icons.map(x => [x[0], new Path2D(x[2])]));
      for (const p of i.places) { p.x = p.u + p.w / 2; p.y = p.v + p.h / 2; }
      for (const m of i.markers) { m.x = m.u; m.y = m.v; m.marker = true; }
      title.textContent = i.world; add.hidden = !i.mark; status.hidden = true;
      drawLayers(); if (fitted) fit(); draw();
      if (ready) ready(i.world);
      poll();
    } catch (e) { status.hidden = false; status.textContent = e.message; if (!stopped) setTimeout(load, 10000); }
  }
  let polling = 0;
  async function poll() {
    clearTimeout(polling);
    if (stopped) return;
    if (!document.hidden && host.offsetParent !== null) {
      try {
        const l = await api('/api/map/live');
        if (l.loading || l.picture !== info.picture || l.edits !== info.edits) { load(); return; }
        live = l; draw();
      } catch (e) { if (e.status === 401) return; }
    }
    polling = setTimeout(poll, info.people ? 4000 : 15000);
  }

  function drawLayers() {
    const check = (key, text) => el('label', {}, el('input', { type: 'checkbox', checked: on[key], onchange: e => choose(key, e.target.checked) }), text);
    const names = el('select', { id: 'map-names', onchange: e => choose('names', e.target.value) },
      NAMES.map(o => el('option', { value: o[0] }, o[1])));
    names.value = on.names;
    layers.replaceChildren(el('label', { htmlFor: 'map-names' }, 'Place names'), names, check('markers', 'Markers'), check('traders', 'Traders'), check('buildings', 'Buildings'), check('grid', 'Coordinate grid'),
      ...(info.people ? [check('players', 'Players online'), check('offline', 'Players offline'), check('claims', 'Claims and bedrolls'), ...THINGS.map((t, i) => check('t' + i, t[0]))] : []));
    const hidden = info.places.filter(p => p.hidden).length;
    if (hidden) layers.append(el('button', { onclick: async () => {
      try { for (const p of info.places.filter(p => p.hidden)) await savePlace(p, { hidden: false }); load(); } catch (e) { say(e.message, true); }
    } }, 'Show ' + hidden + ' hidden ' + (hidden === 1 ? 'place' : 'places')));
  }

  // ---------------------------------------------- moving around
  const width = () => canvas.clientWidth, height = () => canvas.clientHeight;
  const fitScale = () => Math.min(width(), height()) / info.size;
  function fit() {
    if (!info || !width()) return;
    scale = fitScale(); fitted = true;
    left = (info.size - width() / scale) / 2; top = (info.size - height() / scale) / 2;
    draw();
  }
  function keep() {
    const n = info.size, w = width() / scale, h = height() / scale;
    left = w >= n ? (n - w) / 2 : Math.max(0, Math.min(n - w, left));
    top = h >= n ? (n - h) / 2 : Math.max(0, Math.min(n - h, top));
    draw();
  }
  function zoom(by, x = width() / 2, y = height() / 2) {
    if (!info) return;
    const s = Math.max(fitScale(), Math.min(8, scale * by));
    if (s <= fitScale() * 1.0001) { fit(); return; }
    left += x / scale - x / s; top += y / scale - y / s; scale = s; fitted = false;
    keep();
  }
  function pan(dx, dy) { if (!info) return; left -= dx / scale; top -= dy / scale; keep(); }
  const toMap = e => { const r = canvas.getBoundingClientRect(); return { x: left + (e.clientX - r.left) / scale, y: top + (e.clientY - r.top) / scale }; };
  function coordinates(p) {
    const e = Math.floor(p.x - info.size / 2), n = Math.floor(info.size / 2 - p.y);
    return Math.abs(n) + (n < 0 ? ' S  ' : ' N  ') + Math.abs(e) + (e < 0 ? ' W' : ' E');
  }

  const fingers = new Map();
  let moved = 0;
  canvas.onpointerdown = e => {
    if (e.button) return;
    canvas.setPointerCapture(e.pointerId);
    if (!fingers.size) moved = 0;
    fingers.set(e.pointerId, e);
  };
  canvas.onpointermove = e => {
    if (!info) return;
    const old = fingers.get(e.pointerId);
    if (!old) { if (e.pointerType === 'mouse') hover(toMap(e)); return; }
    const dx = e.clientX - old.clientX, dy = e.clientY - old.clientY;
    if (fingers.size === 1) {
      // A few pixels of movement still count as a click.
      if (moved < 5 && Math.hypot(dx, dy) < 5) return;
      moved = 9; pan(dx, dy);
    } else {
      moved = 9;
      const other = [...fingers.values()].find(f => f.pointerId !== e.pointerId), r = canvas.getBoundingClientRect();
      const before = Math.hypot(old.clientX - other.clientX, old.clientY - other.clientY), now = Math.hypot(e.clientX - other.clientX, e.clientY - other.clientY);
      if (before > 0) zoom(now / before, (e.clientX + other.clientX) / 2 - r.left, (e.clientY + other.clientY) / 2 - r.top);
      pan(dx / 2, dy / 2);
    }
    fingers.set(e.pointerId, e);
  };
  canvas.onpointerup = e => {
    if (!fingers.delete(e.pointerId) || fingers.size || moved || !info) return;
    const p = toMap(e);
    if (pick) { const f = pick; setPick(null); f(p); } else { const t = at(p); if (t) show(t); else hide(); }
  };
  canvas.onpointercancel = e => fingers.delete(e.pointerId);
  canvas.addEventListener('wheel', e => { e.preventDefault(); const r = canvas.getBoundingClientRect(); zoom(Math.exp(-Math.max(-100, Math.min(100, e.deltaY)) * 0.0025), e.clientX - r.left, e.clientY - r.top); }, { passive: false });
  canvas.oncontextmenu = e => { e.preventDefault(); if (!info || fingers.size > 1) return; fingers.clear(); const p = toMap(e), t = at(p); if (t) show(t); else if (info.mark) newMarker(p); };
  canvas.onkeydown = e => {
    const k = { ArrowLeft: [60, 0], ArrowRight: [-60, 0], ArrowUp: [0, 60], ArrowDown: [0, -60] }[e.key];
    if (k) pan(...k); else if (e.key === '+' || e.key === '=') zoom(1.25); else if (e.key === '-') zoom(0.8);
    else if (e.key === 'Enter' && pick) { const f = pick; setPick(null); f({ x: left + width() / scale / 2, y: top + height() / scale / 2 }); }
    else if (e.key === 'Escape') { setPick(null); hide(); } else return;
    e.preventDefault();
  };

  function setPick(f, text) {
    pick = f; canvas.classList.toggle('pick', !!f); add.textContent = f ? 'Cancel' : 'Add marker';
    if (f) { hide(); canvas.focus(); }
    where.textContent = f ? text : 'Drag to move, scroll or pinch to zoom';
  }
  const shown = p => !p.hidden && (p.trader ? on.traders : on.buildings);
  function at(p) {
    const r = 14 / scale, near = x => Math.hypot(x.x - p.x, x.y - p.y) <= r;
    return (on.markers && [...info.markers].reverse().find(near)) || info.places.find(x => shown(x) && (x.trader || x.icon) && near(x))
      || info.places.filter(x => shown(x) && p.x >= x.u && p.x < x.u + x.w && p.y >= x.v && p.y < x.v + x.h).sort((a, b) => a.w * a.h - b.w * b.h)[0];
  }
  function hover(p) {
    if (pick || p.x < 0 || p.y < 0 || p.x >= info.size || p.y >= info.size) return;
    const t = at(p);
    where.textContent = coordinates(p) + (t ? '   ' + t.name + (t.tier ? ' (tier ' + t.tier + ')' : '') + (t.note ? ': ' + t.note : '') : '');
    canvas.classList.toggle('over', !!t);
  }

  // ---------------------------------------------- the card with details and editing
  function hide() { card.hidden = true; chosen = null; draw(); }
  function show(t) {
    chosen = t;
    card.replaceChildren(...[el('h3', {}, t.name), el('p', { className: 'muted' }, [t.marker ? 'Marker' : t.trader ? 'Trader' : t.tier ? 'Tier ' + t.tier : 'Building', t.secret ? 'private' : '', coordinates(t)].filter(Boolean).join(', ')),
      t.note ? el('p', {}, t.note) : null, t.original && t.original !== t.name ? el('p', { className: 'muted' }, 'Originally ' + t.original) : null,
      el('div', { className: 'row' }, (t.marker ? info.mark : info.edit) ? [el('button', { className: 'primary', onclick: () => edit(t) }, t.marker ? 'Edit' : 'Change name or icon'),
        t.marker ? el('button', { onclick: () => { hide(); setPick(p => run(() => saveMarker(t, { x: p.x, y: p.y })), 'Choose the new spot for ' + t.name); } }, 'Move') : null,
        t.marker ? el('button', { onclick: async () => { if (await ask('Delete ' + t.name + '?', '', [], 'Delete')) run(() => api('/api/map/edit', { action: 'deleteMarker', world: info.world, id: t.id })); } }, 'Delete') : null,
        !t.marker ? el('button', { onclick: () => run(() => savePlace(t, { hidden: true })) }, 'Hide') : null,
        !t.marker && t.original ? el('button', { onclick: () => run(() => savePlace(t, { name: '', icon: '', color: '', note: '' })) }, 'Undo changes') : null] : null,
        el('button', { onclick: hide }, 'Close'))].filter(Boolean));
    card.hidden = false; draw();
  }
  async function run(f) { try { await f(); hide(); await load(); say('Saved'); } catch (e) { say(e.message, true); } }
  const savePlace = (p, c) => api('/api/map/edit', Object.assign({ action: 'place', world: info.world, key: p.key, name: p.original && p.name === p.original ? '' : p.original ? p.name : '', icon: p.icon || '', color: p.color || '', note: p.note || '', hidden: false }, c));
  const saveMarker = (m, c) => { const x = Object.assign({}, m, c); return api('/api/map/edit', { action: 'marker', world: info.world, id: x.id || '', name: x.name, icon: x.icon, color: x.color, note: x.note, secret: !!x.secret, u: x.x, v: x.y }); };
  function newMarker(p) {
    if (p.x < 0 || p.y < 0 || p.x > info.size || p.y > info.size) { say('That spot is outside the map.', true); return; }
    edit({ marker: true, x: p.x, y: p.y, name: '', icon: 'pin', color: '', note: '' });
  }
  function svg(path) {
    const ns = 'http://www.w3.org/2000/svg', s = document.createElementNS(ns, 'svg'), p = document.createElementNS(ns, 'path');
    s.setAttribute('viewBox', '0 0 24 24'); s.setAttribute('aria-hidden', 'true'); p.setAttribute('d', path); p.setAttribute('fill-rule', 'evenodd'); s.append(p);
    return s;
  }
  function edit(t) {
    chosen = t;
    const name = el('input', { id: 'map-name', value: t.name, maxLength: 60, required: true }), note = el('textarea', { id: 'map-note', value: t.note || '', maxLength: 300, rows: 2 });
    const secret = el('input', { type: 'checkbox', checked: !!t.secret }), error = el('p', { className: 'error', role: 'alert' });
    const icons = (t.marker ? [] : [['', 'Original', '']]).concat(info.icons).map(i => el('label', { title: i[1] }, el('input', { type: 'radio', name: 'map-icon', value: i[0], checked: i[0] === (t.icon || ''), ariaLabel: i[1] }), i[2] ? svg(i[2]) : el('span', {}, 'None')));
    const colors = info.colors.map(c => { const s = el('span', { className: 'swatch' }); s.style.background = c[0]; return el('label', { title: c[1] }, el('input', { type: 'radio', name: 'map-color', value: c[0], checked: c[0] === (t.color || info.colors[0][0]), ariaLabel: c[1] }), s); });
    const form = el('form', {}, el('h3', {}, t.marker ? (t.id ? 'Edit marker' : 'New marker') : 'Change ' + (t.original || t.name)),
      el('div', { className: 'field' }, el('label', { htmlFor: 'map-name' }, 'Name'), name),
      el('fieldset', { className: 'choices' }, el('legend', {}, 'Icon'), icons), el('fieldset', { className: 'choices' }, el('legend', {}, 'Icon color'), colors),
      el('div', { className: 'field' }, el('label', { htmlFor: 'map-note' }, 'Note (optional)'), note),
      t.marker ? el('label', { className: 'check' }, secret, 'Private: only for people who sign in') : null, error,
      el('div', { className: 'row' }, el('button', { className: 'primary' }, 'Save'), el('button', { type: 'button', onclick: hide }, 'Cancel')));
    form.onsubmit = async e => {
      e.preventDefault();
      const c = { name: name.value, note: note.value, icon: form.elements['map-icon'].value, color: form.elements['map-color'].value, secret: secret.checked };
      try { await (t.marker ? saveMarker(t, c) : savePlace(t, { name: c.name, note: c.note, icon: c.icon, color: c.color })); hide(); await load(); say('Saved'); }
      catch (x) { error.textContent = x.message; }
    };
    card.replaceChildren(form); card.hidden = false; name.focus(); draw();
  }

  // ---------------------------------------------- drawing
  function draw() { if (!queued) { queued = true; requestAnimationFrame(() => { queued = false; paint(); }); } }
  function paint() {
    if (!info || !picture) return;
    const w = width(), h = height(), d = window.devicePixelRatio || 1;
    if (canvas.width !== Math.round(w * d) || canvas.height !== Math.round(h * d)) { canvas.width = Math.round(w * d); canvas.height = Math.round(h * d); }
    ctx.setTransform(d, 0, 0, d, 0, 0);
    ctx.fillStyle = '#20242A'; ctx.fillRect(0, 0, w, h);
    ctx.imageSmoothingQuality = 'high';
    ctx.drawImage(picture, -left * scale, -top * scale, info.size * scale, info.size * scale);
    const X = u => (u - left) * scale, Y = v => (v - top) * scale, inside = (x, y, m = 0) => x >= -m && y >= -m && x <= w + m && y <= h + m;
    const used = [];
    const circle = (x, y, r, fill, line, lw) => { ctx.beginPath(); ctx.arc(x, y, r, 0, 7); ctx.fillStyle = fill; ctx.fill(); if (line) { ctx.strokeStyle = line; ctx.lineWidth = lw; ctx.stroke(); } };
    const badge = (x, y, icon, color, sel) => {
      color = /^#[0-9A-F]{6}$/i.test(color) ? color : '#F2C230';
      circle(x, y, sel ? 15 : 12, 'rgba(27,30,34,.93)', color, sel ? 3 : 1.5);
      ctx.save(); ctx.translate(x - 7.2, y - 7.2); ctx.scale(0.6, 0.6); ctx.fillStyle = color; ctx.fill(shapes[icon] || shapes.pin, 'evenodd'); ctx.restore();
      used.push([x - 12, y - 12, x + 12, y + 12]);
    };
    const label = (text, x, y, gap, color, must) => {
      ctx.font = '600 12px "Segoe UI", system-ui, sans-serif';
      const tw = (labels[text] = labels[text] || ctx.measureText(text).width) + 8, lx = Math.max(2, Math.min(w - tw - 2, x - tw / 2));
      for (const ly of [y + gap, y - gap - 17]) {
        const r = [lx, ly, lx + tw, ly + 17], free = r[1] > 0 && r[3] < h && !used.some(u => u[0] < r[2] && u[2] > r[0] && u[1] < r[3] && u[3] > r[1]);
        if (!free && !(must && ly < y)) continue;
        ctx.fillStyle = 'rgba(27,30,34,.75)'; ctx.fillRect(lx, ly, tw, 17); ctx.fillStyle = color; ctx.textBaseline = 'middle'; ctx.fillText(text, lx + 4, ly + 9); used.push(r);
        return;
      }
    };
    if (on.grid) {
      const step = [100, 200, 500, 1000, 2000].find(s => s * scale >= 84) || 5000, half = info.size / 2;
      ctx.font = '600 11px "Segoe UI", system-ui, sans-serif'; ctx.textBaseline = 'top';
      for (let k = -Math.floor(half / step); k <= half / step; k++) {
        const x = X(k * step + half), y = Y(half - k * step), t = k ? Math.abs(k * step) : '0';
        ctx.fillStyle = k ? 'rgba(255,255,255,.35)' : 'rgba(255,255,255,.7)';
        if (x >= 0 && x <= w) { ctx.fillRect(x, 0, 1, h); ctx.fillStyle = '#fff'; ctx.fillText(t + (k ? (k < 0 ? ' W' : ' E') : ''), x + 4, 3); }
        ctx.fillStyle = k ? 'rgba(255,255,255,.35)' : 'rgba(255,255,255,.7)';
        if (y >= 0 && y <= h) { ctx.fillRect(0, y, w, 1); ctx.fillStyle = '#fff'; ctx.fillText(t + (k ? (k < 0 ? ' S' : ' N') : ''), 4, y + 3); }
      }
    }
    const places = info.places.filter(p => shown(p) && X(p.u + p.w) >= 0 && X(p.u) <= w && Y(p.v + p.h) >= 0 && Y(p.v) <= h);
    if (on.buildings) for (const p of places) {
      const pw = p.w * scale;
      if (pw < 1.5) continue;
      ctx.fillStyle = 'rgba(58,52,49,.6)'; ctx.fillRect(X(p.u), Y(p.v), pw, p.h * scale);
      if (pw > 5) { ctx.strokeStyle = 'rgba(29,25,23,.8)'; ctx.lineWidth = 1; ctx.strokeRect(X(p.u), Y(p.v), pw, p.h * scale); }
    }
    if (chosen && !chosen.marker) { ctx.strokeStyle = '#fff'; ctx.lineWidth = 2; ctx.strokeRect(X(chosen.u) - 3, Y(chosen.v) - 3, chosen.w * scale + 6, chosen.h * scale + 6); }
    const claims = on.claims && live.claims || [];
    for (const c of claims.filter(c => !c.bed)) { const s = Math.max(live.claimSize * scale, 10); ctx.fillStyle = 'rgba(47,143,224,.25)'; ctx.strokeStyle = '#2F8FE0'; ctx.lineWidth = 1.5; ctx.fillRect(X(c.u) - s / 2, Y(c.v) - s / 2, s, s); ctx.strokeRect(X(c.u) - s / 2, Y(c.v) - s / 2, s, s); }
    for (const c of claims.filter(c => c.bed)) circle(X(c.u), Y(c.v), 4, '#E86FA0', '#fff', 1);
    for (const t of live.things || []) if (on['t' + t.kind] && inside(X(t.u), Y(t.v))) {
      if (t.kind < 2) circle(X(t.u), Y(t.v), 4, THINGS[t.kind][1], '#1B1E22', 1);
      else { ctx.fillStyle = THINGS[t.kind][1]; ctx.strokeStyle = '#1B1E22'; ctx.lineWidth = 1; ctx.fillRect(X(t.u) - 4, Y(t.v) - 4, 8, 8); ctx.strokeRect(X(t.u) - 4, Y(t.v) - 4, 8, 8); }
    }
    const players = (live.players || []).filter(p => (p.online ? on.players : on.offline) && inside(X(p.u), Y(p.v)));
    for (const p of players) { circle(X(p.u), Y(p.v), 6, p.online ? '#35C46A' : '#9AA0A6', '#fff', 1.5); used.push([X(p.u) - 6, Y(p.v) - 6, X(p.u) + 6, Y(p.v) + 6]); }
    for (const p of players) label(p.name, X(p.u), Y(p.v), 9, '#fff', true);
    const marks = on.markers ? info.markers.filter(m => inside(X(m.x), Y(m.y), 12)) : [];
    for (const m of marks) badge(X(m.x), Y(m.y), m.icon, m.color, chosen && chosen.id === m.id);
    if (chosen && chosen.marker && !chosen.id) badge(X(chosen.x), Y(chosen.y), chosen.icon, chosen.color, true);
    for (const p of places) if (p.icon) badge(X(p.x), Y(p.y), p.icon, p.color);
      else if (p.trader) { const x = X(p.x), y = Y(p.y); ctx.beginPath(); ctx.moveTo(x, y - 7); ctx.lineTo(x + 7, y); ctx.lineTo(x, y + 7); ctx.lineTo(x - 7, y); ctx.closePath(); ctx.fillStyle = '#F2C230'; ctx.fill(); ctx.strokeStyle = '#3A2E05'; ctx.lineWidth = 1; ctx.stroke(); used.push([x - 7, y - 7, x + 7, y + 7]); }
    for (const m of marks) label(m.name, X(m.x), Y(m.y), 14, '#fff');
    for (const c of claims.filter(c => !c.bed && inside(X(c.u), Y(c.v)))) label(c.owner + "'s claim", X(c.u), Y(c.v), live.claimSize * scale / 2, '#A9D4FF');
    if (on.names !== 'none') for (const p of places) {
      if (!p.trader && !p.named && (on.names === 'traders' || on.names === 'notable' && !(p.tier >= 3)) || p.filler || !inside(X(p.x), Y(p.y))) continue;
      label(p.name, X(p.x), Y(p.y), p.icon ? 14 : Math.max(9, p.trader ? 0 : p.h * scale / 2), p.trader ? '#F2C230' : '#fff');
    }
    if (live.clock) { ctx.font = '600 13px "Segoe UI", system-ui, sans-serif'; const tw = ctx.measureText(live.clock).width; ctx.fillStyle = 'rgba(27,30,34,.8)'; ctx.fillRect(8, h - 32, tw + 16, 24); ctx.fillStyle = '#fff'; ctx.textBaseline = 'middle'; ctx.fillText(live.clock, 16, h - 19); }
  }

  const watch = new ResizeObserver(() => { if (!info) return; if (fitted) fit(); else keep(); });
  watch.observe(canvas);
  load();
  return { stop() { stopped = true; clearTimeout(polling); watch.disconnect(); }, resume() { if (info) poll(); } };
}
