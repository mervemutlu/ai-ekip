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
let repo = localStorage.hub || localStorage.repo || '', project = localStorage.project || repo, token = localStorage.token || '', tab = localStorage.tab || 'ekip';
let issues = {}, state = {}, messages = new Map(), etags = {}, unread = new Set(), timer, loaded = false;

let older = {}; // sekme başına sıradaki eski sayfa; 0 ise geçmiş bitti
const labelOf = p => p === repo ? 'ai-ekip' : 'proje:' + p.split('/')[1];
const titleOf = (c, p) => 'AI Ekip · ' + names[c] + (p === repo ? '' : ' · ' + p.split('/')[1]);
const saved = () => JSON.parse(localStorage.projects || '[]');
const clean = s => s.trim().replace(/^https:\/\/github\.com\//, '').replace(/(\.git)?\/?$/, '');

async function gh(path, opt = {}) {
  const headers = { Authorization: 'Bearer ' + token, Accept: 'application/vnd.github+json' };
  if (!opt.method && etags[path]) headers['If-None-Match'] = etags[path];
  const r = await fetch(`${API}/repos/${repo}/${path}`, { ...opt, headers, cache: 'no-store' });
  if (r.status === 304) return null;
  if (r.status === 403) throw new Error('Telefon anahtarının bu projeye izni yok ya da GitHub sınırı doldu.');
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
      else s.split(/^#{1,6} +(.+)$|\*\*(.+?)\*\*/m).forEach((t, k) => { if (t) box.append(k % 3 ? el('strong', '', t.replaceAll('**', '')) : t); });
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
  if (loaded && older[tab] > 0) { const b = el('button', 'older', 'Daha eski mesajlar'); b.onclick = () => loadOlder(b); list.prepend(b); }
  list.scrollTop = stick || atEnd ? list.scrollHeight : old;
}
function chrome() {
  $('projectName').textContent = project.split('/')[1];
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
  else if (run === 'waiting' && state.kotaBekle) s.append('Kullanım sınırı bekleniyor · ' + new Date(state.kotaBekle).toLocaleTimeString('tr', { hour: '2-digit', minute: '2-digit' }) + ' gibi yeniden bakılacak');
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
const pageOf = (ch, page) => gh(`issues/${issues[ch]}/comments?per_page=100&page=${page}`);
async function loadOlder(b) {
  const p = project, t = tab, list = $('list'); b.disabled = true; b.textContent = 'Yükleniyor…';
  try {
    const got = await pageOf(t, older[t]) || [];
    if (p !== project) return;
    for (const c of got) { const m = parse(c); if (m) messages.set(m.id, m); }
    older[t]--;
    const fromEnd = list.scrollHeight - list.scrollTop; render(false); list.scrollTop = list.scrollHeight - fromEnd;
  } catch (e) { alert(e.message); render(false); }
}
async function connect(create = false) {
  clearTimeout(timer); const p = project, counts = {};
  etags = {}; issues = {}; state = {}; messages.clear(); unread.clear(); loaded = false; older = {};
  const note = i => { const ch = channels.find(c => i.title === titleOf(c, p)); if (ch && !issues[ch]) { issues[ch] = i.number; counts[ch] = i.comments || 0; } };
  (await gh('issues?state=all&per_page=100&labels=' + encodeURIComponent(labelOf(p)))).forEach(note);
  if (create) {
    try { await gh('labels', { method: 'POST', body: JSON.stringify({ name: labelOf(p), color: '5319e7' }) }); } catch { } // zaten varsa hata verir
    for (const c of channels) if (!issues[c]) {
      const made = await gh('issues', { method: 'POST', body: JSON.stringify({ title: titleOf(c, p), labels: [labelOf(p)], body: 'AI Ekip yazışmaları' }) });
      if (!made.labels?.length) throw new Error('Telefon anahtarı etiket ekleyemiyor. Issues izni Read and write olmalı.');
      note(made);
    }
  }
  if (Object.keys(issues).length < 4) throw Object.assign(new Error(p === repo ? 'Bu depoda AI Ekip kurulu değil.' : 'Bu projede ekip henüz açılmadı.'), { fresh: p !== repo });
  if (p !== project) return;
  localStorage.hub = repo; localStorage.project = project; localStorage.token = token;
  localStorage.projects = JSON.stringify([p, ...saved().filter(x => x !== p)]);
  $('pair').hidden = true; $('app').hidden = false; chrome(); render();
  await Promise.all(channels.map(async ch => {
    let page = Math.floor(counts[ch] / 100) + 1, n = 0; // +1: sayımdan sonra gelenler yeni sayfaya geçmiş olabilir
    for (; page >= 1 && n < 50; page--) { const got = await pageOf(ch, page) || []; if (p !== project) return; n += got.length; take(got); }
    older[ch] = page;
  }));
  if (p !== project) return;
  loaded = true; render(); tick();
}
const comments = page => `issues/comments?sort=created&direction=desc&per_page=100&page=${page}`;
async function tick() {
  clearTimeout(timer);
  if (document.hidden) return;
  const r = project; // yanıt beklerken proje değişirse eski projenin mesajları karışmasın
  try {
    const i = await gh('issues/' + issues.ekip);
    if (r !== project) return;
    if (i) { const m = (i.body || '').match(STATE); state = m ? JSON.parse(m[1]) : {}; }
    const list = await gh(comments(1));
    if (r !== project) return;
    if (list) take(list);
    chrome();
  } catch { if (r !== project) return; }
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
  repo = project = clean($('repo').value); token = $('token').value.trim();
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
// ---------- projeler ----------
let switching = false, opened = new Set();
async function openProjects() {
  const owner = repo.split('/')[0], all = new Set([repo, ...saved()]);
  $('projErr').textContent = ''; drawProjects([...all]); $('projects').showModal();
  const get = async path => { try { const r = await fetch(API + path, { headers: { Authorization: 'Bearer ' + token, Accept: 'application/vnd.github+json' }, cache: 'no-store' }); return r.ok ? await r.json() : []; } catch { return []; } };
  // Daha önce açılanlar, anahtarın gördükleri ve hesabın herkese açık depoları.
  const [labels, mine, open] = await Promise.all([get(`/repos/${repo}/labels?per_page=100`), get('/user/repos?per_page=100&sort=pushed&affiliation=owner'), get(`/users/${owner}/repos?per_page=100&sort=pushed`)]);
  for (const l of labels) if (l.name.startsWith('proje:')) all.add(owner + '/' + l.name.slice(6));
  opened = new Set([repo, ...saved(), ...[...all].filter(p => labels.some(l => l.name === labelOf(p)))]);
  for (const x of [...mine, ...open]) if (!x.archived && x.full_name.split('/')[0].toLowerCase() === owner.toLowerCase() && x.name !== 'ai-ekip') all.add(x.full_name);
  drawProjects([...all]);
}
function drawProjects(all) {
  $('projectList').replaceChildren(...all.map(p => {
    const b = el('button', '', p.split('/')[1]);
    b.append(el('small', '', p === project ? 'Açık' : opened.has(p) || saved().includes(p) ? 'Geç' : 'Yeni'));
    b.setAttribute('aria-current', p === project); b.onclick = () => switchTo(p); return b;
  }));
}
async function switchTo(p) {
  if (switching) return;
  if (p === project) { $('projects').close(); return; }
  if (p !== repo && labelOf(p).length > 50) { $('projErr').textContent = 'Proje adı çok uzun.'; return; }
  switching = true; $('projErr').textContent = p.split('/')[1] + ' açılıyor…';
  const old = project; project = p;
  try {
    try { await connect(); }
    catch (e) {
      if (!e.fresh || !confirm(p.split('/')[1] + ' projesinde ekip açılsın mı? Sohbetler özel ' + repo.split('/')[1] + ' deposunda saklanır.')) throw e;
      await connect(true);
    }
    $('projects').close(); $('addRepo').value = '';
  } catch (e) {
    project = old; $('projErr').textContent = e.message;
    try { await connect(); } catch { }
  }
  switching = false;
}
$('projectBtn').onclick = openProjects;
$('closeProjects').onclick = () => $('projects').close();
$('addForm').onsubmit = e => { e.preventDefault(); const [ad, sahip] = clean($('addRepo').value).split('/').reverse(), o = repo.split('/')[0]; if (!/^[\w.-]+$/.test(ad)) $('projErr').textContent = 'Projenin adını yazın.'; else if (sahip && sahip.toLowerCase() !== o.toLowerCase()) $('projErr').textContent = 'Yalnızca ' + o + ' hesabındaki projeler açılabilir.'; else switchTo(o + '/' + ad); };
$('unlink').onclick = () => { if (confirm('Bu telefondaki anahtar silinsin mi? Yazışmalarınız GitHub\'da kalır.')) { $('projects').close(); localStorage.removeItem('token'); token = ''; showPair(); } };
// Klavye açılınca iOS görünür alanı küçültür; yazı kutusu altında kalmasın.
visualViewport?.addEventListener('resize', () => { $('app').style.bottom = Math.max(0, innerHeight - visualViewport.height) + 'px'; });
document.addEventListener('visibilitychange', () => { if (!document.hidden && loaded) tick(); });
async function start() { try { await connect(); } catch (e) { if ($('pair').hidden && navigator.onLine === false) setTimeout(start, 3000); else if ($('app').hidden) showPair(e.message); else setTimeout(start, 3000); } }
if (token) start(); else showPair();
