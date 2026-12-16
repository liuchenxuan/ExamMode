/* ExamMode v1.4 看板增强层。作为第二段脚本注入 index.html，通过全局 state / control / render 与原看板协作，不改动原有逻辑。 */
(function () {
'use strict';
const Q = new URLSearchParams(location.search), EMBED = window.parent !== window;
let PK = Q.get('preview') || '', PKS = Q.get('subject') || '';
const g = id => document.getElementById(id);
const E = (tag, props, ...kids) => { const e = document.createElement(tag); if (props) for (const k in props) { if (k === 'class') e.className = props[k]; else if (k === 'html') e.innerHTML = props[k]; else if (k.startsWith('on')) e[k] = props[k]; else if (k === 'style') e.style.cssText = props[k]; else e.setAttribute(k, props[k]); } kids.flat().forEach(c => c != null && e.append(c.nodeType ? c : document.createTextNode(c))); return e; };
const clamp = (v, a, b) => Math.min(b, Math.max(a, v));
const DEF = {
  className: '',
  subjects: {},
  vis: { cb: false, icons: true, texture: false, tint: true, eye: 0, bright: 100 },
  time: { show: ['remain', 'elapsed', 'clock', 'endat'], minuteOnly: false, minuteAbove: 30, prog: 'bar', nodes: true, milestones: true, marks: [25, 50, 75], fx: 'none', still: false, sprint: true, sprintMin: 15, enlargeMin: 3, fx60: 'none', timers: true },
  layout: { mods: {}, order: [], density: 'normal', phased: true, bar: ['school', 'title', 'subject', 'room', 'invigilator', 'date', 'status'], widgets: {} },
  idle: { show: ['quote', 'countdown', 'week', 'quick', 'event'], standbyMin: 0, black: false },
  flow: { quick: [15, 20, 30, 40, 45, 60], meta: {}, stages: {}, subjectStages: {}, stageView: 'list', checklist: ['文具齐全', '桌面清理干净', '手机关机并放入指定位置', '核对姓名与座位号'], ceremony: true, encourage: [], relax: ['深呼吸三次，放松肩颈', '起身活动一下，喝口水', '考完这一科，先不对答案'], semesterStart: '' },
  alerts: { plans: {} },
  audio: { volumes: {}, cap: 1, fade: 0 },
  ops: { dock: false, incidents: [], quickPhrases: ['还剩 {m} 分钟', '请再检查一遍姓名与考号', '请检查答题卡是否涂写完整'], voice: false, hold: true, away: true, keys: { pause: ' ', extend: 'e', undo: 'u', notice: 'n', incident: 'i', correction: 'c', edit: 'l', help: '?' } },
  cls: { quotes: [], countdowns: [], glow: false, texture: false, season: false, after: true, events: [] },
  highlight: []
};
const merge = (a, b) => { if (Array.isArray(a) || typeof a !== 'object' || a === null) return b === undefined ? a : b; const o = { ...a }; if (b && typeof b === 'object') for (const k in b) o[k] = k in a && a[k] && typeof a[k] === 'object' && !Array.isArray(a[k]) ? merge(a[k], b[k]) : b[k]; return o; };
let cfg = merge(DEF, {}), cfgKey = '';
const subj = n => (cfg.subjects || {})[n] || null;
const SEL = '.side-block[data-m]';

/* ---------- 样式补丁：不能被原脚本的内联样式覆盖的规则 ---------- */
document.head.append(E('style', { html: '.v14-hide{display:none!important}.side-block[data-v14o]{order:var(--v14o)!important}.v14-col>*:not(label){display:none!important}' }));

/* ---------- 工具：弹层 / 提示 / 文本渲染 ---------- */
function toast(msg, btn) { let box = g('v14toasts'); const t = E('div', { class: 'v14t' }, msg); if (btn) t.append(E('button', { onclick: () => { btn.fn(); t.remove(); } }, btn.label)); box.append(t); setTimeout(() => t.remove(), btn ? 9000 : 4200); }
function modal(title, build, wide) { const wrap = E('div', { class: 'modal-wrap show', style: 'z-index:85' }), box = E('div', { class: 'modal', style: wide ? 'width:min(860px,100%)' : '' }); const close = () => { wrap.classList.remove('show'); setTimeout(() => wrap.remove(), 250); }; box.append(E('small', null, 'EXAM MODE · v1.4'), E('h2', { style: 'margin:.3rem 0 .6rem' }, title)); build(box, close); box.append(E('div', { class: 'v14-row' }, E('button', { class: 'primary ghost', onclick: close, style: 'background:transparent;color:var(--muted);border:1px solid var(--line)' }, '关闭'))); wrap.append(box); wrap.onclick = e => { if (e.target === wrap) close(); }; document.body.append(wrap); return close; }
const esc2 = t => String(t == null ? '' : t).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
function hl(html, words) { const ws = (words || []).filter(Boolean).map(esc2); if (!ws.length) return html; return html.split(/(<[^>]+>)/).map(seg => seg.startsWith('<') ? seg : ws.reduce((s, w) => s.split(w).join('<mark>' + w + '</mark>'), seg)).join(''); }
function md(t, formula) { let s = esc2(t); if (formula) { s = s.replace(/&lt;=/g, '≤').replace(/&gt;=/g, '≥').replace(/!=/g, '≠').replace(/-&gt;/g, '→').replace(/\+-/g, '±').replace(/sqrt\(([^)]+)\)/g, '√($1)').replace(/\^\{([^}]+)\}/g, '<sup>$1</sup>').replace(/\^([0-9A-Za-z+\-])/g, '<sup>$1</sup>').replace(/_\{([^}]+)\}/g, '<sub>$1</sub>').replace(/_([0-9])/g, '<sub>$1</sub>'); } s = s.replace(/\*\*(.+?)\*\*/g, '<b>$1</b>').replace(/==(.+?)==/g, '<mark>$1</mark>'); const lines = s.split('\n'); let out = '', inList = false; for (const l of lines) { if (/^\s*[-•]\s+/.test(l)) { if (!inList) { out += '<ul>'; inList = true; } out += '<li>' + l.replace(/^\s*[-•]\s+/, '') + '</li>'; } else { if (inList) { out += '</ul>'; inList = false; } out += (/^#\s+/.test(l) ? '<b style="font-size:1.1em">' + l.replace(/^#\s+/, '') + '</b>' : l) + '<br>'; } } if (inList) out += '</ul>'; return hl(out.replace(/(<br>)+$/, ''), cfg.highlight); }
const ICONS = [[/手机|电子/, '📵'], [/安静|保持/, '🤫'], [/交头|传递|作弊|违纪/, '🚫'], [/举手|帮助/, '✋'], [/答题卡|涂/, '📝'], [/时间|分钟/, '⏱'], [/诚信/, '🤝']];
const hasEmoji = t => /^\p{Extended_Pictographic}/u.test(t);
const phaseOf = s => !s || !s.active ? 'idle' : s.phase === 'Armed' ? 'armed' : s.phase === 'Paused' ? 'paused' : s.phase === 'Cooldown' ? 'cooldown' : 'running';
const phLetter = p => ({ armed: 'b', running: 'd', paused: 'd', cooldown: 'a', idle: 'i' }[p]);
const ro = () => !!(state && state.readOnly);
const copy = t => { try { navigator.clipboard.writeText(t); toast('已复制：' + t); } catch (e) { toast(t); } };

/* ---------- 预览用模拟状态（工作室实时预览 / VIS-11） ---------- */
function fake(kind) {
  const now = Date.now(), m = 60000; let ph = 'Running', start = now - 20 * m, end = now + 25 * m, close = end + 10 * m, active = true, paused = false;
  if (kind === 'armed') { ph = 'Armed'; start = now + 3 * m; end = start + 45 * m; close = end + 10 * m; }
  if (kind === 'warn') { start = now - 32 * m; end = now + 13 * m; }
  if (kind === 'danger') { start = now - 42 * m; end = now + 3 * m; }
  if (kind === 'paused') paused = true;
  if (kind === 'cooldown') { ph = 'Cooldown'; start = now - 46 * m; end = now - 60000; close = now + 8 * m; }
  if (kind === 'idle') active = false;
  const p = ph === 'Armed' ? .4 : clamp((now - start) / (end - start), 0, 1);
  const mk = [[.33, 'during', '剩余 30 分钟'], [.66, 'during', '剩余 15 分钟'], [.89, 'during', '剩余 5 分钟']].map(([f, k, l]) => ({ f, kind: k, label: l }));
  const iso = t => new Date(t).toISOString();
  return { active, phase: active ? (paused ? 'Paused' : ph) : 'Idle', phaseText: ph === 'Armed' ? '距离考试开始' : ph === 'Cooldown' ? '考试已结束' : paused ? '考试已暂停' : '距离考试结束', subject: PKS || '数学', detectedSubject: (PKS || '数学') + '周测', subjectConfirmed: true, serverNowUnixMs: now, startIso: iso(start), endIso: iso(end), closeIso: iso(close), progress: p, nextExamText: '今天 15:30 英语周测', nextStartIso: iso(now + 90 * m), subjects: ['语文', '数学', '英语', '物理'], events: ['预览模式：以下为模拟数据'], revision: 1, version: '1.4', theme: 'dark', fontScale: 1, warnMinutes: 15, dangerMinutes: 5, markers: mk, today: [{ subject: '数学', startIso: iso(start), endIso: iso(end), status: ph === 'Cooldown' ? 'done' : 'running' }, { subject: '英语', startIso: iso(now + 90 * m), endIso: iso(now + 135 * m), status: 'upcoming' }], rules: ['考试期间请保持安静', '手机须关机并放入指定位置', '如需帮助请举手示意监考老师'], modules: ['schedule', 'clock', 'close', 'rules', 'today', 'log'], title: '高二(3)班 数学周测', room: 'A302', invigilator: '王老师', motto: '诚信考试 · 从容作答', paused, pausedAtIso: paused ? iso(now - 2 * m) : '', pauseReason: '设备故障', totalPausedSeconds: paused ? 120 : 0, incidentTypes: ['迟到', '离场', '换答题卡'], schoolName: '示范中学', weekParityText: '单周', clockOffsetSeconds: .3, v14: { examId: 'preview', slotTitle: '数学周测', stageTemplate: '', notices: [], correctionItems: [], away: [], delivery: { bellOk: 3, bellFail: 0, bannerOk: 3, bannerFail: 0, speech: 2 } }, readOnly: false, pinRequired: false };
}

/* ---------- 网络层：预览 / 时间平滑（TIME-07）/ 离线缓存（REL-01） ---------- */
const _fetch = window.fetch.bind(window); let offline = false, sm = { last: 0, perf: 0 }, jumpNote = '';
const jr = o => new Response(JSON.stringify(o), { status: 200, headers: { 'Content-Type': 'application/json' } });
window.fetch = async function (input, init) {
  const url = typeof input === 'string' ? input : input.url;
  if (!url.startsWith('/api/state')) return _fetch(input, init);
  if (PK) return jr(fake(PK));
  try {
    const r = await _fetch(input, init); if (!r.ok) throw Error('bad'); const n = await r.json(); const p = performance.now();
    if (sm.last) { const exp = sm.last + (p - sm.perf), d = n.serverNowUnixMs - exp; if (Math.abs(d) > 5000) { jumpNote = '时间源已校正 ' + (d > 0 ? '+' : '') + (d / 1000).toFixed(1) + ' 秒'; toast(jumpNote); setTimeout(() => jumpNote = '', 60000); } else if (Math.abs(d) <= 1500) n.serverNowUnixMs = exp + clamp(d, -150, 150); }
    sm = { last: n.serverNowUnixMs, perf: p }; offline = false;
    try { n._t = Date.now(); localStorage.setItem('exam.v14.state', JSON.stringify(n)); } catch (e) { /* 忽略 */ }
    return jr(n);
  } catch (e) {
    try { const c = JSON.parse(localStorage.getItem('exam.v14.state') || 'null'); if (c && c.active && Date.now() - c._t < 180000 && Date.parse(c.closeIso) > Date.now()) { c.serverNowUnixMs += Date.now() - c._t; c._t = Date.now(); offline = true; return jr(c); } } catch (x) { /* 忽略 */ }
    throw e;
  }
};

/* ---------- 配置加载 / 保存 ---------- */
async function loadCfg() { if (PK && EMBED) return; try { const r = await _fetch('/api/v14/config', { cache: 'no-store' }); const j = await r.json(); const key = JSON.stringify(j); if (key !== cfgKey) { cfgKey = key; cfg = merge(DEF, j); applyCfg(); } } catch (e) { /* 离线时沿用上次配置 */ } }
async function saveCfg() {
  if (PK && EMBED) { parent.postMessage({ type: 'v14cfg-changed', cfg }, '*'); return; }
  const body = { config: cfg }; if (state && state.pinRequired) { const pin = await getPin(); if (pin === null) return; body.pin = pin; }
  try { await post('/api/v14/config', body); cfgKey = JSON.stringify(cfg); toast('看板设计已保存'); } catch (e) { alert(e.message); }
}
window.addEventListener('message', e => { const d = e.data || {}; if (d.type === 'v14cfg') { cfg = merge(DEF, d.cfg || {}); applyCfg(); } else if (d.type === 'v14preview') { PK = d.kind || ''; PKS = d.subject || ''; if (typeof refresh === 'function') refresh(); } else if (d.type === 'v14edit') setEdit(!!d.on); });

/* ---------- 一次性构建 DOM ---------- */
function build() {
  const body = document.body;
  body.append(E('div', { id: 'v14tint' }), E('div', { id: 'v14eye' }), E('div', { id: 'v14dim' }), E('div', { id: 'v14notices' }), E('div', { id: 'v14toasts' }), E('div', { id: 'v14ceremony' }), E('div', { id: 'v14season' }));
  document.querySelector('.topbar').append(E('div', { id: 'v14bar' }));
  const chips = g('chips');
  chips.before(E('div', { id: 'v14view' }, '👀 发卷浏览中 · 只看不写，请勿作答'), E('div', { id: 'v14sprint' }), E('div', { id: 'v14timers' }), E('div', { id: 'v14sub' }));
  g('phaseLabel').before(E('div', { id: 'v14prep' }));
  g('motto').after(E('div', { id: 'v14enc', style: 'color:var(--muted);font-size:.95rem;min-height:1.2rem;margin-top:.3rem' }));
  document.querySelector('.track').after(E('div', { id: 'v14prog' }));
  document.querySelector('.ticks').after(E('div', { id: 'v14nodes' }));
  const idle = document.querySelector('#idle > div'); if (idle) idle.append(E('div', { id: 'v14idle' }));
  g('summary').append(E('div', { id: 'v14after', class: 'v14md', style: 'margin-top:.7rem;color:var(--muted);font-size:.9rem' }));
  body.append(E('div', { id: 'v14dock' }), E('div', { id: 'v14editbar' }, E('b', null, '布局编辑'), '拖动模块调整顺序，拖动浮窗调整位置，拖角缩放', E('button', { onclick: () => setEdit(false, true) }, '保存'), E('button', { onclick: () => setEdit(false, false) }, '取消'), E('button', { onclick: resetLayout }, '重置')));
  for (const k of ['stage', 'away', 'notes']) {
    const w = E('div', { class: 'v14w hidden', id: 'v14w-' + k, 'data-w': k }, E('h4', null, { stage: '答题阶段 / STAGE', away: '离场计时 / AWAY', notes: '监考备忘 / NOTES' }[k]), E('div', { class: 'wb' }), E('i', { class: 'rs' }));
    body.append(w); dragify(w, k);
  }
  g('v14w-notes').classList.add('invig-only');
  g('v14w-notes').querySelector('.wb').append(E('textarea', { id: 'v14notes', placeholder: '仅本机可见，不会同步到局域网看板', style: 'width:100%;min-height:5rem;background:transparent;border:1px solid var(--line);border-radius:.5rem;color:inherit;padding:.4rem', oninput: e => { try { localStorage.setItem('exam.v14.notes', e.target.value); } catch (x) { /* 忽略 */ } } }), E('button', { class: 'v14-btn', onclick: openBoard, style: 'margin-top:.4rem' }, '✏ 白板'));
  try { g('v14notes').value = localStorage.getItem('exam.v14.notes') || ''; } catch (e) { /* 忽略 */ }
  const style = E('style'); style.textContent = '.invig-only{}body.ro .invig-only{display:none!important}'; document.head.append(style);
}

/* ---------- 配置应用 ---------- */
function applyCfg() {
  const b = document.body, v = cfg.vis, t = cfg.time;
  b.dataset.cb = v.cb ? '1' : '0'; b.classList.toggle('v14-tex', !!v.texture); b.classList.remove('v14-bright'); g('v14dim').style.opacity = String((100 - clamp(Number(v.bright) || 100, 30, 100)) / 100); /* 用黑色遮罩调亮度：body 上的 filter 会让整页文字变糊 */
  g('v14eye').style.opacity = clamp(v.eye || 0, 0, .45);
  b.dataset.prog = t.prog || 'bar'; b.classList.toggle('v14-still', !!t.still); b.classList.toggle('v14-breath', t.fx === 'breath' && !t.still);
  b.classList.add('dens-' + (cfg.layout.density || 'normal')); ['compact', 'normal', 'spacious'].filter(x => x !== (cfg.layout.density || 'normal')).forEach(x => b.classList.remove('dens-' + x));
  b.classList.toggle('v14-dock', !!(cfg.ops.dock || (state && state.touch)));
  b.classList.toggle('v14-glow', !!cfg.cls.glow); b.classList.toggle('v14-texture', !!cfg.cls.texture); b.classList.toggle('v14-black', !!cfg.idle.black);
  const wm = cfg.vis.warnColor, dm = cfg.vis.dangerColor, st = document.body.style; wm ? st.setProperty('--warn', wm) : st.removeProperty('--warn'); dm ? st.setProperty('--danger', dm) : st.removeProperty('--danger');
  progKey = ''; nodeKey = ''; barKey = ''; modApplied = ''; dockKey = ''; idleKey = ''; applyMods(true);
  for (const k of ['stage', 'away', 'notes']) placeWidget(k);
  buildSeason();
}
let progKey = '', nodeKey = '', barKey = '', modApplied = '', dockKey = '', idleKey = '';

/* ---------- 模块：显隐 / 顺序 / 字号 / 透明度 / 阶段 ---------- */
function modCfg(k) { return Object.assign({ show: true, fs: 1, op: 1, w: 100, collapsed: false, ph: 'bda' }, (cfg.layout.mods || {})[k] || {}); }
function applyMods(force) {
  const ph = phaseOf(state), letter = phLetter(ph), key = ph + JSON.stringify(cfg.layout);
  if (!force && key === modApplied) return; modApplied = key;
  const order = cfg.layout.order || [], blocks = document.querySelectorAll(SEL);
  blocks.forEach(el => {
    const k = el.dataset.m, m = modCfg(k), i = order.indexOf(k);
    const visible = m.show && (!cfg.layout.phased || ph === 'idle' || m.ph.includes(letter));
    el.classList.toggle('v14-hide', !visible && !EDITING);
    if (i >= 0) { el.dataset.v14o = i; el.style.setProperty('--v14o', i); } else { delete el.dataset.v14o; }
    el.style.fontSize = m.fs !== 1 ? m.fs + 'em' : ''; el.style.opacity = m.op !== 1 ? m.op : ''; el.style.maxWidth = m.w !== 100 ? m.w + '%' : '';
    el.classList.toggle('v14-col', !!m.collapsed && !EDITING);
  });
}
const WDEF = { stage: { x: 60, y: 58, w: 30, h: 32 }, away: { x: 62, y: 20, w: 26, h: 22 }, notes: { x: 3, y: 62, w: 22, h: 28 } };
function widgetCfg(k) { return Object.assign({ show: true }, WDEF[k], (cfg.layout.widgets || {})[k] || {}); }
function placeWidget(k) { const w = g('v14w-' + k), c = widgetCfg(k); if (!w) return; w.style.left = c.x + 'vw'; w.style.top = c.y + 'vh'; w.style.width = c.w + 'vw'; w.style.maxHeight = c.h + 'vh'; w.style.fontSize = (c.fs || 1) + 'em'; w.style.opacity = c.op || 1; }
function dragify(w, k) {
  let mode = '', sx = 0, sy = 0, ox = 0, oy = 0, ow = 0;
  const snap = v => Math.round(v / 2) * 2;
  w.addEventListener('pointerdown', e => { if (!EDITING) return; mode = e.target.classList.contains('rs') ? 'r' : 'm'; sx = e.clientX; sy = e.clientY; const c = widgetCfg(k); ox = c.x; oy = c.y; ow = c.w; w.setPointerCapture(e.pointerId); e.preventDefault(); });
  w.addEventListener('pointermove', e => { if (!mode) return; const dx = (e.clientX - sx) / innerWidth * 100, dy = (e.clientY - sy) / innerHeight * 100; cfg.layout.widgets = cfg.layout.widgets || {}; const c = cfg.layout.widgets[k] = Object.assign({}, widgetCfg(k)); if (mode === 'm') { c.x = clamp(snap(ox + dx), 0, 90); c.y = clamp(snap(oy + dy), 0, 90); } else c.w = clamp(snap(ow + dx), 12, 60); placeWidget(k); });
  w.addEventListener('pointerup', () => { mode = ''; });
}

/* ---------- 编辑模式（LAY-02 / LAY-03） ---------- */
let EDITING = false, snapshotCfg = null;
function setEdit(on, save) {
  if (on === EDITING) return; if (on && ro()) return;
  EDITING = on; document.body.classList.toggle('v14-editing', on);
  if (on) { snapshotCfg = JSON.stringify(cfg); if (!cfg.layout.order.length) cfg.layout.order = [...document.querySelectorAll(SEL)].map(e => e.dataset.m); decorateBlocks(); for (const k of ['stage', 'away', 'notes']) g('v14w-' + k).classList.remove('hidden'); }
  else { document.querySelectorAll('.v14-tools').forEach(e => e.remove()); document.querySelectorAll(SEL).forEach(e => { e.draggable = false; }); if (save) saveCfg(); else if (snapshotCfg) { cfg = JSON.parse(snapshotCfg); } for (const k of ['stage', 'away', 'notes']) placeWidget(k); }
  applyMods(true); stageKey = ''; if (!on && EMBED && PK) parent.postMessage({ type: 'v14edit-end' }, '*');
}
function resetLayout() { cfg.layout.mods = {}; cfg.layout.order = []; cfg.layout.widgets = {}; document.querySelectorAll('.v14-tools').forEach(e => e.remove()); decorateBlocks(); for (const k of ['stage', 'away', 'notes']) placeWidget(k); applyMods(true); }
function decorateBlocks() {
  document.querySelectorAll('.v14-tools').forEach(e => e.remove());
  document.querySelectorAll(SEL).forEach(el => {
    const k = el.dataset.m; el.draggable = true;
    const upd = patch => { cfg.layout.mods[k] = Object.assign(modCfg(k), patch); applyMods(true); decorateBlocks(); };
    const m = modCfg(k), ph = x => E('button', { title: { b: '考前显示', d: '考中显示', a: '考后显示' }[x], style: m.ph.includes(x) ? 'color:var(--accent)' : 'opacity:.4', onclick: () => upd({ ph: m.ph.includes(x) ? m.ph.replace(x, '') : m.ph + x }) }, { b: '前', d: '中', a: '后' }[x]);
    el.append(E('div', { class: 'v14-tools' }, E('button', { title: '显示 / 隐藏', onclick: () => upd({ show: !m.show }) }, m.show ? '👁' : '🚫'), E('button', { title: '折叠', onclick: () => upd({ collapsed: !m.collapsed }) }, m.collapsed ? '▸' : '▾'), E('button', { title: '字号 −', onclick: () => upd({ fs: Math.max(.7, +(m.fs - .1).toFixed(1)) }) }, 'A−'), E('button', { title: '字号 +', onclick: () => upd({ fs: Math.min(1.8, +(m.fs + .1).toFixed(1)) }) }, 'A+'), E('button', { title: '透明度', onclick: () => upd({ op: m.op <= .4 ? 1 : +(m.op - .2).toFixed(1) }) }, '◐'), E('button', { title: '宽度', onclick: () => upd({ w: m.w <= 50 ? 100 : m.w - 25 }) }, '↔'), ph('b'), ph('d'), ph('a')));
    el.ondragstart = e => { e.dataTransfer.setData('text/plain', k); el.style.opacity = .4; };
    el.ondragend = () => { el.style.opacity = ''; document.querySelectorAll('.v14-drop').forEach(x => x.classList.remove('v14-drop')); };
    el.ondragover = e => { e.preventDefault(); el.classList.add('v14-drop'); };
    el.ondragleave = () => el.classList.remove('v14-drop');
    el.ondrop = e => { e.preventDefault(); const from = e.dataTransfer.getData('text/plain'); if (!from || from === k) return; const o = cfg.layout.order.filter(x => x !== from), i = o.indexOf(k); o.splice(i, 0, from); cfg.layout.order = o; applyMods(true); decorateBlocks(); };
  });
}

/* ---------- 顶部状态栏（LAY-07） ---------- */
function updateBar() {
  const s = state; if (!s) return; const items = [], n = new Date(nowMs());
  const map = { school: [s.schoolName, 0], title: [s.title || (s.v14 && s.v14.slotTitle), 1], subject: [s.active ? s.subject : '', 1], room: [s.room, 0], invigilator: [s.invigilator ? '监考 ' + s.invigilator : '', 0], date: [`${n.getMonth() + 1}月${n.getDate()}日 周${WD[n.getDay()]}`, 0], clock: [hm(n), 0], cls: [cfg.className, 0] };
  for (const k of cfg.layout.bar) { if (k === 'status') continue; const m = map[k]; if (m && m[0]) items.push([m[0], m[1] ? 'key' : '']); }
  if (cfg.layout.bar.includes('status')) {
    if (s.muted) items.push(['🔇 已静音', 'bad']); if (s.pinRequired) items.push(['🔒 已加锁', '']); if (s.paused) items.push(['⏸ 暂停', 'bad']); if (s.readOnly) items.push(['📡 只读', '']);
    if (offline) items.push(['⚠ 离线缓存', 'bad']);
    const dv = s.v14 && s.v14.delivery; if (dv && s.active) { const f = dv.bellFail + dv.bannerFail; items.push([f ? `⚠ 提醒送达失败 ${f} 次（已降级为看板提示）` : `✓ 提醒送达 ${dv.bellOk + dv.bannerOk}/${dv.bellOk + dv.bannerOk}`, f ? 'bad' : '']); }
    const j = s.v14 && s.v14.lastJumpSeconds; items.push([jumpNote ? '⏱ ' + jumpNote : '⏱ ' + (s.clockOffsetSeconds == null ? '时间源正常' : `偏差 ${s.clockOffsetSeconds >= 0 ? '+' : ''}${s.clockOffsetSeconds.toFixed(1)}s`), jumpNote || (Math.abs(j) > 5 && Date.now() - s.v14.lastJumpAtUnixMs < 120000) ? 'bad' : '']);
  }
  const key = JSON.stringify(items); if (key === barKey) return; barKey = key; const bar = g('v14bar'); bar.innerHTML = ''; items.forEach(([t, c]) => bar.append(E('span', { class: c }, t)));
}

/* ---------- 主时间区：副时间、计时条、冲刺、进度形态、节点 ---------- */
const fmtHM = d => hm(new Date(d)), fmtD = ms => plain(Math.max(0, ms));
let lastExam = '', msPrev = -1, msTimer = 0, stageKey = '', lastStage = -1;
function updateTime(s) {
  const ph = phaseOf(s), paused = !!s.paused, ref = paused && s.pausedAtIso ? Date.parse(s.pausedAtIso) : nowMs();
  const st = Date.parse(s.startIso), en = Date.parse(s.endIso), cl = Date.parse(s.closeIso), t = cfg.time;
  const target = ph === 'armed' ? st : ph === 'cooldown' ? cl : en, remain = target - ref, remainEnd = en - ref;
  const ex = (s.v14 && s.v14.examId) || ''; if (ex !== lastExam) { lastExam = ex; msPrev = -1; lastStage = -1; }
  /* 副时间 */
  const sub = g('v14sub'); const parts = [];
  if (ph === 'running' || ph === 'paused') { const L = { remain: ['剩余', fmtD(remainEnd)], elapsed: ['已用', fmtD(ref - st - (paused ? 0 : 0))], clock: ['现在', clock(new Date(ref))], endat: ['预计结束', clock(new Date(en))] }; t.show.forEach(k => L[k] && parts.push(`<span>${L[k][0]}<b>${L[k][1]}</b></span>`)); }
  else if (ph === 'armed') parts.push(`<span>开考时刻<b>${clock(new Date(st))}</b></span><span>预计结束<b>${clock(new Date(en))}</b></span>`);
  const sh = parts.join(''); if (sub.dataset.k !== sh) { sub.dataset.k = sh; sub.innerHTML = sh; }
  /* 独立计时（TIME-08） */
  const tm = [];
  if (t.timers) {
    if (ph === 'armed') tm.push(['考前准备', fmtD(st - ref)]);
    if (ph === 'paused' || paused) tm.push(['本次暂停', fmtD(ref - Date.parse(s.pausedAtIso || s.startIso))], ['累计暂停', fmtD((s.totalPausedSeconds || 0) * 1000)]);
    if (ph === 'cooldown') { tm.push(['收卷 / 自动关闭', fmtD(cl - nowMs())]); if (s.nextStartIso) tm.push(['课间休息 · 距下一场', fmtD(Date.parse(s.nextStartIso) - nowMs())]); }
  }
  const tk = JSON.stringify(tm), tel = g('v14timers'); if (tel.dataset.k !== tk) { tel.dataset.k = tk; tel.innerHTML = tm.map(x => `<span>${x[0]}<b>${x[1]}</b></span>`).join(''); }
  /* 冲刺阶段（TIME-06） */
  const mins = remainEnd / 60000, sp = g('v14sprint'), on = t.sprint && ph === 'running' && mins <= t.sprintMin && mins > 0;
  sp.classList.toggle('on', on); if (on) sp.textContent = `🏁 冲刺阶段 · 最后 ${t.sprintMin} 分钟 · 请检查答题卡与姓名考号`;
  document.body.classList.toggle('v14-enlarge', ph === 'running' && t.enlargeMin > 0 && mins <= t.enlargeMin && mins > 0 && !t.still);
  const sec = Math.ceil(remainEnd / 1000), fx = ph === 'running' && sec <= 60 && sec > 0 ? t.fx60 : 'none';
  document.body.classList.toggle('fx60-pulse', fx === 'pulse' && !t.still); document.body.classList.toggle('fx60-glow', fx === 'glow' && !t.still);
  /* 状态徽标：除颜色外用图标 + 文字（VIS-09） */
  const lvl = document.body.classList.contains('danger') ? 'danger' : document.body.classList.contains('warn') ? 'warn' : 'ok', badge = g('v14state') || (() => { const b = E('span', { id: 'v14state', class: 'v14-state' }); g('phaseLabel').after(b); return b; })();
  if (cfg.vis.icons && ph === 'running') { badge.style.display = ''; badge.className = 'v14-state ' + lvl; badge.textContent = { ok: '● 时间充裕', warn: '▲ 注意时间', danger: '■ 即将结束' }[lvl]; } else badge.style.display = 'none';
  /* 里程碑（TIME-04） */
  const p = parseFloat(g('percent').textContent) || 0;
  if (t.milestones && ph === 'running' && !paused) { if (msPrev >= 0) for (const mk of t.marks) if (msPrev < mk && p >= mk) { const txt = { 25: '已完成 1/4', 33: '已过 1/3', 50: '已过半', 66: '已过 2/3', 67: '已过 2/3', 75: '进入最后 1/4' }[mk] || `已完成 ${mk}%`; document.querySelectorAll('.v14ms').forEach(x => x.remove()); document.body.append(E('div', { class: 'v14ms' }, `${txt} · 还剩 ${Math.ceil(remainEnd / 60000)} 分钟`)); clearTimeout(msTimer); msTimer = setTimeout(() => document.querySelectorAll('.v14ms').forEach(x => x.remove()), 6000); } msPrev = p; }
  /* 进度形态（TIME-02） */
  const style = t.prog || 'bar', pr = g('v14prog'), colr = lvl === 'danger' ? 'var(--danger)' : lvl === 'warn' ? 'var(--warn)' : 'var(--accent)';
  if (style !== 'bar') {
    if (progKey !== style) { progKey = style; pr.innerHTML = ''; if (style === 'segments') { const w = E('div', { id: 'v14segs' }); for (let i = 0; i < 20; i++) w.append(E('i')); pr.append(w); } else pr.append(E('div', { id: 'v14shape', html: shapeSvg(style) })); }
    if (style === 'segments') [...g('v14segs').children].forEach((e, i) => e.classList.toggle('on', i < Math.floor(p / 5 + .0001)));
    else { const sh = g('v14shape'); sh.style.color = colr; const q = sh.querySelector('.pf'); if (style === 'ring') q.setAttribute('stroke-dashoffset', (283 * (1 - p / 100)).toFixed(1)); else if (style === 'pie') { const a = Math.min(.9999, p / 100) * 2 * Math.PI; q.setAttribute('d', p <= 0 ? '' : `M50 50 L50 6 A44 44 0 ${a > Math.PI ? 1 : 0} 1 ${(50 + 44 * Math.sin(a)).toFixed(2)} ${(50 - 44 * Math.cos(a)).toFixed(2)} Z`); } else { sh.querySelector('.top').setAttribute('y', (12 + 34 * (p / 100)).toFixed(1)); sh.querySelector('.top').setAttribute('height', (34 * (1 - p / 100)).toFixed(1)); sh.querySelector('.bot').setAttribute('y', (88 - 34 * (p / 100)).toFixed(1)); sh.querySelector('.bot').setAttribute('height', (34 * (p / 100)).toFixed(1)); } sh.dataset.p = p; }
    if (!pr.querySelector('.pp')) pr.append(E('b', { class: 'pp', style: 'font-size:2.2rem;font-weight:300;font-variant-numeric:tabular-nums' })); pr.querySelector('.pp').textContent = p.toFixed(0) + '%';
  } else progKey = 'bar';
  /* 关键节点标签（TIME-03） */
  updateNodes(s, ph, st, en, p);
}
function shapeSvg(k) { if (k === 'ring') return '<svg viewBox="0 0 100 100"><circle cx="50" cy="50" r="45" fill="none" stroke="var(--track)" stroke-width="8"/><circle class="pf" cx="50" cy="50" r="45" fill="none" stroke="currentColor" stroke-width="8" stroke-linecap="round" stroke-dasharray="283" stroke-dashoffset="283" transform="rotate(-90 50 50)"/></svg>'; if (k === 'pie') return '<svg viewBox="0 0 100 100"><circle cx="50" cy="50" r="44" fill="none" stroke="var(--track)" stroke-width="2"/><path class="pf" d="" fill="currentColor" opacity=".85"/></svg>'; return '<svg viewBox="0 0 100 100"><path d="M24 8h52M24 92h52M28 8c0 26 22 30 22 42S28 66 28 92M72 8c0 26-22 30-22 42s22 16 22 42" fill="none" stroke="var(--dim)" stroke-width="3"/><rect class="top" x="32" y="12" width="36" height="34" fill="currentColor" opacity=".7"/><rect class="bot" x="32" y="88" width="36" height="0" fill="currentColor" opacity=".7"/></svg>'; }
function updateNodes(s, ph, st, en, p) {
  const box = g('v14nodes'); if (!cfg.time.nodes || (ph !== 'running' && ph !== 'paused' && ph !== 'armed')) { box.style.display = 'none'; return; } box.style.display = '';
  const nodes = []; const dur = en - st; const add = (f, lab) => { if (f > 0 && f < 1) nodes.push([f, lab]); };
  if (ph === 'armed') (s.markers || []).forEach(m => add(m.f, m.label)); else {
    (s.markers || []).forEach(m => add(m.f, m.label.replace(/^\d\d:\d\d\s*/, '')));
    if (s.lateEntryIso) add((Date.parse(s.lateEntryIso) - st) / dur, '迟到截止'); if (s.earliestLeaveIso) add((Date.parse(s.earliestLeaveIso) - st) / dur, '允许交卷');
    const stg = stagesFor(s); if (stg) { let c = 0; stg.forEach(x => { c += x.minutes; add(c * 60000 / dur, x.name); }); }
    add(1 - 5 * 60000 / dur, '收卷准备');
  }
  nodes.sort((a, b) => a[0] - b[0]); const key = JSON.stringify(nodes) + ph; if (key !== nodeKey) { nodeKey = key; box.innerHTML = ''; nodes.forEach((n, i) => box.append(E('i', { class: i % 2 ? 'row1' : '', style: `left:${(n[0] * 100).toFixed(2)}%`, 'data-f': n[0] }, n[1]))); }
  [...box.children].forEach(e => e.classList.toggle('passed', parseFloat(e.dataset.f) * 100 <= p));
}

/* ---------- 阶段卡（FLOW-04 / 05） ---------- */
function stagesFor(s) { const tpl = (s.v14 && s.v14.stageTemplate) || cfg.flow.subjectStages[s.subject] || cfg.flow.subjectStages[s.detectedSubject] || ''; const list = cfg.flow.stages[tpl]; return list && list.length ? list : null; }
function updateStage(s, ph) {
  const w = g('v14w-stage'), stg = stagesFor(s); if (!w) return;
  if (EDITING) { w.classList.remove('hidden'); } else if (!stg || (ph !== 'running' && ph !== 'paused') || !widgetCfg('stage').show) { w.classList.add('hidden'); return; } else w.classList.remove('hidden');
  const list = stg || [{ name: '示例阶段 A', minutes: 20 }, { name: '示例阶段 B', minutes: 25 }];
  const ref = s.paused && s.pausedAtIso ? Date.parse(s.pausedAtIso) : nowMs(), el = (ref - Date.parse(s.startIso)) / 60000 - (s.totalPausedSeconds || 0) / 60; let acc = 0, idx = list.length - 1, inStage = 0, left = 0;
  for (let i = 0; i < list.length; i++) { if (el < acc + list[i].minutes) { idx = i; inStage = el - acc; left = acc + list[i].minutes - el; break; } acc += list[i].minutes; if (i === list.length - 1) { inStage = list[i].minutes; } }
  if (idx !== lastStage) { if (lastStage >= 0 && !EDITING) toast(`📍 进入「${list[idx].name}」${list[idx].tip ? ' · ' + list[idx].tip : ''}`); lastStage = idx; }
  const key = JSON.stringify([idx, Math.floor(inStage * 2), cfg.flow.stageView]); if (key === stageKey) return; stageKey = key;
  const cur = list[idx], pc = clamp(inStage / cur.minutes, 0, 1), view = cfg.flow.stageView, body = w.querySelector('.wb');
  let h = `<b style="font-size:1.1rem">${esc2(cur.name)}</b> <small style="color:var(--muted)">建议 ${cur.minutes} 分钟 · 剩 ${Math.max(0, Math.ceil(left))} 分钟</small><div class="stg-bar"><i style="width:${pc * 100}%"></i></div>${cur.tip ? `<div style="color:var(--muted);font-size:.8rem">${esc2(cur.tip)}</div>` : ''}`;
  if (view === 'cards') h += '<div class="stg-cards">' + list.map((x, i) => `<span class="${i === idx ? 'cur' : ''}">${esc2(x.name)} ${x.minutes}′</span>`).join('') + '</div>';
  else if (view === 'list') h += '<div class="stg-list">' + list.map((x, i) => `<div class="${i === idx ? 'cur' : i < idx ? 'done' : ''}">${i === idx ? '▶' : i < idx ? '✓' : '○'} ${esc2(x.name)} · ${x.minutes} 分钟</div>`).join('') + '</div>';
  else if (view === 'bars') h += list.map((x, i) => `<div style="display:flex;gap:.4rem;align-items:center;font-size:.72rem"><span style="width:4.5rem">${esc2(x.name)}</span><div class="stg-bar" style="flex:1;margin:.15rem 0"><i style="width:${i < idx ? 100 : i === idx ? pc * 100 : 0}%"></i></div></div>`).join('');
  else { const tot = list.reduce((a, x) => a + x.minutes, 0); let c = 0; const grad = list.map((x, i) => { const a = c / tot * 100; c += x.minutes; return `hsl(${(i * 67) % 360} 55% ${i === idx ? 62 : 38}%) ${a}% ${c / tot * 100}%`; }).join(','); h += `<div style="width:5.5rem;height:5.5rem;border-radius:50%;background:conic-gradient(${grad});margin:.4rem auto"></div>`; }
  body.innerHTML = h;
}

/* ---------- 通知队列、离场计时、更正 ---------- */
function updateNotices(s) {
  const box = g('v14notices'), ns = (s.v14 && s.v14.notices) || [], key = JSON.stringify(ns.map(n => n.id)); if (box.dataset.k === key) return; box.dataset.k = key; box.innerHTML = '';
  ns.slice(-3).forEach(n => box.append(E('div', { class: 'v14n ' + n.level, html: `<small>${n.level === 'urgent' ? '紧急通知' : '通知'}</small>` + md(n.text) })));
  if (ns.length > 3) box.append(E('div', { class: 'v14n', style: 'font-size:.8rem;opacity:.7' }, `还有 ${ns.length - 3} 条排队通知`));
}
function updateAway(s) {
  const w = g('v14w-away'), list = (s.v14 && s.v14.away) || [];
  if (EDITING) w.classList.remove('hidden'); else if (!list.length || s.readOnly) { w.classList.add('hidden'); return; } else w.classList.remove('hidden');
  w.querySelector('.wb').innerHTML = list.map(a => { const sec = Math.floor((nowMs() - Date.parse(a.startIso)) / 1000); return `<div class="v14-item ${sec / 60 > a.limitMinutes ? 'over' : ''}"><span class="t">${esc2(a.seat)} 号 · ${esc2(a.kind)}</span><b>${pad(Math.floor(sec / 60))}:${pad(sec % 60)}</b></div>`; }).join('') || '<small style="color:var(--dim)">暂无离场</small>';
}

/* ---------- 考前准备卡 / 发卷浏览 / 3-2-1 仪式（FLOW-02 / 03） ---------- */
let viewOnly = false, cerLast = -1, cerTimer = 0;
function checklistFor(ex) { try { return JSON.parse(sessionStorage.getItem('v14chk.' + ex) || '[]'); } catch (e) { return []; } }
function updatePrep(s, ph) {
  const box = g('v14prep'); if (ph !== 'armed') { box.classList.remove('show'); g('v14view').classList.remove('on'); return; }
  const ex = (s.v14 && s.v14.examId) || 'x', meta = cfg.flow.meta[s.subject] || {}, done = checklistFor(ex), ref = nowMs(), st = Date.parse(s.startIso);
  const key = JSON.stringify([ex, done, meta, viewOnly, s.subject, s.room]); g('v14view').classList.toggle('on', viewOnly);
  if (box.dataset.k !== key) {
    box.dataset.k = key; box.classList.add('show');
    const mt = [['满分', meta.full], ['页数', meta.pages], ['题数', meta.questions], ['答题卡', meta.sheet], ['计算器', meta.calc], ['编号', meta.code], [weekLabel(), '']].filter(x => x[1] || x[0] === weekLabel() && x[0]);
    box.innerHTML = `<h4>考前准备 / PREPARATION</h4><div><b style="font-size:1.1rem">${esc2(s.subject)}</b> · ${hm(new Date(st))}—${hm(new Date(Date.parse(s.endIso)))}${s.room ? ' · ' + esc2(s.room) : ''}</div><div class="v14-meta">${mt.map(x => `<span>${esc2(x[0])}${x[1] ? ' ' + esc2(x[1]) : ''}</span>`).join('')}</div><div class="v14-chk">${cfg.flow.checklist.map((c, i) => `<label><input type="checkbox" data-i="${i}" ${done.includes(i) ? 'checked' : ''}><span>${esc2(c)}</span></label>`).join('')}</div><div class="row"><button data-a="view">${viewOnly ? '结束发卷浏览' : '开始发卷浏览（只看不写）'}</button><button data-a="check">考前自检</button></div>`;
    box.querySelectorAll('input').forEach(i => i.onchange = () => { const d = checklistFor(ex), n = +i.dataset.i; const nd = i.checked ? [...new Set([...d, n])] : d.filter(x => x !== n); try { sessionStorage.setItem('v14chk.' + ex, JSON.stringify(nd)); } catch (e) { /* 忽略 */ } });
    box.querySelector('[data-a=view]').onclick = () => { viewOnly = !viewOnly; box.dataset.k = ''; };
    box.querySelector('[data-a=check]').onclick = openPreflight;
  }
  const left = Math.ceil((st - ref) / 1000), c = g('v14ceremony');
  if (cfg.flow.ceremony && left >= 1 && left <= 3 && !ro()) { if (cerLast !== left) { cerLast = left; c.innerHTML = '<b>' + left + '</b>'; c.classList.add('show'); } } else if (cerLast !== -1 && left < 1) { c.innerHTML = '<b style="font-size:.35em">开始作答</b>'; clearTimeout(cerTimer); cerTimer = setTimeout(() => c.classList.remove('show'), 1400); cerLast = -1; }
}
function weekLabel() { const b = cfg.flow.semesterStart ? Date.parse(cfg.flow.semesterStart) : NaN; if (isNaN(b)) return ''; const w = Math.floor((nowMs() - b) / 6048e5) + 1; return w > 0 ? `第 ${w} 周` : ''; }
function updateEnc(s, ph) { const e = g('v14enc'); if (ph === 'armed' && cfg.flow.encourage.length) e.textContent = cfg.flow.encourage[Math.floor(nowMs() / 15000) % cfg.flow.encourage.length]; else e.textContent = ''; }

/* ---------- 结束后：放松提示 / 鼓励卡 / 环境声 ---------- */
let amb = null;
function ambient(on) { if (!on) { if (amb) { amb.ctx.close(); amb = null; } return; } try { const ctx = new (window.AudioContext || window.webkitAudioContext)(), len = ctx.sampleRate * 2, buf = ctx.createBuffer(1, len, ctx.sampleRate), d = buf.getChannelData(0); let last = 0; for (let i = 0; i < len; i++) { const w = Math.random() * 2 - 1; last = (last + .02 * w) / 1.02; d[i] = last * 3.5; } const src = ctx.createBufferSource(); src.buffer = buf; src.loop = true; const gn = ctx.createGain(); gn.gain.value = .04; src.connect(gn).connect(ctx.destination); src.start(); amb = { ctx }; } catch (e) { toast('此浏览器不支持环境声'); } }
function updateAfter(s, ph) { const el = g('v14after'); if (ph !== 'cooldown') { if (amb) ambient(false); el.innerHTML = ''; delete el.dataset.k; return; } if (el.dataset.k) return; el.dataset.k = '1'; const tip = cfg.flow.relax[Math.floor(Math.random() * cfg.flow.relax.length)] || ''; el.innerHTML = (cfg.cls.after ? `🌱 辛苦了！${esc2(tip)}<br>` : '') + '<button class="v14-btn" id="v14amb">🎧 低音量环境声</button>'; g('v14amb').onclick = () => { ambient(!amb); }; }

/* ---------- 空闲 / 待机页（LAY-08 / CLASS-01 / CLASS-03） ---------- */
let weekData = null, weekAt = 0, lastAct = Date.now(), quoteI = 0;
['pointerdown', 'pointermove', 'keydown', 'touchstart'].forEach(ev => addEventListener(ev, () => { lastAct = Date.now(); document.body.classList.remove('standby'); }, { passive: true }));
async function loadWeek() { if (Date.now() - weekAt < 120000) return; weekAt = Date.now(); try { weekData = await (await _fetch('/api/planner/week')).json(); idleKey = ''; } catch (e) { /* 忽略 */ } }
function updateIdle(s) {
  const box = g('v14idle'); if (!box) return; const idle = !s.active, show = cfg.idle.show;
  document.body.classList.toggle('standby', idle && cfg.idle.standbyMin > 0 && Date.now() - lastAct > cfg.idle.standbyMin * 60000);
  if (!idle) { amb && 0; return; } loadWeek();
  const quotes = [...cfg.cls.quotes, s.schoolMotto, s.motto].filter(Boolean), q = quotes.length ? quotes[Math.floor(Date.now() / 12000) % quotes.length] : '';
  const today = new Date().toISOString().slice(0, 10), ev = (cfg.cls.events || []).filter(e => e.date === today && !sessionStorage.getItem('v14ev.' + e.date + e.title));
  const cds = (cfg.cls.countdowns || []).map(c => ({ n: c.name, d: Math.ceil((Date.parse(c.date) - Date.now()) / 864e5) })).filter(c => c.d >= 0);
  const key = JSON.stringify([q, ev, cds, show, weekData && weekData.monday, s.subjects, cfg.flow.quick, ro()]) + (weekData ? JSON.stringify(weekData.days.map(d => d.items.length)) : ''); if (key === idleKey) return; idleKey = key;
  let h = '';
  if (show.includes('event') && ev.length) h += `<div id="v14ev" class="show"><b>${esc2(ev[0].title)}</b><div class="v14md">${md(ev[0].text || '')}</div><button class="v14-btn" data-ev="${esc2(ev[0].date + ev[0].title)}">今天不再显示</button></div>`;
  if (show.includes('quote') && q) h += `<div id="v14quote">${esc2(q)}</div>`;
  if (show.includes('countdown') && cds.length) h += '<div id="v14cd">' + cds.map(c => `<span>距${esc2(c.n)}还有<b>${c.d}</b>天</span>`).join('') + '</div>';
  if (show.includes('week') && weekData) { const td = new Date().getDay() || 7; h += '<div class="v14-week">' + weekData.days.map(d => `<div class="${d.weekday === td ? 'today' : ''}"><b>周${WD[d.weekday % 7]} <small style="display:inline">${d.parityText}</small></b>${d.items.map(i => `<small>${i.start} ${esc2(i.subject)}</small>`).join('') || '<small>—</small>'}</div>`).join('') + '</div>'; }
  if (show.includes('quick') && !ro()) { const subs = [...new Set([...(Array.isArray(s.subjects) ? s.subjects : []).filter(x => x !== '其他 / 自定义'), ...Object.keys(cfg.subjects || {})])]; h += `<div class="v14-quick"><div style="font-size:.7rem;letter-spacing:.14em;color:var(--dim)">快速开考 / QUICK START</div><div class="row"><select id="v14qs">${subs.map(x => `<option>${esc2(x)}</option>`).join('')}<option value="__c">自定义…</option></select><select id="v14qd"><option value="0">立即</option><option value="1">1 分钟后</option><option value="5">5 分钟后</option><option value="10">10 分钟后</option></select></div><div class="row">${cfg.flow.quick.map(m => `<button data-q="${m}">${m} 分钟</button>`).join('')}</div></div>`; }
  box.innerHTML = h;
  box.querySelectorAll('[data-q]').forEach(b => b.onclick = async () => { let sub = g('v14qs').value; if (sub === '__c') { const r = await openForm('自定义科目', '', [{ id: 's', label: '科目名称' }]); if (!r || !r.s) return; sub = r.s; } if (await control('quick', { subject: sub, minutes: +b.dataset.q, delay: +g('v14qd').value })) refresh(); });
  box.querySelectorAll('[data-ev]').forEach(b => b.onclick = () => { sessionStorage.setItem('v14ev.' + b.dataset.ev, '1'); idleKey = ''; });
}
function buildSeason() { const el = g('v14season'); if (!el) return; if (!cfg.cls.season) { el.style.display = 'none'; return; } const m = new Date().getMonth() + 1, e = m >= 3 && m <= 5 ? '🌸' : m >= 6 && m <= 8 ? '🌿' : m >= 9 && m <= 11 ? '🍂' : '❄'; el.style.display = 'block'; el.innerHTML = `<div style="font-size:5vh;letter-spacing:4vw;white-space:nowrap;overflow:hidden">${e.repeat(40)}</div>`; }

/* ---------- 科目视觉、色温、规则卡 ---------- */
function updateLook(s, ph) {
  const st = subj(s.subject), b = document.body, root = b.style;
  if (st && st.color && s.active) root.setProperty('--accent', st.color); else root.removeProperty('--accent');
  const h1 = g('subject'); let ic = h1.querySelector('.subj-icon'); if (st && st.icon && s.active) { if (!ic) { ic = E('span', { class: 'subj-icon' }); h1.prepend(ic); } if (ic.textContent !== st.icon) ic.textContent = st.icon; } else if (ic) ic.remove();
  const tint = g('v14tint'); if (cfg.vis.tint && s.active && (ph === 'running' || ph === 'paused')) { const p = (parseFloat(g('percent').textContent) || 0) / 100, hue = 210 - 170 * p; tint.style.background = `hsl(${hue} 70% 50%)`; tint.style.opacity = .05 + .05 * p; } else tint.style.opacity = 0;
  const rule = g('rule'); if (rule) { const txt = rule.textContent; if (txt && txt !== rule._v14) { let ic2 = hasEmoji(txt) ? '' : (ICONS.find(i => i[0].test(txt)) || [0, '📌'])[1]; rule.innerHTML = (ic2 ? `<span class="ico">${ic2}</span>` : '') + md(txt); rule._v14 = rule.textContent; } }
}

/* ---------- 触控工具条（OPS-01）与操作面板 ---------- */
function updateDock(s, ph) {
  const d = g('v14dock'), active = s.active && ph !== 'cooldown', key = JSON.stringify([active, s.paused, s.muted, s.v14 && s.v14.undoLabel, s.pinRequired, ph, cfg.ops.dock]); if (key === dockKey) return; dockKey = key;
  document.body.classList.toggle('v14-dock', !!(cfg.ops.dock || s.touch)); if (!active) { d.innerHTML = ''; return; }
  const B = (i, l, fn, cls) => E('button', { class: cls || '', onclick: fn }, E('b', null, i), l), u = s.v14 && s.v14.undoLabel;
  d.innerHTML = ''; d.append(B(s.paused ? '▶' : '⏸', s.paused ? '恢复' : '暂停', () => togglePause(), s.paused ? 'on' : ''), B('+5', '延时', () => quickAdjust(5)), B('+10', '延时', () => quickAdjust(10)), B('±', '调时', openTime), B(s.muted ? '🔊' : '🔇', s.muted ? '取消静音' : '静音', () => $m()), B('📋', '事件', openIncident), B('📢', '通知', openNotice), B('✏', '更正', openCorrections), B('↩', u ? '撤销' : '撤销', async () => { if (await control('undo')) refresh(); }, u ? 'on' : ''), B('⌨', '帮助', openHelp));
}
const $m = async () => { await control('mute', { on: !(state && state.muted) }); refresh(); };
async function quickAdjust(m) { if (await control(m > 0 ? 'extend' : 'adjust', { minutes: m })) refresh(); }
function remainText() { const s = state; if (!s || !s.active) return ''; const r = Math.ceil((Date.parse(s.endIso) - nowMs()) / 60000); return `还剩 ${Math.max(0, r)} 分钟，${hm(new Date(Date.parse(s.endIso)))} 结束`; }
function openTime() {
  modal('调整时间', (box, close) => {
    const end = Date.parse(state.endIso); const prev = E('div', { style: 'color:var(--accent);font-size:1.1rem;margin:.4rem 0' });
    const showPrev = d => { prev.textContent = `调整后结束时间：${clock(new Date(end + d * 60000))}（${d >= 0 ? '+' : ''}${d} 分钟）`; };
    let delta = 0; showPrev(0);
    const btn = m => E('button', { class: 'v14-btn', onclick: () => { delta += m; showPrev(delta); } }, (m > 0 ? '+' : '') + m);
    box.append(E('div', { class: 'v14-row' }, [-10, -5, -1, 1, 5, 10, 15, 30].map(btn)), prev);
    const cus = E('input', { type: 'number', placeholder: '自定义分钟（可负）' }), tm = E('input', { type: 'time', step: 60 });
    box.append(E('div', { class: 'v14-row' }, cus, E('button', { class: 'v14-btn', onclick: () => { delta = +cus.value || 0; showPrev(delta); } }, '预览')), E('div', { class: 'v14-row' }, '改到', tm, E('button', { class: 'v14-btn', onclick: async () => { if (!tm.value) return; if (await control('setEnd', { hhmm: tm.value })) { close(); refresh(); } } }, '直接设为结束时刻')));
    box.append(E('div', { class: 'v14-row' }, E('button', { class: 'primary', onclick: async () => { if (!delta) return close(); if (await control('adjust', { minutes: delta })) { close(); refresh(); } } }, '应用'), E('button', { class: 'v14-btn', onclick: () => copy(remainText()) }, '复制剩余时间'), ...cfg.ops.quickPhrases.map(p => E('button', { class: 'v14-btn', onclick: () => copy(p.replace('{m}', Math.max(0, Math.ceil((end - nowMs()) / 60000)))) }, p.replace('{m}', '…')))));
  });
}
function parseQuick(t) { const out = { type: '其他', seats: '', note: t }; const seats = (t.match(/\d+/g) || []).join(' '); out.seats = seats; const map = [[/厕所|如厕|洗手间/, '上厕所'], [/迟到/, '迟到'], [/答题卡/, '换答题卡'], [/草稿/, '补发草稿纸'], [/备用卷|备卷/, '备用卷'], [/印刷|模糊|缺页/, '印刷错误'], [/违纪|作弊/, '违纪'], [/缺考/, '缺考'], [/离场|离开|出去/, '离场']]; for (const [re, ty] of map) if (re.test(t)) { out.type = ty; break; } out.note = t.replace(/\d+\s*号?/g, '').trim(); return out; }
function openIncident() {
  const icons = [{ t: '迟到', i: '🕒' }, { t: '离场', i: '🚪', away: 1 }, { t: '上厕所', i: '🚻', away: 1 }, { t: '换答题卡', i: '📝' }, { t: '补发草稿纸', i: '📄' }, { t: '备用卷', i: '📑' }, { t: '印刷错误', i: '🖨' }, { t: '违纪', i: '⚠' }, { t: '缺考', i: '🚷' }, ...(cfg.ops.incidents || [])];
  modal('记录考场事件', (box, close) => {
    let sel = icons[0]; const seats = E('input', { placeholder: '座号，可批量：3 5 8' }), note = E('input', { placeholder: '原因 / 备注（可选）' }), qk = E('input', { placeholder: '快速录入：如“3号上厕所”', onchange: () => { const r = parseQuick(qk.value); const f = icons.find(x => x.t === r.type); if (f) { sel = f; draw(); } seats.value = r.seats; note.value = r.note; } });
    const grid = E('div', { class: 'v14-grid' }), draw = () => { grid.innerHTML = ''; icons.forEach(x => grid.append(E('button', { class: x === sel ? 'sel' : '', onclick: () => { sel = x; draw(); } }, E('b', null, x.i), x.t))); }; draw();
    const mic = cfg.ops.voice && (window.SpeechRecognition || window.webkitSpeechRecognition) ? E('button', { class: 'v14-btn', onclick: () => { const R = window.SpeechRecognition || window.webkitSpeechRecognition, r = new R(); r.lang = 'zh-CN'; r.onresult = e => { qk.value = e.results[0][0].transcript; qk.onchange(); }; r.start(); } }, '🎤 语音（浏览器引擎，可能联网）') : null;
    box.append(E('div', { class: 'v14-row' }, qk, mic), grid, E('div', { class: 'v14-row' }, seats, note), E('div', { class: 'v14-row' }, E('button', { class: 'primary', onclick: async () => { const sl = seats.value.split(/[\s,，、]+/).filter(Boolean); let ok; if (sel.away) { if (!sl.length) return alert('离场计时需要填写座号'); ok = true; for (const x of sl) ok = ok && await control('away', { seat: x, kind: sel.t }); } else ok = await control('incidents', { type: sel.t, seats: seats.value, note: note.value }); if (ok) { close(); refresh(); } } }, '记录')));
    const away = (state.v14 && state.v14.away) || []; if (away.length) box.append(E('div', { class: 'v14-list' }, away.map(a => E('div', { class: 'v14-item ' + (a.over ? 'over' : '') }, E('span', { class: 't' }, `${a.seat} 号 · ${a.kind} · 已 ${Math.floor(a.seconds / 60)} 分钟`), E('button', { onclick: async () => { if (await control('awayEnd', { seat: a.seat })) { close(); refresh(); } } }, '归位')))));
  }, true);
}
function openNotice() {
  modal('发布通知', (box, close) => {
    const text = E('textarea', { rows: 3, placeholder: '支持 **加粗**、==高亮==、- 列表', maxlength: 300 }), lv = E('select', null, E('option', { value: 'normal' }, '普通（底部卡片）'), E('option', { value: 'urgent' }, '紧急（大字 + 横幅）')), du = E('select', null, ...[['60', '1 分钟'], ['180', '3 分钟'], ['600', '10 分钟'], ['0', '常驻直到清除']].map(x => E('option', { value: x[0] }, x[1])));
    box.append(E('div', { class: 'v14-row' }, text), E('div', { class: 'v14-row' }, lv, du, E('button', { class: 'primary', onclick: async () => { if (!text.value.trim()) return; if (await control('notice', { text: text.value, level: lv.value, seconds: +du.value })) { close(); refresh(); } } }, '发布')));
    const ns = (state.v14 && state.v14.notices) || []; box.append(E('div', { class: 'v14-list' }, ns.map(n => E('div', { class: 'v14-item' }, E('span', { class: 't' }, (n.level === 'urgent' ? '【紧急】' : '') + n.text), E('button', { onclick: async () => { if (await control('noticeclear', { id: n.id })) { close(); refresh(); } } }, '清除')))));
  });
}
function openCorrections() {
  modal('试题更正管理', (box, close) => {
    const text = E('textarea', { rows: 2, maxlength: 200, placeholder: '例：第 3 题 x^2+y^2<=r^2；H_2O；sqrt(a+b)' }), pv = E('div', { class: 'v14md', style: 'min-height:1.6rem;color:var(--accent)' });
    text.oninput = () => { pv.innerHTML = md(text.value, true); };
    box.append(E('div', { class: 'v14-row' }, text), pv, E('div', { class: 'v14-row' }, E('button', { class: 'primary', onclick: async () => { if (!text.value.trim()) return; if (await control('correction', { text: text.value })) { close(); refresh(); } } }, '发布新更正（可同时存在多条）')));
    const items = ((state.v14 && state.v14.correctionItems) || []); box.append(E('div', { class: 'v14-list' }, items.map(c => E('div', { class: 'v14-item', style: c.revoked ? 'opacity:.4' : '' }, E('span', { class: 't', html: `#${c.id} ${c.pinned ? '📌 ' : ''}` + md(c.text, true) + (c.edited ? ' <small>(已修改)</small>' : '') + ` <small>${c.timeText}</small>` }), !c.revoked && E('button', { onclick: async () => { const r = await openForm('修改更正 #' + c.id, '', [{ id: 't', label: '内容', type: 'textarea', value: c.text, max: 200 }]); if (r && await control('corrEdit', { id: c.id, text: r.t })) { close(); refresh(); } } }, '编辑'), !c.revoked && E('button', { onclick: async () => { if (await control('corrPin', { id: c.id, on: !c.pinned })) { close(); refresh(); } } }, c.pinned ? '取消置顶' : '置顶'), !c.revoked && E('button', { onclick: async () => { if (await control('corrRevoke', { id: c.id })) { close(); refresh(); } } }, '撤回')))));
  }, true);
}
async function openPreflight() {
  modal('考前自检', async (box) => {
    const list = E('div', { class: 'v14-pf' }, '检查中…'); box.append(list, E('div', { class: 'v14-row' }, ['before', 'start', 'end'].map(k => E('button', { class: 'v14-btn', onclick: async () => { try { await post('/api/v14/selftest', { kind: k }); toast('已触发试音：' + { before: '预备提醒', start: '开考铃', end: '结束铃' }[k]); } catch (e) { alert(e.message); } } }, '🔔 试音 · ' + { before: '预备', start: '开考', end: '结束' }[k]))));
    try { const j = await (await _fetch('/api/v14/preflight')).json(); list.innerHTML = [...j.items, ...j.manual].map(i => `<div class="${i.status}"><i>${{ ok: '✓ 正常', warn: '! 注意', fail: '✗ 失败', manual: '☐ 人工' }[i.status]}</i><span>${esc2(i.title)}：${esc2(i.detail)}${i.fix && i.status !== 'ok' ? ' → ' + esc2(i.fix) : ''} ${i.ms ? `<small style="color:var(--dim)">${i.ms}ms</small>` : ''}</span></div>`).join(''); } catch (e) { list.textContent = '自检仅限本机访问'; }
  }, true);
}
function openHelp() {
  const k = cfg.ops.keys, rows = [[k.pause === ' ' ? 'Space' : k.pause, '暂停 / 恢复'], [k.extend, '延时 +5 分钟'], [k.undo, '撤销上一步'], [k.notice, '发布通知'], [k.incident, '记录考场事件'], [k.correction, '试题更正管理'], [k.edit, '编辑看板布局'], [k.help, '本帮助'], ['F', '全屏'], ['B', '侧栏'], ['T', '主题'], ['D', '切换剩余 / 已用 / 当前'], ['K', '暂停（原快捷键）'], ['双击时间', '全屏'], ['长按时间', '暂停 / 恢复'], ['双指缩放', '调整字号']];
  modal('快捷键与手势', box => box.append(E('div', { id: 'v14help' }, E('div', { class: 'keys' }, rows.flatMap(r => [E('kbd', null, r[0]), E('span', null, r[1])])))));
}
function openBoard() {
  let wb = g('v14wb'); if (wb) { wb.classList.toggle('show'); return; }
  wb = E('div', { id: 'v14wb', class: 'show invig-only' }, E('div', { style: 'display:flex;gap:.5rem;margin-bottom:.4rem' }, E('b', null, '临时白板'), E('button', { class: 'v14-btn', onclick: () => cv.getContext('2d').clearRect(0, 0, cv.width, cv.height) }, '清空'), E('button', { class: 'v14-btn', onclick: () => wb.classList.remove('show') }, '收起')));
  const cv = E('canvas'); wb.append(cv); document.body.append(wb); const fit = () => { cv.width = cv.clientWidth; cv.height = cv.clientHeight; }; fit(); let draw = false, lx = 0, ly = 0; const cx = cv.getContext('2d'); cx.lineWidth = 3; cx.lineCap = 'round'; cx.strokeStyle = '#ffd166';
  cv.onpointerdown = e => { draw = true; const r = cv.getBoundingClientRect(); lx = e.clientX - r.left; ly = e.clientY - r.top; cv.setPointerCapture(e.pointerId); }; cv.onpointermove = e => { if (!draw) return; const r = cv.getBoundingClientRect(), x = e.clientX - r.left, y = e.clientY - r.top; cx.beginPath(); cx.moveTo(lx, ly); cx.lineTo(x, y); cx.stroke(); lx = x; ly = y; }; cv.onpointerup = () => draw = false;
}

/* ---------- 操作回显 / 危险操作防护（OPS-04 / OPS-05） ---------- */
const RECEIPT = { extend: e => `已延时 ${e.minutes} 分钟`, adjust: e => `已调整结束时刻 ${e.minutes > 0 ? '+' : ''}${e.minutes} 分钟`, setEnd: e => `已将结束时刻设为 ${e.hhmm}`, pause: () => '已暂停计时', unpause: () => '已恢复计时，提醒已顺延', mute: e => e.on ? '已静音' : '已取消静音', incident: () => '已记录考场事件', incidents: () => '已记录考场事件', away: e => `已开始计时 ${e.seat} 号离场`, awayEnd: e => `${e.seat} 号已归位`, notice: () => '通知已发布', noticeclear: () => '通知已清除', correction: () => '试题更正已发布', corrEdit: () => '更正已修改', corrRevoke: () => '更正已撤回', corrPin: () => '更正置顶已更新', undo: () => '已撤销上一步', quick: e => `已创建临时考试：${e.subject} ${e.minutes} 分钟`, cancel: () => '已取消', page: () => '页码已更新', ticker: () => '滚动通知已更新' };
const UNDOABLE = ['extend', 'adjust', 'mute', 'incident', 'incidents', 'notice'];
if (typeof PIN_ACTIONS !== 'undefined') PIN_ACTIONS.push('quick', 'notice', 'noticeclear', 'corrEdit', 'corrRevoke', 'corrPin', 'away', 'awayEnd', 'adjust', 'setEnd', 'undo', 'incidents', 'cancel');
const _control = window.control;
window.control = async function (action, extra) {
  if (PK) { toast('预览模式不会执行操作'); return false; }
  const ok = await _control(action, extra);
  if (ok && RECEIPT[action]) { const msg = `✓ ${clock(new Date(nowMs()))} ${RECEIPT[action](extra || {})}`; toast(msg, UNDOABLE.includes(action) ? { label: '撤销', fn: async () => { if (await _control('undo')) refresh(); } } : null); }
  return ok;
};
function holdify(id, label, run) {
  const b = g(id); if (!b || !cfg.ops.hold) return; b.classList.add('hold'); b.onclick = null; let timer = 0, t0 = 0, raf = 0, fired = false;
  const reset = () => { clearTimeout(timer); cancelAnimationFrame(raf); b.style.setProperty('--hold', '0%'); };
  const down = () => { fired = false; t0 = performance.now(); timer = setTimeout(() => { fired = true; reset(); run(); }, 1200); const step = () => { b.style.setProperty('--hold', Math.min(100, (performance.now() - t0) / 12) + '%'); raf = requestAnimationFrame(step); }; step(); };
  b.addEventListener('pointerdown', e => { if (e.button === 0) down(); }); ['pointerup', 'pointerleave', 'pointercancel'].forEach(ev => b.addEventListener(ev, reset));
  b.addEventListener('click', e => { if (fired) return; if (e.detail === 0) { modal('确认' + label, (box, close) => box.append(E('p', null, label + '：' + (id === 'stop' ? '铃声与语音立即关闭，本场今天不会再次触发。' : '立即进入结束流程并播放结束铃。')), E('div', { class: 'v14-row' }, E('button', { class: 'primary', onclick: () => { close(); run(); } }, '确认' + label)))); } else toast(`请长按「${label}」1.2 秒以确认`); }, true);
}

/* ---------- 键盘 / 手势（OPS-02） ---------- */
document.addEventListener('keydown', e => {
  if (/INPUT|TEXTAREA|SELECT/.test(e.target.tagName) || e.ctrlKey || e.metaKey || e.altKey || !state || document.querySelector('.modal-wrap.show')) return;
  const K = cfg.ops.keys, k = e.key, act = Object.keys(K).find(a => K[a] === k || (K[a].length === 1 && K[a].toLowerCase() === k.toLowerCase() && K[a] !== ' '));
  if (!act) return; const grab = () => { e.preventDefault(); e.stopImmediatePropagation(); };
  if (act === 'help') { grab(); openHelp(); } else if (act === 'edit') { grab(); setEdit(!EDITING); } else if (ro()) return;
  else if (act === 'pause' && state.active) { grab(); togglePause(); } else if (act === 'extend' && state.active) { grab(); quickAdjust(5); } else if (act === 'undo') { grab(); control('undo').then(refresh); }
  else if (act === 'notice') { grab(); openNotice(); } else if (act === 'incident' && state.active) { grab(); openIncident(); } else if (act === 'correction' && state.active) { grab(); openCorrections(); }
}, true);
(function gestures() {
  const t = g('time'); if (!t) return; let lp = 0;
  t.addEventListener('dblclick', () => fullscreen());
  t.addEventListener('pointerdown', () => { if (ro() || !state || !state.active) return; lp = setTimeout(() => { toast(state.paused ? '长按：恢复计时' : '长按：暂停计时'); togglePause(); }, 900); }); ['pointerup', 'pointerleave', 'pointercancel'].forEach(ev => t.addEventListener(ev, () => clearTimeout(lp)));
  let d0 = 0, f0 = 1; addEventListener('touchstart', e => { if (e.touches.length === 2) { d0 = Math.hypot(e.touches[0].clientX - e.touches[1].clientX, e.touches[0].clientY - e.touches[1].clientY); f0 = fs; } }, { passive: true });
  addEventListener('touchmove', e => { if (e.touches.length === 2 && d0) { const d = Math.hypot(e.touches[0].clientX - e.touches[1].clientX, e.touches[0].clientY - e.touches[1].clientY); setFs(f0 * d / d0); } }, { passive: true }); addEventListener('touchend', () => { d0 = 0; }, { passive: true });
})();

/* ---------- 时间显示覆盖：分钟模式 / 数字动效（TIME-01 / 05） ---------- */
const _dur = window.duration; let dgPrev = '', dgHtml = '', dgFlip = 0;
window.duration = function (ms) {
  const t = cfg.time, s = Math.max(0, Math.ceil(ms / 1000));
  if (t.minuteOnly && state && state.phase === 'Running' && ms > t.minuteAbove * 60000) { const tm = Math.ceil(s / 60); return `${pad(Math.floor(tm / 60))}<i class="colon">:</i>${pad(tm % 60)}<small style="font-size:.28em;letter-spacing:0;color:var(--muted)"> 分钟</small>`; }
  if (t.fx !== 'flip' && t.fx !== 'roll') return _dur(ms);
  const str = `${pad(Math.floor(s / 3600))}:${pad(Math.floor(s % 3600 / 60))}:${pad(s % 60)}`; if (str === dgPrev) return dgHtml; const prev = dgPrev; dgPrev = str; dgFlip ^= 1; let out = '';
  for (let i = 0; i < str.length; i++) { const ch = str[i]; if (ch === ':') { out += '<i class="colon">:</i>'; continue; } const chg = prev.length === str.length && prev[i] !== ch; out += `<span class="dg${chg ? ' ' + (t.fx === 'flip' ? 'f' : 'c') + (dgFlip ? 1 : 2) : ''}">${ch}</span>`; } return dgHtml = out;
};

/* ---------- 主循环 ---------- */
function tick() {
  const s = state; if (!s) return; const ph = phaseOf(s), b = document.body; b.dataset.ph = ph; for (const p of ['idle', 'armed', 'running', 'paused', 'cooldown']) b.classList.toggle('ph-' + p, p === ph);
  try {
    applyMods(false); updateBar(); updateLook(s, ph);
    if (ph !== 'idle') { updateTime(s); updateStage(s, ph); updatePrep(s, ph); updateEnc(s, ph); updateAfter(s, ph); } else { updatePrep(s, 'idle'); updateAfter(s, 'idle'); }
    updateNotices(s); updateAway(s); updateDock(s, ph); updateIdle(s);
    g('v14eye').style.opacity = clamp(cfg.vis.eye || 0, 0, .45);
  } catch (e) { console.warn('v14 tick', e); }
}
function init() {
  build(); holdify('stop', '终止考试', async () => { if (await window.control('stop')) showClosed(); }); holdify('endNow', '提前结束', async () => { if (await window.control('endnow')) refresh(); });
  const act = document.querySelector('.actions'); if (act) { const eb = E('button', { class: 'icon-btn mut full', id: 'v14edit', title: '编辑看板布局 (L)', onclick: () => setEdit(!EDITING) }, '布局'); act.insertBefore(eb, g('moreBtn')); const hb = E('button', { class: 'icon-btn full', title: '快捷键与手势 (?)', onclick: openHelp }, '?'); act.insertBefore(hb, g('moreBtn')); }
  const menu = g('menu'); if (menu) { const add = (t, fn) => { const x = E('button', { class: 'mut', onclick: fn }, t); menu.append(x); }; menu.append(E('hr'), E('div', { class: 'mg' }, 'v1.4 增强')); add('调整时间 / 减时…', openTime); add('试题更正管理…', openCorrections); add('发布通知…', openNotice); add('快速记录考场事件…', openIncident); add('考前自检与试音…', openPreflight); add('打开可视化工作室', () => window.open('/studio', '_blank')); add('临时白板', openBoard); }
  setInterval(tick, 250); setInterval(loadCfg, 30000); loadCfg();
  if (PK && EMBED) { document.body.classList.add('v14-preview'); }
  if (Q.has('edit')) setTimeout(() => setEdit(true), 800);
}
if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init); else init();
window.__v14 = { get cfg() { return cfg; }, set cfg(v) { cfg = merge(DEF, v); applyCfg(); }, DEF, md, setEdit };
})();
