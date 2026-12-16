#!/usr/bin/env node
// Picks the German names of the towns (cities15000), regions (admin1) and countries of GeoNames from its alternate names (https://download.geonames.org/export/dump/,
// CC BY 4.0) for scripts/geonames.js:
//   alternateNamesV2.zip (unpacked: alternateNamesV2.txt, about 800 MB – read line by line) beside cities15000.txt, admin1CodesASCII.txt, countryInfo.txt.
//   node scripts/geonames-de.js <folder with the dumps> <German names to write>
// One line per place: geonameid TAB town|region|country TAB name [TAB name …]. Only names of the language "de" that are no colloquial or historic name and
// have not ended, of the best rank: a preferred one, a preferred short one above it ("Deutschland" beside "Bundesrepublik Deutschland"), a short one that is
// not preferred ("USA") below the others. Most German names carry no mark at all, so several share the best rank: all of them are written, the latest entry
// of GeoNames first – an old exonym GeoNames does not mark as historic is mostly an early one ("Reichenberg" before "Liberec", "Nordkastilien" before
// "Kastilien und León"). scripts/geonames.js chooses among them by the name MatPhoto stores (Liberec stays Liberec).
const fs = require('fs');
const path = require('path');
const readline = require('readline');

const [source, out] = process.argv.slice(2);
if (!source || !out) {
  console.error('usage: node scripts/geonames-de.js <folder with cities15000.txt, admin1CodesASCII.txt, countryInfo.txt, alternateNamesV2.txt> <out file>');
  process.exit(64);
}

const lines = file => fs.readFileSync(path.join(source, file), 'utf8').split('\n').map(l => l.replace(/\r$/, ''));
const kind = new Map();
for (const l of lines('cities15000.txt')) { const p = l.split('\t'); if (p[0]) kind.set(p[0].trim(), 'town'); }
for (const l of lines('admin1CodesASCII.txt')) { const p = l.split('\t'); if (p[3]) kind.set(p[3].trim(), 'region'); }
for (const l of lines('countryInfo.txt')) { if (l.startsWith('#')) continue; const p = l.split('\t'); if (p[16]) kind.set(p[16].trim(), 'country'); }

const best = new Map(); // geonameid -> { score, names: [{ id, name }] }
const reader = readline.createInterface({ input: fs.createReadStream(path.join(source, 'alternateNamesV2.txt'), 'utf8'), crlfDelay: Infinity });
reader.on('line', line => {
  // alternateNameId, geonameid, isolanguage, alternate name, isPreferredName, isShortName, isColloquial, isHistoric, from, to
  const p = line.split('\t');
  if (p[2] !== 'de' || !kind.has(p[1])) return;
  const [preferred, short, colloquial, historic, , to] = [p[4], p[5], p[6], p[7], p[8], p[9]];
  if (colloquial === '1' || historic === '1' || (to && to.trim())) return;
  const name = (p[3] || '').replace(/[\t\r\n]/g, ' ').trim();
  if (!name) return;
  const score = (preferred === '1' ? 2 : 0) + (short === '1' ? (preferred === '1' ? 1 : -1) : 0);
  const entry = { id: Number(p[0]) || 0, name };
  const now = best.get(p[1]);
  if (!now || score > now.score) best.set(p[1], { score, names: [entry] });
  else if (score === now.score && !now.names.some(n => n.name === name)) now.names.push(entry);
});
reader.on('close', () => {
  const rows = [...best].map(([id, v]) => [id, kind.get(id), ...v.names.sort((a, b) => b.id - a.id).map(n => n.name)].join('\t')).sort();
  fs.writeFileSync(out, rows.join('\n') + '\n');
  const counts = {};
  for (const [id] of best) counts[kind.get(id)] = (counts[kind.get(id)] || 0) + 1;
  const several = [...best.values()].filter(v => v.names.length > 1).length;
  console.log(`${rows.length} places with German names (${Object.entries(counts).map(([k, n]) => `${n} ${k}`).join(', ')}; ${several} with several of one rank) written to ${out}`);
});
