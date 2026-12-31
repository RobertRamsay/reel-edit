// Reel Edit desktop shell for macOS and Linux (the Windows build is desktop/Program.cs, WebView2).
// It loads the single-file editor in Electron's Chromium, so WebCodecs, proxies and export behave
// the same everywhere, and turns the editor's downloads into a native Save dialog.
const { app, BrowserWindow, Menu, dialog, session, shell } = require('electron');
const path = require('path');
const projects = require('./projects');

app.setName('Reel Edit');
let lastDir = null, win = null;

const KINDS = {
  '.mp4': ['MP4 video', ['mp4']], '.webm': ['WebM video', ['webm']], '.json': ['Reel Edit project', ['json']],
  '.png': ['PNG image', ['png']], '.wav': ['WAV audio', ['wav']], '.m4a': ['M4A audio', ['m4a']], '.mp3': ['MP3 audio', ['mp3']],
};

function createWindow() {
  win = new BrowserWindow({
    width: 1600, height: 950, minWidth: 1000, minHeight: 640, show: false,
    backgroundColor: '#14110d', title: 'Reel Edit', icon: path.join(__dirname, 'icon.png'),
    webPreferences: { autoplayPolicy: 'no-user-gesture-required', backgroundThrottling: false, spellcheck: false, preload: path.join(__dirname, 'preload.js') },
  });
  projects.wire(win.webContents);
  win.webContents.on('will-navigate', e => e.preventDefault()); // the page never leaves the editor
  win.once('ready-to-show', () => win.show());
  win.loadFile(path.join(__dirname, 'ReelEdit.html'));
  win.webContents.setWindowOpenHandler(({ url }) => { if (/^https?:/.test(url)) shell.openExternal(url); return { action: 'deny' }; });
  win.on('closed', () => { win = null; });
}

// downloads (export, project, frame, audio) → native Save dialog; the right extension is added if you leave it off
function wireDownloads() {
  session.defaultSession.on('will-download', (e, item) => {
    const name = item.getFilename(), ext = path.extname(name).toLowerCase(), kind = KINDS[ext];
    const home = ext === '.json' ? 'documents' : ext === '.png' ? 'pictures' : ['.wav', '.m4a', '.mp3'].includes(ext) ? 'music' : 'videos';
    let start; try { start = (ext === '.json' && projects.projectDir()) || lastDir || app.getPath(home); } catch { start = app.getPath('home'); }
    const file = dialog.showSaveDialogSync(win, {
      title: ext === '.json' ? 'Save project' : ext === '.png' ? 'Save frame' : kind && ext !== '.mp4' && ext !== '.webm' ? 'Save audio' : 'Save exported video',
      defaultPath: path.join(start, name),
      filters: kind ? [{ name: kind[0], extensions: kind[1] }, { name: 'All files', extensions: ['*'] }] : [{ name: 'All files', extensions: ['*'] }],
    });
    if (!file) return item.cancel();
    const out = path.extname(file) ? file : file + ext;
    lastDir = path.dirname(out);
    item.setSavePath(out);
    if (ext === '.json') item.once('done', (e2, state) => { if (state === 'completed') projects.projectAt(out, 'saved'); });
  });
}

function wirePermissions() {
  const ok = new Set(['media', 'audioCapture', 'fullscreen', 'clipboard-read', 'clipboard-sanitized-write', 'mediaKeySystem']);
  session.defaultSession.setPermissionRequestHandler((wc, perm, cb) => cb(ok.has(perm)));
  session.defaultSession.setPermissionCheckHandler((wc, perm) => ok.has(perm));
}

function buildMenu() {
  if (process.platform !== 'darwin') return Menu.setApplicationMenu(null);
  // The editor handles its own shortcuts (Cmd+C/V/Z/X/A…): registerAccelerator:false lets those keys reach the page
  const ed = role => ({ role, registerAccelerator: false });
  Menu.setApplicationMenu(Menu.buildFromTemplate([
    { label: 'Reel Edit', submenu: [{ role: 'about' }, { type: 'separator' }, { role: 'hide' }, { role: 'hideOthers' }, { role: 'unhide' }, { type: 'separator' }, { role: 'quit' }] },
    { label: 'Edit', submenu: [ed('undo'), ed('redo'), { type: 'separator' }, ed('cut'), ed('copy'), ed('paste'), ed('selectAll')] },
    { label: 'View', submenu: [{ role: 'togglefullscreen' }, { role: 'toggleDevTools' }] },
    { label: 'Window', submenu: [{ role: 'minimize' }, { role: 'zoom' }, { role: 'front' }] },
  ]));
}

if (process.platform === 'linux') {
  // hardware video where the driver has it; otherwise Chromium falls back to software
  app.commandLine.appendSwitch('enable-features', 'VaapiVideoEncoder,VaapiVideoDecoder,VaapiIgnoreDriverChecks');
}

app.whenReady().then(() => {
  wirePermissions(); wireDownloads(); buildMenu(); createWindow();
  app.on('activate', () => { if (!BrowserWindow.getAllWindows().length) createWindow(); });
});
app.on('window-all-closed', () => app.quit());
