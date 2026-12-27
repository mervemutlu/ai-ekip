const $ = id => document.getElementById(id);
const names = { ekip: 'Ekip', gpt: 'GPT', claude: 'Claude', codex: 'Codex', user: 'Siz', system: 'Sistem' };
const channels = ['ekip', 'gpt', 'claude', 'codex'];
const hints = {
  ekip: 'Üçünün bütün yazışmaları burada görünür. Buraya yazdığınız iş doğrudan ekibe verilir.',
  gpt: 'Proje yöneticisi. Siz istemeden ekibe iş vermez, önce sorar.',
  claude: 'Yazılımcı. Buraya yazdığınız yalnızca Claude\'a gider.',
  codex: 'Analist ve test uzmanı. Buraya yazdığınız yalnızca Codex\'e gider.'
};
const holders = { ekip: 'Ekibe iş ver', gpt: 'GPT\'ye yaz', claude: 'Claude\'a yaz', codex: 'Codex\'e yaz' };
const API = localStorage.apiBase || 'https://api.github.com';
const MARK = /<!-- ai-ekip (\{.*?\}) -->\n?/s, STATE = /<!-- ai-ekip-durum (\{.*\}) -->/s;
let repo = localStorage.repo || '', token = localStorage.token || '', tab = localStorage.tab || 'ekip';
let issues = {}, state = {}, messages = new Map(), etags = {}, unread = new Set(), timer, loaded = false;

async function gh(path, opt = {}) {
  const headers = { Authorization: 'Bearer ' + token, Accept: 'application/vnd.github+json' };
  if (!opt.method && etags[path]) headers['If-None-Match'] = etags[path];
  const r = await fetch(`${API}/repos/${repo}/${path}`, { ...opt, headers, cache: 'no-store' });
  if (r.status === 304) return null;
  if (r.status === 401) { showPair('Telefon anahtarı geçersiz ya da süresi dolmuş.'); throw new Error('Anahtar geçersiz.'); }
  if (!r.ok) throw new Error(r.status === 404 ? 'Projeye erişilemedi. Adresi ve anahtarın yetkisini kontrol edin.' : 'GitHub hatası: ' + r.status);
  if (!opt.method && r.headers.get('ETag')) etags[path] = r.headers.get('ETag');
  return r.json();
}
const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
function showPair(err = '') { clearTimeout(timer); $('app').hidden = true; $('pair').hidden = false; $('repo').value = repo; $('pairErr').textContent = err; }

function parse(c) {
  const channel = channels.find(k => issues[k] === +c.issue_url.split('/').pop());
  if (!channel) return null;
  const mark = c.body.match(MARK), mine = c.user.login.toLowerCase() === repo.split('/')[0].toLowerCase();
  let meta = {}; try { meta = mark ? JSON.parse(mark[1]) : {}; } catch { }
  let text = c.body.replace(MARK, '').replaceAll('@\u200b', '@').trim();
  if (!mine) text = text.replace(/^\*\*[^\n]+\*\*\n\n/, '');
  if (meta.kind === 'plan') text = text.slice(0, text.lastIndexOf('\n\n> ' + meta.task.split('\n')[0]) >>> 0).trim();
  return { id: c.id, channel, text, time: c.created_at, seen: c.reactions?.eyes > 0, kind: 'chat', ...meta, from: mine ? 'user' : meta.from || 'system' };
}
function rich(box, text) {
  text.split(/```(?:[\w-]*\n)?/).forEach((part, i) => {
    if (i % 2) { box.append(el('pre', '', part.replace(/\n$/, ''))); return; }
    part.split(/(https:\/\/[^\s)]+)/).forEach((s, j) => {
      if (j % 2) { const a = el('a', '', s); a.href = s; a.target = '_blank'; a.rel = 'noopener'; box.append(a); }
      else box.append(s.replace(/\*\*(.+?)\*\*/g, '$1'));
    });
  });
}
function bubble(m, decisions) {
  const d = el('div', `m ${m.from} ${m.kind} a-${m.from}`);
  if (m.from !== 'user' && m.kind !== 'system') {
    const w = el('div', 'who', names[m.from] + (tab === 'ekip' && m.to && m.to !== 'user' ? ' → ' + names[m.to] : '') + (m.kind === 'error' ? ' · hata' : ''));
    w.append(el('time', '', new Date(m.time).toLocaleTimeString('tr', { hour: '2-digit', minute: '2-digit' })));
    d.append(w);
  }
  const b = el('div', 'body'); rich(b, m.text); d.append(b);
  if (m.kind === 'plan') {
    const p = el('div', 'plan'); p.append(el('p', '', m.task));
    if (decisions.has(m.id)) p.append(el('strong', '', decisions.get(m.id) ? 'Ekibe verildi' : 'Vazgeçildi'));
    else [['Ekibe yaptır', true, 'primary'], ['Vazgeç', false, 'no']].forEach(([t, approve, c]) => {
      const x = el('button', c, t);
      x.onclick = async () => { x.disabled = true; if (await send(approve ? 'Ekibe yaptır' : 'Vazgeç', { decide: m.id, approve })) { if (approve) setTab('ekip'); } else x.disabled = false; };
      p.append(x);
    });
    d.append(p);
  }
  return d;
}
function render(stick = true) {
  const list = $('list'), atEnd = list.scrollHeight - list.scrollTop - list.clientHeight < 90, old = list.scrollTop;
  const all = [...messages.values()].sort((a, b) => a.id - b.id);
  const decisions = new Map(all.filter(m => m.decide).map(m => [m.decide, m.approve]));
  const shown = all.filter(m => m.channel === tab);
  list.replaceChildren(...(shown.length ? shown.map(m => bubble(m, decisions)) : [el('p', 'empty', loaded ? hints[tab] : 'Yükleniyor…')]));
  list.scrollTop = stick || atEnd ? list.scrollHeight : old;
}
function chrome() {
  $('projectName').textContent = repo.split('/')[1];
  const alive = Date.now() - Date.parse(state.alive || 0) < 50 * 60e3, run = state.run?.state;
  const pending = [...messages.values()].some(m => m.from === 'user' && !m.seen && Date.now() - Date.parse(m.time) < 15 * 60e3);
  const active = alive && state.activeAgent;
  $('stop').hidden = !(active || run === 'running' || run === 'waiting');
  $('tabs').replaceChildren(...channels.map(t => {
    const b = el('button', 'a-' + t + (unread.has(t) ? ' new' : ''), names[t]);
    b.setAttribute('role', 'tab'); b.setAttribute('aria-selected', t === tab); b.onclick = () => setTab(t); return b;
  }));
  const s = $('status'); s.replaceChildren(); s.hidden = false; s.className = '';
  if (active) { s.className = 'a-' + state.activeAgent; s.append(el('b', '', names[state.activeAgent]), ' · ' + state.activity); }
  else if (pending) s.append('GitHub\'daki bilgisayar hazırlanıyor, ilk yanıt 1-2 dakika sürebilir…');
  else if (run === 'waiting') s.append('Ekip sizi bekliyor');
  else s.hidden = true;
  $('text').placeholder = run === 'running' && tab === 'ekip' ? 'Çalışan ekibe not bırak' : holders[tab];
}
function setTab(t) { tab = localStorage.tab = t; unread.delete(t); chrome(); render(); }

function take(list) {
  let changed = false, mine = false;
  for (const c of list) {
    const m = parse(c); if (!m) continue;
    const old = messages.get(m.id);
    if (old && old.seen === m.seen && old.text === m.text) continue;
    messages.set(m.id, m); changed = true;
    if (!old && loaded && m.channel !== tab) unread.add(m.channel);
    if (!old && m.from === 'user') mine = true;
  }
  if (changed) render(mine);
}
async function connect() {
  etags = {}; issues = {}; messages.clear(); loaded = false;
  for (const i of await gh('issues?labels=ai-ekip&state=all&per_page=100')) {
    const ch = channels.find(c => i.title === 'AI Ekip · ' + names[c]);
    if (ch && !issues[ch]) issues[ch] = i.number;
  }
  if (Object.keys(issues).length < 4) throw new Error('Bu projede AI Ekip kurulu değil.');
  localStorage.repo = repo; localStorage.token = token;
  $('pair').hidden = true; $('app').hidden = false; chrome(); render();
  for (let page = 3; page > 0; page--) take(await gh(comments(page)) || []);
  loaded = true; render(); tick();
}
const comments = page => `issues/comments?sort=created&direction=desc&per_page=100&page=${page}`;
async function tick() {
  clearTimeout(timer);
  if (document.hidden) return;
  try {
    const i = await gh('issues/' + issues.ekip);
    if (i) { const m = (i.body || '').match(STATE); state = m ? JSON.parse(m[1]) : {}; }
    const list = await gh(comments(1));
    if (list) take(list);
    chrome();
  } catch { }
  if ($('pair').hidden) { clearTimeout(timer); timer = setTimeout(tick, 4000); }
}
async function send(text, meta) {
  try {
    const body = (meta ? `<!-- ai-ekip ${JSON.stringify(meta)} -->\n` : '') + text;
    take([await gh(`issues/${issues[tab]}/comments`, { method: 'POST', body: JSON.stringify({ body }) })]);
    chrome(); return true;
  } catch (e) { alert(e.message); return false; }
}

$('pairForm').onsubmit = async e => {
  e.preventDefault(); $('pairErr').textContent = '';
  repo = $('repo').value.trim().replace(/^https:\/\/github\.com\//, '').replace(/(\.git)?\/?$/, ''); token = $('token').value.trim();
  try { await connect(); $('token').value = ''; } catch (x) { $('pairErr').textContent = x.message; }
};
let sending = false;
$('composer').onsubmit = async e => {
  e.preventDefault();
  const text = $('text').value.trim();
  if (!text || sending) return;
  sending = true;
  if (await send(text)) { $('text').value = ''; grow(); }
  sending = false;
};
const grow = () => { const t = $('text'); t.style.height = 'auto'; t.style.height = t.scrollHeight + 2 + 'px'; };
$('text').oninput = grow;
$('stop').onclick = () => confirm('Çalışan iş durdurulsun mu?') && send('Durdur', { stop: true });
$('projectBtn').onclick = () => { if (confirm('Bu telefondaki bağlantı kaldırılıp başka projeye geçilsin mi?')) { localStorage.removeItem('token'); token = ''; showPair(); } };
// Klavye açılınca iOS görünür alanı küçültür; yazı kutusu altında kalmasın.
visualViewport?.addEventListener('resize', () => { $('app').style.bottom = Math.max(0, innerHeight - visualViewport.height) + 'px'; });
document.addEventListener('visibilitychange', () => { if (!document.hidden && loaded) tick(); });
async function start() { try { await connect(); } catch (e) { if ($('pair').hidden && navigator.onLine === false) setTimeout(start, 3000); else if ($('app').hidden) showPair(e.message); else setTimeout(start, 3000); } }
if (token) start(); else showPair();
