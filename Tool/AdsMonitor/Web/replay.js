import { escapeHtml as esc, eventLabel, formatBadge, icon, labels, num, pill, shortId, tier, time, usd } from './icons.js';

let recording = '';
let stream = 'events';
let position = 0;
let interval;
let pace = 1;

/** 暂停自动播放. 离开复盘页、打开详情或切换会话时停止旧计时器. */
export function pauseReplay() {
  clearInterval(interval);
  interval = undefined;
  const play = document.querySelector('#playReplay');
  if (play) play.innerHTML = icon('play') + '播放';
}

/** 按 SDK 采集顺序生成每一步的累计值. 只读当前行及此前的事件, 不借用本局最终结果. */
function steps(view) {
  const totals = {requests: 0, loaded: 0, shown: 0, rewards: 0, revenue: 0};
  const counters = {LoadRequested: 'requests', LoadSucceeded: 'loaded', ShowSucceeded: 'shown',
    RewardReceived: 'rewards', RevenuePaid: 'revenue'};
  const attention = new Set(['LoadFailed', 'ShowRejected', 'ShowFailed', 'RevenueUnmatched', 'InventoryExpired']);
  if (stream === 'logs') {
    let warnings = 0;
    let errors = 0;
    let calls = 0;
    return view.logs.map(log => {
      if (log.level === 'W') warnings++;
      if (['E', 'F'].includes(log.level)) errors++;
      if (log.name) calls++;
      return {attention: 'WEF'.includes(log.level), warnings, errors, calls};
    });
  }
  return view.events.map(event => {
    if (Object.hasOwn(counters, event.EventType)) totals[counters[event.EventType]]++;
    return {...totals, attention: attention.has(event.EventType)};
  });
}

/** 生成指定 step 的累计回调次数. 每一项表示截至游标的原始记录数. */
function counts(step) {
  const fields = stream === 'events' ? [['发单', step.requests], ['加载成功', step.loaded], ['展示确认', step.shown],
    ['奖励回调', step.rewards], ['收益记录', step.revenue]] : [['客户端调用', step.calls], ['警告', step.warnings], ['错误', step.errors]];
  return fields.map(([name, count]) => `<span>${name}<b>${num(count)}</b></span>`).join('');
}

/** 把 row 转为当前位置附近的一条记录. index 是本会话内的顺序, 选中行可以打开完整详情. */
function stepRow(row, index) {
  const isLog = stream === 'logs';
  const d = row.Data || {};
  const title = isLog ? pill(row.level, 'WEF'.includes(row.level) ? 'warn' : 'quiet') : eventLabel(row.EventType);
  const value = row.EventType === 'RevenuePaid' ? usd(d.RevenueUsd) : d.ErrorMessage || d.Placement || d.AdUnitId || tier(d.TargetTier);
  const detail = isLog ? row.line.replace(/^.*?\[AdsManager\]\s*/, '') : value;
  const attr = index === position ? ' aria-current="step"' : '';
  return `<button data-step="${index}"${attr}><span class="mono">#${isLog ? index + 1 : row.Sequence}</span>
    <time class="mono">${time(isLog ? row.time : row.TimestampUtc)}</time>${isLog ? esc(row.tag) : formatBadge(row.Format)}
    ${title}<span class="clip" title="${esc(detail)}">${esc(detail)}</span>${icon('right', 14)}</button>`;
}

/** 在 host 中回放 view. JSONL 按 Sequence, 纯日志按文件行序, 两者不依赖手机时区同步. */
export function renderReplay(view, host) {
  const playing = Boolean(interval);
  pauseReplay();
  const same = recording === view.meta.id;
  if (!same) {
    recording = view.meta.id;
    position = 0;
    stream = view.events.length ? 'events' : 'logs';
  }
  const frames = view[stream];
  const timeline = steps(view);
  const last = frames.length - 1;
  const logMode = stream === 'logs';
  const speeds = [0.5, 1, 2, 4].map(value => `<option value="${value}" ${value === pace ? 'selected' : ''}>${value} 条/秒</option>`);
  host.innerHTML = `<section class="panel replay">
    <div class="block-head"><div class="segments">
      <button data-replay="events" class="${logMode ? '' : 'active'}" ${view.events.length ? '' : 'disabled'}>SDK 事件</button>
      <button data-replay="logs" class="${logMode ? 'active' : ''}" ${view.logs.length ? '' : 'disabled'}>客户端日志</button></div>
      <span class="muted">${logMode ? '按文件行序' : '按 SDK 采集顺序'} · <span id="playIndex"></span></span></div>
    <div class="scrubber"><button id="playReplay" class="primary">${icon('play')}播放</button>
      <button id="prevReplay" class="square" aria-label="上一条" title="上一条">${icon('left')}</button>
      <button id="nextReplay" class="square" aria-label="下一条" title="下一条">${icon('right')}</button>
      <input type="range" min="0" max="${last}" step="1" id="playRange" aria-label="复盘进度">
      <select id="playSpeed" aria-label="播放速度">${speeds.join('')}</select>
      <button id="nextAlert">${icon('warn', 16)}下一处异常</button></div>
    <div class="play-current" id="playCurrent"></div>
    <div id="playStats" class="play-stats"></div>
    <div id="playRows" class="play-rows"></div></section>`;
  const find = id => host.querySelector('#' + id);
  const range = find('playRange');
  const play = find('playReplay');

  // 聚焦单条记录, 将附近九条一并显示, 便于直接点选上下文或逐步后退.
  function seek(value) {
    position = Math.min(last, Math.max(0, value));
    const item = frames[position];
    const data = item.Data || {};
    const name = logMode ? item.name || item.tag : labels[item.EventType] || item.EventType;
    const key = data.ShowId || data.LoadId || data.DecisionId || item.load || item.decision;
    const detail = logMode ? item.line : [item.Format, data.Placement, data.AdUnitId, data.ErrorMessage,
      data.RevenueUsd == null ? '' : usd(data.RevenueUsd), key ? shortId(key) : ''].filter(Boolean).join(' · ');
    const selected = logMode ? 'log' : 'event';
    find('playCurrent').innerHTML = `<div><h2>${esc(name)}</h2><p>${esc(detail || '—')}</p></div>
      <button class="link" data-${selected}="${position}">查看完整关联 ${icon('arrow', 16)}</button>`;
    find('playStats').innerHTML = counts(timeline[position]);
    range.value = position;
    find('playIndex').textContent = `${position + 1} / ${frames.length}`;
    find('prevReplay').disabled = position === 0;
    find('nextReplay').disabled = position === last;
    play.disabled = !last;
    const alertIndex = timeline.findIndex((step, index) => index > position && step.attention);
    find('nextAlert').disabled = alertIndex < 0;
    find('nextAlert').dataset.step = alertIndex;
    const start = Math.max(0, Math.min(position - 4, frames.length - 9));
    find('playRows').innerHTML = frames.slice(start, start + 9).map((row, index) => stepRow(row, start + index)).join('');
    if (position === last) pauseReplay();
  }

  // 每秒播放固定条数, 避免两次广告之间的长时间等待. 到末尾后可从第一条重播.
  function startPlayback() {
    if (position === last) seek(0);
    play.innerHTML = icon('pause') + '暂停';
    interval = setInterval(() => seek(position + 1), 1000 / pace);
  }
  play.onclick = () => interval ? pauseReplay() : startPlayback();
  find('playSpeed').onchange = event => {
    pace = Number(event.target.value);
    if (interval) {
      pauseReplay();
      startPlayback();
    }
  };
  range.oninput = () => {
    pauseReplay();
    seek(Number(range.value));
  };
  host.querySelector('.replay').onclick = event => {
    const button = event.target.closest('button');
    if (!button || button === play) return;
    pauseReplay();
    if (button.dataset.replay && stream !== button.dataset.replay) {
      stream = button.dataset.replay;
      position = 0;
      renderReplay(view, host);
    } else if (button.dataset.step != null) seek(Number(button.dataset.step));
    else if (button.id === 'prevReplay') seek(position - 1);
    else if (button.id === 'nextReplay') seek(position + 1);
  };
  seek(position);
  if (same && playing && position < last) startPlayback();
}
