#!/usr/bin/env node
// Draws the PNG icons of MatPhoto from the SVG logo (scripts/logo.js writes them) with resvg – no browser (a headless Edge with a fresh profile counts as
// a failed sign-in of the Windows account): the PWA icons (192, 512, maskable 512), the apple-touch-icon (180), the favicon (32) and
// docs/logo/matphoto-mark-512.png.
//   cd scripts && npm install && cd .. && node scripts/logo.js && node scripts/icons.js
const fs = require('fs');
const path = require('path');
const { Resvg } = require('@resvg/resvg-js');

const root = path.join(__dirname, '..');
const logo = path.join(root, 'src', 'MatPhoto', 'wwwroot', 'img', 'logo');
const img = path.join(root, 'src', 'MatPhoto', 'wwwroot', 'img');

function draw(svg, size, target) {
  const source = fs.readFileSync(path.join(logo, svg), 'utf8');
  fs.writeFileSync(target, new Resvg(source, { fitTo: { mode: 'width', value: size } }).render().asPng());
  console.log(`drew ${path.relative(root, target)}`);
}

draw('matphoto-mark.svg', 192, path.join(img, 'icon-192.png'));
draw('matphoto-mark.svg', 512, path.join(img, 'icon-512.png'));
draw('matphoto-maskable.svg', 512, path.join(img, 'icon-maskable-512.png'));
draw('matphoto-maskable.svg', 180, path.join(img, 'apple-touch-icon.png'));
draw('matphoto-favicon.svg', 32, path.join(img, 'favicon-32.png'));
draw('matphoto-mark.svg', 512, path.join(root, 'docs', 'logo', 'matphoto-mark-512.png'));
