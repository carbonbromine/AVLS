'use strict';
// 这里只读取导出的静态投影。事件在原进程提交，浏览器不运行模拟或发送模型请求。
const el = id => document.getElementById(id);
const log = JSON.parse(el('data').textContent);
const frames = new Map(log.frames.map(f => [f.entryId, f]));
const person = id => log.people.find(p => p.id === id)?.name ?? id;
const get = id => log.events[id - 1];
const money = cents => '¥' + (cents / 100).toFixed(2);
const pad = value => String(value).padStart(2, '0');
const day = ticks => Math.floor(ticks / 864000000000) + 1;
function clock(ticks, seconds = false) {
  const time = Math.floor(ticks / 10000000);
  return pad(Math.floor(time / 3600) % 24) + ':' + pad(Math.floor(time / 60) % 60)
    + (seconds || time % 60 ? ':' + pad(time % 60) : '');
}
const stamp = at => 'D' + day(at) + ' ' + clock(at);
const sources = { life: '生命核心', body: '身体', notes: '手记', bank: '账本', work: '工作', illness: '病程', world: '世界' };
const tags = { Background: '前情', Episode: '亲历', Belief: '猜想', Reflection: '印象' };
// 标识可以来自配置或插件。只认字典本身的键，例如名叫 constructor 的居民仍然显示人名。
const lookup = (map, key) => Object.hasOwn(map, key) ? map[key] : undefined;
const by = f => lookup({ planner: '离线规划', manual: '人工选择', fallback: '离线补位' }, f.by) ?? f.by;
const label = e => frames.has(e.id) ? by(frames.get(e.id)) :
  lookup({ perceived: '感受', belief: '主观判断', habit: '习惯', attention: '注意', wake: '唤醒', interrupt: '中断' }, e.kind)
    ?? lookup(sources, e.source) ?? e.source;
const locations = { home: '家', park: '河边公园', shop: '街角商店', office: '办公室', hospital: '医院大厅',
  hand: '手中', bag: '背包', worn: '身上', box: '家中药箱', cabinet: '公共柜', shelf: '商店货架', spent: '已消耗' };
const owner = who => lookup({ public: '公用', shop: '商店', employer: '雇主' }, who) ?? person(who);
const title = e => frames.has(e.id) ? e.detail.replace(/（\d+ 分钟）$/, '') : e.detail;
const button = (text, handler, style = '') => {
  const b = node('button', text, style);
  b.type = 'button';
  b.addEventListener('click', handler);
  return b;
};
function node(name, text = '', style = '') {
  const element = document.createElement(name);
  element.textContent = text;
  if (style) element.className = style;
  return element;
}
function group(heading, ...lines) {
  const section = node('section', '', 'block');
  section.append(node('h2', heading), ...lines);
  el('content').append(section);
}
function row(...values) {
  const element = node('div', '', 'row');
  element.append(...values.map(v => v instanceof Node ? v : node('span', v)));
  return element;
}
function meta(values) {
  const element = node('div', '', 'metadata');
  for (const [key, value] of values) {
    const span = node('span', key);
    span.append(node('b', value));
    element.append(span);
  }
  return element;
}
const caption = text => node('p', text, 'caption');
const tag = (text, assumed = false) => node('span', text, assumed ? 'tag assumed' : 'tag');
function folded(label, ...lines) {
  const details = node('details');
  details.append(node('summary', label), ...lines);
  el('content').append(details);
}

// 选择有对应决定的首次注意力唤醒。没有这种时刻时从第一项选择或第一条记录开始。
const salient = log.events.find(e => e.kind === 'attention');
const initial = log.frames.find(f => salient && f.entryId > salient.id && get(f.entryId).actor === salient.actor)
  || log.frames[0];
let state = { mode: initial ? 'decision' : 'all', actor: '', day: '', id: initial?.entryId || log.events[0]?.id || 0,
  page: initial ? 'view' : 'trace', end: false };
const historyStack = [];
const select = (id, value, text) => el(id).add(new Option(text, value));
select('actor', '', '所有人');
for (const p of log.people) select('actor', p.id, p.name);
select('day', '', '全部日期');
for (const d of new Set(log.events.map(e => day(e.at)))) select('day', String(d), '第 ' + d + ' 天');
el('day').disabled = el('day').options.length <= 2;
el('actor').disabled = log.people.length === 1;
el('range').textContent = stamp(log.start) + '  →  ' + stamp(log.until) + ' · 种子 ' + log.seed;
el('count').textContent = log.frames.length + ' 次决定　' + log.events.length + ' 条证据　' + log.ledger.count + ' 笔交易';
el('identity').textContent = 'SHA-256  ' + log.digest.slice(0, 16).toLowerCase();
function visible() {
  return log.events.filter(e => (state.mode === 'all' || e.kind === state.mode) &&
    (!state.actor || e.actor === state.actor) && (!state.day || day(e.at) === Number(state.day)));
}
function remember() {
  historyStack.push({ ...state });
  if (historyStack.length > 60) historyStack.shift();
}
function jump(id, direct = false) {
  if (state.id === id && !state.end) return;
  remember();
  if (direct) {
    const entry = get(id);
    if (entry.kind !== state.mode) state.mode = 'all';
    if (state.actor !== entry.actor) state.actor = '';
    if (Number(state.day) !== day(entry.at)) state.day = '';
  }
  state.end = false;
  state.id = id;
  state.page = frames.has(id) ? 'view' : 'trace';
  render();
}
function filter(key, value) {
  remember();
  const old = get(state.id)?.at ?? 0;
  state[key] = value;
  state.end = false;
  // 切换人物时停在邻近时刻，便于对照借出与借入的两种记忆。
  const list = visible();
  const selected = list.find(e => e.id === state.id) ?? list.find(e => e.at >= old) ?? list.at(-1);
  state.id = selected?.id ?? 0;
  state.page = frames.has(state.id) ? 'view' : 'trace';
  render();
}
el('back').onclick = () => {
  if (historyStack.length) { state = historyStack.pop(); render(); }
};
el('end').onclick = () => {
  state.end = !state.end;
  render();
};
el('actor').onchange = event => filter('actor', event.target.value);
el('day').onchange = event => filter('day', event.target.value);
for (const b of el('filter').children) b.onclick = () => filter('mode', b.dataset.mode);
for (const b of el('tabs').children) b.onclick = () => {
  state.page = b.dataset.page;
  renderDetail();
};

// 很长的模拟按窗口呈现。上下翻页只改变所选位置，不截断可追溯的原始事件。
function render() {
  el('actor').value = state.actor;
  el('day').value = state.day;
  el('end').setAttribute('aria-pressed', state.end);
  el('end').textContent = state.end ? '回到记录 ↙' : '查看终态 ↗';
  for (const button of el('filter').children) button.setAttribute('aria-pressed', button.dataset.mode === state.mode);
  const list = visible();
  const index = list.findIndex(e => e.id === state.id);
  el('back').disabled = !historyStack.length;
  el('position').textContent = state.end ? '终态' : (index + 1) + ' / ' + list.length;
  el('prev').disabled = index <= 0 || state.end;
  el('next').disabled = index >= list.length - 1 || state.end;
  el('prev').onclick = () => jump(list[index - 1].id);
  el('next').onclick = () => jump(list[index + 1].id);
  const timeline = el('timeline');
  timeline.replaceChildren();
  if (!list.length) timeline.append(node('p', '当前范围内没有记录', 'empty'));
  const from = Math.max(0, Math.floor(index / 120) * 120);
  const to = Math.min(list.length, from + 120);
  if (from > 0) timeline.append(button('更早的记录', () => jump(list[from - 1].id), 'event more'));
  for (const e of list.slice(from, to)) {
    const item = button('', () => jump(e.id), 'event');
    item.setAttribute('aria-current', e.id === state.id && !state.end);
    item.append(node('time', clock(e.at).slice(0, 5)), node('span', title(e)),
      node('small', (day(log.start) !== day(log.until) ? 'D' + day(e.at) + ' · ' : '')
        + person(e.actor) + ' · ' + label(e) + '  #' + e.id));
    timeline.append(item);
  }
  if (to < list.length) timeline.append(button('更晚的记录', () => jump(list[to].id), 'event more'));
  const active = timeline.querySelector('[aria-current=true]');
  if (active) {
    const box = active.getBoundingClientRect(), area = timeline.getBoundingClientRect();
    timeline.scrollTop += box.top - area.top - (area.height - box.height) / 2;
    timeline.scrollLeft += box.left - area.left - (area.width - box.width) / 2;
  }
  renderDetail();
  // 从长列表末尾点进前因时，让新的标题重新进入视野。
  if (el('hero').getBoundingClientRect().top < 0) el('hero').previousElementSibling.scrollIntoView();
}

// 角色回忆、当下感受与离线整理的审计分开显示。信念和反思永远标注来源。
function renderView(f) {
  const brief = JSON.parse(f.prompt || 'null');
  el('content').append(meta([['余额', money(f.cash)], ['压力', f.stress], ['信任', f.trust], ['饮水习惯', f.waterHabit]]));
  if (f.feelings.length) group('仍在持续的感受', ...f.feelings.map(s => row(tag('此刻'), s)));
  if (f.recent.length) group('近半小时的体验', ...f.recent.map(m => row(node('time', clock(m.at, true)), m.text)));
  if (brief) {
    const scene = brief.看得见;
    const items = scene.物品.map(item => row(item.位置, item.名称, node('span', item.归属, 'right')));
    if (scene.在场同伴.length) items.unshift(row('身边', scene.在场同伴.join('、')));
    group('当时能接触到的', ...(items.length ? items : [caption('没有可见物品或同伴')]));
  }
  if (f.recall.length) group('本轮召回', ...f.recall.map(m => {
    const when = m.kind === 'Background' ? '开局前' : stamp(m.at);
    const data = node('span', m.text);
    const ref = node('small', when + ' · M' + m.id + (m.sources.length ? ' ← M' + m.sources.join('、M') : ''), 'ref');
    for (const id of m.origins) {
      const detail = m.kind === 'Belief' ? '查看原话' : '查看亲历';
      ref.append('　', button(detail + ' #' + id, () => jump(id, true), 'origin'));
    }
    data.append(ref);
    return row(tag(tags[m.kind], ['Belief', 'Reflection'].includes(m.kind)), data);
  }));
  if (brief) {
    const options = brief.行动清单.map(o => {
      const line = row(node('code', (o.编号 === f.choice ? '✓ ' : '') + o.编号), o.尝试,
        node('span', o.分钟 + ' 分钟' + (o.价格分 ? ' · ' + money(o.价格分) : ''), 'right fixed'));
      if (o.编号 === f.choice) line.classList.add('chosen');
      return line;
    });
    folded('本轮可选行动 · ' + options.length + ' 项', ...options);
  }
}
function renderPrompt(f) {
  if (!f.prompt) { group('提示词超出预算', caption('本轮没有组装出可发送的提示词。')); return; }
  const simulated = ['planner', 'manual'].includes(f.by);
  const description = simulated ? '离线预览。本轮由' + by(f) + '作答，未发送给模型。' :
    f.by === 'fallback' ? '本轮采用离线补位。这里展示可供模型使用的资料，受限或超出预算时可能没有发起请求。' :
    '展示本轮首次组装的消息，格式重试会额外提醒返回格式。';
  group('系统消息', caption(description), node('pre', log.system));
  group('角色资料与当轮行动', node('pre', JSON.stringify(JSON.parse(f.prompt), null, 2)));
  group('采用的选择 · ' + by(f), node('pre', JSON.stringify({ choice: f.choice, belief: f.belief }, null, 2)));
}
function proofLink(e) {
  const line = button('', () => jump(e.id, true), 'row jump');
  const detail = node('span', e.detail, 'narrative');
  detail.append(node('small', stamp(e.at) + ' · ' + person(e.actor) + ' · ' + e.source + '.' + e.kind));
  line.append(node('span', '#' + e.id, 'digits'), detail, node('span', '↗'));
  return line;
}
function renderTrace(e) {
  const parents = e.parents.map(get);
  if (!parents.length) {
    group('直接依据', caption('这条记录从初态或第一次选择开始，没有更早的已登记前因。'));
    return;
  }
  group('直接依据', ...parents.map(proofLink));
  // 只沿真实父边回溯。较早的日常工作折叠，不因时间相邻就把无关事件关联进来。
  const seen = new Set(e.parents);
  const queue = [...parents];
  for (let n = 0; n < queue.length; n++) {
    for (const id of queue[n].parents) {
      if (seen.has(id)) continue;
      seen.add(id);
      queue.push(get(id));
    }
  }
  const routine = new Set(['entry', 'checked', 'continue', 'wake']);
  const relevant = queue.filter(x => !routine.has(x.kind)).sort((a, b) => b.id - a.id).slice(0, 14);
  if (relevant.length > 1) group('上游关键记录', caption('从近到远，隐藏常规录入、正常核对、继续和唤醒。选择任一条可继续追溯。'),
    ...relevant.map(proofLink));
  // 跨日的因果链可能包含上万条记录。只在读者展开时构造第一批节点，后续按需展开。
  const details = node('details');
  details.append(node('summary', '完整前因 · ' + seen.size + ' 条'));
  details.addEventListener('toggle', function open() {
    if (!details.open) return;
    details.removeEventListener('toggle', open);
    queue.sort((a, b) => a.id - b.id);
    let shown = 0;
    const more = button('显示更多前因', appendBatch, 'row jump');
    function appendBatch() {
      more.remove();
      const batch = queue.slice(shown, shown + 120);
      details.append(...batch.map(proofLink));
      shown += batch.length;
      if (shown < queue.length) details.append(more);
    }
    appendBatch();
  });
  el('content').append(details);
}
function renderDetail() {
  const e = get(state.id);
  const f = frames.get(state.id);
  const hero = el('hero');
  const tabs = el('tabs');
  hero.replaceChildren();
  el('content').replaceChildren();
  tabs.hidden = !f || state.end;
  if (state.end) { renderEnd(); return; }
  if (!e) {
    hero.append(node('h1', '没有匹配的记录'), caption('调整人物或日期范围，也可以直接查看终态。'));
    return;
  }
  const line = node('div', '', 'where');
  const link = node('a', '#' + e.id, 'digits');
  link.href = '#' + e.id;
  link.setAttribute('aria-label', '事件 #' + e.id + ' 的链接');
  line.append(node('time', 'D' + day(e.at) + '  ' + clock(e.at, true)), node('span', person(e.actor)), tag(label(e)),
    link);
  hero.append(line, node('h1', title(e)));
  if (f) {
    const chosen = f.prompt && JSON.parse(f.prompt).行动清单[f.choice - 1];
    const headline = [f.place, '决定 ' + f.number, '选择 ' + f.choice];
    if (chosen) headline.push(chosen.分钟 + ' 分钟');
    hero.append(node('p', headline.join('  ·  '), 'subtitle'));
    hero.append(node('p', '此时唤醒　' + f.reason, 'subtitle'));
    if (f.belief) {
      const quote = node('blockquote');
      quote.append(node('small', '个人想法 · 尚未证实'), node('span', '“' + f.belief + '”'));
      hero.append(quote);
    }
    if (f.note && ['planner', 'fallback'].includes(f.by)) hero.append(caption('规划依据　' + f.note));
  } else {
    const type = e.kind === 'belief' ? '个人猜测' : e.kind === 'perceived' ? '进入本人感知' : '审计记录';
    const reference = e.memoryId ? '  ·  本人记忆 M' + e.memoryId : '';
    hero.append(node('p', type + '  ·  ' + e.source + '.' + e.kind + reference, 'subtitle'));
  }
  for (const b of tabs.children) b.setAttribute('aria-pressed', b.dataset.page === state.page);
  if (!f || state.page === 'trace') renderTrace(e);
  else if (state.page === 'prompt') renderPrompt(f);
  else renderView(f);
}
function renderEnd() {
  el('hero').append(caption(stamp(log.until) + ' · 全局审计'), node('h1', '本次模拟的终态'),
    node('p', '以下信息仅供复核，人物无法查看他人的私有状态。', 'subtitle'));
  for (const p of log.people) {
    const place = p.location.place === 'road' ? '前往' + locations[p.location.destination] + '途中' : locations[p.location.place];
    group(p.name + ' · ' + place, meta([['余额', money(p.cash)], ['家中餐食', p.location.meals + ' 份'], ['完成核对', p.job.checked + '/' + p.job.entered],
      ['错行', p.job.errors], ['检出', p.job.detected], ['手记', p.book.pages + ' 页'], ['图卡', p.album.cards + ' 张']]),
      caption(p.book.species.length ? '收录 ' + p.book.species.join('、') : '尚未完成观察手记'),
      caption(p.activity.act ? '进行中　' + p.activity.act.verb + ' · 预计 ' + stamp(p.activity.due) + ' 结束' : '当前没有在途活动'),
      ...[p.album.card, p.album.outline || p.album.page, p.book.source].filter(Boolean).map(id => proofLink(get(id))));
  }
  const items = log.items.map(i => {
    const [where, who] = i.container.split(':');
    const label = (who ? person(who) + '的' : '') + locations[where];
    const detail = node('span', log.names[i.kind]);
    detail.append(node('small', i.id + ' · 归属 ' + owner(i.owner), 'ref'));
    const item = row(detail, node('span', label, 'right'));
    if (i.lastMove) item.append(button('追溯 #' + i.lastMove, () => jump(i.lastMove, true), 'origin'));
    return item;
  });
  group('实物与存放位置', caption(log.resolved ? '公共柜库存已经确定' : '公共柜尚未揭晓'), ...items);
  group('账户余额', ...log.ledger.accounts.map(a => row(owner(a.name), node('code', money(a.cents), 'right'))));
  if (log.ledger.recent.length) folded('最近 ' + log.ledger.recent.length + ' 笔交易',
    ...log.ledger.recent.map(t => proofLink(get(t.id))));
  group('本次运行的 SHA-256 摘要 · 存档 V' + log.version, node('pre', log.digest));
}
// 本地链接可直接指向一条证据。片段只按十进制序号解析，不能带入代码或修改回放内容。
function openLinkedEntry() {
  const linked = /^#(\d+)$/.exec(location.hash);
  const target = linked && get(Number(linked[1]));
  if (target && (target.id !== state.id || state.end)) jump(target.id, true);
  else render();
}
window.addEventListener('hashchange', openLinkedEntry);
openLinkedEntry();
