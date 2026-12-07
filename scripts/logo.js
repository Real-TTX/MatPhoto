#!/usr/bin/env node
// Writes the logo of MatPhoto in its levels of detail (docs/logo and src/MatPhoto/wwwroot/img/logo, the favicon of wwwroot). The mark is the ONE
// mark of the photo family – ThixPhoto, MatPhoto and the MatPhoto iOS app: the iris of a lens on a tile from evening orange to the orchid of the
// accent. A port of ThixPhoto's tools/logo.js (its branding/logo-*.svg): change both together.
//   mark      the full mark (256 grid): the shaded iris on the rounded tile – the launcher, the foot of a shared link
//   favicon   the small mark (16-32 px): a flat iris on the accent, wider cuts
//   maskable  the mark without corners, inside the safe circle of 80 % (PWA, Android adaptive icons)
//   mono      one colour (currentColor) for places that tint it: the flat iris
//   logo      the mark with the word mark (light surfaces), logo-dark (dark surfaces)
// The PNG icons are made from these files with scripts/icons.js (resvg, no browser).
//   node scripts/logo.js
const fs = require('fs');
const path = require('path');

const accent = '#B81F8A';
const warm = '#FF9A4D';
const deep = '#7A1460';
const root = path.join(__dirname, '..');

const n = (value) => Math.round(value * 10) / 10;
const pt = (p) => `${n(p[0])} ${n(p[1])}`;
const rad = (deg) => deg * Math.PI / 180;

// Six blades round a hexagonal opening of radius r in a disk of radius R, centred at 128/128. Corner k of the hexagon starts cut k, which leaves
// along the edge that ends in that corner and bends by `bend` degrees on its way to the rim. Blade k lies between cut k and cut k + 1.
function iris(R, r, bend) {
  const corners = [];
  for (let k = 0; k < 6; k++) {
    const a = rad(-90 + 60 * k);
    corners.push([128 + r * Math.cos(a), 128 + r * Math.sin(a)]);
  }

  const cuts = corners.map((c, k) => {
    const p = corners[(k + 5) % 6];
    let dx = c[0] - p[0];
    let dy = c[1] - p[1];
    const length = Math.hypot(dx, dy);
    dx /= length;
    dy /= length;
    const ox = c[0] - 128;
    const oy = c[1] - 128;
    const b = ox * dx + oy * dy;
    const t = -b + Math.sqrt(b * b - (ox * ox + oy * oy - R * R));
    const hit = Math.atan2(c[1] + t * dy - 128, c[0] + t * dx - 128) + rad(bend);
    const end = [128 + R * Math.cos(hit), 128 + R * Math.sin(hit)];
    const ctrl = [c[0] + dx * t * 0.5, c[1] + dy * t * 0.5];
    return { start: c, ctrl, end, mid: [(c[0] + 2 * ctrl[0] + end[0]) / 4, (c[1] + 2 * ctrl[1] + end[1]) / 4] };
  });
  const cutPath = cuts.map((cut) => `M${pt(cut.start)}Q${pt(cut.ctrl)} ${pt(cut.end)}`).join('');
  const blades = corners.map((c, k) => {
    const next = cuts[(k + 1) % 6];
    const own = cuts[k];
    return `M${pt(c)}L${pt(corners[(k + 1) % 6])}Q${pt(next.ctrl)} ${pt(next.end)}A${R} ${R} 0 0 0 ${pt(own.end)}Q${pt(own.ctrl)} ${pt(c)}Z`;
  });
  return { cuts, cutPath, blades, hexagon: corners.map(pt).join(' ') };
}

// The full mark: the ring, a disk darkening towards the middle under the blades, the blades shaded from the blade above with a soft shadow, the
// glint on the glass. `id` keeps the ids apart.
function mark(id) {
  const g = iris(82, 27, 14);
  const r = 27;
  const gradients = g.blades.map((_, k) => {
    const from = g.cuts[k].mid;
    const to = g.cuts[(k + 1) % 6].mid;
    return `<linearGradient id="${id}b${k}" gradientUnits="userSpaceOnUse" x1="${n(from[0])}" y1="${n(from[1])}" x2="${n(to[0])}" y2="${n(to[1])}">` +
      `<stop offset="0" stop-color="#F4CFE6"/><stop offset="0.65" stop-color="#FFFFFF"/></linearGradient>`;
  }).join('');
  const blades = g.blades.map((d, k) => `<path d="${d}" fill="url(#${id}b${k})"/>`).join('');
  const gx = n(128 - r * 0.32);
  const gy = n(128 - r * 0.34);
  return {
    defs: `<linearGradient id="${id}tile" x1="0" y1="0" x2="0.55" y2="1"><stop offset="0" stop-color="${warm}"/><stop offset="1" stop-color="${accent}"/></linearGradient>` +
      gradients +
      `<mask id="${id}cuts" maskUnits="userSpaceOnUse" x="0" y="0" width="256" height="256"><rect x="0" y="0" width="256" height="256" fill="#fff"/>` +
      `<path d="${g.cutPath}" fill="none" stroke="#000" stroke-width="5" stroke-linecap="butt"/></mask>` +
      `<filter id="${id}shadow" x="-25%" y="-25%" width="150%" height="150%"><feDropShadow dx="0" dy="6" stdDeviation="7" flood-color="${deep}" flood-opacity="0.4"/></filter>` +
      `<radialGradient id="${id}depth" cx="0.5" cy="0.5" r="0.5"><stop offset="0" stop-color="#2A0E30"/><stop offset="0.4" stop-color="#4A1450"/><stop offset="1" stop-color="#9A1A74"/></radialGradient>`,
    body: `<circle cx="128" cy="128" r="95" fill="none" stroke="#fff" stroke-opacity="0.3" stroke-width="5"/>` +
      `<g filter="url(#${id}shadow)"><circle cx="128" cy="128" r="82" fill="url(#${id}depth)"/><g mask="url(#${id}cuts)">${blades}</g></g>` +
      `<ellipse cx="${gx}" cy="${gy}" rx="${n(r * 0.3)}" ry="${n(r * 0.17)}" transform="rotate(-35 ${gx} ${gy})" fill="#fff" fill-opacity="0.85"/>`,
  };
}

// The iris in one colour: a disk with the opening and the cuts taken out.
function flatIris(id, R, r, cutWidth, colour) {
  const g = iris(R, r, 14);
  return {
    defs: `<mask id="${id}" maskUnits="userSpaceOnUse" x="0" y="0" width="256" height="256">` +
      `<circle cx="128" cy="128" r="${R}" fill="#fff"/><polygon points="${g.hexagon}" fill="#000"/>` +
      `<path d="${g.cutPath}" fill="none" stroke="#000" stroke-width="${cutWidth}" stroke-linecap="butt"/></mask>`,
    body: `<circle cx="128" cy="128" r="${R}" fill="${colour}" mask="url(#${id})"/>`,
  };
}

const full = mark('m');
const small = flatIris('iris', 100, 36, 14, '#fff');
const mono = flatIris('iris', 118, 42, 17, 'currentColor');
const svg = (body, defs) =>
  `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" role="img" aria-label="MatPhoto">\n  <defs>${defs}</defs>\n  ${body}\n</svg>\n`;

const files = {
  'matphoto-mark.svg': svg(`<rect width="256" height="256" rx="56" fill="url(#mtile)"/>${full.body}`, full.defs),
  'matphoto-favicon.svg': svg(`<rect width="256" height="256" rx="60" fill="${accent}"/>${small.body}`, small.defs),
  'matphoto-maskable.svg': svg(`<rect width="256" height="256" fill="url(#mtile)"/><g transform="translate(12.8 12.8) scale(0.9)">${full.body}</g>`, full.defs),
  'matphoto-mono.svg': svg(mono.body, mono.defs),
  'matphoto-logo.svg': wordmark('#1F1E1B', accent),
  'matphoto-logo-dark.svg': wordmark('#F4F2EF', '#E77CC0'),
};

function wordmark(text, photo) {
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 172 40" width="172" height="40" role="img" aria-label="MatPhoto">\n` +
    `  <defs>${full.defs}</defs>\n` +
    `  <g transform="translate(2 2) scale(0.140625)"><rect width="256" height="256" rx="56" fill="url(#mtile)"/>${full.body}</g>\n` +
    `  <text x="48" y="28.5" font-family="'Segoe UI','Helvetica Neue',Arial,sans-serif" font-size="22" font-weight="700" letter-spacing="-0.4" fill="${text}">Mat<tspan fill="${photo}">Photo</tspan></text>\n</svg>\n`;
}

for (const dir of [path.join(root, 'docs', 'logo'), path.join(root, 'src', 'MatPhoto', 'wwwroot', 'img', 'logo')]) {
  fs.mkdirSync(dir, { recursive: true });
  for (const [name, text] of Object.entries(files)) {
    fs.writeFileSync(path.join(dir, name), text);
  }
}

fs.writeFileSync(path.join(root, 'src', 'MatPhoto', 'wwwroot', 'favicon.svg'), files['matphoto-favicon.svg']);
console.log(`wrote ${Object.keys(files).length} files into docs/logo and wwwroot/img/logo, and wwwroot/favicon.svg`);
