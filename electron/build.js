// Builds the Reel Edit desktop app for the OS this runs on (macOS or Linux):
//   node build.js [--arch x64|arm64|both] [--sign]
// Needs Node 20+. Copies the editor + version in, installs Electron + packager, packages.
// --sign (macOS): signs with the Developer ID and notarises with the keychain profile; run it in a
// Terminal window on the Mac (see tools/mac_release.sh), plain SSH has no unlocked keychain.
const fs = require('fs'), path = require('path'), { execSync } = require('child_process');
const here = __dirname, root = path.join(here, '..');
const V = JSON.parse(fs.readFileSync(path.join(root, 'version.json'), 'utf8'));
const arg = n => { const i = process.argv.indexOf('--' + n); return i > 0 ? process.argv[i + 1] : null; };
const plat = process.platform === 'darwin' ? 'darwin' : 'linux';
const arch = arg('arch') || (plat === 'darwin' ? 'both' : 'x64');
const sign = process.argv.includes('--sign');
const IDENTITY = process.env.SIGN_ID || 'Developer ID Application: Robert Ramsay (6N9SMK537V)';
const PROFILE = process.env.NOTARY_PROFILE || 'polytricity-notary';

const pkg = JSON.parse(fs.readFileSync(path.join(here, 'package.json'), 'utf8'));
pkg.version = V.version; fs.writeFileSync(path.join(here, 'package.json'), JSON.stringify(pkg, null, 2) + '\n');
const app = path.join(here, 'app'); fs.rmSync(app, { recursive: true, force: true }); fs.mkdirSync(app);
for (const f of ['main.js', 'preload.js', 'projects.js', 'package.json']) fs.copyFileSync(path.join(here, f), path.join(app, f));
fs.copyFileSync(path.join(root, 'ReelEdit.html'), path.join(app, 'ReelEdit.html'));
fs.copyFileSync(path.join(here, 'icons', 'icon_512.png'), path.join(app, 'icon.png'));

if (!fs.existsSync(path.join(here, 'node_modules', '@electron', 'packager'))) execSync('npm install --no-audit --no-fund --no-save electron @electron/packager', { cwd: here, stdio: 'inherit' });
const ev = JSON.parse(fs.readFileSync(path.join(here, 'node_modules', 'electron', 'package.json'), 'utf8')).version;

// macOS .icns from the PNG set (iconutil ships with macOS)
if (plat === 'darwin') {
  const set = path.join(here, 'icons', 'icon.iconset'); fs.rmSync(set, { recursive: true, force: true }); fs.mkdirSync(set);
  for (const [n, f] of [[16, '16x16'], [32, '16x16@2x'], [32, '32x32'], [64, '32x32@2x'], [128, '128x128'], [256, '128x128@2x'], [256, '256x256'], [512, '256x256@2x'], [512, '512x512'], [1024, '512x512@2x']])
    fs.copyFileSync(path.join(here, 'icons', `icon_${n}.png`), path.join(set, `icon_${f}.png`));
  execSync(`iconutil -c icns "${set}" -o "${path.join(here, 'icons', 'icon.icns')}"`);
}

(async () => {
  const pk = require('@electron/packager'), packager = pk.packager || pk.default || pk;
  const opts = {
    dir: app, name: 'Reel Edit', platform: plat, arch: arch === 'both' ? ['x64', 'arm64'] : [arch], out: path.join(here, 'out'), overwrite: true,
    electronVersion: ev, appVersion: V.version, buildVersion: String(V.build), appCopyright: 'Reel Edit ' + V.version,
  };
  if (plat === 'darwin') {
    Object.assign(opts, { icon: path.join(here, 'icons', 'icon.icns'), appBundleId: 'com.polytricity.reeledit', appCategoryType: 'public.app-category.video', extendInfo: path.join(here, 'extend.plist') });
    if (sign) {
      const ent = path.join(here, 'entitlements.plist');
      opts.osxSign = { identity: IDENTITY, optionsForFile: () => ({ hardenedRuntime: true, entitlements: ent }) };
      opts.osxNotarize = { keychainProfile: PROFILE };
    }
  }
  const out = await packager(opts);
  if (plat === 'linux') for (const d of out) { // keep English only: the Chromium locale packs add ~40 MB
    const loc = path.join(d, 'locales'); if (fs.existsSync(loc)) for (const f of fs.readdirSync(loc)) if (!/^en-(US|GB)\.pak$/.test(f)) fs.rmSync(path.join(loc, f));
  }
  if (plat === 'linux') for (const d of out) { // launcher: Ubuntu 24+ blocks Chromium's unprivileged sandbox helper, and that check happens before any app code runs
    const l = path.join(d, 'reel-edit.sh');
    fs.writeFileSync(l, ['#!/bin/sh', '# Starts Reel Edit. --no-sandbox because the app only ever loads its own local page.', 'exec "$(dirname "$(readlink -f "$0")")/Reel Edit" --no-sandbox --ozone-platform-hint=auto "$@"', ''].join(String.fromCharCode(10)));
    fs.chmodSync(l, 0o755);
  }
  console.log('built:', out.join('\n       '));
})().catch(e => { console.error(e); process.exit(1); });
