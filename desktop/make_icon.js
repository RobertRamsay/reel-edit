// Draws the Reel Edit logo (film-leader countdown ring) into a multi-size .ico. No dependencies.
const fs = require('fs'), path = require('path'), zlib = require('zlib');

function crc32(buf) {
  let c, crc = 0xffffffff;
  for (let n = 0; n < buf.length; n++) { c = (crc ^ buf[n]) & 0xff; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; crc = (crc >>> 8) ^ c; }
  return (crc ^ 0xffffffff) >>> 0;
}
function png(w, h, rgba) {
  const chunk = (type, data) => { const b = Buffer.alloc(12 + data.length); b.writeUInt32BE(data.length, 0); b.write(type, 4, 'latin1'); data.copy(b, 8); b.writeUInt32BE(crc32(Buffer.concat([Buffer.from(type, 'latin1'), data])), 8 + data.length); return b; };
  const ihdr = Buffer.alloc(13); ihdr.writeUInt32BE(w, 0); ihdr.writeUInt32BE(h, 4); ihdr[8] = 8; ihdr[9] = 6;
  const raw = Buffer.alloc((w * 4 + 1) * h);
  for (let y = 0; y < h; y++) { raw[y * (w * 4 + 1)] = 0; rgba.copy(raw, y * (w * 4 + 1) + 1, y * w * 4, (y + 1) * w * 4); }
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', ihdr), chunk('IDAT', zlib.deflateSync(raw, { level: 9 })), chunk('IEND', Buffer.alloc(0))]);
}
// signed distance helpers (unit square coords 0..1)
const sdRoundBox = (x, y, cx, cy, hw, hh, r) => { const qx = Math.abs(x - cx) - hw + r, qy = Math.abs(y - cy) - hh + r; return Math.hypot(Math.max(qx, 0), Math.max(qy, 0)) + Math.min(Math.max(qx, qy), 0) - r; };
function sdTri(x, y, a, b, c) { // inside-negative distance to triangle
  const ed = (px, py, ax, ay, bx, by) => { const ex = bx - ax, ey = by - ay, wx = px - ax, wy = py - ay, t = Math.max(0, Math.min(1, (wx * ex + wy * ey) / (ex * ex + ey * ey))); return [Math.hypot(wx - ex * t, wy - ey * t), ex * wy - ey * wx]; };
  const e = [ed(x, y, ...a, ...b), ed(x, y, ...b, ...c), ed(x, y, ...c, ...a)];
  const d = Math.min(e[0][0], e[1][0], e[2][0]), inside = e.every(v => v[1] >= 0) || e.every(v => v[1] <= 0);
  return inside ? -d : d;
}
function render(N) {
  // Leader-countdown mark: tomato tile, ink ring + crosshair, paper sweep wedge
  const out = Buffer.alloc(N * N * 4), ss = 4;
  const TOMATO = [255, 74, 28], INK = [20, 17, 13], PAPER = [240, 230, 208];
  for (let py = 0; py < N; py++) for (let px = 0; px < N; px++) {
    let acc = [0, 0, 0, 0];
    for (let sy = 0; sy < ss; sy++) for (let sx = 0; sx < ss; sx++) {
      const x = (px + (sx + 0.5) / ss) / N, y = (py + (sy + 0.5) / ss) / N;
      let col = null, a = 0;
      if (sdRoundBox(x, y, 0.5, 0.5, 0.48, 0.48, 0.22) < 0) { col = TOMATO; a = 1; }
      if (a) {
        const dx = x - 0.5, dy = y - 0.5, r = Math.hypot(dx, dy);
        let ang = Math.atan2(dx, -dy); if (ang < 0) ang += Math.PI * 2; // 0 = up, clockwise
        if (r < 0.31 && ang < Math.PI * 0.55) col = PAPER;                 // the sweep
        if (Math.abs(r - 0.36) < 0.04) col = INK;                         // outer ring
        if (r < 0.30 && (Math.abs(dx) < 0.011 || Math.abs(dy) < 0.011) && !(r < 0.31 && ang < Math.PI * 0.55)) col = INK; // crosshair
        if (r < 0.065) col = INK;                                           // hub
      }
      if (a) { acc[0] += col[0]; acc[1] += col[1]; acc[2] += col[2]; acc[3] += 255; }
    }
    const n = ss * ss, o = (py * N + px) * 4, al = acc[3] / n;
    out[o] = al ? acc[0] / (acc[3] / 255) : 0; out[o + 1] = al ? acc[1] / (acc[3] / 255) : 0; out[o + 2] = al ? acc[2] / (acc[3] / 255) : 0; out[o + 3] = al;
  }
  return png(N, N, out);
}
const sizes = [256, 64, 48, 32, 24, 16], imgs = sizes.map(render);
const head = Buffer.alloc(6 + 16 * sizes.length); head.writeUInt16LE(0, 0); head.writeUInt16LE(1, 2); head.writeUInt16LE(sizes.length, 4);
let off = head.length;
sizes.forEach((s, i) => { const e = 6 + i * 16; head[e] = s >= 256 ? 0 : s; head[e + 1] = s >= 256 ? 0 : s; head.writeUInt16LE(1, e + 4); head.writeUInt16LE(32, e + 6); head.writeUInt32LE(imgs[i].length, e + 8); head.writeUInt32LE(off, e + 12); off += imgs[i].length; });
fs.writeFileSync(path.join(__dirname, 'app.ico'), Buffer.concat([head, ...imgs]));
fs.writeFileSync(path.join(__dirname, 'icon_preview.png'), imgs[0]);
// PNG set for the macOS .icns and the Linux app icon (electron/icons)
const edir = path.join(__dirname, '..', 'electron', 'icons'); fs.mkdirSync(edir, { recursive: true });
for (const n of [16, 32, 64, 128, 256, 512, 1024]) fs.writeFileSync(path.join(edir, 'icon_' + n + '.png'), render(n));
console.log('app.ico written');
