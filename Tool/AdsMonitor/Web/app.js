import { escapeHtml as esc, icon, pill, time } from './icons.js';
import { overview, pages, pageShell, listContent, welcome } from './dashboard.js';
import { inspect, inspectPoint } from './detail.js';
import { pauseReplay, renderReplay } from './replay.js';

const $ = id => document.getElementById(id);
const defaults = () => ({query: '', format: '', status: '', page: 1, stream: 'events'});
let filter = defaults();
let tab = 'overview';
let status = {active: false};
let view = null;
let records = [];
let apps = [];
let pendingFiles = [];
let busy = false;
let polling = false;
let follow = true;
let lastRevision = '';
let requestNo = 0;
let packageRequest = 0;
let notice = '';
let timer;
let focusIndex = -1;

/** 访问本地 API path. 仅显式传入 body 时发起操作请求, 返回经过校验的 JSON 响应. */
async function api(path, body) {
  const options = body === undefined ? {} : {
    method: 'POST', headers: {'Content-Type': 'application/json', 'X-AdsMonitor': '1'},
    body: JSON.stringify(body),
  };
  const response = await fetch('/api/' + path, options);
  const data = await response.json();
  if (!response.ok) throw new Error(data.error || '操作失败');
  return data;
}

/** 短暂显示操作结果 message, 连续操作时保留最新一条. */
function notify(message) {
  clearTimeout(timer);
  $('toast').textContent = message;
  $('toast').hidden = false;
  timer = setTimeout(() => { $('toast').hidden = true; }, 4000);
}

/** 根据当前所选项生成目标, 允许手动填写未列出的游戏包. */
function target() {
  return {serial: $('device').value, package: $('package').value.trim()};
}

/** 保持按钮、目标选择器与服务状态一致, 监控期间锁定设备和包名. */
function controls() {
  const active = status.active;
  const ready = target().serial && target().package;
  for (const name of ['device', 'refresh', 'package', 'appToggle']) $(name).disabled = busy || active;
  $('start').disabled = busy || (!active && !ready);
  $('start').classList.toggle('stop', active);
  $('start').innerHTML = active ? icon('stop') + '停止并保存' : icon('play') + '开始监控';
  $('restart').disabled = busy || !active;
  $('deviceHistory').disabled = busy || active || !ready;
  $('download').disabled = !view || !(view.events.length || view.logs.length);
  $('import').disabled = busy;
  const message = notice || (active && follow && status.note) || '';
  $('notice').textContent = message;
  $('notice').hidden = !message;
  $('notice').classList.toggle('error', Boolean(notice) || ['disconnected', 'partial'].includes(status.state));
  const label = $('mode');
  if (active && follow && tab !== 'history') {
    const states = {waiting: '等待游戏', connecting: '连接中', watching: '实时监控', partial: '部分可用', disconnected: '连接中断', saving: '正在保存'};
    label.textContent = states[status.state] || '监控中';
    label.className = 'pill live ' + (status.state === 'watching' ? 'ok' : 'warn');
  } else {
    label.textContent = tab === 'history' ? `${records.length} 次` : view ? '历史回放' : '未开始';
    label.className = 'pill ' + (view ? 'blue' : 'quiet');
  }
}

/** 绘制会话来源和版本, 回看历史时明确区分当前监控目标. */
function sessionLine() {
  const meta = view?.meta;
  const back = status.active && (!follow || tab === 'history') ?
    `<button class="link" data-action="follow">${icon('activity', 15)}返回实时监控</button>` : '';
  let content = '';
  if (meta && tab !== 'history') {
    const app = meta.package || meta.label || '本地记录';
    const version = meta.version ? `v${meta.version}${meta.code ? ' (' + meta.code + ')' : ''}` : '';
    // 同包名和版本可以来自不同构建, 优先展示本次 SDK 实际写入或明确报告的状态.
    const states = {enabled: '本地明细已开启', disabled: '本地明细已关闭', failed: '本地明细记录异常'};
    const local = view.events.length ? '已读取本地明细' : states[view.localFiles];
    const parts = [app, version, meta.model, meta.pid ? 'PID ' + meta.pid : '', time(meta.first ?? meta.created, true), local].filter(Boolean);
    content = `<div class="session-info">${icon('clock', 15)}${parts.map(item => `<span title="${esc(item)}">${esc(item)}</span>`).join('')}
      ${view.test ? pill('测试流量', 'violet') : ''}</div>`;
    if (!meta.closed && meta.id !== status.id && !follow) content += pill('上次观测中断', 'warn');
    if (meta.unassigned) content += pill(`本批另有 ${meta.unassigned} 条无效行`, 'warn');
  }
  if (tab === 'history') content = '<span>按设备和游戏包名保存, 点选任一记录可回放.</span>';
  $('session').innerHTML = content + back;
  $('session').hidden = !(content || back);
}

/** 保留筛选焦点和光标, 增量更新当前列表内容. */
function renderList() {
  if ($('listContent')) $('listContent').innerHTML = listContent(tab, view, records, filter);
}

/** 刷新当前页, refreshOnly 表示后台轮询带来的变化. */
function render(refreshOnly = false) {
  $('title').textContent = pages[tab][0];
  document.querySelectorAll('#nav button').forEach(button => {
    button.classList.toggle('active', button.dataset.go === tab);
    if (button.dataset.go === tab) button.setAttribute('aria-current', 'page');
    else button.removeAttribute('aria-current');
  });
  controls();
  sessionLine();
  const board = $('board');
  if (tab !== 'history' && (!view || !(view.events.length || view.logs.length))) {
    pauseReplay();
    board.innerHTML = welcome(status.active && follow, target().serial && target().package, tab);
    return;
  }
  if (tab === 'replay') {
    renderReplay(view, board);
    return;
  }
  if (tab === 'overview') {
    board.innerHTML = overview(view);
    return;
  }
  const focus = refreshOnly && document.activeElement.id === 'search';
  const cursor = focus ? $('search').selectionStart : 0;
  const scroll = board.querySelector('.listing .table-wrap')?.scrollLeft || 0;
  board.innerHTML = pageShell(tab, view, filter);
  renderList();
  const table = board.querySelector('.listing .table-wrap');
  if (table) table.scrollLeft = scroll;
  if (focus) {
    $('search').focus({preventScroll: true});
    $('search').setSelectionRange(cursor, cursor);
  }
}

/** 切换到 page, 可由图表附带预设筛选 preset. */
async function navigate(page, preset = {}) {
  if (page === 'logs') {
    page = 'events';
    preset.stream = 'logs';
  }
  if (page === 'events' && !preset.stream && !view?.events.length && view?.logs.length) preset.stream = 'logs';
  if (!Object.hasOwn(pages, page)) return;
  pauseReplay();
  tab = page;
  filter = {...defaults(), ...preset};
  if (page === 'history') {
    records = await api('history');
  } else if (follow && status.active && status.id !== (view?.meta.id || '')) {
    await loadSession(status.id, true);
    return;
  }
  render();
  window.scrollTo({top: 0});
}

/** 用唯一会话 id 读取记录, 迟到的旧请求不覆盖用户刚选择的游戏. */
async function loadSession(id, live) {
  const current = ++requestNo;
  const data = id ? await api('session?id=' + encodeURIComponent(id)) : null;
  if (current !== requestNo) return;
  view = data;
  follow = live;
  if (id && (data.events.length || data.logs.length)) localStorage.setItem('monitor.session', id);
  // 从选档页结束监控时继续查看刚保存的决策, 避免页面跳回概览后丢失核对位置.
  if (!live || tab === 'history') await navigate(tab === 'decisions' ? 'decisions' : 'overview');
  else render(true);
}

/** 获取设备列表, 选择已保存的设备或第一台已授权手机. */
async function refreshDevices() {
  notice = '';
  $('refresh').classList.add('spin');
  try {
    const devices = await api('devices');
    const saved = status.target?.serial || $('device').value || localStorage.getItem('monitor.device');
    const select = $('device');
    select.replaceChildren();
    for (const item of devices) {
      const suffix = item.status === 'device' ? '' : item.status === 'unauthorized' ? ' · 请在手机授权' : ' · 离线';
      const option = new Option(`${item.model} · ${item.serial}${suffix}`, item.serial);
      option.disabled = item.status !== 'device';
      select.add(option);
    }
    const usable = devices.filter(d => d.status === 'device');
    if (!usable.length) {
      select.add(new Option('未连接设备', ''), 0);
      select.value = '';
      notice = devices.length ? '请在手机上允许 USB 调试后刷新设备.' : '';
    } else {
      select.value = usable.find(d => d.serial === saved)?.serial || usable[0].serial;
    }
    if (status.active && status.target && select.value !== status.target.serial) {
      select.add(new Option(status.target.model + ' · 断开', status.target.serial));
      select.value = status.target.serial;
    }
    await loadApps();
  } catch (error) {
    apps = [];
    $('package').value = status.target?.package || '';
    $('device').replaceChildren(new Option('ADB 不可用', ''));
    notice = error.message;
  } finally {
    $('refresh').classList.remove('spin');
    controls();
  }
}

/** 读取选中设备的应用清单, 优先显示具有 AdsTracking 记录的包. */
async function loadApps() {
  const serial = target().serial;
  const current = ++packageRequest;
  apps = [];
  $('package').value = status.target?.package || '';
  closeApps();
  controls();
  if (!serial) return;
  localStorage.setItem('monitor.device', serial);
  try {
    const result = await api('packages?serial=' + encodeURIComponent(serial));
    if (current !== packageRequest) return;
    apps = result;
    const saved = localStorage.getItem('monitor.package.' + serial);
    const preferred = apps.find(app => app.package === saved) || apps.find(app => app.has_data);
    if (status.target) $('package').value = status.target.package;
    else if (!$('package').value) $('package').value = preferred?.package || '';
    if (!$('appList').hidden) showApps(target().package);
    notice = '';
  } catch (error) {
    notice = error.message;
  }
  controls();
}

/** 按 query 过滤包名列表, 用原始索引绑定选择操作, 无需录入游戏工程路径. */
function showApps(query = '') {
  if (status.active || busy) return;
  const results = apps.map((item, index) => ({...item, index})).filter(item => item.package.toLowerCase().includes(query.toLowerCase()));
  $('appList').innerHTML = results.map(item => `<button type="button" role="option" data-app="${item.index}">
    <span>${esc(item.package)}</span>${item.has_data ? pill('有明细目录', 'quiet') : ''}</button>`).join('') ||
    '<span class="hint">未找到匹配应用, 可直接填写完整包名.</span>';
  focusIndex = -1;
  $('appList').hidden = false;
  $('package').setAttribute('aria-expanded', 'true');
}

/** 关闭包名选择框并清除键盘选中项. */
function closeApps() {
  $('appList').hidden = true;
  $('package').setAttribute('aria-expanded', 'false');
  focusIndex = -1;
}

/** 根据索引 index 选择当前设备的一款游戏. */
function chooseApp(index) {
  if (apps[index]) $('package').value = apps[index].package;
  const field = $('package');
  field.setSelectionRange(field.value.length, field.value.length);
  closeApps();
  controls();
}

/** 轮询轻量状态, 仅在数据版本改变时传输完整会话. */
async function poll() {
  if (polling || busy) return;
  polling = true;
  try {
    const result = await api('status');
    if (busy) return;
    const previous = status;
    status = result;
    $('service').textContent = '本地服务已连接';
    $('service').parentElement.classList.remove('offline');
    if (status.active && (previous.target?.package !== status.target?.package || previous.target?.serial !== status.target?.serial)) {
      await refreshDevices();
    }
    const key = status.id + ':' + status.revision;
    if (previous.active && !status.active) {
      // 另一窗口停止后转到最终归档, 正在查看的其他历史不受影响.
      if (tab === 'history') await navigate('history');
      else if (follow) await loadSession(status.saved, false);
      sessionLine();
    } else if (follow && status.active && key !== lastRevision && tab !== 'history') {
      await loadSession(status.id, true);
      lastRevision = key;
    }
    controls();
  } catch (error) {
    $('service').textContent = '本地服务已断开';
    $('service').parentElement.classList.add('offline');
    $('mode').textContent = '服务断开';
    $('mode').className = 'pill bad';
  } finally {
    polling = false;
  }
}

/** 执行指令 action, 开始、停止和读取设备历史不会修改游戏的埋点配置. */
async function run(action) {
  if (busy) return;
  closeApps();
  if (action === 'import') {
    pauseReplay();
    selectFiles([]);
    $('importPackage').value = '';
    $('files').value = '';
    $('importDialog').showModal();
    return;
  }
  if (action === 'help') {
    $('guide').showModal();
    return;
  }
  busy = true;
  notice = '';
  controls();
  try {
    const app = target();
    if (action === 'start' && !status.active) {
      $('start').textContent = '连接中…';
      ++requestNo;
      status = await api('start', app);
      localStorage.setItem('monitor.package.' + app.serial, app.package);
      follow = true;
      view = null;
      lastRevision = '';
      await navigate(tab === 'decisions' ? 'decisions' : 'overview');
    } else if (action === 'start') {
      $('start').textContent = '正在保存…';
      $('notice').textContent = '正在收取最后一批记录. 近期广告回调可能需要等待 SDK 写入分卷.';
      $('notice').hidden = false;
      $('notice').classList.remove('error');
      status = await api('stop', {});
      if (status.saved) {
        await loadSession(status.saved, false);
        notify('已停止监控, 报告已保存到本地');
      } else {
        await loadSession('', false);
        notify('已停止, 本次没有可归档的记录');
      }
    } else if (action === 'restart') {
      status = await api('restart', app);
      follow = true;
      lastRevision = '';
      await navigate(tab === 'decisions' ? 'decisions' : 'overview');
      notify('已请求重新启动目标应用');
    } else if (action === 'deviceHistory') {
      $('deviceHistory').classList.add('spin');
      const data = await api('device-history', app);
      localStorage.setItem('monitor.package.' + app.serial, app.package);
      await loadSession(data[0].id, false);
      notify(`读取到 ${data.length} 个会话, 已打开最新记录`);
    } else if (action === 'directory') {
      await api('folder', {});
    } else if (action === 'history') {
      await navigate('history');
    } else if (action === 'follow') {
      follow = true;
      await loadSession(status.id, true);
    }
  } catch (error) {
    notice = error.message;
  } finally {
    busy = false;
    $('deviceHistory').classList.remove('spin');
    controls();
    sessionLine();
  }
}

/** 校验浏览器选择的 files, 返回可见的导入文件名和体积. */
function selectFiles(files) {
  pendingFiles = Array.from(files);
  const size = pendingFiles.reduce((sum, file) => sum + file.size, 0);
  const message = pendingFiles.length > 128 ? '一次最多选择 128 个文件.' :
    pendingFiles.some(file => !/\.(jsonl|log|txt|json)$/i.test(file.name)) ? '请使用 JSONL、LOG、TXT 或观测台导出的 JSON 文件.' :
    size > 24 * 1024 * 1024 ? '一次最多选择 24 MiB 的文件, 请分批导入.' : '';
  $('confirmImport').disabled = !pendingFiles.length || Boolean(message);
  $('importError').textContent = message;
  $('importError').hidden = !message;
  $('filelist').textContent = pendingFiles.map(file => file.name).join('、');
}

/** 读取 file 的实际字节与 BOM, 支持 Windows 控制台重定向日志, 返回文件名和解码后的内容. */
async function readLog(file) {
  const bytes = new Uint8Array(await file.arrayBuffer());
  const encoding = bytes[0] === 255 && bytes[1] === 254 ? 'utf-16le' :
    bytes[0] === 254 && bytes[1] === 255 ? 'utf-16be' : 'utf-8';
  return {name: file.name, content: new TextDecoder(encoding).decode(bytes)};
}

// 导入只接收用户选中的内容. 文件路径不会作为服务端读取任意文件的指令.
$('files').addEventListener('change', event => selectFiles(event.target.files));
$('dropzone').addEventListener('dragover', event => event.preventDefault());
$('dropzone').addEventListener('drop', event => {
  event.preventDefault();
  selectFiles(event.dataTransfer.files);
});
$('importForm').addEventListener('submit', async event => {
  event.preventDefault();
  if (!pendingFiles.length || busy) return;
  busy = true;
  $('confirmImport').disabled = true;
  $('confirmImport').textContent = '导入中…';
  try {
    const files = await Promise.all(pendingFiles.map(readLog));
    const result = await api('import', {files, package: $('importPackage').value.trim()});
    await loadSession(result[0].id, false);
    notice = '';
    $('importDialog').close();
    selectFiles([]);
    const skipped = result.reduce((total, item) => total + item.invalid, 0) + (result[0].unassigned || 0);
    notify(`已导入 ${result.length} 个会话${skipped ? ', 跳过 ' + skipped + ' 条无效记录' : ''}`);
  } catch (error) {
    $('importError').hidden = false;
    $('importError').textContent = error.message;
  } finally {
    busy = false;
    $('confirmImport').disabled = false;
    $('confirmImport').textContent = '导入并查看';
    controls();
  }
});

// 加载固定图标、左侧导航和目标选择行为. 动态内容使用事件委托保留焦点.
for (const node of document.querySelectorAll('[data-icon]')) node.insertAdjacentHTML('afterbegin', icon(node.dataset.icon));
$('nav').innerHTML = Object.entries(pages).map(([name, [caption, glyph]]) =>
  `${name === 'history' ? '<hr>' : ''}<button data-go="${name}" title="${caption}" aria-label="${caption}">${icon(glyph, 19)}${caption}</button>`).join('');
for (const id of ['start', 'restart', 'deviceHistory', 'help', 'directory', 'import']) $(id).onclick = () => run(id);
$('refresh').onclick = refreshDevices;
$('device').onchange = loadApps;
$('package').onfocus = () => { $('package').select(); showApps(); };
$('package').oninput = () => { showApps(target().package); controls(); };
$('package').onkeydown = event => {
  if (['ArrowDown', 'ArrowUp'].includes(event.key) && $('appList').hidden) showApps();
  const options = $('appList').querySelectorAll('button');
  if (event.key === 'Escape') closeApps();
  if (event.key === 'Enter' && options[focusIndex]) chooseApp(Number(options[focusIndex].dataset.app));
  if (!['ArrowDown', 'ArrowUp'].includes(event.key) || !options.length) return;
  event.preventDefault();
  focusIndex = Math.max(0, Math.min(options.length - 1, focusIndex + (event.key === 'ArrowDown' ? 1 : -1)));
  options.forEach((option, index) => option.classList.toggle('focused', index === focusIndex));
  options[focusIndex].scrollIntoView({block: 'nearest'});
};
$('appToggle').onclick = () => $('appList').hidden ? showApps() : closeApps();
$('download').onclick = () => {
  $('exportMenu').hidden = !$('exportMenu').hidden;
  $('download').setAttribute('aria-expanded', String(!$('exportMenu').hidden));
  for (const link of $('exportMenu').querySelectorAll('a')) {
    const kind = link.dataset.kind;
    link.hidden = (kind === 'events' || kind === 'logs') && !view[kind].length;
    link.href = `/api/export?id=${view.meta.id}&kind=${kind}`;
  }
};

// 列表筛选只影响可见结果, 保持报告与总指标覆盖完整会话.
$('board').oninput = event => {
  const attr = {search: 'query', filterFormat: 'format', filterStatus: 'status'}[event.target.id];
  if (!attr) return;
  filter[attr] = event.target.value;
  filter.page = 1;
  renderList();
};
document.addEventListener('keydown', event => {
  if (event.key === 'Escape') {
    closeApps();
    $('exportMenu').hidden = true;
    $('download').setAttribute('aria-expanded', 'false');
  }
  if (['Enter', ' '].includes(event.key) && event.target.matches('tr[tabindex]')) {
    event.preventDefault();
    event.target.click();
  }
});
document.addEventListener('click', async event => {
  const node = event.target;
  if (!node.closest('.app-field')) closeApps();
  if (!node.closest('#download')) {
    $('exportMenu').hidden = true;
    $('download').setAttribute('aria-expanded', 'false');
  }
  if (node.closest('[data-close]')) node.closest('dialog').close();
  if (node.matches('dialog')) {
    const rect = node.getBoundingClientRect();
    if (event.clientX < rect.left || event.clientX > rect.right || event.clientY < rect.top || event.clientY > rect.bottom) node.close();
  }
  const button = node.closest('button, tr[tabindex]');
  if (!button || button.closest('#drawer')) return;
  const data = button.dataset;
  try {
    if (data.go) await navigate(data.go, {format: data.format || ''});
    else if (data.action) await run(data.action);
    else if (data.app != null) chooseApp(Number(data.app));
    else if (data.stream) await navigate('events', {stream: data.stream});
    else if (data.event != null) inspect(view, Number(data.event));
    else if (data.log != null) inspect(view, Number(data.log), true);
    else if (data.history) await loadSession(data.history, data.history === status.id && status.active);
    else if (data.point) inspectPoint(view, data.point);
    else if (data.page) {
      filter.page += Number(data.page);
      renderList();
      document.querySelector('.listing').scrollIntoView({block: 'start'});
    }
  } catch (error) {
    notify(error.message);
  }
});

/** 恢复当前活动会话或上次打开的记录. 连接设备本身不会启动游戏. */
async function boot() {
  render();
  try {
    const [info, state, history] = await Promise.all([api('info'), api('status'), api('history')]);
    status = state;
    records = history;
    $('paths').textContent = `ADB　${info.adb || '未找到'}\n日志　${status.root}`;
    $('directory').title = status.root;
    $('service').textContent = '本地服务已连接';
    // 决策链接可以锁定一份已有的回放. 查看回放时继续采集当前目标, 绝不拿别的会话填补空白.
    const query = new URLSearchParams(location.search);
    const requested = query.get('session');
    const previous = localStorage.getItem('monitor.session');
    const fallback = status.active ? status.id : (history.find(item => item.id === previous) || history[0])?.id;
    const first = requested || fallback;
    follow = !requested || requested === status.id;
    if (first) await loadSession(first, status.active && follow);

    // 游戏尚未启动时也保留选档页, 首批分卷到达后在原页刷新.
    if (query.get('page') === 'decisions') await navigate('decisions');
    if (info.adb || status.active) {
      await refreshDevices();
    } else {
      $('device').replaceChildren(new Option('未安装 ADB, 可离线导入', ''));
    }
    render();
  } catch (error) {
    notice = error.message;
    controls();
  }
  setInterval(poll, 1800);
}
boot();
