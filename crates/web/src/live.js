// The dashboard and the admin page share controls, never their data or streams.
(() => {
  const root = document.documentElement;
  const saved = (key, choices) => {
    try {
      const value = localStorage.getItem('lm.' + key);
      if (choices.includes(value)) return value;
    } catch { /* private browsing: keep settings for this document only */ }
    return choices[0];
  };
  const remember = (key, value) => {
    try { localStorage.setItem('lm.' + key, value); } catch { /* optional */ }
  };
  root.dataset.theme = saved('theme', ['auto', 'dark', 'light']);
  root.dataset.view = saved('view', ['grid', 'list']);
  document.addEventListener('DOMContentLoaded', () => {
    const byId = id => document.getElementById(id);
    function group(name, current, select) {
      const buttons = document.querySelectorAll(`button[data-${name}]`);
      const mark = value => buttons.forEach(btn => btn.setAttribute('aria-pressed', btn.dataset[name] === value));
      buttons.forEach(btn => btn.addEventListener('click', () => {
        const value = btn.dataset[name];
        mark(value);
        select(value);
      }));
      mark(current);
      return mark;
    }
    group('mode', root.dataset.theme, v => { root.dataset.theme = v; remember('theme', v); });
    const query = byId('query');
    if (!query) return;
    const publicPage = !!byId('cards');
    let filter = 'all';
    function apply() {
      const term = query.value.trim().toLowerCase();
      const rows = document.querySelectorAll('[data-state]');
      let count = 0;
      for (const row of rows) {
        const state = filter === 'all' || row.dataset.state === filter ||
          (filter === 'due' && row.dataset.due === 'true');
        const matches = !term || [...row.querySelectorAll('.identity h3, .identity small, .vendor span')]
          .some(el => el.textContent.toLowerCase().includes(term));
        row.hidden = !(state && matches);
        if (!row.hidden) count++;
      }
      byId('no-results').hidden = count > 0 || rows.length === 0;
    }
    const mark = group('filter', filter, v => { filter = v; apply(); });
    group('view', root.dataset.view, v => { root.dataset.view = v; remember('view', v); });
    query.addEventListener('input', apply);
    byId('reset').addEventListener('click', () => {
      query.value = ''; filter = 'all'; mark(filter); apply(); query.focus();
    });
    apply();
    if (!publicPage || !window.EventSource) return;
    let stream;
    const status = message => {
      const el = byId('status');
      el.textContent = message;
      el.classList.add('paused');
    };
    function connect() {
      if (document.hidden || stream) return;
      status('正在连接…');
      stream = new EventSource('/events');
      stream.onerror = () => status('连接中断 · 正在重连');
      stream.onmessage = event => {
        // Only same-origin fragments rendered by Maud; never interpolate search text.
        const frame = document.createElement('template');
        frame.innerHTML = event.data;
        const summary = frame.content.querySelector('#summary');
        const cards = frame.content.querySelector('#cards');
        if (!summary || !cards) return;
        const focused = document.activeElement.closest('[data-node]')?.dataset.node;
        byId('summary').replaceWith(summary);
        const existing = byId('cards');
        const changed = !existing.isEqualNode(cards);
        if (changed) existing.replaceWith(cards);
        const ts = byId('status');
        ts.textContent = '实时更新 · ' + ts.textContent;
        apply();
        if (changed && focused) {
          const target = [...cards.children].find(el => el.dataset.node === focused && !el.hidden);
          (target || query).focus({ preventScroll: true });
        }
      };
    }
    function disconnect() { stream?.close(); stream = null; }
    document.addEventListener('visibilitychange', () => document.hidden ? disconnect() : connect());
    window.addEventListener('pagehide', disconnect);
    window.addEventListener('pageshow', connect);
    connect();
  });
})();
