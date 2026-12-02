// Builds the README's artwork. The step cards and icons are written straight to docs/assets as SVG. The cover and the
// section strips are pictures of the client with a title over them: this script writes one HTML page each into the
// folder given as its argument, and tools/render-readme-art.ps1 photographs those pages into docs/assets/*.jpg.
//   node tools/render-readme-art.mjs <pages folder>
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';

const assets = fileURLToPath(new URL('../docs/assets/', import.meta.url));
const pages = process.argv[2];
if (!pages) throw new Error('usage: node tools/render-readme-art.mjs <pages folder>');
mkdirSync(pages, { recursive: true });

const sans = "'Segoe UI', -apple-system, Helvetica, Arial, sans-serif";
const serif = "'Palatino Linotype', Palatino, 'Book Antiqua', Georgia, serif";
const navy = '#0a0f1c', gold = '#f2c14e', line = '#263247';
const shot = name => 'data:image/jpeg;base64,' + readFileSync(join(assets, 'screens', name)).toString('base64');

// One picture: a screenshot, a shade that is darkest on the left, a serif title, a gold bar and an optional line or two.
function page({ file, width, height, image, at, title, size, top, lines = [] }) {
  const text = lines.map(([px, weight, color, words]) =>
    `<div style="font-size:${px}px;font-weight:${weight};color:${color};margin:12px 0 0 3px">${words}</div>`).join('');
  writeFileSync(join(pages, file + '.html'), `<!doctype html><html><head><meta charset="utf-8"><style>
html,body{margin:0;background:${navy};overflow:hidden}
.c{position:relative;width:${width}px;height:${height}px;overflow:hidden;font-family:${sans};color:#fff}
.c>*{position:absolute}
img{inset:0;width:100%;height:100%;object-fit:cover;object-position:50% ${at}}
.shade{inset:0;background:linear-gradient(90deg,rgba(10,15,28,.97) 0%,rgba(10,15,28,.88) 38%,rgba(10,15,28,.25) 72%,rgba(10,15,28,.35) 100%)}
h1{margin:0;font-family:${serif};font-weight:700;font-size:${size}px;letter-spacing:1px;line-height:1}
.bar{background:${gold};height:4px;width:${Math.round(size * 0.95)}px;margin:${Math.round(size * 0.22)}px 0 ${Math.round(size * 0.14)}px 3px}
</style></head><body><div class="c"><img src="${shot(image)}" alt=""><div class="shade"></div>
<div style="left:${Math.round(width * 0.055)}px;top:${top}px"><h1>${title}</h1><div class="bar"></div>${text}</div></div></body></html>`);
}

const soft = '#d5dbe6';
page({ file: 'cover', width: 1280, height: 448, image: 'world.jpg', at: '45%', title: 'RO3Emu', size: 100, top: 108, lines: [
  [32, 600, '#fff', 'Ragnarok Online 3, on your own server.'],
  [22, 400, soft, 'The unmodified game client. Your world, your rules.']] });
const strip = (file, image, at, title, sub) => page({ file, width: 1280, height: 220, image, at, title, size: 58, top: sub ? 48 : 66,
  lines: sub ? [[22, 400, soft, sub]] : [] });
strip('strip-play', 'town.jpg', '42%', 'Play in three steps');
strip('strip-friends', 'guild.jpg', '34%', 'Bring your friends');
strip('strip-works', 'world.jpg', '8%', 'What works today');
strip('strip-why', 'merge.jpg', '30%', 'Why RO3Emu');
strip('strip-end', 'world.jpg', '46%', 'Your world, your rules.', 'Free and open source. Built in the open.');

const steps = [['1', 'Download', 'RO3Emu-win-x64.zip'], ['2', 'Run RO3Emu.exe', 'It finds or downloads the game'], ['3', 'Log in and play', 'Any name, any password']];
for (const [n, title, sub] of steps) {
  writeFileSync(join(assets, `step-${n}.svg`), `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 360 110" width="360" height="110" role="img" aria-label="Step ${n}: ${title}">
  <rect x="1" y="1" width="358" height="108" rx="12" fill="${navy}" stroke="${line}" stroke-width="2"/>
  <rect x="1" y="1" width="6" height="108" rx="3" fill="${gold}"/>
  <text x="54" y="76" text-anchor="middle" font-family="${serif}" font-weight="700" font-size="64" fill="${gold}">${n}</text>
  <text x="100" y="52" font-family="${sans}" font-weight="700" font-size="22" fill="#ffffff">${title}</text>
  <text x="100" y="78" font-family="${sans}" font-size="15" fill="#aeb9cc">${sub}</text>
</svg>
`);
}

const icons = {
  faithful: '<path d="M11 9h20a6 6 0 0 1 6 6v24H17a6 6 0 0 1-6-6z"/><path d="M17 17h14M17 23h14M17 29h8"/>',
  oneclick: '<path d="M15 9l20 13-9 3 6 11-5 3-6-12-6 7z"/>',
  ownfiles: '<path d="M7 14h12l4 5h18v19H7z"/><path d="M18 29l5 5 9-10"/>',
  together: '<circle cx="18" cy="17" r="6"/><circle cx="33" cy="19" r="5"/><path d="M6 40c0-8 5-12 12-12s12 4 12 12"/><path d="M33 28c6 0 10 3 10 10"/>',
};
for (const [name, body] of Object.entries(icons)) {
  writeFileSync(join(assets, `icon-${name}.svg`), `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 48 48" width="48" height="48" aria-hidden="true">
  <rect width="48" height="48" rx="11" fill="${navy}"/>
  <g fill="none" stroke="${gold}" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round">${body}</g>
</svg>
`);
}
console.log(`wrote the step cards and icons to ${assets} and the picture pages to ${pages}`);
