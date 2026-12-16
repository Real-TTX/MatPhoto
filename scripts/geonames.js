#!/usr/bin/env node
// Writes the places of MatPhoto (src/MatPhoto/Resources/Geo) from the dumps of GeoNames (https://download.geonames.org/export/dump/, CC BY 4.0):
//   cities15000.zip (unpacked: cities15000.txt), admin1CodesASCII.txt, countryInfo.txt in one folder; the German names (scripts/geonames-de.js) beside them.
//   node scripts/geonames.js <folder with the dumps> [<German names: geonameid TAB town|region|country TAB name [TAB name …]>] [--renew]
// cities.tsv.gz: name, latitude, longitude, country code, region, German name, German region (one town per line); countries.tsv: code, name, German name.
// The names of GeoNames are what MatPhoto STORES of a photo (Media.City …, the keys place:DE/Munich); the German ones are only shown (GeoPlaces).
// What is stored does not change with a newer dump: the towns (name, position, country code, region) and the names of the countries stay those already in
// Resources/Geo – a town that fell under 15,000 people stays (Bludenz), one GeoNames spells anew keeps its name (Vitebsk, now "Viciebsk") – and only the German
// columns come from the dumps (a town found by its country and name, else at its position; a region by its country and name, else by its town). --renew takes
// the towns and names of the dumps instead (without the parts of a town, PPLX – a photo in Berlin is in Berlin, not in "Mitte" –, and without the records
// GeoNames marks as duplicates): that changes the town, region and country MatPhoto stores of a photo from then on – say so in CLAUDE.md.
// A German name is empty where it says what the stored name says or only spells it otherwise (germanOf); scripts/geonames-de-fixes.tsv corrects what GeoNames
// gets wrong.
const fs = require('fs');
const path = require('path');
const zlib = require('zlib');

const args = process.argv.slice(2);
const renew = args.includes('--renew');
const [source, germanFile] = args.filter(a => a !== '--renew');
if (!source) {
  console.error('usage: node scripts/geonames.js <folder with cities15000.txt, admin1CodesASCII.txt, countryInfo.txt> [<German names>] [--renew]');
  process.exit(64);
}

const target = path.join(__dirname, '..', 'src', 'MatPhoto', 'Resources', 'Geo');
const lines = file => fs.readFileSync(file, 'utf8').split('\n').map(l => l.replace(/\r$/, '')).filter(l => l.length > 0);
const clean = text => (text || '').replace(/[\t\r\n]/g, ' ').trim();

// ---- the German name of a stored name -------------------------------------------------------------------------------------------------------------------
// the German names by kind and geonameid: those of the best rank, the latest entry of GeoNames first; none without the file
const german = { town: new Map(), region: new Map(), country: new Map() };
if (germanFile) {
  for (const line of lines(germanFile)) {
    const [id, kind, ...names] = line.split('\t');
    const found = names.map(clean).filter(n => n.length > 0);
    if (german[kind] && found.length > 0) german[kind].set(id.trim(), found);
  }
}

// what GeoNames gets wrong: kind TAB country code TAB stored name TAB German name (empty: shown as stored) TAB why
const fixes = new Map();
for (const line of lines(path.join(__dirname, 'geonames-de-fixes.tsv'))) {
  if (line.startsWith('#')) continue;
  const [kind, code, name, de] = line.split('\t');
  fixes.set([kind, code, clean(name)].join('\t'), clean(de));
}

const marks = /[\u0300-\u036f]/g; // the marks NFD splits off a letter
const bare = text => text.normalize('NFD').replace(marks, '').toLowerCase(); // "Lanús" → "lanus"
const spelt = text => text.toLowerCase().replace(/ä/g, 'ae').replace(/ö/g, 'oe').replace(/ü/g, 'ue').replace(/ß/g, 'ss').normalize('NFD').replace(marks, ''); // "Meißen" → "meissen"
// a spelling of the other name in plain letters ("Lanus" of "Lanús", "Meissen" of "Meißen", "Novo mesto" of "Novo Mesto")
const plainOf = (text, other) => /^[\x20-\x7e]*$/.test(text) && (bare(text) === bare(other) || spelt(text) === spelt(other));
// the words of an administration a name carries before or after it ("Rødovre Kommune", "Iloilo City", "Provinz Macerata", "Bundesland Wien", "Timaru-Distrikt",
// "Departamento del Cauca"): German, English and those of other languages GeoNames lists as German
const offices = ['Bundesland', 'Land', 'Bundesstaat', 'Staat', 'State', 'Republik', 'Provinz', 'Province', 'Provincia', 'Region', 'Región', 'Distrikt', 'District',
  'Distrito', 'Departement', 'Département', 'Departamento', 'Department', 'Kanton', 'Bezirk', 'Landkreis', 'Kreis', 'County', 'Parish', 'Division', 'Stadt', 'City',
  'Township', 'Gemeinde', 'Kommune', 'Municipality', 'Municipio', 'Munizip', 'Munizipalität', 'Opština', 'Oblast', 'Gebiet', 'Rajon', 'Gouvernement', 'Gouvernorat',
  'Governorate', 'Präfektur', 'Prefecture', 'Woiwodschaft', 'Gespanschaft', 'Komitat', 'Emirat', 'Aimag', 'Aymag', 'welaýaty'];
const regionWords = offices.filter(o => !['Stadt', 'City', 'Township'].includes(o)).join('|'); // a town's word after a name is part of a region's name: "Basel-Stadt", "Kowloon City"
const officeBefore = new RegExp(`^(?:${offices.join('|')})(?: (?:of|de|del|do|da|di|du))? (.+)$`, 'iu'); // "Provinz Macerata", "Parish of Saint George"
const officeAfter = new RegExp(`^(.+?)[ -](?:${offices.join('|')})$`, 'iu'); // "Rødovre Kommune", "Ibiza-Stadt"
const officeHyphen = new RegExp(`^(.+?)-(?:${regionWords})$`, 'iu'); // "Thimphu-Distrikt", "Kachin-Staat"
const officeSpace = new RegExp(`^(.+?) (?:${regionWords})$`, 'iu'); // "Machakos District"
// the name without the word of its administration before or after it, null without one ("Rødovre" of "Rødovre Kommune", "Wien" of "Bundesland Wien")
const withoutOffice = text => { const m = officeBefore.exec(text) || officeAfter.exec(text); return m ? m[1].trim() : null; };
// the plain name of a region: without the word of its administration before it or after a hyphen ("Wien" of "Bundesland Wien", "Lissabon" of "Distrikt
// Lissabon", "Thimphu" of "Thimphu-Distrikt"); one after a space only where the rest is the stored name without its own word ("Machakos District" of Machakos
// County), else it follows a word that says which ("Karlsbader Region", "Nördliches Gouvernement")
const plainRegion = (text, core) => {
  const after = officeSpace.exec(text);
  const m = officeBefore.exec(text) || officeHyphen.exec(text) || (after && core && (after[1] === core || plainOf(after[1], core)) ? after : null);
  return m ? m[1].trim() : text;
};
// the German name is the stored name: the same, the same with a word in brackets that only tells it apart ("Naples (Florida)", "Winsen (Luhe)"), or the same
// – also in plain letters – with the word of its administration before or after it ("Rødovre Kommune", "Iloilo City", "Provinz Macerata", "Bezirk Wufeng")
const named = (de, name) => de === name || (de.startsWith(name + ' (') && de.endsWith(')'))
  || ((rest => rest !== null && (rest === name || plainOf(rest, name)))(withoutOffice(de)));
// it says the stored name: that, or the same in plain letters ("Lanus" for "Lanús": the German UI would spell it worse than the English one)
const says = (de, name) => named(de, name) || plainOf(de, name);

// ---- no German name of its own: what GeoNames lists under "de" for a town or region and only spells the stored name otherwise -------------------------------
// (applied after the rules of germanOf below; the German names of the countries are real ones)
const fold = (text, map) => text.replace(/[äöüß]/g, c => map[c]);
const umlauts = { plain: { 'ä': 'a', 'ö': 'o', 'ü': 'u', 'ß': 'ss' }, spelt: { 'ä': 'ae', 'ö': 'oe', 'ü': 'ue', 'ß': 'ss' } };
const unmarkedLetters = { 'æ': 'ae', 'œ': 'oe', 'ø': 'o', 'đ': 'd', 'ð': 'd', 'ł': 'l', 'ı': 'i', 'ə': 'a', 'ħ': 'h', 'þ': 'th', 'ĳ': 'ij' }; // letters NFD does not split
// 1. only punctuation or an abbreviation differs: the name in lower case without apostrophes (' ’ ‘ ʻ ʿ) and dots, a hyphen as a space, "St."/"St"/"Saint"/
//    "Ste."/"Sainte" as one – "St. Louis" of Saint-Louis, "Sharm el Sheikh" of Sharm el-Sheikh, "Montecatini Terme", "King’s Lynn", "Lee’s Summit"; "Sankt" is
//    German and stays ("Sankt Petersburg" of Saint Petersburg)
const punctuated = text => text.normalize('NFC').toLowerCase().replace(/['’‘ʻʼʽʾʿ`´]/g, '').replace(/[.\-‐‑‒–—]/g, ' ')
  .replace(/(?<![\p{L}\p{N}])(?:saint|sainte|st|ste)(?![\p{L}\p{N}])/gu, 'st').replace(/\s+/g, ' ').trim();
// the same without its marks either ("Ōsaka" → "osaka", "Đà Nẵng" → "da nang", "Lənkəran" → "lankaran", "Kāne‘ohe" → "kaneohe")
const unmarked = text => punctuated(text).normalize('NFD').replace(marks, '').replace(/[æœøđðłıəħþĳ]/g, c => unmarkedLetters[c]).replace(/ß/g, 'ss');
// 2. the German name holds the stored name and more (whole words, any case, without marks): "Royal Sutton Coldfield", "London Borough of Sutton", "Croydon,
//    London", "Wil SG", "Uccle/Ukkel", "Montreuil-sous-Bois", "Oaxaca de Juárez", "Palma de Mallorca", "Mestre bei Venedig", "Thanh pho Tra Vinh",
//    "Kushiro-shi"; a shorter one the stored name holds stays ("Biel" of Biel/Bienne, "Vitoria" of Gasteiz / Vitoria)
const words = text => unmarked(text).split(/[^\p{L}\p{N}]+/u).filter(w => w.length > 0);
const holds = (de, name) => {
  const [d, n] = [words(de), words(name)];
  return n.length > 0 && d.length > n.length && d.some((_, i) => n.every((w, j) => d[i + j] === w));
};
// 3. only the marks of the letters differ: the German name stays where what it adds are German letters, ä ö ü ß ("Brügge" of Brugge, "Meißen" of Meissen,
//    "Namür"), else none ("Ōsaka", "Kyōto", "Cádiz", "Québec", "Hội An", "Lənkəran", "Cirié" of Ciriè, "Ukmergė", "Chișinău": shown as stored)
const sameLetters = (de, name) => unmarked(de) === unmarked(name) || unmarked(fold(de.toLowerCase(), umlauts.spelt)) === unmarked(fold(name.toLowerCase(), umlauts.spelt));
const germanLetters = (de, name) => Object.values(umlauts).some(map => fold(punctuated(de), map) === fold(punctuated(name), map));
// 4. the countries whose towns German does not rename: what GeoNames lists as German there are transliterations and spellings ("Merath" of Meerut, "Hội An",
//    "Kāne‘ohe", "Kalgoorlie-Boulder"), their regions alike; a real German name there is a fix ("Neu-Delhi", "Mexiko-Stadt", "Kalifornien", "Schottland")
const unrenamed = new Set(['US', 'GB', 'IN', 'VN', 'MX', 'CA', 'AU', 'NZ', 'IE']);
// the rule that leaves the German name of a town or region out, 0 for none
const noneBy = (kind, code, de, name) => {
  if (kind === 'country') return 0;
  if (punctuated(de) === punctuated(name)) return 1;
  if (holds(de, name)) return 2;
  if (sameLetters(de, name) && !germanLetters(de, name)) return 3;
  return unrenamed.has(code) ? 4 : 0;
};
const leftOut = { town: [0, 0, 0, 0, 0], region: new Map() }; // what each rule left out: towns by rule, regions by CC/name

// The German name to show for a stored name, empty where there is none or it says the same (shown as stored). Of the names of the best rank: none where the
// stored name is one of them, also with the word of its administration ("Rødovre Kommune", "Iloilo City") – GeoNames knows it as German, the others are older
// exonyms ("Liberec", not "Reichenberg"; "Esztergom", not "Gran"); the stored name with the letters it lacks (shown only where they are German ones, rule 3:
// "Meißen" for "Meissen", not "Ukmergė" for "Ukmerge"); none where one is the stored name in plain letters ("Pecs" for "Pécs", not "Fünfkirchen"); else the
// latest that is not another one with a word in front ("Niedersachsen", not "Land Niedersachsen"). A region's is its plain name ("Wien", not "Bundesland Wien";
// none for "Präfektur Aichi" of Aichi; the stored one with the letters it lacks: "Nghệ An" of "Nghệ An Province" for "Provinz Nghe An"), unless another region
// of the country has that plain name too ("Oblast Kiew" and "Stadt Kiew", "Gespanschaft Zagreb" beside the city Zagreb). Then none where it only spells the
// stored name otherwise (rules 1–4 above); scripts/geonames-de-fixes.tsv before all of it.
const germanOf = (kind, code, id, stored) => {
  const name = clean(stored);
  if (!name) return '';
  const fix = fixes.get([kind, code, name].join('\t'));
  if (fix !== undefined) return fix === name ? '' : fix;
  const de = fromGeoNames(kind, code, id, name);
  const rule = de ? noneBy(kind, code, de, name) : 0;
  if (rule && kind === 'town') leftOut.town[rule]++;
  if (rule && kind === 'region') leftOut.region.set(code + '/' + name, rule);
  return rule ? '' : de;
};
const fromGeoNames = (kind, code, id, name) => {
  const names = german[kind].get((id || '').trim()) || [];
  if (names.length === 0 || names.some(de => named(de, name))) return '';
  const fuller = names.find(de => !says(de, name) && plainOf(name, de));
  if (fuller) return fuller;
  if (names.some(de => says(de, name))) return '';
  const de = names.find(de => !names.some(other => other !== de && de.endsWith(' ' + other))) || names[0];
  if (kind !== 'region') return de;
  const core = withoutOffice(name) || name;
  const plain = plainRegion(de, core);
  if (plain === de) return de;
  if (says(plain, name)) return '';
  if ([...(plainRegions.get(code + '/' + plain.toLowerCase()) || [])].some(other => other !== (id || '').trim())) return de;
  return plain !== core && plainOf(plain, core) ? core : plain;
};

// ---- the dumps ------------------------------------------------------------------------------------------------------------------------------------------
const regions = new Map(); // CC.code → { id, name }
const regionIds = new Map(); // CC/name → id (null where two regions of a country share it)
for (const line of lines(path.join(source, 'admin1CodesASCII.txt'))) {
  const p = line.split('\t');
  const name = clean(p[1]);
  const id = (p[3] || '').trim();
  regions.set(p[0], { id, name });
  for (const n of new Set([name, clean(p[2])])) {
    const key = p[0].split('.')[0] + '/' + n;
    regionIds.set(key, regionIds.has(key) && regionIds.get(key) !== id ? null : id);
  }
}
// the regions of a country by their plain names, stored and German ("UA/kiew": Kyiv City and Kyiv Oblast; "PE/lima": Lima Province and Lima region)
const plainRegions = new Map(); // CC/plain name in lower case → Set of ids
for (const [key, region] of regions) {
  const plains = [withoutOffice(region.name) || region.name, ...(german.region.get(region.id) || []).map(n => plainRegion(n, withoutOffice(region.name) || region.name))];
  for (const plain of plains) {
    const k = key.split('.')[0] + '/' + plain.toLowerCase();
    if (!plainRegions.has(k)) plainRegions.set(k, new Set());
    plainRegions.get(k).add(region.id);
  }
}

const countryIds = new Map(); // CC → { id, name }
for (const line of lines(path.join(source, 'countryInfo.txt'))) {
  if (line.startsWith('#')) continue;
  const p = line.split('\t');
  countryIds.set(p[0], { id: (p[16] || '').trim(), name: clean(p[4]) });
}

const dump = [];
for (const line of lines(path.join(source, 'cities15000.txt'))) {
  const p = line.split('\t');
  if (p[7] === 'PPLX') continue;
  const name = clean(p[1]);
  if (/DUPLICATE OF|:\/\//i.test(name)) continue; // a record GeoNames marked as the twin of another ("Redford DUPLICATE OF https://…")
  dump.push({ id: p[0].trim(), name, lat: +p[4], lon: +p[5], code: p[8], region: regions.get(p[8] + '.' + p[10]) || { id: '', name: '' } });
}

// ---- what is stored: the towns and the names of the countries of now, or those of the dumps with --renew --------------------------------------------------
const citiesFile = path.join(target, 'cities.tsv.gz');
const countriesFile = path.join(target, 'countries.tsv');
const keep = !renew && fs.existsSync(citiesFile) && fs.existsSync(countriesFile);

const km = (a, b) => {
  const rad = Math.PI / 180;
  const h = Math.sin((b.lat - a.lat) * rad / 2) ** 2 + Math.cos(a.lat * rad) * Math.cos(b.lat * rad) * Math.sin((b.lon - a.lon) * rad / 2) ** 2;
  return 2 * 6371 * Math.asin(Math.min(1, Math.sqrt(h)));
};
const byName = new Map();
const byCountry = new Map();
for (const t of dump) {
  for (const [map, key] of [[byName, t.code + '/' + t.name], [byCountry, t.code]]) {
    if (!map.has(key)) map.set(key, []);
    map.get(key).push(t);
  }
}

// the town of the dumps a stored town is: of its country and name the nearest within 25 km, else one of its country within 2 km (spelt anew where it lies)
const counted = { name: 0, position: 0, none: 0 };
const townOf = town => {
  const nearest = (pool, limit) => pool.reduce((best, t) => { const d = km(town, t); return d < best.d ? { t, d } : best; }, { t: null, d: limit }).t;
  const byItsName = nearest(byName.get(town.code + '/' + town.name) || [], 25);
  const found = byItsName || nearest(byCountry.get(town.code) || [], 2);
  counted[byItsName ? 'name' : found ? 'position' : 'none']++;
  return found;
};

let stored;
let countryNames;
if (keep) {
  stored = zlib.gunzipSync(fs.readFileSync(citiesFile)).toString('utf8').split('\n').filter(l => l.length > 0).map(line => {
    const p = line.split('\t');
    return { name: p[0], latText: p[1], lonText: p[2], lat: +p[1], lon: +p[2], code: p[3], region: p[4] || '' };
  });
  countryNames = lines(countriesFile).map(line => line.split('\t')).map(p => [p[0], p[1]]);
} else {
  stored = dump.map(t => ({ name: t.name, latText: t.lat.toFixed(4), lonText: t.lon.toFixed(4), lat: t.lat, lon: t.lon, code: t.code, region: t.region.name, town: t }));
  countryNames = [...countryIds].map(([code, c]) => [code, c.name]);
}

const towns = [];
let townsDe = 0;
const regionsDe = new Set();
for (const town of stored) {
  const found = town.town || (keep ? townOf(town) : null);
  const regionId = regionIds.get(town.code + '/' + clean(town.region)) || (found ? found.region.id : '');
  const de = germanOf('town', town.code, found && found.id, town.name);
  const regionDe = town.region ? germanOf('region', town.code, regionId, town.region) : '';
  if (de) townsDe++;
  if (regionDe) regionsDe.add(town.code + '/' + town.region);
  towns.push([town.name, town.latText, town.lonText, town.code, town.region, de, regionDe].join('\t'));
}

const countries = countryNames.map(([code, name]) => [code, name, germanOf('country', code, (countryIds.get(code) || {}).id, name)].join('\t')).sort();

fs.mkdirSync(target, { recursive: true });
fs.writeFileSync(citiesFile, zlib.gzipSync(towns.join('\n') + '\n', { level: 9 }));
fs.writeFileSync(countriesFile, countries.join('\n') + '\n');
const countriesDe = countries.filter(c => c.split('\t')[2]).length;
console.log(`${towns.length} towns${keep ? ` kept (found in the dumps by name ${counted.name}, by position ${counted.position}, not ${counted.none})` : ' of the dumps'}, `
  + `${townsDe} with a German name of their own, ${regionsDe.size} regions with one; ${countries.length} countries (${countriesDe}) written to ${target}`);
const regionsBy = rule => [...leftOut.region.values()].filter(r => r === rule).length;
console.log(`only spelt otherwise, left out (towns/regions): 1 punctuation ${leftOut.town[1]}/${regionsBy(1)}, 2 holds the stored name ${leftOut.town[2]}/${regionsBy(2)}, `
  + `3 marks ${leftOut.town[3]}/${regionsBy(3)}, 4 country ${leftOut.town[4]}/${regionsBy(4)}`);
