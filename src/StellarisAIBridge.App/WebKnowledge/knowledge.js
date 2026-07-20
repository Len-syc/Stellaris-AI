import { KnowledgeBridge } from './bridge.js';

const root = document.querySelector('#knowledge');
let state = null;
let error = '';

const bridge = new KnowledgeBridge(message => {
  if (message?.v !== 1) return;
  if (message.type === 'knowledge.state') {
    state = message.payload;
    error = '';
    render();
  } else if (message.type === 'knowledge.error') {
    error = message.error || '银河档案暂不可用。';
    render();
  }
});

function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function renderModule(module) {
  const card = element('article', 'module-card');
  const cardTop = element('div', 'module-top');
  const mark = element('span', 'module-mark', '⌬');
  mark.setAttribute('aria-hidden', 'true');
  const heading = element('div', 'module-heading');
  heading.append(element('p', 'eyebrow', '本地工具模块'));
  heading.append(element('h2', '', module.name));
  cardTop.append(mark, heading);

  const availability = element('span', `availability ${module.isAvailable ? 'ready' : 'blocked'}`, module.isAvailable ? '就绪' : '不可用');
  cardTop.append(availability);
  card.append(cardTop);
  card.append(element('p', 'module-version', module.version));
  card.append(element('p', 'module-description', module.description));
  card.append(element('p', 'module-status', module.availabilityMessage));

  const button = element('button', 'open-module', '进入科技树');
  button.type = 'button';
  button.disabled = !module.isAvailable;
  button.addEventListener('click', () => bridge.send('knowledge.openTechnologyTree'));
  card.append(button);
  return card;
}

function render() {
  root.replaceChildren();
  root.setAttribute('aria-busy', String(!state));
  if (!state) {
    root.append(element('section', 'loading', error || '正在等待银河档案状态…'));
    return;
  }

  const shell = element('div', 'page-shell');
  const hero = element('header', 'hero');
  const heroCopy = element('div', 'hero-copy');
  heroCopy.append(element('p', 'eyebrow signal', 'GALACTIC CODEX'));
  heroCopy.append(element('h1', '', state.title));
  heroCopy.append(element('p', 'subtitle', state.subtitle));
  hero.append(heroCopy);
  hero.append(element('p', 'hero-status', state.status));
  shell.append(hero);

  if (error) {
    const notice = element('aside', 'notice', error);
    notice.setAttribute('role', 'alert');
    shell.append(notice);
  }

  const section = element('section', 'module-section');
  const sectionHeading = element('div', 'section-heading');
  sectionHeading.append(element('div', '', undefined));
  sectionHeading.firstChild.append(element('p', 'eyebrow', '已接入模块'));
  sectionHeading.firstChild.append(element('h2', '', '本地知识工具'));
  sectionHeading.append(element('p', 'module-count', `${state.modules?.length ?? 0} 个模块`));
  section.append(sectionHeading);

  const grid = element('div', 'module-grid');
  for (const module of state.modules ?? []) grid.append(renderModule(module));
  section.append(grid);
  shell.append(section);

  const note = element('p', 'lazy-note', '科技树内容在点击“进入科技树”后才加载，档案首页不会预读取其页面或数据。');
  shell.append(note);
  root.append(shell);
}

bridge.send('knowledge.ready');
