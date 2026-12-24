import { escapeHtml as esc, eventLabel, feedbackLabels, formatBadge, formats, icon, labels, maxIssues, num, reasons, shortId, tier, time, usd } from './icons.js';

const drawer = document.querySelector('#drawer');
const root = document.querySelector('#detail');
let session;
let selected;

/** 将给定 value 转成可读标量, 避免零、缺失和 false 混用. */
function scalar(value) {
  if (value == null || value === '') return '—';
  if (typeof value === 'boolean') return value ? '是' : '否';
  if (typeof value === 'number') return num(value, 6);
  return String(value);
}

/** 用 entries 中的名称和值生成只读字段列表. */
function values(entries) {
  return `<dl class="facts">${entries.map(([name, value]) =>
    `<div><dt>${esc(name)}</dt><dd>${esc(scalar(value))}</dd></div>`).join('')}</dl>`;
}

/** 按完整关联键 value 生成可复制的行, name 用于解释键的作用. */
function idRow(name, value) {
  if (!value) return '';
  return `<div class="id-line"><span>${esc(name)}</span><code>${esc(value)}</code>
      <button class="inline-icon" title="复制完整标识" data-copy="${esc(value)}">${icon('copy', 15)}</button></div>`;
}

/** 从 decision 中读取当前正式目标及当时冻结的价格、模型和两次库存观测. */
function decisionPanel(decision) {
  const d = decision.Data;
  const summary = d.DecisionSummary || {};
  const before = d.PredictionInput || {};
  const after = d.Adopted || {};
  const input = before.ModelInput;
  const candidates = Array.isArray(before.Candidates) ? before.Candidates.filter(Boolean) : [];
  const adopted = Array.isArray(after.Candidates) ? after.Candidates.filter(Boolean) : [];
  const state = {Idle: '空闲', Loading: '加载中', Ready: '可用', Reserved: '已占用'};
  const info = values([
    ['决策国家', summary.DecisionCountry], ['模型', summary.ModelVersion],
    ['预测 eCPM', d.PredictedEcpm], ['参考 eCPM', summary.ReferenceEcpm],
    ['常规档', tier(summary.NormalTier)], ['目标档', tier(d.TargetTier)],
    ['选档原因', reasons[d.SelectionReason] || d.SelectionReason], ['是否上探', summary.IsProbe],
    ['策略版本', summary.PolicyVersion], ['配置版本', summary.ConfigVersion],
    ['上探档', tier(summary.ProbeTier)], ['上探判定价', summary.ProbeEcpm],
    ['最近三次 eCPM', [summary.LatestEcpm, summary.SecondEcpm, summary.ThirdEcpm].map(scalar).join(' / ')],
    ['24 小时上探次数', summary.ProbeCount24H],
  ]);
  const attrs = input && values([
    ['格式', formats[decision.Format] || decision.Format], ['国家', input.Country],
    ['设备品牌', input.DeviceBrand], ['系统版本', input.OsVersion], ['语言', input.Language],
    ['安装天数', input.InstallDays], ['7 日活跃天数', input.ActiveDays7D],
    ['会话时长 (秒)', input.SessionSeconds], ['今日游玩 (秒)', input.TodayPlayTime],
    ['末次 eCPM', input.LastEcpm], ['倒数第二次', input.SecondEcpm], ['倒数第三次', input.ThirdEcpm],
    ['近 3 次均值', input.MeanLast3Ecpm], ['近 10 次均值', input.MeanLast10Ecpm],
    ['近 10 次标准差', input.StdLast10Ecpm], ['距上次展示 (秒)', input.SecondsSinceLast],
    ['本次会话广告数', input.SessionAdCount], ['今日广告数', input.TodayAdCount], ['历史广告数', input.HistoryAdCount],
  ]);
  let inventory = '';
  if (candidates.length || adopted.length) {
    const items = [...candidates, ...adopted.filter(item => !candidates.some(old => old.Tier === item.Tier))];
    const rows = items.map(item => {
      const previous = candidates.find(other => other.Tier === item.Tier);
      const current = adopted.find(other => other.Tier === item.Tier);
      return `<tr><td>${esc(tier(item.Tier))}</td><td class="mono">${esc(item.AdUnitId || '—')}</td>
        <td>${esc(scalar(item.LowerBound))}</td><td>${esc(scalar(item.FloorUsd))}</td>
        <td>${esc(state[previous?.State] || previous?.State || '—')}</td>
        <td>${esc(state[current?.State] || current?.State || '—')}</td>
        <td>${esc(scalar(current?.CanRequest))}</td><td>${esc(scalar(current?.CacheAgeMs))}</td></tr>`;
    }).join('');
    inventory = `<details><summary>候选库存 · ${items.length} 档</summary><div class="table-wrap"><table>
      <thead><tr><th>档位</th><th>广告单元</th><th>分界</th><th>底价</th><th>预测前</th><th>采用时</th><th>可发单</th><th>缓存 ms</th></tr></thead>
      <tbody>${rows}</tbody></table></div></details>`;
  }
  return `<details open><summary>选档信息 · ${esc(shortId(d.DecisionId))}</summary>${info}</details>
    ${attrs ? `<details><summary>预测前输入</summary>${attrs}</details>` : ''}${inventory}`;
}

/** 根据 event 中实际存在的标识构建事件链. 当次决策、库存来源与展示键分开匹配. */
function relatedRows(event) {
  const data = event.Data;
  const decisionIds = new Set([data.DecisionId, data.LoadDecisionId].filter(Boolean));
  const matching = [];
  session.events.forEach((candidate, index) => {
    if (candidate.Format !== event.Format) return;
    const info = candidate.Data;
    const sameShow = data.ShowId && data.ShowId === info.ShowId;
    const sameLoad = data.LoadId && data.LoadId === info.LoadId;
    const decisionMatches = decisionIds.has(info.DecisionId) || decisionIds.has(info.LoadDecisionId);
    if (index === selected || sameShow || sameLoad || decisionMatches) matching.push([candidate, index]);
  });
  return matching.map(([row, index]) => {
    const d = row.Data;
    const price = row.EventType === 'RevenuePaid' ? usd(d.RevenueUsd) : '';
    const detail = [shortId(d.LoadId || d.LoadDecisionId || d.DecisionId), d.Placement, price].filter(Boolean).join(' · ');
    return `<button class="trace-row ${index === selected ? 'selected' : ''}" data-event="${index}">
      <time>${time(row.TimestampUtc)}</time>${eventLabel(row.EventType)}<small>${esc(detail)}</small></button>`;
  }).join('');
}

/** 逐个展示当前响应 responses 的状态和耗时, 顺序沿用平台容器. */
function networkTable(responses) {
  if (!Array.isArray(responses) || !responses.length) return '';
  const names = ['未知', '未尝试', '成功', '失败'];
  const rows = responses.filter(Boolean).map(item => `<tr><td>${esc(item.Network || '—')}</td>
    <td>${esc(names[item.State] || item.State || '—')}</td><td>${esc(scalar(item.LatencyMs))}</td>
    <td>${esc(scalar(item.ErrorCode))}</td></tr>`).join('');
  return `<details open><summary>渠道响应 · ${responses.length}</summary><div class="table-wrap"><table>
    <thead><tr><th>渠道</th><th>状态</th><th>耗时 ms</th><th>错误码</th></tr></thead><tbody>${rows}</tbody></table></div></details>`;
}

/** 呈现第 index 条记录的实际回调、收益及关联来源. */
function renderEvent(index) {
  const event = session.events[index];
  if (!event) return;
  selected = index;
  const d = event.Data;
  const context = d.ShowContext || {};
  const full = session.shows.find(show => show.id && show.id === d.ShowId && show.format === event.Format);
  const load = session.loads.find(item => item.id && item.id === (d.LoadId || full?.load) && item.format === event.Format);
  const current = session.decisions.find(item => item.id && item.id === d.DecisionId);
  const source = session.decisions.find(item => item.id && item.id === (d.LoadDecisionId || full?.source));
  const keyRows = [idRow('决策 ID', d.DecisionId), idRow('来源决策', d.LoadDecisionId || full?.source), idRow('加载 ID', d.LoadId || full?.load),
    idRow('父请求', d.ParentLoadId), idRow('展示 ID', d.ShowId), idRow('收益 ID', d.RevenueId)].join('');
  const overview = [
    ['版位', d.Placement || full?.placement], ['广告单元', d.AdUnitId || full?.unit],
    ['广告渠道', d.Network || full?.network || load?.network], ['实际档位', tier(d.ActualTier ?? full?.actual)],
  ];
  if (full) {
    overview.push(['关卡', context.LevelId || full.context.LevelId], ['对局模式', context.Flag || full.context.Flag],
      ['奖励用途', context.RewardType || full.context.RewardType], ['奖励回调次数', full.rewards],
      ['等待展示', full.waiting == null ? null : full.waiting + ' ms'], ['点击次数', full.clicks],
      ['展示实收', full.paid == null && full.displayed ? '待结算' : usd(full.paid)],
      ['实收 eCPM', full.paid == null ? '—' : num(full.paid * 1000)],
      ['拦截原因', reasons[full.reject] || full.reject], ['兜底原因', reasons[full.fallback] || full.fallback],
      ['展示来源', reasons[full.route] || full.route], ['是否兜底', full.fallbackUsed]);
  }
  if (load) {
    overview.push(['加载原因', reasons[load.reason] || load.reason], ['加载耗时', load.duration == null ? null : load.duration + ' ms'],
      ['加载估值', usd(load.estimate)], ['重试次数', load.retries]);
  }
  const code = d.ErrorCode ?? full?.code ?? load?.code;
  const message = d.ErrorMessage || full?.error || load?.error;
  if (code != null || message) overview.push(['错误码', code], ['错误说明', message]);
  const raw = JSON.stringify(event, null, 2);
  const associated = session.logs.map((log, id) => ({log, id})).filter(({log}) => log.event === event.EventId
    || (log.load && log.load === (d.LoadId || full?.load)) || (log.show && log.show === d.ShowId)
    || (log.decision && log.decision === d.DecisionId));
  const extra = associated.length ? `<details><summary>关联客户端日志 · ${associated.length}</summary>${associated.map(({log, id}) =>
    `<button class="trace-row" data-log="${id}"><time>${time(log.time)}</time><span>${esc(log.name || log.tag)}</span></button>`).join('')}</details>` : '';
  document.querySelector('#detailTitle').textContent = labels[event.EventType] || event.EventType;
  root.innerHTML = `<div class="detail-info">${formatBadge(event.Format)} <time>${time(event.TimestampUtc, true)}</time>
      <span class="mono">#${event.Sequence}</span></div>
    ${event.EventType === 'DecisionSelected' ? '' : values(overview)}
    <div class="id-group">${keyRows}</div>
    ${networkTable(d.Responses)}
    ${current ? decisionPanel(session.events[current.index]) : ''}
    ${source && source !== current ? decisionPanel(session.events[source.index]) : ''}
    <details open><summary>关联事件</summary><div class="trace-list">${relatedRows(event)}</div></details>
    ${extra}<details><summary>原始事件 JSON</summary><pre>${esc(raw)}</pre></details>`;
  root.scrollTop = 0;
}

/** 对照 view 中点位 name 的本地来源和出口记录, 首先列出可定位到 ID 的缺口. */
export function inspectPoint(view, name) {
  // 同名的 ad_impression 有全屏和 Banner 两种来源, 通过表格行标识选择对应证据.
  const extra = view.revenuePoints?.find(item => item.id === name);
  const point = extra || view.points.find(item => item.name === name);
  if (!point) return;
  session = view;
  document.querySelector('#detailTitle').textContent = point.name + ' · ' + point.title;
  const missing = new Set(point.missing || []);
  const references = [...missing, ...(point.events || []).filter(id => !missing.has(id))];
  const rows = references.map(id => {
    const item = view.events[id];
    const d = item.Data;
    const key = ['ls_ad_decision', 'ls_ad_snapshot'].includes(name) ? d.DecisionId : d.LoadId || d.ShowId;
    return `<button class="trace-row" data-event="${id}"><time>${time(item.TimestampUtc)}</time>${eventLabel(item.EventType)}
      <small>${esc(shortId(key || item.EventId))}</small>${missing.has(id) ? '<span class="pill warn">缺调用记录</span>' : ''}</button>`;
  });
  // 相关平台反馈只用于回查哪个阶段已经发生, Firebase 的逐笔调用始终另列.
  const callbacks = (point.feedback || []).map(id => {
    const line = view.logs[id];
    return `<button class="trace-row" data-log="${id}"><time>${time(line.time)}</time>${formatBadge(line.format)}
      ${esc(feedbackLabels[line.feedback] || line.feedback)}<small>${esc(line.tag)}</small></button>`;
  });
  const lines = point.logs.map(id => {
    const line = view.logs[id];
    return `<button class="trace-row" data-log="${id}"><time>${time(line.time)}</time><span>${esc(line.format || line.tag)}</span>
      <small>${esc(shortId(line.load || line.decision || line.show || line.event))}</small></button>`;
  });
  root.innerHTML = values([['相关回调', callbacks.length || null], ['客户端调用', point.seen]])
    + (callbacks.length ? `<details open><summary>广告回调 · ${callbacks.length}</summary>${callbacks.join('')}</details>` : '')
    + (extra ? '' : `<details open><summary>本地事件 · ${num(point.expected)}</summary>${rows.join('') || '缺少本地事件'}</details>`)
    + `<details open><summary>客户端调用 · ${num(point.seen)}</summary>${lines.join('') || '未观测到对应的客户端调用'}</details>`;
  root.scrollTop = 0;
  if (!drawer.open) drawer.showModal();
}

/** 由当前 view 和原始索引 index 打开对应详情, logMode 表示显示客户端文本证据. */
export function inspect(view, index, logMode = false) {
  session = view;
  if (logMode) {
    const entry = session.logs[index];
    if (!entry) return;
    // 原生诊断给出原因与核对位置, 下方仍展示这条日志本身及其原始级别.
    const issue = maxIssues[entry.maxIssue];
    document.querySelector('#detailTitle').textContent = issue?.title || entry.name || '客户端日志';
    root.innerHTML = values([['来源', entry.tag], ['时间', time(entry.time, true)], ['级别', entry.level], ['广告格式', entry.format]])
      + (issue ? `<p class="notice">${esc(issue.detail)}</p>` : '')
      + idRow('决策 ID', entry.decision) + idRow('加载 ID', entry.load) + idRow('展示 ID', entry.show) + `<pre>${esc(entry.line)}</pre>`;
    root.scrollTop = 0;
    const match = session.events.findIndex(row => entry.event === row.EventId || (entry.show && entry.show === row.Data.ShowId)
      || (entry.load && entry.load === row.Data.LoadId)
      || (entry.decision && entry.decision === row.Data.DecisionId));
    if (match >= 0) root.insertAdjacentHTML('beforeend', `<button data-event="${match}">${icon('link')} 查看关联事件</button>`);
  } else {
    renderEvent(index);
  }
  if (!drawer.open) drawer.showModal();
}

// 弹层使用打开时的快照, 即使后台收到新事件, 点击关联行仍对应原来的序号.
root.addEventListener('click', async event => {
  const button = event.target.closest('button');
  if (!button) return;
  if (button.dataset.event != null) renderEvent(Number(button.dataset.event));
  if (button.dataset.log != null) inspect(session, Number(button.dataset.log), true);
  if (button.dataset.copy) {
    try {
      await navigator.clipboard.writeText(button.dataset.copy);
      button.innerHTML = icon('check');
    } catch {
      const selection = window.getSelection();
      selection.selectAllChildren(button.previousElementSibling);
    }
  }
});
