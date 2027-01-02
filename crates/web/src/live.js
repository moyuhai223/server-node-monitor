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
    const command = byId('agent-command');
    const copy = byId('copy-command');
    if (command && copy) {
      // No URL paths, query strings, credentials or node keys in shell history.
      if (/^https:\/\/[a-z0-9][a-z0-9.-]*(?::[1-9][0-9]{0,4})?$/i.test(location.origin)) {
        command.textContent += ' ' + location.origin;
      }
      if (navigator.clipboard) {
        copy.hidden = false;
        copy.addEventListener('click', async () => {
          try {
            await navigator.clipboard.writeText(command.textContent);
            copy.textContent = '已复制命令';
          } catch { copy.textContent = '请手动复制上方命令'; }
        });
      }
    }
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
    const rules = document.querySelector('form.nc-edit');
    if (rules) {
      const start = rules.elements.quiet_start;
      const end = rules.elements.quiet_end;
      const validate = () => {
        start.required = !!end.value;
        end.required = !!start.value;
        end.setCustomValidity(start.value && start.value === end.value ? '开始和结束时间不能相同' : '');
      };
      rules.addEventListener('input', validate);
      validate();
    }
    for (const button of document.querySelectorAll('button[data-retest]')) {
      const seconds = button.querySelector('span');
      const deadline = Date.now() + Number(seconds.textContent) * 1000;
      const tick = () => {
        const left = Math.ceil((deadline - Date.now()) / 1000);
        if (left > 0) {
          button.textContent = `${left} 秒后可重测`;
          window.setTimeout(tick, 1000);
        } else {
          button.textContent = '发送测试';
          button.disabled = false;
        }
      };
      tick();
    }
    const fleet = document.querySelector('form.fleet');
    if (fleet) {
      const filter = byId('fleet-group');
      const all = byId('fleet-all');
      const rows = Array.from(fleet.querySelectorAll('.fleet-row'));
      const sync = () => {
        const shown = rows.filter(row => !row.hidden);
        const n = shown.filter(row => row.querySelector('input').checked).length;
        byId('selected-count').textContent = `已选 ${n} 个`;
        all.checked = n > 0 && n === shown.length;
        all.indeterminate = n > 0 && n < shown.length;
        fleet.querySelector('button').disabled = n < 1 || n > 200;
        for (const name of ['group', 'position']) {
          const input = fleet.elements.namedItem(name);
          input.disabled = fleet.elements.namedItem('action').value !== name;
          input.closest('label').hidden = input.disabled;
        }
      };
      filter.addEventListener('change', () => {
        for (const row of rows) {
          const key = row.dataset.group ? 'g:' + row.dataset.group : 'none';
          row.hidden = !!filter.value && key !== filter.value;
          row.querySelector('input').checked = false;
        }
        sync();
      });
      all.addEventListener('change', () => {
        for (const row of rows) row.querySelector('input').checked = !row.hidden && all.checked;
        sync();
      });
      fleet.addEventListener('change', sync);
      sync();
    }
    const query = byId('query');
    if (!query) return;
    for (const select of document.querySelectorAll('select[name=map_mode]')) {
      const update = () => {
        const manual = select.value === 'manual';
        select.closest('fieldset').querySelectorAll('.coord input').forEach(input => {
          input.required = manual;
          input.disabled = !manual;
          input.parentElement.hidden = !manual;
        });
      };
      select.addEventListener('change', update);
      update();
    }
    const publicPage = !!byId('cards');
    const atlas = byId('atlas');
    let lastMap = byId('geo-data')?.outerHTML;
    if (atlas) {
      atlas.open = saved('atlas', ['open', 'closed']) === 'open';
      atlas.addEventListener('toggle', () => remember('atlas', atlas.open ? 'open' : 'closed'));
      const markLocation = event => {
        const id = event.target.closest('[data-geo]')?.dataset.geo;
        atlas.querySelectorAll('[data-geo]').forEach(el => el.classList.toggle('highlight', el.dataset.geo === id));
      };
      for (const kind of ['pointerover', 'focusin']) atlas.addEventListener(kind, markLocation);
      for (const kind of ['pointerleave', 'focusout']) atlas.addEventListener(kind, () => {
        atlas.querySelectorAll('.highlight').forEach(el => el.classList.remove('highlight'));
      });
    }
    let filter = 'all';
    function apply() {
      const term = query.value.trim().toLowerCase();
      const rows = document.querySelectorAll('[data-state]');
      const visible = new Set();
      let count = 0;
      for (const row of rows) {
        const state = filter === 'all' || row.dataset.state === filter ||
          (filter === 'due' && row.dataset.due === 'true');
        const matches = !term || [...row.querySelectorAll('.identity h3, .identity small, .vendor span')]
          .some(el => el.textContent.toLowerCase().includes(term));
        row.hidden = !(state && matches);
        if (!row.hidden) {
          count++;
          if (atlas) visible.add(row.dataset.node);
        }
      }
      if (atlas) {
        const places = atlas.querySelectorAll('.place');
        atlas.hidden = places.length === 0;
        let mapped = 0;
        for (const link of atlas.querySelectorAll('[data-geo]')) {
          const show = visible.has(link.dataset.geo);
          link.toggleAttribute('hidden', !show);
          if (show && link.classList.contains('place')) mapped++;
        }
        byId('geo-count').textContent = mapped + ' 个节点';
        byId('geo-empty').hidden = mapped !== 0;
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
        const map = frame.content.querySelector('#geo-data');
        if (!summary || !cards || !map) return;
        const signature = map.outerHTML;
        const oldMapFocus = document.activeElement.closest('[data-geo]');
        if (signature !== lastMap) {
          const top = atlas.querySelector('.places').scrollTop;
          byId('geo-data').replaceWith(map);
          map.querySelector('.places').scrollTop = top;
          lastMap = signature;
        }
        const focused = document.activeElement.closest('[data-node]')?.dataset.node;
        byId('summary').replaceWith(summary);
        const existing = byId('cards');
        const changed = !existing.isEqualNode(cards);
        if (changed) existing.replaceWith(cards);
        const ts = byId('status');
        ts.textContent = '实时更新 · ' + ts.textContent;
        apply();
        if (oldMapFocus && !oldMapFocus.isConnected) {
          const selector = oldMapFocus.classList.contains('pin') ? '.pin' : '.place';
          const target = [...map.querySelectorAll(selector)].find(el => el.dataset.geo === oldMapFocus.dataset.geo && !el.hasAttribute('hidden'));
          (target || query).focus({ preventScroll: true });
        }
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
