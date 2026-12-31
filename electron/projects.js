// Project files and their media on disk: save in place, the Recent list, finding media again.
// Same behaviour and messages as desktop/Program.cs, so the page doesn't care which app it is in.
const { app, ipcMain } = require('electron');
const fs = require('fs'), path = require('path');

const MAX = 10;
const MEDIA = new Set(['.mp4', '.m4v', '.mov', '.webm', '.mkv', '.ogv', '.avi', '.mp3', '.wav', '.ogg', '.oga', '.m4a', '.aac', '.flac', '.opus', '.weba', '.png', '.jpg', '.jpeg', '.gif', '.webp', '.bmp', '.avif', '.svg']);
const known = new Set(); // projects opened or saved in this session
let projectDir = null, wc = null;

const listFile = () => path.join(app.getPath('userData'), 'recent.json');
function recents() { try { const l = JSON.parse(fs.readFileSync(listFile(), 'utf8')); return Array.isArray(l) ? l.filter(p => typeof p === 'string') : []; } catch { return []; } }
function store(l) { try { fs.writeFileSync(listFile(), JSON.stringify(l.slice(0, MAX))); } catch (e) { console.error('recent list not saved:', e.message); } }
const isFile = async p => { try { return (await fs.promises.stat(p)).isFile(); } catch { return false; } };
const send = m => { if (wc && !wc.isDestroyed()) wc.send('host', m); };

// tells the page which file its project lives in, so saving goes back there
function projectAt(file, type) {
  known.add(file); projectDir = path.dirname(file); store([file, ...recents().filter(p => p !== file)]);
  send({ type, path: file });
}
function save(file, json) {
  let tmp = null;
  try { // only over project files the user has opened or saved: the page can't pick any other path
    if (!known.has(file) && !recents().includes(file)) throw new Error("this project's file isn't known any more.");
    let to = file, mode; // write through a link rather than replacing it
    try { to = fs.realpathSync(file); mode = fs.statSync(to).mode; } catch { }
    if (mode !== undefined) try { fs.accessSync(to, fs.constants.W_OK); } catch { throw new Error('the file is read-only.'); } // a rename would go over it regardless
    tmp = to + '.tmp'; // written beside it first, so a failure can't leave half a project
    fs.writeFileSync(tmp, json, mode === undefined ? undefined : { mode }); fs.renameSync(tmp, to);
    projectAt(file, 'saved');
  } catch (e) {
    if (tmp) try { fs.unlinkSync(tmp); } catch { }
    const why = { ENOENT: "its folder isn't there any more.", EACCES: 'no permission to write there.', EPERM: 'no permission to write there.', ENOSPC: 'the disk is full.', EROFS: 'the disk is read-only.' }[e.code];
    send({ type: 'saveFailed', msg: why || e.message });
  }
}

// Gives the page real, disk-backed Files (footage can be huge, so never copies): they are set on a file
// input the page made for this, the way a file picker would. One at a time, the debugger is shared.
let queue = Promise.resolve(), seq = 0;
function giveFiles(paths, message) {
  queue = queue.then(async () => {
    const id = 'f' + (++seq), dbg = wc.debugger, mine = !dbg.isAttached();
    if (paths.length) {
      if (mine) dbg.attach('1.3');
      try {
        const r = await dbg.sendCommand('Runtime.evaluate', { expression: `hostInput(${JSON.stringify(id)})` });
        if (!r.result.objectId) throw new Error('no file input');
        await dbg.sendCommand('DOM.setFileInputFiles', { files: paths, objectId: r.result.objectId });
      } finally { if (mine) try { dbg.detach(); } catch { } }
    }
    send({ ...message, input: paths.length ? id : null });
  }).catch(e => console.error('files not handed over:', e.message));
  return queue;
}

// a project may come from someone else, so its paths aren't trusted: media files at full local paths only
const usable = async p => typeof p === 'string' && path.isAbsolute(p) && !/^(\\\\|\/\/)/.test(p) && MEDIA.has(path.extname(p).toLowerCase()) && isFile(p);
async function relink({ items, dir }) {
  const dirs = [dir, projectDir], hits = new Map();
  for (const w of items) if (await usable(w.path)) { hits.set(w.id, w.path); dirs.push(path.dirname(w.path)); }
  for (const w of items) {
    if (hits.has(w.id) || !w.name) continue;
    for (const d of new Set(dirs.filter(Boolean))) {
      const p = path.join(d, path.basename(String(w.name)));
      if (await usable(p) && (await fs.promises.stat(p)).size === w.size) { hits.set(w.id, p); break; }
    }
  }
  const found = [...hits];
  await giveFiles(found.map(f => f[1]), { type: 'relink', items: found.map(([id, p]) => ({ id, path: p })), onLoad: !dir });
}
async function sendRecents() {
  const l = recents(), there = await Promise.all(l.map(isFile));
  send({ type: 'recents', list: l.filter((p, i) => there[i]).map(p => ({ path: p, name: path.basename(p), dir: path.dirname(p) })) });
}

function wire(webContents) {
  wc = webContents;
}
ipcMain.on('host', (e, m) => {
  if (e.sender !== wc || e.senderFrame !== wc.mainFrame || !m) return;
  if (m.type === 'save') save(String(m.path), String(m.json));
  else if (m.type === 'recents') sendRecents();
  else if (m.type === 'forget') { store(recents().filter(p => p !== m.path)); sendRecents(); }
  else if (m.type === 'forgetAll') store([]);
  else if (m.type === 'openRecent') { // only files already on the list
    if (recents().includes(m.path)) giveFiles([m.path], { type: 'open', files: [{ name: path.basename(m.path), path: m.path }] });
  } else if (m.type === 'opened') { if (m.path) projectAt(m.path, 'project'); }
  else if (m.type === 'path') { if (m.path) send({ type: 'path', id: m.id, path: m.path }); } // empty for sounds made in the app
  else if (m.type === 'relink' && Array.isArray(m.items)) relink(m).catch(err => console.error('relink failed:', err));
});
module.exports = { wire, projectAt, projectDir: () => projectDir };
