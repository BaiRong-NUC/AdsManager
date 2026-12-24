// 图标使用固定路径, 设备或日志文本一律通过 escapeHtml 处理.
const paths = {
  grid: 'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z',
  layers: 'm12 3 10 5-10 5L2 8zM2 12l10 5 10-5M2 16l10 5 10-5',
  cloud: 'M8 18H6a5 5 0 1 1 1-10 6 6 0 0 1 11 2 4 4 0 0 1 0 8h-2M12 11v10m-3-3 3 3 3-3',
  display: 'M3 4h18v14H3zM8 21h8m-4-3v3M10 8l5 3-5 3z',
  chart: 'M4 19V9m5 10V4m5 15v-6m5 6V7',
  activity: 'M2 12h5l3-9 4 18 3-9h5',
  history: 'M3 11a9 9 0 1 1 2 7M3 5v6h6m3-4v6l4 2',
  phone: 'M7 2h10a1.5 1.5 0 0 1 1.5 1.5v17A1.5 1.5 0 0 1 17 22H7a1.5 1.5 0 0 1-1.5-1.5v-17A1.5 1.5 0 0 1 7 2zm4 17h2',
  box: 'M3 7l9-5 9 5v10l-9 5-9-5zM3 7l9 5 9-5m-9 5v10M7.5 4.5l9 5',
  refresh: 'M20 6v5h-5M4 18v-5h5M20 10a8.3 8.3 0 0 0-15-3M4 14a8.3 8.3 0 0 0 15 3',
  restart: 'M3 4v6h6M3.6 9a9 9 0 1 1 1 8',
  play: 'M7 4.5 20 12 7 19.5z', stop: 'M5.5 5.5h13v13h-13z',
  pause: 'M6 5h4v14H6zM14 5h4v14h-4z', replay: 'M3 12a9 9 0 1 1 3 6.7M3 6v6h6M10 8l6 4-6 4z',
  down: 'm6 9 6 6 6-6', right: 'm9 6 6 6-6 6', left: 'm15 6-6 6 6 6',
  arrow: 'M4 12h16m-6-6 6 6-6 6', close: 'M6 6l12 12M6 18 18 6',
  download: 'M12 3v12m-5-5 5 5 5-5M4 15v5h16v-5', upload: 'M12 16V4m-5 5 5-5 5 5M4 15v5h16v-5',
  archive: 'M3 4h18v5H3zm2 5v11h14V9m-9 4h4',
  help: 'M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0M9 9a3 3 0 1 1 4 2.8c-1 .5-1 1.5-1 2.2m0 3h.01',
  folder: 'M3 6a1 1 0 0 1 1-1h6l2 2h8a1 1 0 0 1 1 1v11H3zM3 10h18',
  rows: 'M8 5h13M8 12h13M8 19h13M3 5h.3M3 12h.3M3 19h.3',
  terminal: 'M3 4h18v16H3zM6.5 9l3 3-3 3m6 0h5', code: 'M8 6l-6 6 6 6M16 6l6 6-6 6M14 3l-4 18',
  document: 'M5 3h9l5 5v13H5zM14 3v6h5M9 13h6M9 17h5',
  coin: 'M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0M12 5v14m4-10c-1-3-8-3-8 .5 0 3.5 8 1.5 8 5s-7 3.5-8 .5',
  check: 'm5 12 4 4L19 6', warn: 'M12 7v6m0 4h.01',
  search: 'M17 10a7 7 0 1 1-14 0 7 7 0 0 1 14 0m-2 5 6 6',
  copy: 'M9 9h12v12H9zM5 15H3V3h12v2',
  monitor: 'M3 4h18v13H3zM8 21h8m-4-4v4M5 11h4l2-4 3 7 2-3h3',
  link: 'M9 15l6-6M7 10l-3 3a5 5 0 0 0 7 7l3-3m3-3 3-3a5 5 0 0 0-7-7l-3 3',
  clock: 'M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0M12 6v6l4 2',
  filter: 'M3 6h18M6 12h12m-9 6h6',
};

/** 由固定图标名称 name 构造矢量图标, size 是像素尺寸. */
export function icon(name, size = 18) {
  return `<svg aria-hidden="true" width="${size}" height="${size}" viewBox="0 0 24 24" stroke="currentColor"
    stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" fill="none"><path d="${paths[name] || paths.rows}"/></svg>`;
}

/** 对插入模板的 value 做文本及属性转义, 保留零值. */
export function escapeHtml(value) {
  const characters = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };
  return String(value ?? '').replace(/[&<>"']/g, char => characters[char]);
}

/** 返回状态徽标, label 为显示内容, tone 为受控颜色. */
export function pill(label, tone = 'quiet') {
  return `<span class="pill ${escapeHtml(tone)}">${escapeHtml(label)}</span>`;
}

export const formats = { INTER: '插屏', REWARDED: '激励', APPOPEN: '开屏', BANNER: '横幅' };
// 列表和详情共享原生诊断文案. 保留厂商日志原始级别, 便于对照设备输出.
export const maxIssues = {
  postback_queue_missing: {
    title: 'MAX 未找到历史回传队列文件',
    detail: '首次启动或清除数据后可能出现. MAX 从空队列继续处理回传. 若同一轮反复出现, 请检查文件读写错误. 广告加载结果请查看后续回调.',
  },
  vungle_inline_required: {
    title: 'Vungle 自适应 Banner 缺少 Inline 版位',
    detail: '当前 Vungle 版位不支持自适应尺寸, 适配器已回退到固定尺寸. 请在 MAX 的 Liftoff Monetize 配置中核对映射的 Inline Placement ID.',
  },
};
// 仅表示日志中实际出现的反馈. MAX 的 RevenuePaid 在取到收入出口证据之前只作为平台回调展示.
export const feedbackLabels = {
  loaded: '加载成功', load_failed: '加载失败', retry: '安排重试', expired: '库存失效',
  shown: '确认展示', failed: '展示失败', clicked: '点击', reward: '发奖回调', closed: '关闭', revenue: '收益回调',
  banner_created: 'Banner 创建', banner_loaded: 'Banner 加载成功', banner_failed: 'Banner 加载失败',
  banner_retry: 'Banner 网络重试', banner_shown: 'Banner 显示', banner_hidden: 'Banner 隐藏',
  banner_refresh_start: 'Banner 启动刷新', banner_refresh_stop: 'Banner 停止刷新', banner_destroyed: 'Banner 销毁',
  banner_clicked: 'Banner 点击', banner_revenue: 'Banner 收益回调',
};
export const labels = {
  DecisionSelected: '正式选档', DecisionResolved: '库存复核', LoadRequested: '请求加载',
  LoadSucceeded: '加载成功', LoadFailed: '加载失败', LoadRetryScheduled: '安排重试',
  LoadRetryCancelled: '取消重试', InventoryExpired: '库存过期', ShowRequested: '展示请求',
  ShowRejected: '展示拦截', ShowSubmitted: '提交展示', ShowSucceeded: '确认展示', ShowClicked: '广告点击',
  ShowClosed: '广告关闭', ShowFailed: '展示失败', RewardReceived: '收到奖励',
  RevenuePaid: '收益到账', RevenueUnmatched: '收益未归属',
};
export const reasons = {
  Model: '按模型预测选档', InvalidPrice: '价格无效', InvalidHistory: '历史顺序或时间无效', OutsideWindow: '超出上探时间窗',
  ProbeDisabled: '本轮未启用上探', ProbeCheckFailed: '上探复核异常', PriceDecay: '连续衰减触发上探',
  NeedNormalShows: '普通展示次数不足', NoDecay: '未满足衰减条件', TopTier: '已是最高档',
  SameTier: '上探与常规同档', BelowNormal: '候选低于常规档', Cooldown: '上探冷却中',
  DailyLimit: '达到滚动 24 小时上限', CandidateUnavailable: '上探或常规档不可发单',
  Startup: '首次备货', Preload: '手动预加载', Closed: '关闭后补货', Expired: '过期补货',
  DisplayFailed: '展示失败', Retry: '重试', LowerTier: '相邻退档', ProbeRecovery: '上探恢复',
  ProbeNormal: '回到常规档', NoInventory: '无库存', FullScreenBusy: '全屏占用',
  FormatDisabled: '格式停用', SdkNotReady: 'SDK 未就绪', NoPriceBands: '仅基准档', NoHistory: '历史不足',
  PendingRevenue: '等待结算', NoModel: '无模型', HigherBaseValue: '基准估值更高',
  PredictionFailed: '预测失败', LoadFailed: '加载失败', BaseNotReady: '基准未就绪',
  Normal: '常规梯度', Probe: '上探', ProbeFallback: '上探兜底', ReusedProbe: '复用上探库存',
};

/** 以本地时间显示毫秒时钟 ms, full 额外包含日期. */
export function time(ms, full = false) {
  if (ms == null || !Number.isFinite(Number(ms))) return '—';
  const d = new Date(Number(ms));
  const two = n => String(n).padStart(2, '0');
  const date = `${d.getFullYear()}-${two(d.getMonth() + 1)}-${two(d.getDate())} `;
  const clock = `${two(d.getHours())}:${two(d.getMinutes())}:${two(d.getSeconds())}`;
  return full ? date + clock : clock + '.' + String(d.getMilliseconds()).padStart(3, '0');
}

/** 保留最多 places 位小数, 对缺失的 value 单独展示未知. */
export function num(value, places = 4) {
  if (typeof value !== 'number' || !Number.isFinite(value)) return '—';
  return Number(value.toFixed(places)).toLocaleString('en-US', {maximumFractionDigits: places});
}

/** 将单次美元收入 value 格式化, 确保小额收入和零价可区分. */
export function usd(value) {
  if (value == null) return '—';
  if (value > 0 && value < 1e-8) return '< $0.00000001';
  return '$' + num(value, 8);
}

/** 格式化档号 value, 所有游戏仅约定 1 为基准档. */
export function tier(value) {
  if (value == null || value === '') return '—';
  return Number(value) === 1 ? 'Base' : `T${value}`;
}

/** 显示标识 value 中可辨识的尾部, 悬停与详情保留完整关联键. */
export function shortId(value) {
  if (!value) return '—';
  return String(value).replace(/^[a-f0-9]{32}-/i, '').slice(-16);
}

/** 依据格式 fmt 显示标签, 遇到新格式直接显示 SDK 原值. */
export function formatBadge(fmt) {
  const tone = {INTER: 'blue', REWARDED: 'teal', APPOPEN: 'violet'}[fmt];
  return pill(formats[fmt] || fmt || '未知', tone || 'quiet');
}

/** 显示事件 type, 以颜色区分异常、拦截及完成回调. */
export function eventLabel(type) {
  let tone = 'neutral';
  if (['ShowFailed', 'LoadFailed', 'RevenueUnmatched'].includes(type)) tone = 'bad';
  if (['ShowRejected', 'InventoryExpired', 'LoadRetryScheduled'].includes(type)) tone = 'warn';
  if (['RevenuePaid', 'ShowSucceeded', 'LoadSucceeded', 'RewardReceived'].includes(type)) tone = 'ok';
  return `<span class="event-name ${tone}"><i></i>${escapeHtml(labels[type] || type)}</span>`;
}
