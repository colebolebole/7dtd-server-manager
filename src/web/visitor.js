'use strict';
// The page with only the map.
api('/api/me').then(me => {
  const host = el('div', { className: 'only-map' });
  document.getElementById('app').append(host);
  const bar = me.near ? el('a', { href: '/', className: 'panel-link' }, me.user ? 'Open the panel' : 'Sign in') : null;
  makeMap(host, bar, world => { document.title = world + ' map'; });
}).catch(e => say(e.message, true));
