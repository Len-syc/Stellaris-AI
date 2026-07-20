import { DashboardBridge } from './bridge.js';

const root = document.querySelector('#dashboard');
const dialog = document.querySelector('#priority-dialog');
let currentState = null;
let isBusy = false;
let lastError = '';

const bridge = new DashboardBridge(handleMessage);

function handleMessage(message) {
  if (!message || message.v !== 1) return;
  if (message.type === 'dashboard.state') {
    currentState = message.payload;
    lastError = '';
    render();
  } else if (message.type === 'dashboard.busy') {
    isBusy = Boolean(message.payload?.isBusy);
    render();
  } else if (message.type === 'dashboard.error') {
    lastError = message.error || '仪表盘操作失败。';
    render();
  }
}

function escape(value) {
  return String(value ?? '').replace(/[&<>'"]/g, character => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', "'": '&#39;', '"': '&quot;' })[character]);
}

function severityClass(value) {
  return value === 'Risk' || value === '紧急' ? 'risk' : value === 'Watch' || value === '关注' || value === '观察' ? 'watch' : 'normal';
}

function emptyPanel(message) {
  return `<p class="empty">${escape(message)}</p>`;
}

function renderPriorities(priorities) {
  if (!priorities.length) return emptyPanel('当前已导出的真实数据未触发运营规则。');
  return `<div class="priority-grid">${priorities.map(item => `
    <button class="priority-card ${severityClass(item.severity)}" data-priority-id="${escape(item.id)}" type="button">
      <span class="priority-number">${escape(item.number)}</span>
      <span class="priority-copy"><strong>${escape(item.title)}</strong><small>${escape(item.entity)} · ${escape(item.detail)}</small></span>
      <span class="priority-timing">${escape(item.timing)}</span>
    </button>`).join('')}</div>`;
}

function renderSupply(state) {
  const options = state.options;
  const nodes = state.supplyNodes || [];
  return `<section class="panel supply-panel" aria-labelledby="supply-title">
    <div class="panel-heading"><div><p class="eyebrow">当前战役 · 数据链路</p><h2 id="supply-title">帝国供给链</h2></div>
      <div class="controls">
        <label><span class="sr-only">供应链范围</span><select data-control="supply-mode">${options.supplyModes.map(mode => `<option value="${escape(mode)}"${mode === options.supplyMode ? ' selected' : ''}>${escape(mode)}</option>`).join('')}</select></label>
        <label class="toggle"><input type="checkbox" data-control="bottlenecks"${options.bottlenecksOnly ? ' checked' : ''}><span>仅看瓶颈</span></label>
      </div>
    </div>
    ${nodes.length ? `<ol class="supply-flow">${nodes.map(node => `<li class="supply-node ${severityClass(node.severity)}"><span class="stage">${escape(node.stage)}</span><strong>${escape(node.name)}</strong><b>${escape(node.metric)}</b><small>${escape(node.detail)} · ${escape(node.source)} · ${escape(node.gameDate)}</small></li>`).join('')}</ol>` : emptyPanel('当前筛选条件下没有可展示的真实供应链实体。')}
  </section>`;
}

function renderChart(chart) {
  const series = chart.series || [];
  const visible = series.filter(item => item.isVisible);
  const graph = visible.length ? `<svg class="trend-chart" viewBox="0 0 1000 260" preserveAspectRatio="none" role="img" aria-label="资源月度结余趋势">
    <path class="grid-lines" d="M58 25H976M58 61H976M58 97H976M58 133H976M58 169H976M58 205H976" />
    ${chart.axisLabels.map(label => `<text class="axis-label" x="${label.x}" y="${label.y}">${escape(label.text)}</text>`).join('')}
    ${chart.monthLabels.map(label => `<text class="month-label" x="${label.x}" y="${label.y}">${escape(label.text)}</text>`).join('')}
    ${visible.map((item, index) => `<polyline class="series series-${index % 6} ${item.tone === 'Negative' ? 'negative' : ''}" points="${item.points.map(point => `${point.x},${point.y}`).join(' ')}" />`).join('')}
  </svg>` : emptyPanel('请选择至少一项资源以显示趋势。');
  return `<section class="panel chart-panel" aria-labelledby="chart-title">
    <div class="panel-heading"><div><p class="eyebrow">本地完整快照</p><h2 id="chart-title">资源月度结余</h2><p class="caption">${escape(chart.rangeLabel)}</p></div></div>
    <div class="chart-metrics">${series.map(item => `<label class="resource-metric ${item.tone === 'Negative' ? 'negative' : ''}"><input type="checkbox" data-resource-key="${escape(item.key)}"${item.isVisible ? ' checked' : ''}><span><small>${escape(item.name)}</small><b>${escape(item.value)}</b><em>${escape(item.change)}</em></span></label>`).join('')}</div>
    <div class="chart-frame">${graph}</div>
  </section>`;
}

function renderOperations(state) {
  const agendas = state.agendas || [];
  const timeline = state.timeline || [];
  return `<section class="operations">
    <article class="panel agenda-panel"><div class="panel-heading"><div><p class="eyebrow">完整存档</p><h2>银河共同体议案</h2></div></div>
      ${agendas.length ? `<div class="agenda-list">${agendas.map(item => `<article class="agenda"><div><strong>${escape(item.title)}</strong><small>${escape(item.source)} · ${escape(item.gameDate)}</small></div><span>${escape(item.stage)}</span><dl><div><dt>支持</dt><dd>${escape(item.support)}</dd></div><div><dt>剩余</dt><dd>${escape(item.remaining)}</dd></div><div><dt>影响</dt><dd>${escape(item.impact)}</dd></div><div><dt>立场</dt><dd>${escape(item.position)}</dd></div></dl></article>`).join('')}</div>` : emptyPanel('当前确认的完整存档没有可展示的议案。')}
    </article>
    <article class="panel timeline-panel"><div class="panel-heading"><div><p class="eyebrow">相邻完整快照</p><h2>变更时间轴</h2></div></div>
      ${timeline.length ? `<ol class="timeline">${timeline.map(item => `<li class="${severityClass(item.severity)}"><span></span><div><small>${escape(item.category)}</small><strong>${escape(item.title)}</strong><p>${escape(item.detail)}</p></div></li>`).join('')}</ol>` : emptyPanel('等待相邻完整快照以生成变化记录。')}
    </article>
  </section>`;
}

function render() {
  const state = currentState;
  if (!state) return;
  const context = state.context;
  root.setAttribute('aria-busy', String(isBusy));
  root.innerHTML = `
    <header class="context-bar"><div class="brand"><span class="brand-mark">◈</span><div><strong>${escape(context.brand)}</strong><small>${escape(context.brandSubtitle)}</small></div></div>
      <div class="context-meta"><div><span>实时态势</span><b>${escape(context.liveStatus)}</b></div><div><span>完整存档</span><b>${escape(context.saveStatus)}</b></div></div></header>
    <div class="workspace">
      <section class="hero"><div><p class="eyebrow">帝国指挥中枢</p><h1>${escape(context.pageTitle)}</h1><p class="hero-copy">以本地遥测、确认存档和可解释规则组织当前战役信息。</p></div><div class="cycle"><span>当前周期</span><b>${escape(context.gameDate)}</b><button class="refresh" data-action="refresh" type="button"${isBusy ? ' disabled' : ''}>${isBusy ? '正在刷新…' : '刷新遥测'}</button></div></section>
      ${lastError ? `<p class="error" role="alert">${escape(lastError)}</p>` : ''}
      <section class="panel priority-panel"><div class="panel-heading"><div><p class="eyebrow">确定性运营规则</p><h2>需要关注的事项</h2></div><span class="count">${String((state.priorities || []).length).padStart(2, '0')} 项</span></div>${renderPriorities(state.priorities || [])}</section>
      ${renderSupply(state)}
      ${renderChart(state.resourceChart)}
      ${renderOperations(state)}
      ${state.emptyMessage ? `<p class="status-note">${escape(state.emptyMessage)}</p>` : ''}
    </div>`;
}

root.addEventListener('click', event => {
  const refresh = event.target.closest('[data-action="refresh"]');
  if (refresh) bridge.send('dashboard.refresh');
  const priority = event.target.closest('[data-priority-id]');
  if (priority && currentState) showPriority(priority.dataset.priorityId);
});

root.addEventListener('change', event => {
  const target = event.target;
  if (target.matches('[data-control="supply-mode"], [data-control="bottlenecks"]')) {
    const mode = root.querySelector('[data-control="supply-mode"]').value;
    const bottlenecksOnly = root.querySelector('[data-control="bottlenecks"]').checked;
    bridge.send('dashboard.setSupplyFilter', { mode, bottlenecksOnly });
  }
  if (target.matches('[data-resource-key]')) bridge.send('dashboard.setVisibleSeries', { key: target.dataset.resourceKey, isVisible: target.checked });
});

function showPriority(id) {
  const item = currentState.priorities.find(priority => priority.id === id);
  if (!item) return;
  dialog.innerHTML = `<form method="dialog"><button class="dialog-close" aria-label="关闭">×</button><p class="eyebrow">${escape(item.number)} / ${escape(item.severity)}</p><h2 id="priority-title">${escape(item.title)}</h2><p>${escape(item.detail)}</p><dl class="detail-list"><div><dt>领域</dt><dd>${escape(item.domain)}</dd></div><div><dt>对象</dt><dd>${escape(item.entity)}</dd></div><div><dt>规则时间</dt><dd>${escape(item.timing)}</dd></div></dl></form>`;
  dialog.showModal();
}

bridge.send('dashboard.ready');
