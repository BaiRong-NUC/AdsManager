import { escapeHtml as esc, eventLabel, feedbackLabels, formatBadge, formats, icon, labels, maxIssues, num, pill, reasons, shortId, tier, time, usd } from './icons.js';

export const pages = {
  overview: ['运行概览', 'grid'], decisions: ['选档决策', 'layers'], loads: ['加载记录', 'cloud'],
  shows: ['展示与收益', 'display'], points: ['埋点核对', 'activity'], events: ['事件与日志', 'terminal'],
  replay: ['逐条复盘', 'replay'], history: ['历史会话', 'history'],
};
const colors = ['#3468ef', '#10ae99', '#8a64e9', '#e6982a', '#54738f'];
const pairLabels = { paired: ['已配对', 'ok'], duplicate: ['重复', 'bad'], missing: ['记录不全', 'warn'],
  equal: ['次数一致', 'blue'], unknown: ['未观测', 'quiet'], different: ['有差异', 'warn'], unused: ['未触发', 'quiet'] };
const pageSize = 30;
const titleCase = {live: '设备监控', import: '本地导入', device: '设备历史'};
const loadFeedback = new Set(['loaded', 'load_failed', 'retry', 'expired', 'banner_loaded', 'banner_failed', 'banner_retry']);

/** 为空的视图显示原因 message 和下一步 action. */
export function empty(message, action = '') {
  return `<div class="empty">${icon('rows', 24)}<strong>${esc(message)}</strong><span>${esc(action)}</span></div>`;
}

/** 根据监控状态 active、设备选择 ready 和当前页面 tab 提供对应的启动提示. */
export function welcome(active, ready, tab) {
  if (active && tab === 'decisions') {
    return empty('等待本轮选档', '在手机上启动带本地明细的游戏. MAX 就绪后会自动进行首轮选档, 收到分卷后在此显示.');
  }
  return `<section class="panel welcome">
    <div class="welcome-symbol">${icon('monitor', 36)}</div>
    <h2>${active ? '等待游戏产生 SDK 记录' : '选择要监控的游戏'}</h2>
    <p>${active ? '在手机上打开游戏, 触发加载或展示后, 这里会自动更新.' : '通过 USB 连接手机, 选择已接入 AdsManager 的应用包名.'}</p>
    <div class="actions">${active || !ready ? '' : `<button data-action="deviceHistory">${icon('archive')}读取设备记录</button>`}
      <button data-action="import">${icon('upload')}导入日志</button><button data-action="help">${icon('help')}使用说明</button></div>
  </section>`;
}

/** 计算 numerator 相对 denominator 的比例, 分母为空时保持未知. */
function rate(numerator, denominator) {
  return denominator ? num(numerator * 100 / denominator, 1) + '%' : '—';
}

/** 将 value 按时间类型渲染为可悬停的本地时钟. */
function clock(value) {
  return `<time class="mono" title="${time(value, true)}">${time(value)}</time>`;
}

/** 为 value 显示简短的业务标识, 悬停可查看完整值. */
function keyCell(value) {
  return `<span class="key mono" title="${esc(value)}">${esc(shortId(value))}</span>`;
}

/** 对完整文本 value 做单行缩略, 保留可查看原文的标题. */
function clip(value) {
  return `<span class="clip" title="${esc(value)}">${esc(value || '—')}</span>`;
}

/** 生成可跳转到 tab 的指标, 主值 value 和说明 detail 来自同一统计口径. */
function metric(tab, symbol, title, value, detail, tone) {
  return `<button class="metric panel" data-go="${tab}"><span class="metric-title">${title}</span>
    <span class="metric-icon ${tone}">${icon(symbol, 20)}</span><strong>${value}</strong><small>${detail}</small></button>`;
}

/** 将 view 的全屏统计呈现为四张指标卡, 不为无 JSONL 的观测补造数值. */
function metrics(view) {
  const m = view.metrics;
  // 只有日志时展示确实出现的原文次数. 不用没有展示键的回调推算实际收入.
  if (!view.events.length) {
    const observed = view.feedback || {};
    const warnings = view.logs.filter(line => 'WEF'.includes(line.level)).length;
    return `<section class="metrics">
      ${metric('logs', 'terminal', '日志行数', num(view.logs.length), '目标 SDK 与关联平台', 'blue')}
      ${metric('shows', 'display', '全屏展示反馈', num(observed.shown?.length), 'Banner 显示 ' + num(observed.banner_shown?.length) + ' 次', 'teal')}
      ${metric('shows', 'coin', '全屏收益回调', num(observed.revenue?.length), 'Banner 收益回调 ' + num(observed.banner_revenue?.length) + ' 次', 'violet')}
      ${metric('logs', 'warn', '警告与错误', num(warnings), '查看客户端日志', 'amber')}
    </section>`;
  }
  const ratio = (a, b) => `${num(a)}<span class="fraction"> / ${num(b)}</span>`;
  const pairResult = view.decisions.some(d => d.pairing !== 'unknown') ? `快照配对 ${m.paired} / ${m.decisions}` : '快照出口未观测';
  const income = m.revenue == null ? '—' : esc(usd(m.revenue));
  return `<section class="metrics">
    ${metric('decisions', 'layers', '选档决策', num(m.decisions), `上探 ${m.probes} 次　·　${pairResult}`, 'blue')}
    ${metric('loads', 'cloud', '加载成功 / 请求', ratio(m.loaded, m.requests), `成功率 ${rate(m.loaded, m.loaded + m.load_failed)}　·　在途 ${m.inflight}`, 'teal')}
    ${metric('shows', 'display', '确认展示 / 机会', ratio(m.shown, m.opportunities), `拦截 ${m.rejected}　·　兜底 ${m.fallbacks}　·　奖励 ${m.rewards}`, 'violet')}
    ${metric('shows', 'coin', '全屏实收 (USD)', income, `eCPM ${num(m.ecpm)}　·　待结算 ${m.pending} 笔`, 'amber')}
  </section>`;
}

/** 用当前会话的每种格式绘制同尺度分组柱图, 点击柱子可查看对应阶段. */
function comparison(view) {
  const series = Object.entries(view.formats);
  if (!series.length) {
    // 纯日志时按格式列出各阶段可见次数, 保留点击筛选. 不从平台回调反推 SDK 事件或结算.
    const counts = new Map();
    for (const line of view.logs) {
      if (!line.feedback) continue;
      const group = line.format || '未知';
      if (!counts.has(group)) counts.set(group, {});
      const stages = counts.get(group);
      const key = line.feedback.replace(/^banner_/, '');
      stages[key] = (stages[key] || 0) + 1;
    }
    const rows = Array.from(counts, ([format, stages]) => {
      const failed = format === 'BANNER' ? stages.failed : stages.load_failed;
      return row(`data-go="logs" data-format="${esc(format)}"`, [formatBadge(format), num(stages.loaded),
        num(failed), num(stages.shown), num(stages.revenue), num(stages.reward)]);
    });
    return `<div class="block-head"><h2>广告回调与显隐</h2>${pill('仅日志', 'quiet')}</div>
      ${rows.length ? table(['格式', '加载成功', '加载失败', '显示', '收益回调', '发奖', ''], rows.join('')) :
        empty('尚无加载或展示反馈', '可在事件与日志中查看平台初始化记录')}`;
  }
  const stages = [['decisions', '选档', 'decisions'], ['requests', '发单', 'loads'], ['loaded', '加载成功', 'loads'],
    ['opportunities', '展示机会', 'shows'], ['shown', '确认展示', 'shows'], ['settled', '收益结算', 'shows']];
  const max = Math.max(1, ...series.flatMap(([, stats]) => stages.map(([key]) => stats[key])));
  const spacing = Math.max(1, Math.ceil(max / 4));
  const limit = Math.max(4, spacing * 4);
  const legend = series.map(([name], i) => `<button data-go="events" data-format="${esc(name)}" class="legend-item">
    <i style="background:${colors[i % colors.length]}"></i>${esc(formats[name] || name)}</button>`).join('');
  const grid = [0, 1, 2, 3, 4].map(i => `<div class="grid-line" style="bottom:${i * 25}%"><span>${num(i * spacing)}</span></div>`).join('');
  const columns = stages.map(([field, caption, target]) => {
    const bars = series.map(([name, stats], i) => {
      const value = stats[field];
      const label = `${formats[name] || name} · ${caption} ${value} 次`;
      return `<button data-go="${target}" data-format="${esc(name)}" aria-label="${esc(label)}" title="${esc(label)}"
        class="bar-hit"><span class="bar" style="height:${value * 100 / limit}%;background:${colors[i % colors.length]}">
        <b>${num(value)}</b></span></button>`;
    }).join('');
    return `<div class="column">${bars}<span class="x-label">${caption}</span></div>`;
  }).join('');
  return `<div class="block-head"><h2>广告流程</h2><div class="legend">${legend}</div></div>
    <div class="plot">${grid}<div class="columns">${columns}</div></div>`;
}

/** 根据 checks 的证据状态生成可跳转的检查项, 未观测状态独立于异常. */
function health(checks) {
  const concerns = checks.filter(item => ['warn', 'bad'].includes(item.tone)).length;
  const status = concerns ? pill(`${concerns} 项需关注`, 'warn') :
    (checks.some(r => r.tone === 'quiet') ? pill('部分待核对') : pill('检查通过', 'ok'));
  return `<div class="block-head"><h2>运行检查</h2>${status}</div><div class="checks">${checks.map(item =>
    `<button class="check" ${Number.isInteger(item.log) ? `data-log="${item.log}"` : `data-go="${esc(item.tab)}"`}><span class="signal ${item.tone}">
      ${icon(item.tone === 'ok' ? 'check' : item.tone === 'quiet' ? 'clock' : 'warn', 14)}</span>
      <b>${esc(item.title)}</b><span class="check-detail" title="${esc(item.detail)}">${esc(item.detail)}</span>${icon('right', 14)}</button>`).join('')}</div>`;
}

/** 按日志产生的平台证据 platforms 绘制状态条, 可点击查看对应日志. */
function platformStrip(platforms) {
  return `<div class="platforms">${platforms.map(item => {
    const action = item.index == null ? 'disabled' : `data-log="${item.index}"`;
    return `<button ${action}><i class="dot ${item.tone}"></i><b>${esc(item.name)}</b><span>${esc(item.status)}</span></button>`;
  }).join('')}</div>`;
}

/** 按事件 event 类型显示最有用的一个指标, 原始结构在右侧详情内保留. */
function eventValue(event) {
  const d = event.Data;
  if (event.EventType === 'RevenuePaid') return usd(d.RevenueUsd);
  if (d.ErrorMessage) return `${d.ErrorMessage} ${d.ErrorCode ?? ''}`;
  if (d.RejectReason != null) return ['无库存', '全屏占用', '格式停用', 'SDK 未就绪'][d.RejectReason] || reasons[d.RejectReason] || d.RejectReason;
  if (event.EventType === 'DecisionSelected') return `${tier(d.TargetTier)} · ${reasons[d.SelectionReason] || d.SelectionReason || '—'}`;
  if (d.TargetAvailable != null) return d.TargetAvailable ? '目标可用' : '目标不可用';
  if (d.LoadDurationMs != null) return `${d.LoadDurationMs} ms`;
  if (d.ShowDurationMs != null) return `${d.ShowDurationMs} ms`;
  if (d.RetryDelayMs != null) return `等待 ${d.RetryDelayMs} ms`;
  return tier(d.ActualTier ?? d.TargetTier);
}

/** 使用 headers 列名和已转义的 body 生成可滚动表格. */
function table(headers, body) {
  return `<div class="table-wrap"><table><thead><tr>${headers.map(title => `<th>${esc(title)}</th>`).join('')}</tr></thead><tbody>${body}</tbody></table></div>`;
}

/** 可点击表格行, attrs 是受控操作, cells 是经过转义的单元格数组. */
function row(attrs, cells) {
  return `<tr tabindex="0" ${attrs}>${cells.map(cell => `<td>${cell}</td>`).join('')}<td class="chevron">${icon('right', 15)}</td></tr>`;
}

/** 原始事件行, item.index 指向会话内稳定的原始序号. */
function eventRow(item) {
  const e = item.raw;
  const d = e.Data;
  return row(`data-event="${item.index}"`, [clock(e.TimestampUtc), formatBadge(e.Format), eventLabel(e.EventType),
    clip(d.Placement || d.AdUnitId || d.DecisionSummary?.DecisionCountry), clip(eventValue(e)),
    keyCell(d.ShowId || d.LoadId || d.DecisionId)]);
}

const eventHeaders = ['时间', '格式', '事件', '版位 / 单元', '结果', '关联 ID', ''];

/** 从 logs 倒序选取最近六行. 连续的 MAX 旧格式错误只占一行, 详情指向该组最新的原始记录. */
function recentLogs(logs) {
  const entries = [];
  for (let index = logs.length - 1; index >= 0 && entries.length < 6; index--) {
    const raw = logs[index];
    const entry = {raw, index, count: 1};
    // 只合并相邻的同类原生日志, 其他错误和业务回调都在原来的时间位置显示.
    if (raw.maxIssue === 'REWARDED_INTER') {
      while (index > 0 && logs[index - 1].maxIssue === raw.maxIssue) {
        entry.count++;
        index--;
      }
    }
    entries.push(entry);
  }
  return entries;
}

/** 展示 view 的全局指标、分格式对比和按实际顺序倒排的最新记录. */
export function overview(view) {
  const recent = view.events.slice(-6).reverse().map((raw, position) => eventRow({raw, index: view.events.length - position - 1}));
  const latest = recent.length ? table(eventHeaders, recent.join('')) : logTable(recentLogs(view.logs));
  return `${metrics(view)}<div class="overview-grid">
    <section class="panel graph">${comparison(view)}</section>
    <section class="panel diagnostics">${health(view.checks)}</section>
    </div><section class="panel evidence">
    <div class="block-head"><h2>${recent.length ? '最近事件' : '最近日志'}</h2>
    <button class="link" data-go="${recent.length ? 'events' : 'logs'}">查看全部 ${icon('arrow', 16)}</button></div>
    ${platformStrip(view.platforms)}${latest}</section>`;
}

/** 用点位 item 的实际证据区分平台反馈、已见调用和可逐笔核对的结果. */
function pointRow(item) {
  let result = pairLabels[item.status] || pairLabels.unknown;
  if (!item.status || item.status === 'unknown') {
    if (item.logs.length) result = ['已见调用', 'blue'];
    else if (item.feedback?.length) result = ['仅见回调', 'quiet'];
    else if (item.expected) result = ['仅本地事件', 'quiet'];
  }
  return row(`data-point="${esc(item.id || item.name)}"`, [`<code>${esc(item.name)}</code>`,
    esc(item.title), num(item.feedback?.length || null), num(item.expected), num(item.seen), pill(...result)]);
}

/** 按照 view 的证据显示全屏七点位, Banner 和补充收益单列以免重复累计. */
function pointsPanel(view) {
  const headers = ['事件名', '口径', '相关回调', '本地可触发', '客户端调用', '核对', ''];
  const hasCalls = view.points.some(item => item.logs.length) || view.revenuePoints?.some(item => item.logs.length);
  const source = [view.events.length ? '已读取 SDK 明细' : '缺少 SDK 明细', hasCalls ? '已见调用记录' : '缺少调用日志'];
  return `<section class="panel evidence point-table"><div class="block-head"><h2>全屏广告 · 七个自动点位</h2>
    <span class="muted">${source.join(' · ')}</span></div>
    ${table(headers, view.points.map(pointRow).join(''))}
    <p class="footnote">相关回调来自 MAX 或 AdsManager. 客户端调用仅统计明确的接收记录. 点击行可核对来源、时间和关联 ID.</p></section>
    <section class="panel evidence point-table"><div class="block-head"><h2>Banner 与补充收益</h2></div>
    ${table(headers, (view.revenuePoints || []).map(pointRow).join(''))}
    <p class="footnote">ad_impression 按单次实收记录. 全屏和 Banner 的补充收入共用累计余额, 达标时 Total_Ads_Revenue_001 记录本轮全额. 实收汇总只计算标准点位一次.</p></section>`;
}

/** 根据当前 tab 定义筛选项和列名, 所有格式来自本次运行. */
function filterOptions(tab, view) {
  const options = {
    decisions: [['probe', '上探'], ['normal', '常规'], ['missing', '配对异常']],
    loads: [['success', '加载成功'], ['failed', '加载失败'], ['pending', '加载中'], ['expired', '已过期']],
    shows: [['shown', '确认展示'], ['failed', '展示失败'], ['rejected', '被拦截'], ['reward', '收到奖励'], ['pending', '待结算']],
    points: [['paired', '已配对'], ['missing', '记录不全'], ['duplicate', '重复'], ['unknown', '未观测']],
    events: [...new Set((view?.events || []).map(item => item.EventType))].map(name => [name, labels[name] || name]),
    logs: [['warn', '警告与错误'], ['error', '仅错误'], ['point', '接收记录'], ...Object.entries(feedbackLabels)],
  };
  return options[tab] || [];
}

/** 根据 tab、view 的实际记录以及 state 的日志选择决定列表模式. */
function listMode(tab, view, state) {
  if (tab === 'events') return state.stream;
  if ((tab === 'loads' || tab === 'shows') && !view.events.length) return tab === 'loads' ? 'loadLogs' : 'showLogs';
  return tab;
}

/** 生成表头和工具栏, state 保存当前筛选条件, 内容更新时不重建用户正在输入的字段. */
export function pageShell(tab, view, state) {
  const mode = listMode(tab, view, state);
  const titles = {decisions: '选档明细', loads: '加载明细', shows: '展示机会', points: '决策与快照配对', history: '本地归档',
    loadLogs: '加载回调 · 仅日志', showLogs: '展示与收益回调 · 仅日志'};
  const heading = tab === 'events' ? `<div class="segments"><button data-stream="events" class="${mode === 'events' ? 'active' : ''}">SDK 事件</button>
    <button data-stream="logs" class="${mode === 'logs' ? 'active' : ''}">客户端日志</button></div>` : `<h2>${titles[mode]}</h2>`;
  const choices = filterOptions(mode, view);
  const options = (id, caption, pairs, value) => `<select id="${id}" aria-label="${caption}"><option value="">${caption}</option>
    ${pairs.map(([key, title]) => `<option value="${esc(key)}" ${key === value ? 'selected' : ''}>${esc(title)}</option>`).join('')}</select>`;
  const logMode = ['logs', 'loadLogs', 'showLogs'].includes(mode);
  const groups = logMode ? new Set(view.logs.map(line => line.format).filter(Boolean)) : Object.keys(view?.formats || {});
  const names = Array.from(groups, name => [name, formats[name] || name]);
  const hint = mode === 'history' ? '搜索包名、设备或版本' : logMode ? '搜索日志或点位' : '搜索 ID、单元或版位';
  return `${tab === 'points' ? pointsPanel(view) : ''}<section class="panel listing">
    <div class="block-head toolbar">${heading}<div class="filters">
      <div class="with-icon"><span>${icon('search', 16)}</span><input id="search" placeholder="${hint}" aria-label="${hint}" value="${esc(state.query)}"></div>
      ${tab !== 'history' && names.length ? options('filterFormat', '全部格式', names, state.format) : ''}
      ${choices.length ? options('filterStatus', mode === 'events' ? '全部事件' : '全部状态', choices, state.status) : ''}
      ${tab === 'history' ? `<button class="square" data-action="history" aria-label="刷新历史">${icon('refresh')}</button>` : ''}
    </div></div><div id="listContent"></div></section>`;
}

/** 根据 mode 从 view 或历史数据 history 取得列表, 附加原始数组索引以定位详情. */
function itemsFor(mode, view, history) {
  if (mode === 'history') return history.slice();
  if (mode === 'events') return view.events.map((raw, index) => ({raw, index, format: raw.Format})).reverse();
  if (['logs', 'loadLogs', 'showLogs'].includes(mode)) {
    // 回调列表使用原始下标, 方便在日志原文、点位和回放间追溯. 不给缺少 JSONL 的回调分配展示 ID.
    const entries = view.logs.map((raw, index) => ({raw, index, format: raw.format})).reverse();
    if (mode === 'logs') return entries;
    return entries.filter(({raw}) => raw.feedback && loadFeedback.has(raw.feedback) === (mode === 'loadLogs'));
  }
  return view[mode === 'points' ? 'decisions' : mode].slice().reverse();
}

/** 检查 item 是否符合当前 mode 和筛选条件 state. query 为已规范化的关键字或短标识匹配规则. */
function matches(mode, item, state, query) {
  if (state.format && item.format !== state.format) return false;
  if (query) {
    const words = maxIssues[item.raw?.maxIssue]?.title || feedbackLabels[item.raw?.feedback] ||
      labels[item.raw?.EventType] || reasons[item.reason || item.reject];
    const text = (JSON.stringify(item) + (words || '')).toLowerCase();
    const found = typeof query === 'string' ? text.includes(query) : query.test(text);
    if (!found) return false;
  }
  const filter = state.status;
  if (!filter) return true;
  if (mode === 'points') return item.pairing === filter;
  if (mode === 'decisions') return filter === 'missing' ? ['missing', 'duplicate'].includes(item.pairing) : Boolean(item.probe) === (filter === 'probe');
  if (mode === 'loads') return filter === 'expired' ? item.expired : item.status === filter;
  if (mode === 'shows') {
    if (filter === 'shown') return item.displayed;
    if (filter === 'reward') return item.rewards > 0;
    if (filter === 'pending') return item.displayed && item.paid == null;
    return item.status === filter;
  }
  if (mode === 'events') return item.raw.EventType === filter;
  if (mode === 'logs') {
    if (filter === 'point') return Boolean(item.raw.name);
    if (!['warn', 'error'].includes(filter)) return (item.raw.feedback || item.raw.callback) === filter;
    return (filter === 'warn' ? 'WEF' : 'EF').includes(item.raw.level);
  }
  return true;
}

/** 将原生日志 raw 译成可定位的摘要, 保留原始级别, 点击可阅读原文. count 为概览折叠的连续次数. */
function logSummary(raw, count) {
  const issue = maxIssues[raw.maxIssue];
  if (issue) return issue.title;
  if (raw.maxIssue === 'REWARDED_INTER') {
    return 'MAX 无法解析 REWARDED_INTER' + (count > 1 ? ` · 连续 ${num(count)} 条` : '');
  }
  if (raw.maxIssue === 'max_revenue_events') return 'MAX 收益主题 max_revenue_events 已有订阅, 收到重复订阅请求';
  if (raw.tag === 'Adjust' && raw.line.includes('PRODUCTION: Adjust is running in Production mode')) {
    return 'Adjust 正在生产模式运行 · 正式包环境提示';
  }
  return raw.line.replace(/^.*?\[AdsManager\]\s*(\[[^\]]+\]\s*){0,2}/, '')
    .replace(/^.*?\[AppLovin MAX\] Invoking event: /, '')
    .replace(/^.*?\[MaxUnityAdManager\] /, '');
}

/** 根据 entries 的原始日志内容和级别生成表格. */
function logTable(entries) {
  const body = entries.map(({raw, index, count}) => {
    const level = ['E', 'F'].includes(raw.level) ? 'bad' : raw.level === 'W' ? 'warn' : 'quiet';
    const line = logSummary(raw, count);
    return row(`data-log="${index}"`, [clock(raw.time), pill(raw.level, level), esc(raw.tag),
      `<span class="log-line">${esc(line)}</span>`]);
  }).join('');
  return body ? table(['时间', '级别', '来源', '内容', ''], body) : empty('尚无客户端日志');
}

/** 对视图 mode 的可见条目 items 渲染表格, 明细导航采用原始事件索引. */
function renderTable(mode, items) {
  if (mode === 'events') return table(eventHeaders, items.map(eventRow).join(''));
  if (mode === 'logs') return logTable(items);
  if (mode === 'loadLogs' || mode === 'showLogs') {
    const rows = items.map(({raw, index}) => row(`data-log="${index}"`, [clock(raw.time), formatBadge(raw.format),
      esc(feedbackLabels[raw.feedback] || raw.feedback), esc(raw.tag), `<span class="log-line">${esc(logSummary(raw))}</span>`]));
    return table(['时间', '格式', '阶段', '来源', '记录', ''], rows.join(''));
  }
  if (mode === 'history') return table(['记录时间', '应用 / 文件', '设备', '版本', '来源', '事件', '日志', ''],
    items.map(item => row(`data-history="${esc(item.id)}"`, [esc(time(item.first ?? item.created, true)),
      clip(item.package || item.label), esc(item.model || '—'), esc(item.version || '—'),
      pill(titleCase[item.source] || '本地记录', item.source === 'live' ? 'blue' : 'quiet'), num(item.events), num(item.logs)])).join(''));
  if (mode === 'points') return table(['决策 ID', '时间', '格式', '目标档', '摘要次数', '快照次数', '配对结果', ''], items.map(item =>
    row(`data-event="${item.index}"`, [keyCell(item.id), clock(item.time), formatBadge(item.format), esc(tier(item.target)),
      item.pairing === 'unknown' ? '—' : item.receipts[0], item.pairing === 'unknown' ? '—' : item.receipts[1], pill(...pairLabels[item.pairing])])).join(''));
  if (mode === 'decisions') return table(['时间', '格式', '决策', '国家', '目标档', '预测 eCPM', '参考 eCPM', '选档原因', '发单', '快照', ''], items.map(item =>
    row(`data-event="${item.index}"`, [clock(item.time), formatBadge(item.format), keyCell(item.id), esc(item.country || '—'),
      esc(tier(item.target)) + (item.probe ? ' ' + pill('上探', 'violet') : ''), num(item.predicted), num(item.reference),
      clip(reasons[item.reason] || item.reason), num(item.loads), pill(...pairLabels[item.pairing])])).join(''));
  if (mode === 'loads') return table(['时间', '格式', '加载 ID', '广告单元', '实际档', '触发原因', '渠道 / 失败原因', '耗时', '状态', ''], items.map(item => {
    const status = item.expired ? pill('已过期', 'warn') : item.status === 'success' ? pill('成功', 'ok') :
      item.status === 'failed' ? pill('失败', 'bad') : pill('加载中', 'blue');
    return row(`data-event="${item.result ?? item.index}"`, [clock(item.time), formatBadge(item.format), keyCell(item.id),
      clip(item.unit), esc(tier(item.actual)), clip(reasons[item.reason] || item.reason), clip(item.error || item.network),
      item.duration == null ? '—' : num(item.duration) + ' ms', status]);
  }).join(''));
  const status = {failed: ['展示失败', 'bad'], rejected: ['拦截', 'warn'], shown: ['已展示', 'ok'],
    closed: ['已关闭', 'ok'], pending: ['等待中', 'quiet'], submitted: ['已提交', 'blue']};
  return table(['时间', '格式', '版位', '结果', '实际档', '库存来源', '展示 ID', '点击', '奖励', '实收 USD', ''], items.map(item => {
    const result = item.reject ? pill(reasons[item.reject] || item.reject, 'warn') : pill(...status[item.status]);
    const income = item.paid == null && item.displayed ? pill('待结算') : esc(usd(item.paid));
    return row(`data-event="${item.index}"`, [clock(item.time), formatBadge(item.format), clip(item.placement), result,
      esc(tier(item.actual)) + (item.fallbackUsed ? ' ' + pill('兜底', 'warn') : ''), keyCell(item.load), keyCell(item.id),
      num(item.clicks), item.format === 'REWARDED' ? num(item.rewards) : '—', income]);
  }).join(''));
}

/** 按 tab 和筛选状态 state 对 view 进行分页, history 独立于当前观测会话. */
export function listContent(tab, view, history, state) {
  const mode = listMode(tab, view, state);
  const all = itemsFor(mode, view, history);
  // D3 等短标识只匹配完整编号, 避免 D30 或同一批会话的随机前缀包含 d3 时命中整页.
  const search = (state.query || '').trim().toLowerCase();
  const query = /^[dlers][0-9]{1,19}$/.test(search) ? new RegExp('\\b' + search + '\\b') : search;
  const filtered = all.filter(item => matches(mode, item, state, query));
  const last = Math.max(1, Math.ceil(filtered.length / pageSize));
  state.page = Math.max(1, Math.min(last, state.page));
  const start = (state.page - 1) * pageSize;
  const visible = filtered.slice(start, start + pageSize);
  if (!visible.length) {
    if (mode === 'decisions' && !all.length) {
      // 选档摘要可能先于异步 JSONL 到达. 仅陈述已观测的记录, 不将平台加载结果当成选档依据.
      if (view.events.length) return empty('已收到 SDK 明细', '这份记录里尚未出现正式选档事件 DecisionSelected.');
      if (view.localFiles === 'failed') {
        return empty('本地明细记录异常', '在「事件与日志」中查看本地采集器或写入失败的原因.');
      }
      if (view.localFiles === 'disabled') {
        return empty('本次启动已关闭本地明细', 'SDK 报告 Tracking.LocalFiles=False. 在仓库根目录运行 .\\Tool\\AdsMonitor\\install-aab.ps1 -LocalFiles 安装观测包, 并检查游戏是否显式关闭了本地明细.');
      }
      if (view.localFiles === 'enabled' || view.receipts?.ls_ad_decision) {
        const hint = view.meta?.closed ? '归档中缺少 AdsTracking 分卷, 可尝试读取设备记录.' :
          '首批事件通常在 MAX 就绪后约 10 秒写入. 超时请检查 AdsTracking 分卷及设备读取权限.';
        return empty(view.receipts?.ls_ad_decision ? '已收到选档调用记录' : '已开启明细, 尚未读到分卷', hint);
      }
      return empty('当前会话只有日志', '无法从日志确认明细开关. 单独执行 install-aab.ps1 默认安装正式包, 请在仓库根目录用 .\\Tool\\AdsMonitor\\install-aab.ps1 -LocalFiles 选择观测包.');
    }
    if (!view?.events.length && ['points', 'events'].includes(mode)) {
      return empty('缺少 SDK 本地明细', '当前会话仅有日志. 开启 Tracking.LocalFiles 后可核对决策、库存和展示 ID.');
    }
    return all.length ? empty('没有符合筛选条件的记录', '尝试其他关键词或清除筛选条件') :
      empty(mode === 'history' ? '还没有历史会话' : '本次运行暂无此类记录');
  }
  return `${renderTable(mode, visible)}<div class="pager"><span>共 ${filtered.length} 条</span>
    <button class="square" data-page="-1" aria-label="上一页" ${state.page === 1 ? 'disabled' : ''}>${icon('left', 16)}</button>
    <span>${state.page} / ${last}</span><button class="square" data-page="1" aria-label="下一页" ${state.page === last ? 'disabled' : ''}>${icon('right', 16)}</button></div>`;
}
