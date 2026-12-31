// The page's line to main.js, the counterpart of the WebView2 bridge in the Windows app.
const { contextBridge, ipcRenderer, webUtils } = require('electron');
contextBridge.exposeInMainWorld('reelHost', {
  // a file's path is only ever read from a real File here, never taken from what the page says it is
  post: (m, file) => { const o = { ...m }; if (o.type === 'opened' || o.type === 'path') { o.path = ''; try { o.path = file ? webUtils.getPathForFile(file) : ''; } catch { } } ipcRenderer.send('host', o); },
  on: fn => { ipcRenderer.on('host', (e, m) => fn(m)); },
});
