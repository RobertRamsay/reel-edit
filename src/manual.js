/* ============================================================
   built-in manual: the pages are the <section>s of manual.html (a <template> in the page)
   ============================================================ */
const MAN = { pages: [], i: 0, theme: 'dark' };
try { const s = JSON.parse(localStorage.getItem('reeledit.manual') || '{}'); if (s.theme === 'light') MAN.theme = 'light'; MAN.i = s.page | 0; } catch (e) { }
const manOpen = () => !$('#man').hidden;
function manSave() { try { localStorage.setItem('reeledit.manual', JSON.stringify({ theme: MAN.theme, page: MAN.i })); } catch (e) { } }
function openManual(page) {
  if (EXP) return;
  if (UI.playing) pause();
  if (!MAN.pages.length) buildManual();
  $('#toasts').innerHTML = ''; // old messages would sit on top of the page
  $('#man').hidden = false; manTheme(MAN.theme); manGo(page ?? MAN.i);
}
function closeManual() { $('#man').hidden = true; if (document.activeElement) document.activeElement.blur(); }
function buildManual() {
  MAN.pages = [...$('#manualPages').content.querySelectorAll('section')];
  $('#manLogo').src = $('.brand img').src;
  const nav = $('#manNav'); let group = '';
  MAN.pages.forEach((p, i) => {
    if (p.dataset.group !== group) nav.append(h('div', { class: 'mang' }, group = p.dataset.group));
    nav.append(h('button', { onclick: () => manGo(i) }, h('i', {}, String(i + 1).padStart(2, '0')), h('span', {}, p.dataset.title)));
  });
}
function manGo(i) {
  MAN.i = i = clamp(i, 0, MAN.pages.length - 1);
  const p = MAN.pages[i], art = $('#manPage'), go = (j, label) => MAN.pages[j] ? h('button', { onclick: () => manGo(j) }, label < 0 ? '◀ ' + MAN.pages[j].dataset.title : MAN.pages[j].dataset.title + ' ▶') : h('span');
  art.innerHTML = '';
  art.append(h('div', { class: 'mannum' }, String(i + 1).padStart(2, '0')), h('h1', {}, p.dataset.title), document.importNode(p, true), h('div', { class: 'manfoot' }, go(i - 1, -1), h('span', { class: 'dim' }, `${i + 1} / ${MAN.pages.length}`), go(i + 1, 1)));
  const sc = art.querySelector('[data-shortcuts]'); if (sc) sc.append(shortcutList());
  $$('#manNav button').forEach((b, j) => { b.classList.toggle('on', j === i); if (j === i) b.scrollIntoView({ block: 'nearest' }); });
  $('#manScroll').scrollTop = 0; $('#manScroll').focus(); manSave();
}
function manTheme(t) {
  MAN.theme = t; $('#man').classList.toggle('light', t === 'light');
  $('#manSun').classList.toggle('on', t === 'light'); $('#manMoon').classList.toggle('on', t !== 'light'); manSave();
}
// while the manual is open the editor's own shortcuts are off; Space, Page Up/Down and ↑ ↓ scroll the page
function manKey(e) {
  if (e.key === 'Escape' || e.key === 'F1') { e.preventDefault(); closeManual(); }
  else if (!e.ctrlKey && !e.altKey && !e.metaKey && (e.key === 'ArrowLeft' || e.key === 'ArrowRight')) { e.preventDefault(); manGo(MAN.i + (e.key === 'ArrowRight' ? 1 : -1)); }
}
$('#manSun').onclick = () => manTheme('light'); $('#manMoon').onclick = () => manTheme('dark'); $('#manClose').onclick = closeManual;
function openHelpMenu() {
  const r = $('#bHelp').getBoundingClientRect();
  showMenu(r.left, r.bottom + 4, [
    { label: 'Manual', key: 'F1', act: () => openManual() },
    { label: 'Keyboard shortcuts', key: '?', act: openHelp },
    '-', { label: 'Check for updates', act: () => checkUpdates(true) },
    { head: verLine() }]);
}
