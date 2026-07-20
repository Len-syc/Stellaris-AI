(() => {
  const root = document.querySelector('#app');
  const bridge = window.SaveBridge;
  let state = null;
  let isBusy = false;
  let error = '';
  let searchTimer = 0;

  const el = (tag, className, text) => {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = text;
    return node;
  };
  const button = (text, action, className = 'button', disabled = false) => {
    const node = el('button', className, text);
    node.type = 'button'; node.disabled = disabled || isBusy;
    node.addEventListener('click', () => bridge.send(action));
    return node;
  };
  const actionButton = (text, type, payload, className, disabled) => {
    const node = el('button', className || 'button', text);
    node.type = 'button'; node.disabled = Boolean(disabled) || isBusy;
    node.addEventListener('click', () => bridge.send(type, payload || {}));
    return node;
  };
  const divider = () => el('div', 'divider');
  const statusTone = value => value?.includes('已绑定') || value?.includes('已就绪') ? 'good' : value?.includes('不匹配') || value?.includes('不可用') ? 'danger' : 'muted';

  function render() {
    root.replaceChildren();
    if (!state) {
      root.append(el('section', 'loading', '正在连接本地存档管理…'));
      return;
    }

    const page = el('div', 'page');
    page.append(renderHero(), renderWorkspace());
    if (state.pendingActivation) page.append(renderConfirmation());
    root.append(page);
  }

  function renderHero() {
    const hero = el('header', 'hero');
    const eyebrow = el('div', 'eyebrow');
    eyebrow.append(el('span', 'signal'), el('span', '', 'SAVE OPERATIONS'));
    const title = el('h1', '', state.title);
    const summary = el('p', 'hero-copy', state.status);
    const meta = el('div', 'hero-meta');
    meta.append(el('span', 'meta-label', '本地档案根目录'));
    const path = el('code', 'path', state.saveGamesRoot || '尚未配置');
    meta.append(path);
    hero.append(eyebrow, title, summary, meta);
    const command = el('div', 'hero-command');
    command.append(actionButton(state.isRefreshing ? '正在刷新…' : '刷新档案', 'save.refresh', {}, 'button button-primary', state.isRefreshing));
    hero.append(command);
    return hero;
  }

  function renderWorkspace() {
    const workspace = el('section', 'workspace');
    const rail = el('aside', 'archive-rail');
    const header = el('div', 'section-header');
    const heading = el('div');
    heading.append(el('div', 'section-kicker', 'ARCHIVE INDEX'), el('h2', '', '存档档案'));
    header.append(heading, el('span', 'count', `${state.profiles.length} 个档案`));
    rail.append(header, renderFilters(), renderProfiles());

    const detail = el('section', 'detail-panel');
    detail.append(renderDetail());
    workspace.append(rail, detail);
    return workspace;
  }

  function renderFilters() {
    const filters = el('div', 'filters');
    const input = el('input', 'search-input');
    input.type = 'search'; input.placeholder = '筛选存档名称'; input.value = state.searchText || '';
    input.setAttribute('aria-label', '筛选存档名称');
    input.addEventListener('input', event => {
      clearTimeout(searchTimer);
      searchTimer = setTimeout(() => bridge.send('save.search', { search: event.target.value }), 180);
    });
    const select = el('select', 'sort-select');
    select.setAttribute('aria-label', '存档排序');
    (state.sortModes || []).forEach(mode => {
      const option = el('option', '', mode); option.value = mode; option.selected = mode === state.sortMode; select.append(option);
    });
    select.addEventListener('change', event => bridge.send('save.sort', { sortMode: event.target.value }));
    filters.append(input, select);
    return filters;
  }

  function renderProfiles() {
    const list = el('div', 'profile-list');
    if (!state.profiles.length) {
      list.append(el('div', 'empty-list', '此目录中还没有可用存档。请检查根目录后刷新。'));
      return list;
    }
    state.profiles.forEach(profile => {
      const card = el('button', `profile-card${state.selectedProfile?.id === profile.id ? ' selected' : ''}`);
      card.type = 'button'; card.disabled = isBusy;
      card.addEventListener('click', () => bridge.send('save.selectProfile', { profileId: profile.id }));
      const top = el('div', 'profile-top');
      top.append(el('strong', '', profile.name));
      if (profile.isActive) top.append(el('span', 'active-badge', '当前'));
      const data = el('div', 'profile-data');
      data.append(el('span', '', profile.gameDate || '未读取游戏日期'), el('span', '', `${profile.snapshotCount} 快照`));
      card.append(top);
      if (profile.id !== profile.name) card.append(el('code', 'profile-id', profile.id));
      card.append(data, el('span', `binding ${statusTone(profile.bindingStatus)}`, profile.bindingStatus));
      if (profile.error) card.append(el('span', 'card-error', profile.error));
      list.append(card);
    });
    return list;
  }

  function renderDetail() {
    const selected = state.selectedProfile;
    if (!selected) {
      const empty = el('div', 'detail-empty');
      empty.append(el('span', 'empty-mark', '◇'), el('h2', '', '选择一个存档'), el('p', '', '从左侧档案中选择存档，即可查看快照、绑定与解析操作。'), renderRootControls());
      return empty;
    }

    const content = el('div', 'detail-content');
    const heading = el('div', 'detail-heading');
    const name = el('div');
    name.append(el('div', 'section-kicker', selected.isActive ? 'ACTIVE CAMPAIGN' : 'SAVE DOSSIER'), el('h2', '', selected.name));
    if (selected.id !== selected.name) name.append(el('code', 'profile-id detail-profile-id', selected.id));
    heading.append(name, el('span', `binding ${statusTone(selected.bindingStatus)}`, selected.bindingStatus));
    content.append(heading, divider(), renderFacts(selected), renderPrimaryActions(selected), divider(), renderTimeline(selected), divider(), renderRootControls());
    return content;
  }

  function renderFacts(selected) {
    const facts = el('div', 'facts');
    const entries = [
      ['保存点', selected.latestSaveName || '未发现 .sav'], ['游戏日期', selected.latestGameDate || '未读取'],
      ['存档文件', `${selected.saveFileCount}`], ['遥测快照', `${selected.snapshotCount}`]
    ];
    entries.forEach(([label, value]) => { const fact = el('div', 'fact'); fact.append(el('span', '', label), el('strong', '', value)); facts.append(fact); });
    const diagnosis = el('div', 'diagnosis', selected.previewStatus);
    facts.append(diagnosis);
    return facts;
  }

  function renderPrimaryActions(selected) {
    const actions = el('div', 'actions');
    if (!selected.isActive) actions.append(actionButton('设为当前存档', 'save.requestActivation', {}, 'button button-primary'));
    actions.append(actionButton('同步 game.log', 'save.syncLog', {}, 'button', !selected.canSyncLog));
    actions.append(actionButton('重新解析存档', 'save.reparse', {}, 'button', !selected.canReparse));
    actions.append(actionButton('确认战役绑定', 'save.confirmCampaignBinding', {}, 'button', !selected.canConfirmCampaignBinding));
    const more = el('div', 'directory-actions');
    [['打开存档文件夹', 'save'], ['快照目录', 'snapshots'], ['解析报告', 'reports']].forEach(([label, target]) => more.append(actionButton(label, 'save.openDirectory', { target }, 'text-button')));
    actions.append(more);
    return actions;
  }

  function renderTimeline(selected) {
    const block = el('section', 'timeline');
    block.append(el('div', 'section-kicker', 'RECENT ARTIFACTS'), el('h3', '', '最近记录'));
    if (!selected.timeline.length) { block.append(el('p', 'muted', '尚未记录保存点或快照。')); return block; }
    selected.timeline.forEach(item => {
      const row = el('div', 'timeline-row');
      row.append(el('span', item.isSnapshot ? 'timeline-dot snapshot' : 'timeline-dot'), el('code', '', item.date), el('span', 'timeline-kind', item.kind), el('span', 'timeline-detail', item.detail));
      block.append(row);
    });
    return block;
  }

  function renderRootControls() {
    const block = el('section', 'root-controls');
    block.append(el('div', 'section-kicker', 'SAVE ROOT'), el('h3', '', '存档根目录'));
    const form = el('div', 'root-form');
    const input = el('input', 'root-input'); input.value = state.saveGamesRoot || ''; input.setAttribute('aria-label', '存档根目录');
    input.addEventListener('change', event => bridge.send('save.setRoot', { root: event.target.value }));
    form.append(input, actionButton('浏览', 'save.browseRoot', {}, 'button'), actionButton('应用目录', 'save.applyRoot', {}, 'button button-primary'));
    block.append(form, actionButton('在资源管理器中打开根目录', 'save.openDirectory', { target: 'root' }, 'text-button'));
    return block;
  }

  function renderConfirmation() {
    const overlay = el('div', 'modal-backdrop');
    const modal = el('section', 'modal');
    modal.setAttribute('role', 'dialog'); modal.setAttribute('aria-modal', 'true');
    modal.append(el('div', 'section-kicker', 'CONFIRM PROFILE SWITCH'), el('h2', '', '切换当前存档？'), el('p', '', `将“${state.pendingActivation.profileName}”设为当前存档，并请求新的完整快照。`));
    const actions = el('div', 'modal-actions');
    actions.append(actionButton('取消', 'save.cancelActivation', {}, 'button'), actionButton('确认切换', 'save.confirmActivation', {}, 'button button-primary'));
    modal.append(actions); overlay.append(modal); return overlay;
  }

  bridge.onMessage(message => {
    if (message?.v !== 1) return;
    if (message.type === 'save.state') { state = message.payload; error = ''; render(); }
    if (message.type === 'save.busy') { isBusy = Boolean(message.payload?.isBusy); render(); }
    if (message.type === 'save.error') { error = message.error || '操作未完成。'; if (state) { state = { ...state, status: error }; render(); } }
  });
  bridge.send('save.ready');
})();
