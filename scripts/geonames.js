#!/usr/bin/env node
// Writes the places of MatPhoto (src/MatPhoto/Resources/Geo) from the dumps of GeoNames (https://download.geonames.org/export/dump/, CC BY 4.0):
//   cities15000.zip (unpacked: cities15000.txt), admin1CodesASCII.txt, countryInfo.txt in one folder; the German names (scripts/geonames-de.js) beside them.
//   node scripts/geonames.js <folder with the dumps> [<German names: geonameid TAB town|region|country TAB name>]
// cities.tsv.gz: name, latitude, longitude, country code, region, German name, German region (one town per line; a German name is empty where it is the
// name itself, the name with a word in brackets, or GeoNames knows none); countries.tsv: code, name, German name (empty likewise). The names of GeoNames are
// what MatPhoto stores; the German ones are only shown (GeoPlaces). The parts of a town (PPLX, e.g. "Mitte" of Berlin) are left out: a photo in Berlin is in Berlin.
const fs = require('fs');
const path = require('path');
const zlib = require('zlib');

const [source, germanFile] = process.argv.slice(2);
if (!source) {
  console.error('usage: node scripts/geonames.js <folder with cities15000.txt, admin1CodesASCII.txt, countryInfo.txt> [<German names>]');
  process.exit(64);
}

const target = path.join(__dirname, '..', 'src', 'MatPhoto', 'Resources', 'Geo');
const lines = file => fs.readFileSync(file, 'utf8').split('\n').map(l => l.replace(/\r$/, '')).filter(l => l.length > 0);
const clean = text => (text || '').replace(/[\t\r\n]/g, ' ').trim();

// the German names by kind and geonameid; none without the file
const german = { town: new Map(), region: new Map(), country: new Map() };
if (germanFile) {
  for (const line of lines(germanFile)) {
    const [id, kind, name] = line.split('\t');
    if (german[kind] && clean(name)) german[kind].set(id.trim(), clean(name));
  }
}

// the German name of a place, or empty where it is the same – or the name with a word in brackets that only tells it apart ("Naples (Florida)",
// "Winsen (Luhe)"): shown, the name of GeoNames says the same
const germanOf = (kind, id, name) => {
  const de = german[kind].get((id || '').trim()) || '';
  return de === name || (de.startsWith(name + ' (') && de.endsWith(')')) ? '' : de;
};

const regions = {};
for (const line of lines(path.join(source, 'admin1CodesASCII.txt'))) {
  const p = line.split('\t');
  const name = clean(p[1]);
  regions[p[0]] = { name, de: germanOf('region', p[3], name) };
}

const countries = [];
for (const line of lines(path.join(source, 'countryInfo.txt'))) {
  if (line.startsWith('#')) continue;
  const p = line.split('\t');
  const name = clean(p[4]);
  countries.push([p[0], name, germanOf('country', p[16], name)].join('\t'));
}

const towns = [];
let townsDe = 0;
for (const line of lines(path.join(source, 'cities15000.txt'))) {
  const p = line.split('\t');
  if (p[7] === 'PPLX') continue;
  const name = clean(p[1]);
  if (/DUPLICATE OF|:\/\//i.test(name)) continue; // a record GeoNames marked as the twin of another ("Redford DUPLICATE OF https://…")
  const region = regions[p[8] + '.' + p[10]] || { name: '', de: '' };
  const de = germanOf('town', p[0], name);
  if (de) townsDe++;
  towns.push([name, (+p[4]).toFixed(4), (+p[5]).toFixed(4), p[8], region.name, de, region.de].join('\t'));
}

fs.mkdirSync(target, { recursive: true });
fs.writeFileSync(path.join(target, 'cities.tsv.gz'), zlib.gzipSync(towns.join('\n') + '\n', { level: 9 }));
fs.writeFileSync(path.join(target, 'countries.tsv'), countries.sort().join('\n') + '\n');
const countriesDe = countries.filter(c => c.split('\t')[2]).length;
console.log(`${towns.length} towns (${townsDe} with a German name of their own), ${countries.length} countries (${countriesDe}) written to ${target}`);
