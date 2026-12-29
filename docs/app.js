'use strict';

const header = document.querySelector('.site-header');
const menu = document.querySelector('.menu-toggle');
const nav = document.querySelector('.nav-links');

function closeMenu() {
  menu.setAttribute('aria-expanded', 'false');
  menu.setAttribute('aria-label', '打开导航');
  nav.classList.remove('open');
}
menu.addEventListener('click', () => {
  const open = menu.getAttribute('aria-expanded') !== 'true';
  menu.setAttribute('aria-expanded', String(open));
  menu.setAttribute('aria-label', open ? '关闭导航' : '打开导航');
  nav.classList.toggle('open', open);
});
nav.addEventListener('click', event => { if (event.target.closest('a')) closeMenu(); });
document.addEventListener('keydown', event => {
  if (event.key === 'Escape' && menu.getAttribute('aria-expanded') === 'true') { closeMenu(); menu.focus(); }
});
document.addEventListener('click', event => { if (!event.target.closest('.nav')) closeMenu(); });
window.matchMedia('(min-width: 601px)').addEventListener('change', closeMenu);
function updateHeader() { header.classList.toggle('scrolled', window.scrollY > 8); }
window.addEventListener('scroll', updateHeader, { passive: true });
updateHeader();

const tabs = [...document.querySelectorAll('[data-demo]')];
const headings = { overview: '每日概览', timeline: '文件时间线', health: '采集健康' };
function selectTab(tab, focus = false) {
  for (const item of tabs) {
    const selected = item === tab;
    item.setAttribute('aria-selected', String(selected));
    item.tabIndex = selected ? 0 : -1;
    document.getElementById(item.getAttribute('aria-controls')).hidden = !selected;
  }
  document.getElementById('demo-heading').textContent = headings[tab.dataset.demo];
  if (focus) tab.focus();
}
tabs.forEach((tab, index) => {
  tab.addEventListener('click', () => selectTab(tab));
  tab.addEventListener('keydown', event => {
    let next;
    if (event.key === 'ArrowRight') next = (index + 1) % tabs.length;
    if (event.key === 'ArrowLeft') next = (index + tabs.length - 1) % tabs.length;
    if (event.key === 'Home') next = 0;
    if (event.key === 'End') next = tabs.length - 1;
    if (next !== undefined) { event.preventDefault(); selectTab(tabs[next], true); }
  });
});

// Fictional examples only. This page never connects to a local collector.
const demoFiles = [
  { path: 'C:\\Users\\Demo\\AppData\\Local\\Agent\\session.log', attribution: '进程祖先命中 Codex', created: '今天 14:20:03', size: '64 KiB' },
  { path: 'C:\\Users\\Demo\\AppData\\Local\\Agent\\cache.json', attribution: '进程祖先命中 DeepSeek Harness', created: '今天 14:18:25', size: '8 KiB' },
  { path: 'C:\\Users\\Demo\\AppData\\Local\\Temp\\result.tmp', attribution: '进程祖先命中 Codex', created: '今天 14:30:16', size: '4 KiB' }
];
const fileButtons = [...document.querySelectorAll('[data-file]')];
fileButtons.forEach(button => button.addEventListener('click', () => {
  const file = demoFiles[Number(button.dataset.file)];
  for (const item of fileButtons) {
    item.classList.toggle('selected', item === button);
    item.setAttribute('aria-pressed', String(item === button));
  }
  document.getElementById('demo-path').textContent = file.path;
  document.getElementById('demo-attribution').textContent = file.attribution;
  document.getElementById('demo-created').textContent = file.created;
  document.getElementById('demo-size').textContent = file.size;
}));
