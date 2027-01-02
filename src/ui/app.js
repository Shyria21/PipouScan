'use strict';
const $ = (q, r = document) => r.querySelector(q);
const $$ = q => [...document.querySelectorAll(q)];
const esc = t => String(t).replace(/[&<>"']/g, c => '&#' + c.charCodeAt(0) + ';');

// ---- Liaison avec l'application ----
const wv = window.chrome.webview, waiting = new Map();
let seq = 0;
function call(cmd, args = {}, objs) {
  return new Promise((ok, no) => {
    const id = ++seq;
    waiting.set(id, { ok, no });
    objs ? wv.postMessageWithAdditionalObjects({ id, cmd, args }, objs) : wv.postMessage({ id, cmd, args });
  });
}
wv.addEventListener('message', ({ data: m }) => {
  if (m.ev === 'status') { const was = JSON.stringify(S.p); S.p = m; if (JSON.stringify(m) !== was) draw(); return; }
  if (m.ev === 'printers') { gotPrs(m.prs); draw(); if (S.v === 'print' && S.fi) preview(); if (S.v === 'dev') jobsLoad(); return; }
  if (m.ev === 'pages') { S.pages = m.pages; S.cur = S.pages.length - 1; draw(); return; }
  if (m.ev === 'mini') { S.mini = m.on; if (S.mini) docsLoad(); draw(); return; }
  if (m.ev === 'update') { const o = S.upd, busy = x => x && x.pct >= 0; S.upd = m.upd; abDraw(); if (busy(o) && busy(m.upd)) { if ($('#updp')) $('#updp').textContent = updMsg(); } else draw(); return; }
  if (m.ev === 'about') { const go = () => S.version ? about() : setTimeout(go, 100); go(); return; }
  if (m.ev === 'diag') { S.diag = m.steps; if (S.v === 'dev') draw(); return; }
  if (m.ev === 'reading') { const had = S.reading; S.reading = m.left; if (S.v === 'docs' && !S.mini) { const x = $('#reading'); if (x) x.textContent = readMsg(); if (S.q && m.left !== had) search(); } return; }
  const w = waiting.get(m.id);
  if (!w) return;
  waiting.delete(m.id);
  m.ok ? w.ok(m.data) : w.no(new Error(m.error));
});

// ---- État ----
const S = {
  v: 'home', g: 'scan', o: { scan: 0, print: 0, copy: 0 }, p: { st: 'wait', ink: [] }, cfg: {}, upd: null, later: '', busy: '', prs: { cur: '', list: [], caps: null }, found: null,
  pages: [], cur: 0, crop: null, src: 'vitre', col: 'Couleur', dpi: '300', kind: 'Texte et photo', size: 'A4', fmt: 'PDF avec texte', name: '', blank: 1, skew: 1, clean: 1, bri: 0, con: 0,
  files: [], fi: '', face: 0, pv: null, pverr: '', pcop: 1, range: '', pcol: 'Couleur', sides: 'Non', ori: 'Auto', pfmt: 'A4', media: 'Papier ordinaire', qual: 'Normale', scale: 'Ajuster', opt: 'Auto', nup: '1', rev: 0, bl: 0,
  cc: 1, ccol: 'Couleur', cz: 100, cmode: 'Document', cq: 'Normale', clight: 0,
  mini: false, diag: null, reading: 0, hits: null, startup: false, docs: null, q: '', ft: 'Tous', sel: [], jobs: null, open: {}
};
const ST = {
  wait: ['Recherche de l’imprimante…', ''], ok: ['Prête', ''],
  papier: ['Plus de papier', 'Ajoute des feuilles dans le bac. L’impression reprendra toute seule.'],
  bourrage: ['Bourrage papier', 'Ouvre le capot, retire la feuille doucement, puis referme.'],
  capot: ['Capot ouvert', 'Referme le capot de l’imprimante pour continuer.'],
  encre: ['Cartouche vide ou absente', 'Vérifie les cartouches. Tu peux quand même scanner.'],
  stop: ['Imprimante en pause', 'Regarde le message affiché sur l’écran de l’imprimante.'],
  off: ['Imprimante introuvable', 'Vérifie qu’elle est allumée et sur le même Wi-Fi. PipouScan continue de la chercher.']
};
const NAV = [['home', 'Accueil'], ['scan', 'Scanner'], ['print', 'Imprimer'], ['copy', 'Copier'], ['docs', 'Documents'], ['flash', 'Raccourcis'], 0, ['dev', 'Imprimante'], ['set', 'Réglages']];
const DOORS = [
  ['scan', 'Scanner', '#2b259c', 'facture', ['Un document', 'Plusieurs feuilles', 'Une photo'], 'Scanner maintenant'],
  ['print', 'Imprimer', '#1f62d0', 'photo', ['Un document', 'Une photo', 'Un scan récent'], 'Choisir le fichier'],
  ['copy', 'Copier', '#0b7f92', 'carte', ['À l’identique', 'Noir et blanc', 'Carte recto verso'], 'Copier maintenant']];
const COL = { black: ['Noir', 'light-dark(#15173a,#8b91b5)'], cyan: ['Cyan', '#12b5dc'], magenta: ['Magenta', '#dd2f93'], yellow: ['Jaune', '#f5c81f'] };
const inkList = () => ['black', 'cyan', 'magenta', 'yellow'].map(k => { const i = (S.p.ink || []).find(x => x.name.toLowerCase().includes(k)); return i && [...COL[k], i.level]; }).filter(Boolean);
const lvl = n => n < 0 ? '?' : n + ' %';
const off = () => ['off', 'wait'].includes(S.p.st);
const noScan = () => off() || !!S.busy || !cap().scan;
const noPrint = () => off() || !!S.busy || !cap().print;
const noCopy = () => noScan() || noPrint();

// ---- Imprimante choisie et ce qu'elle sait faire ----
const DEF = { print: true, scan: true, color: true, duplex: true, borderless: true, platen: true, feeder: true, scanColor: true, feederMax: 35, platenDpi: [150, 200, 300, 600, 1200], feederDpi: [150, 200, 300], feederMaxSize: [2550, 4200], quality: [3, 4, 5], optimize: ['auto', 'text', 'photo', 'graphics'], sizes: ['A4'], medias: ['Papier ordinaire'] };
const cap = () => S.prs.caps || DEF;
const many = () => S.prs.list.length > 1;
const prn = () => S.prs.list.find(x => x.id === S.prs.cur);
const who = () => many() ? `<select id="cur" class="who" aria-label="Imprimante utilisée" ${S.busy ? 'disabled' : ''}>${S.prs.list.map(x => `<option value="${x.id}" ${x.id === S.prs.cur ? 'selected' : ''}>${esc(x.name)}</option>`).join('')}</select>` : '';
const photoMedia = () => cap().medias.find(m => /papier photo/i.test(m)) || cap().medias[0];
const plain = () => cap().medias.includes('Papier ordinaire') ? 'Papier ordinaire' : cap().medias[0];
function gotPrs(p) {
  const other = S.prs.cur && S.prs.cur !== p.cur;
  S.prs = p;
  // Une autre imprimante : on repart de réglages sûrs plutôt que de garder ceux de la précédente.
  if (other) Object.assign(S, { pcol: 'Couleur', ccol: 'Couleur', sides: 'Non', nup: '1', bl: 0, src: 'vitre', col: 'Couleur', dpi: '300', size: 'A4', pfmt: 'A4', qual: 'Normale', cq: 'Normale', opt: 'Auto', media: plain(), jobs: null, diag: null });
  fit();
}
// 400 ppp n'est proposé que si le scanner ne connaît pas 300.
const allDpi = () => ['150', '200', (S.src === 'vitre' ? cap().platenDpi : cap().feederDpi).includes(300) ? '300' : '400', '600', '1200'];
const dpis = () => { const c = cap(), l = S.src === 'vitre' ? c.platenDpi : c.feederDpi; return allDpi().filter(d => l.includes(+d)); };
const scanSizes = () => S.src === 'vitre' ? ['A4', 'A5', 'Letter', '10 × 15 cm', '13 × 18 cm', 'Carte'] : ['A4', 'A5', 'Letter', ...(cap().feederMaxSize[1] >= 4100 ? ['Legal'] : [])];
const quals = () => ['Brouillon', 'Normale', 'Supérieure'].filter((_, i) => i === 1 || cap().quality.includes(i + 3));
const opts = () => ['Auto', ...[['Texte', 'text'], ['Photo', 'photo'], ['Graphiques', 'graphics']].filter(x => cap().optimize.includes(x[1])).map(x => x[0])];
/** Ramène chaque réglage à une valeur que l'imprimante accepte. */
function fit() {
  const c = cap(), first = (k, l) => { if (l.length && !l.includes(S[k])) S[k] = l[0]; };
  first('pfmt', c.sizes); if (!c.medias.includes(S.media)) S.media = plain();
  if (!c.color) S.pcol = S.ccol = 'Noir';
  if (!c.scanColor && S.col === 'Couleur') S.col = 'Gris';
  if (!c.duplex) { S.sides = 'Non'; if (S.nup === 'Livret') S.nup = '1'; }
  if (!c.borderless) S.bl = 0;
  if (!quals().includes(S.qual)) S.qual = 'Normale';
  if (!quals().includes(S.cq)) S.cq = 'Normale';
  if (!opts().includes(S.opt)) S.opt = 'Auto';
  if (S.src === 'vitre' && !c.platen) S.src = 'chargeur';
  if (S.src !== 'vitre' && !c.feeder) S.src = 'vitre';
  const l = dpis(); if (l.length && !l.includes(S.dpi)) S.dpi = l.find(d => +d >= +S.dpi) || l.at(-1);
  first('size', scanSizes());
}
const bad = () => !['ok', 'wait'].includes(S.p.st);
const stName = () => S.p.st === 'ok' && S.p.busy ? 'Impression en cours' : ST[S.p.st][0];
const pl = (n, w) => `${n} ${w}${n > 1 ? 's' : ''}`;

// ---- Petits composants ----
const seg = (k, o, dis = []) => `<div class="seg" role="group">${o.map(x => { const [v, l] = Array.isArray(x) ? x : [x, x]; return `<button id="${k}-${v}" data-set="${k}" data-v="${v}" aria-pressed="${S[k] == v}" ${dis.includes(v) ? 'disabled' : ''}>${l}</button>`; }).join('')}</div>`;
const F = (l, c) => `<div class="f"><span>${l}</span>${c}</div>`;
const sel = (k, l, o) => `<label><span>${l}</span><select id="${k}" data-k="${k}">${o.map(x => `<option ${S[k] == x ? 'selected' : ''}>${x}</option>`).join('')}</select></label>`;
const sw = (k, l, h = '') => `<label class="sw"><div>${l}${h ? `<p class="m s">${h}</p>` : ''}</div><input type="checkbox" id="${k}" data-c="${k}" ${S[k] ? 'checked' : ''}></label>`;
const rng = (k, l, a, b) => `<label><span>${l} : <output id="${k}o">${S[k]}</output></span><input type="range" id="${k}" data-r="${k}" min="${a}" max="${b}" value="${S[k]}"></label>`;
const num = (k, l) => `<label><span>${l}</span><input type="number" id="${k}" data-k="${k}" min="1" max="99" value="${S[k]}"></label>`;
const act = (a, l, c = '', x = '') => `<button class="b ${c}" data-a="${a}" ${x}>${l}</button>`;
const tool = (a, l, i, x = '') => `<button class="ic" data-a="${a}" title="${esc(l)}" aria-label="${esc(l)}" ${x}>${ic(i)}</button>`;
const inks = h => inkList().length ? `<div class="inks" style="--h:${h}px">${inkList().map(([n, c, l]) => `<div class="ink"><i style="--l:${Math.max(0, l)}%;--c:${c}"></i><b>${lvl(l)}</b>${n}</div>`).join('')}</div>` : '<p class="m">Niveaux indisponibles pour le moment.</p>';
const pills = () => inkList().map(([n, c, l]) => `<span class="pill" title="${n}"><i style="--l:${Math.max(0, l)}%;--c:${c}"></i>${lvl(l)}</span>`).join('');
const pg = (p, w) => `<img src="/page/${p.id}/${w}/${p.rev}" alt="" draggable="false">`;
const demo = k => `<svg viewBox="0 0 210 297"><rect width="210" height="297" fill="#fff"/>${art[k]}</svg>`;
const cssLook = () => `filter:brightness(${1 + S.bri / 100}) contrast(${1 + S.con / 100})`;
const beam = '<i class="beam"></i>';

// ---- Écrans ----
const V = {
  home: () => `<div class="dr"><div class="pn">${DOORS.map(([k, n, c, a, o, go]) => {
    const on = S.g === k, N = S.pages.length, mine = S.busy === k, done = k === 'scan' && N && !mine;
    const dis = k === 'print' ? !!S.busy || !cap().print : k === 'scan' ? noScan() : noCopy(), miss = k !== 'print' && !cap().scan ? 'Cette imprimante n’a pas de scanner.' : k !== 'scan' && !cap().print ? 'Cette imprimante ne sait pas imprimer sans pilote.' : '';
    return `<section class="${on ? 'on' : ''}" style="background:${c}" data-a="door" data-v="${k}"><div class="ar"><span class="pp">${k === 'scan' && N ? pg(S.pages[S.cur], 500) : demo(k === 'copy' && S.o.copy < 2 ? 'courrier' : a)}</span>${mine ? beam : ''}</div><h2><button data-a="door" data-v="${k}">${n}</button></h2><div class="opt">${done
      ? `<p>${N} page${N > 1 ? 's prêtes' : ' prête'}</p><button class="go" data-a="save" ${S.busy ? 'disabled' : ''}>Enregistrer</button><button data-a="hscan" ${dis ? 'disabled' : ''}>Ajouter une page</button><button data-a="go" data-v="scan">Retoucher</button><button class="ln" data-a="clear">Abandonner ce scan</button>`
      : miss ? `<p>${miss}</p>` : `${o.map((x, i) => `<button id="o-${k}${i}" data-a="opt" data-v="${k}${i}" aria-pressed="${S.o[k] == i}" ${S.busy ? 'disabled' : ''}>${x}</button>`).join('')}${k === 'copy' ? `<div class="stp"><span>Copies</span><button data-a="cop" data-v="-1" aria-label="Une copie de moins">−</button><b>${S.cc}</b><button data-a="cop" data-v="1" aria-label="Une copie de plus">+</button></div>` : ''}<button class="go" data-a="h${k}" ${dis ? 'disabled' : ''}>${mine ? 'En cours…' : k === 'print' && S.o.print == 2 ? 'Choisir un scan' : go}</button>${mine ? '<button class="ln" data-a="stop">Annuler</button>' : `<button class="ln" data-a="full" data-v="${k}">Tous les réglages</button>`}`}</div></section>`;
  }).join('')}</div><footer><b><i class="dot ${bad() ? 'x' : S.p.st === 'wait' ? 'w' : ''}"></i>${who()}${stName()}</b>${pills()}<span>${[['docs', 'Documents'], ['flash', 'Raccourcis'], ['dev', 'Imprimante'], ['set', 'Réglages']].map(x => `<button data-a="go" data-v="${x[0]}">${x[1]}</button>`).join('')}<button data-a="about">À propos</button></span></footer></div>`,

  scan: () => {
    const p = S.pages[S.cur], adf = S.src !== 'vitre', mine = S.busy === 'scan';
    const c = cap();
    return `<div class="row sp"><h1>Scanner</h1>${who()}</div>${c.scan ? '' : '<p class="note">Cette imprimante n’a pas de scanner. Choisis-en une autre pour scanner.</p>'}<div class="work"><div><div class="stage"><div class="tools">${S.crop && p
      ? `<span style="padding:9px 10px">Ajuste le cadre avec les coins</span>${act('cropok', 'Recadrer', 'p t2')}${act('cropno', 'Annuler', 't2')}`
      : `${tool('rot', 'Pivoter', 'rot', p ? '' : 'disabled')}${tool('crop', 'Recadrer', 'crop', p ? '' : 'disabled')}${p?.cropped ? act('uncrop', 'Page entière', 't2') : ''}${tool('mvl', 'Déplacer la page avant', 'left', S.cur > 0 ? '' : 'disabled')}${tool('mvr', 'Déplacer la page après', 'right', S.cur < S.pages.length - 1 ? '' : 'disabled')}${tool('delp', 'Supprimer la page', 'del', p ? '' : 'disabled')}<span class="m s" style="margin-left:auto;padding-right:10px">${p ? `Page ${S.cur + 1} sur ${S.pages.length}` : ''}</span>`}</div>
<div class="bed">${mine ? beam : ''}${p ? `<div class="pageimg" id="pg" style="--r:${p.w / p.h}"><div style="${cssLook()}">${pg(p, 1100)}</div>${S.crop ? cropBox() : ''}</div>` : `<div style="text-align:center"><h2>${mine ? 'Numérisation en cours…' : 'Aucune page'}</h2><p>${mine ? 'La première page va apparaître ici.' : 'Pose un document sur la vitre ou dans le chargeur.'}</p></div>`}</div></div>
<div class="strip">${S.pages.map((x, k) => `<button data-a="pg" data-v="${k}" aria-pressed="${k === S.cur}"><span class="th">${pg(x, 160)}</span>${k + 1}</button>`).join('')}</div></div>
<div class="col">${F('Source', seg('src', [['vitre', 'Vitre'], ['chargeur', 'Chargeur'], ['rv', 'Recto verso']], [...(c.platen ? [] : ['vitre']), ...(c.feeder ? [] : ['chargeur', 'rv'])]))}${adf ? `<p class="m s">${S.src === 'rv' ? c.feederDuplex ? 'Le chargeur lit les deux faces en un seul passage.' : 'Le chargeur lit une seule face. PipouScan scanne les rectos, te fait retourner la pile, puis remet les pages dans l’ordre.' : `${c.feederMax ? `Jusqu’à ${c.feederMax} feuilles, ` : ''}${dpis().at(-1) || 300} ppp au maximum.`}</p>` : ''}
${F('Couleur', seg('col', ['Couleur', 'Gris', ['Noir', 'Noir et blanc']], c.scanColor ? [] : ['Couleur']))}${F('Résolution (ppp)', seg('dpi', allDpi(), allDpi().filter(d => !dpis().includes(d))))}
<div class="row" style="flex-wrap:nowrap">${sel('size', 'Taille', scanSizes())}${sel('kind', 'Contenu', ['Texte et photo', 'Texte', 'Photo'])}</div>
${mine ? act('stop', 'Annuler le scan', 'big') : act('scan', ic('scan') + (S.pages.length ? 'Scanner une page de plus' : 'Scanner'), 'p big', noScan() ? 'disabled' : '')}
<div class="row" style="flex-wrap:nowrap"><label><span>Nom du document</span><input id="name" data-k="name" placeholder="Scan" maxlength="120" value="${esc(S.name)}"></label>${sel('fmt', 'Format', ['PDF avec texte', 'PDF', 'JPEG', 'PNG', 'TIFF'])}</div>
${act('save', S.busy === 'save' ? (S.fmt === 'PDF avec texte' ? 'Lecture du texte…' : 'Enregistrement…') : S.pages.length ? `Enregistrer ${pl(S.pages.length, 'page')}` : 'Enregistrer', '', S.pages.length && !S.busy ? '' : 'disabled')}
<details ${S.open.d1 ? 'open' : ''} data-d="d1"><summary>Corrections</summary><div>${sw('skew', 'Redresser la page')}${sw('clean', 'Noirs francs et fond blanc')}${rng('bri', 'Luminosité', -50, 50)}${rng('con', 'Contraste', -50, 50)}${sw('blank', 'Retirer les pages blanches', 'Avec le chargeur')}</div></details>
<p class="m s">Dossier : ${esc(S.cfg.folder || '')}</p></div></div>`;
  },

  print: () => {
    const f = S.files.find(x => x.id === S.fi), e = S.pv, mine = S.busy === 'print';
    const c = cap();
    return `<div class="row sp"><h1>Imprimer</h1>${who()}</div>${c.print ? '' : '<p class="note">Cette imprimante ne sait pas imprimer sans le pilote de son fabricant.</p>'}<div class="work"><div><div class="stage"><div class="tools"><span style="padding:9px 10px" class="cut">${f ? esc(f.name) : 'Aucun fichier'}</span><span style="margin-left:auto" class="row" id="pvbar">${pvBar()}</span></div><div class="bed" id="pv">${pvBody()}</div></div>
<div class="drop" style="margin-top:14px"><div class="row" style="justify-content:center"><span>Dépose ici des PDF ou des images</span>${act('pick', 'Choisir des fichiers')}</div></div>
${S.files.map(x => `<div class="row" style="flex-wrap:nowrap"><button class="li" data-a="pf" data-v="${x.id}"><div><b>${esc(x.name)}</b><span class="m s">${pl(x.count, 'page')}${x.id === S.fi ? ', aperçu affiché' : ''}</span></div></button>${tool('rmf', 'Retirer ' + x.name, 'del', `data-v="${x.id}"`)}</div>`).join('')}</div>
<div class="col"><div class="row" style="flex-wrap:nowrap">${num('pcop', 'Copies')}<label><span>Pages</span><input id="range" data-k="range" placeholder="Toutes" value="${esc(S.range)}" title="Exemple : 1-3, 5"></label></div>
${F('Couleur', seg('pcol', ['Couleur', ['Noir', 'Noir et blanc']], c.color ? [] : ['Couleur']))}${F('Recto verso', seg('sides', ['Non', 'Bord long', 'Bord court'], c.duplex ? [] : ['Bord long', 'Bord court']))}${F('Orientation', seg('ori', ['Auto', 'Portrait', 'Paysage']))}
<div class="row" style="flex-wrap:nowrap">${sel('pfmt', 'Format', c.sizes)}${sel('qual', 'Qualité', quals())}</div>${sel('media', 'Papier', c.medias)}
${act('print', ic('print') + (mine ? 'Envoi en cours…' : off() ? ST[S.p.st][0] : 'Imprimer'), 'p big', f && e && !S.pverr && !noPrint() ? '' : 'disabled')}
<details ${S.open.d3 ? 'open' : ''} data-d="d3"><summary>Mise en page</summary><div class="col">${F('Pages par feuille', seg('nup', ['1', '2', '4', '6', 'Livret'], c.duplex ? [] : ['Livret']))}${S.nup === 'Livret' ? '<p class="m s">Deux pages par face, dans l’ordre d’un livret. Plie la pile au milieu. Le recto verso est réglé tout seul.</p>' : ''}${sel('scale', 'Échelle', ['Ajuster', 'Remplir', 'Taille réelle'])}${sel('opt', 'Optimiser pour', opts())}<div>${c.borderless ? sw('bl', 'Sans bordure', 'Pour le papier photo') : ''}${sw('rev', 'Ordre inverse')}</div></div></details></div></div>`;
  },

  copy: () => {
    const mine = S.busy === 'copy', card = S.cmode === 'Carte';
    const c = cap();
    return `<div class="row sp"><h1>Copier</h1>${who()}</div>${c.scan && c.print ? '' : '<p class="note">Pour copier, il faut une imprimante qui a aussi un scanner.</p>'}<div class="work"><div class="stage" style="grid-template-rows:1fr"><div class="bed">${mine ? beam : ''}<div class="sheet" style="overflow:hidden"><div id="cp" style="height:100%;${copyLook()}">${demo(card ? 'carte' : S.cmode === 'Photo' ? 'photo' : 'courrier')}</div></div></div></div>
<div class="col">${F('Type', seg('cmode', ['Document', ['Carte', 'Carte recto verso'], 'Photo']))}<p class="m s">${card ? 'Pose la carte dans le coin repéré de la vitre. PipouScan scanne le recto puis le verso, et les place sur une seule feuille à taille réelle.' : 'Pose l’original sur la vitre, face vers le bas. L’aperçu montre l’effet des réglages.'}</p>${num('cc', 'Copies')}${F('Couleur', seg('ccol', ['Couleur', ['Noir', 'Noir et blanc']], c.color ? [] : ['Couleur']))}${card ? '' : rng('cz', 'Taille en %', 25, 200)}${rng('clight', 'Luminosité', -50, 50)}${F('Qualité', seg('cq', quals()))}${mine ? act('stop', 'Annuler la copie', 'big') : act('copy', ic('copy') + (off() ? ST[S.p.st][0] : `Lancer ${pl(S.cc, 'copie')}`), 'p big', noCopy() ? 'disabled' : '')}</div></div>`;
  },

  docs: () => `<div class="row sp"><h1>Documents</h1><div style="width:270px">${seg('ft', ['Tous', 'PDF', 'Images'])}</div></div><div class="row" style="margin-top:16px;align-items:end"><label><span>Chercher dans les noms et dans le texte des documents</span><input id="q" type="search" placeholder="assurance, garantie…" value="${esc(S.q)}"></label>${act('folder', 'Ouvrir le dossier')}</div><p class="m s" id="reading" role="status" style="min-height:20px;margin-top:6px">${readMsg()}</p><div id="res">${res()}</div>`,

  dev: () => `<h1>Imprimante</h1><div class="two" style="margin-top:20px"><div class="col" style="gap:24px"><section><h2 style="margin-bottom:12px">Encre restante</h2>${inks(170)}<p class="m s" style="margin-top:10px">Niveaux donnés par l’imprimante.</p></section>
<section class="pan"><div class="row sp"><h2>Diagnostic</h2>${act('diag', S.busy === 'diag' ? 'Vérification…' : 'Tout vérifier', 'p', S.busy ? 'disabled' : '')}</div><p class="m s" style="margin-top:4px">Trouve ce qui bloque et dit quoi faire. Rien n’est imprimé.</p>${S.diag ? `<div class="dg">${S.diag.map(d => `<div><i class="dot ${DOT[d.st]}"></i><p><b>${esc(d.name)}</b><br>${esc(d.text)}</p></div>`).join('')}</div>` : ''}</section>
<section class="pan"><div class="row sp"><h2>File d’attente</h2><div class="row">${S.jobs?.length ? act('clearjobs', 'Tout annuler', 't2') : ''}${act('jobs', 'Actualiser', 't2')}</div></div>${S.jobs === null ? '<p class="m" style="margin-top:8px">Lecture…</p>' : S.jobs.length ? S.jobs.map(x => `<div class="row sp" style="flex-wrap:nowrap;margin-top:8px"><div><b>${esc(x.name)}</b><p class="m s">${esc(x.label)}</p></div>${tool('canceljob', 'Annuler ' + x.name, 'del', `data-v="${x.id}"`)}</div>`).join('') : '<p class="m" style="margin-top:8px">Rien en attente.</p>'}</section></div>
<div class="col"><section class="pan"><h2>État</h2><dl><dt>Statut</dt><dd><i class="dot ${bad() ? 'x' : S.p.st === 'wait' ? 'w' : ''}"></i>${stName()}</dd><dt>Modèle</dt><dd>${esc(S.p.model || 'Inconnu')}</dd><dt>Bac</dt><dd>${esc(paper())}</dd><dt>Chargeur</dt><dd>${!cap().feeder || !cap().scan ? 'Aucun' : /Loaded/.test(S.p.adf) ? 'Feuilles en place' : /Empty/.test(S.p.adf) ? 'Vide' : 'Inconnu'}</dd><dt>Adresse</dt><dd>${esc(S.p.host || prn()?.host || 'Inconnue')}</dd></dl></section>
<section class="pan col"><h2>Mes imprimantes</h2><div>${S.prs.list.map(x => `<div class="row prn" style="flex-wrap:nowrap"><button class="li" id="use-${x.id}" data-a="use" data-v="${x.id}" aria-pressed="${x.id === S.prs.cur}" ${S.busy ? 'disabled' : ''}><div><b>${esc(x.name)}</b><span class="m s">${x.id === S.prs.cur ? 'Utilisée' : 'Cliquer pour utiliser'}, ${esc(x.host)}${x.scan ? '' : ', sans scanner'}</span></div></button>${tool('renp', 'Renommer ' + x.name, 'pen', `data-v="${x.id}"`)}${many() ? tool('delp2', 'Retirer ' + x.name, 'del', `data-v="${x.id}"`) : ''}</div>`).join('') || '<p class="m s">Aucune pour l’instant.</p>'}</div>${act('addp', ic('plus') + 'Ajouter une imprimante', 'p', S.busy ? 'disabled' : '')}${S.p.st === 'off' ? act('find', S.busy === 'find' ? 'Recherche…' : 'Chercher à nouveau', '', S.busy ? 'disabled' : '') : ''}</section>
<section class="pan col"><h2>Entretien</h2><p class="s m">Nettoyage, alignement et réglages avancés se font depuis la page interne de l’imprimante ou son écran.</p>${act('webpage', 'Ouvrir la page interne', '', off() ? 'disabled' : '')}</section></div></div>`,

  set: () => `<h1>Réglages</h1><div style="max-width:640px;margin-top:20px" class="col"><section class="pan col"><h2>Apparence</h2>${seg('theme', ['Système', 'Clair', 'Sombre'])}<h3>Icône de PipouScan</h3><div class="ics">${[['Noir', 'noir', 'Fond noir'], ['Blanc', 'blanc', 'Fond blanc'], ['Sans fond', 'sans', 'Sans fond']].map(x => `<button id="ic-${x[1]}" data-a="icon" data-v="${x[0]}" aria-pressed="${S.cfg.icon === x[0]}"><img src="icone-${x[1]}.png" alt="">${x[2]}</button>`).join('')}</div><p class="m s">${S.installed ? 'Sur le bureau, dans le menu Démarrer et près de l’horloge. Si PipouScan est épinglé à la barre des tâches, épingle-le à nouveau.' : 'Pour la fenêtre et près de l’horloge. Installe PipouScan pour l’avoir aussi sur le bureau.'}</p></section>
<section class="pan col"><h2>Enregistrement</h2><div><p class="m s">Dossier des scans</p><p style="overflow-wrap:anywhere">${esc(S.cfg.folder || '')}</p></div><div class="row">${act('pickfolder', 'Changer de dossier')}${act('folder', 'Ouvrir')}</div><label><span>Modèle de nom</span><input id="tpl" value="${esc(S.cfg.template || '')}"></label><p class="s m">Exemple : <b id="ex">${esc(example())}</b>. Champs possibles : {date}, {heure}, {nom}</p></section>
<section class="pan"><h2>Windows</h2><label class="sw"><div>Garder PipouScan près de l’horloge<p class="m s">Fermer la fenêtre le laisse prêt. Un clic sur l’icône ouvre le Mini.</p></div><input type="checkbox" id="tray" ${S.cfg.tray ? 'checked' : ''}></label><label class="sw"><div>Lancer au démarrage de Windows<p class="m s">Discrètement, sans ouvrir de fenêtre.</p></div><input type="checkbox" id="startup" ${S.startup ? 'checked' : ''}></label>${act('mini', 'Ouvrir le Mini')}</section>
<section class="pan"><h2>Vie privée</h2><p style="margin-top:6px">Pas de compte, pas de publicité. PipouScan parle seulement à tes imprimantes, et à GitHub pour savoir si une nouvelle version existe. Tes scans restent sur ce PC. Le texte est lu par Windows, sans Internet, et gardé chiffré pour la recherche.</p><p class="m s" style="margin-top:8px;overflow-wrap:anywhere">Réglages et données : ${esc(S.dir || '')}</p>${S.ocr === false ? '<p style="margin-top:8px">La lecture de texte n’est pas disponible : ajoute le français dans Paramètres Windows, Heure et langue.</p>' : ''}</section>
<section class="pan"><h2>Mises à jour</h2><label class="sw"><div>Me prévenir des nouvelles versions<p class="m s">Rien n’est installé sans ton accord.</p></div><input type="checkbox" id="updates" ${S.cfg.updates ? 'checked' : ''}></label>${act('chkupd', S.busy === 'upd' ? 'Recherche…' : 'Chercher maintenant', '', S.busy ? 'disabled' : '')}</section>
<section class="pan row sp"><div><h2>À propos</h2><p class="m s">PipouScan, version ${esc(S.version || '')}</p></div>${act('about', 'Voir')}</section></div>`
};
const paper = () => { const m = S.p.media || ''; if (S.p.st === 'papier') return 'Vide'; const k = { iso_a4: 'A4', iso_a5: 'A5', iso_a6: 'A6', na_letter: 'Letter', na_legal: 'Legal', 'na_index-4x6': '10 × 15 cm' }; return k[Object.keys(k).find(x => m.startsWith(x))] || m || 'Inconnu'; };
const z2 = n => String(n).padStart(2, '0');
function example() { const d = new Date(); return ($('#tpl')?.value ?? S.cfg.template ?? '').replace('{date}', `${d.getFullYear()}-${z2(d.getMonth() + 1)}-${z2(d.getDate())}`).replace('{heure}', z2(d.getHours()) + 'h' + z2(d.getMinutes())).replace('{nom}', S.name || 'Scan') + '.pdf'; }
const copyLook = () => `transform:scale(${S.cmode === 'Carte' ? 1 : S.cz / 100});transform-origin:0 0;filter:brightness(${1 + S.clight / 100}) ${S.ccol === 'Couleur' ? '' : 'grayscale(1)'}`;
function res() {
  if (!S.docs) return '<p style="margin-top:30px">Lecture du dossier…</p>';
  if (!S.docs.length) return '<p style="margin-top:30px">Tes scans enregistrés apparaîtront ici.</p>';
  const hit = S.q.trim() && S.hits, r = S.docs.filter(d => (S.ft === 'Tous' || (d.type === 'PDF') === (S.ft === 'PDF')) && (!hit || d.id in hit)), n = S.sel.length;
  return (r.length ? `<div class="docs">${r.map(d => `<button class="doc" data-a="sel" data-v="${d.id}" aria-pressed="${S.sel.includes(d.id)}"><div class="pv"><img loading="lazy" src="/doc/${d.id}/240" alt="" draggable="false"></div><b>${esc(d.name)}</b><span class="m s">${d.type}, ${new Date(d.date).toLocaleDateString('fr-FR', { day: 'numeric', month: 'short', year: 'numeric' })}${d.dir ? ', ' + esc(d.dir) : ''}</span>${hit && hit[d.id] ? `<span class="s hit">${esc(hit[d.id])}</span>` : ''}${S.sel.length > 1 && S.sel.includes(d.id) ? `<i class="rank">${S.sel.indexOf(d.id) + 1}</i>` : ''}</button>`).join('')}</div>` : '<p style="margin-top:30px">Aucun document ne correspond à cette recherche.</p>')
    + (n ? `<div class="bar"><b>${n} sélectionné${n > 1 ? 's' : ''}</b>${n === 1 ? '<button data-a="opendoc">Ouvrir</button><button data-a="reveal">Voir le dossier</button><button data-a="ren">Renommer</button><button data-a="copydoc">Copier</button>' : '<button data-a="merge">Fusionner</button>'}<button data-a="dprint">Imprimer</button><button data-a="deld">Supprimer</button></div>` : '');
}

const readMsg = () => S.reading ? `Lecture du texte des documents : encore ${S.reading}` : '';
let qt, qn = 0;
async function search() {
  const n = ++qn, q = S.q.trim();
  const h = q ? Object.fromEntries((await call('search', { q })).map(x => [x.id, x.hit])) : null;
  if (n !== qn) return;
  S.hits = h;
  if (S.v === 'docs' && $('#res')) $('#res').innerHTML = res();
}

// ---- Mes imprimantes ----
async function useP(id) {
  if (id === S.prs.cur) return;
  try { const p = await call('selectPrinter', { id }); gotPrs(p); toast(`${prn().name} est maintenant utilisée`); } catch (e) { toast(e.message); }
  draw();
}
let fn = 0;
function addForm() {
  ask(`<h2>Ajouter une imprimante</h2><p class="m s" style="margin-top:6px">Elle doit être allumée et sur le même réseau que ce PC.</p><div id="found" role="status" style="margin:14px 0"></div>
<details><summary>Saisir son adresse</summary><div class="col" style="gap:10px"><label><span>Adresse affichée dans les réglages réseau de l’imprimante</span><input id="host" placeholder="192.168.1.20" maxlength="250"></label>${act('addm', 'Ajouter cette adresse')}</div></details><p id="adderr" role="alert" class="s err"></p><div class="row" style="margin-top:16px">${act('again', 'Chercher à nouveau')}${act('close', 'Fermer')}</div>`);
  searchP();
}
async function searchP() {
  const n = ++fn, box = $('#found'); if (!box) return;
  box.innerHTML = '<p>Recherche sur le réseau…</p>'; $('#adderr').textContent = '';
  let l; try { l = await call('searchPrinters'); } catch (e) { l = []; }
  if (n !== fn || !$('#found')) return;
  $('#found').innerHTML = l.map(x => `<div class="row fnd"><div><b>${esc(x.model || x.host)}</b><p class="m s">${x.host}, ${[x.print && (x.color ? 'couleur' : 'noir et blanc'), x.print && x.duplex && 'recto verso', x.scan ? 'scanner' : 'sans scanner'].filter(Boolean).join(', ')}</p></div>${x.known ? '<span class="m s">Déjà ajoutée</span>' : act('addh', 'Ajouter', 'p t2', `data-v="${esc(x.host)}"`)}</div>`).join('') + (l.some(x => !x.known) ? '' : '<p class="m s">Aucune nouvelle imprimante trouvée. Si elle est allumée, saisis son adresse ci-dessous.</p>');
}
let adding = false;
async function addP(host) {
  if (adding) return;
  adding = true; $('#adderr').textContent = 'Connexion à l’imprimante…';
  try { const r = await call('addPrinter', { host, name: '' }); gotPrs(r.prs); shut(); toast(r.known ? `${r.name} était déjà dans ta liste` : `${r.name} ajoutée et utilisée`); draw(); }
  catch (e) { if ($('#adderr')) $('#adderr').textContent = e.message; } finally { adding = false; }
}

// ---- Mini ----
function miniView() {
  const d = S.docs?.[0], mine = S.busy;
  return `<div class="mi"><div class="hd"><i class="dot ${bad() ? 'x' : S.p.st === 'wait' ? 'w' : ''}"></i>${many() ? `${who()}<span class="s st">${stName()}</span>` : `<b>${stName()}</b>`}${act('big', 'Agrandir', 't2')}<button class="ic" data-a="hide" title="Fermer le Mini" aria-label="Fermer le Mini">${ic('x')}</button></div>${bad() ? `<p class="s">${ST[S.p.st][1]}</p>` : ''}${updMini()}
<div class="q3"><button data-a="quick" ${noScan() || !cap().platen ? 'disabled' : ''}>${ic('scan')}Scanner</button><button data-a="miniprint" ${cap().print ? '' : 'disabled'}>${ic('print')}Imprimer</button><button data-a="minicopy" ${noCopy() ? 'disabled' : ''}>${ic('copy')}Copier</button></div>
<div class="last">${mine ? beam : ''}${mine ? `<div class="ls"><b>${mine === 'copy' ? 'Copie en cours…' : 'Scan en cours…'}</b><p class="m s">${mine === 'copy' ? 'Une copie couleur de la page posée sur la vitre.' : 'Le document sera enregistré automatiquement.'}</p><button data-a="stop">Annuler</button></div>` : d ? `<span class="pap"><img src="/doc/${d.id}/300" alt=""></span><div class="ls"><b>${esc(d.name)}</b><button data-a="mopen">Ouvrir</button><button data-a="mcopy">Copier</button><button data-a="mdir">Voir le dossier</button></div>` : '<p>Ton prochain scan apparaîtra ici.</p>'}</div>
<div class="sc3">${(S.cfg.shortcuts || []).slice(0, 4).map((s, i) => `<button data-a="runsc" data-v="${i}" ${noScan() ? 'disabled' : ''}>${ic('flash')}<span>${esc(s.name)}</span></button>`).join('')}</div><div class="row sp">${pills()}</div></div>`;
}
const scSteps = s => [`Scanner ${s.source === 'chargeur' ? 'tout le chargeur' : 'sur la vitre'}, ${s.color === 'Noir' ? 'noir et blanc' : s.color.toLowerCase()}, ${s.dpi} ppp`, s.source === 'chargeur' && 'Retirer les pages blanches', s.fix && 'Redresser et nettoyer', s.fmt === 'PDF avec texte' && 'Lire le texte', `Enregistrer en ${s.fmt}${s.folder ? ' dans ' + s.folder : ''}`].filter(Boolean);
V.flash = () => `<div class="row sp"><h1>Raccourcis</h1>${act('newsc', ic('plus') + 'Nouveau raccourci', 'p')}</div><p class="m" style="margin-top:6px">Un scan complet en un clic, enregistré au bon endroit.</p><div class="cards">${(S.cfg.shortcuts || []).map((s, i) => `<section class="pan"><div class="row sp" style="flex-wrap:nowrap"><h2 class="cut" style="max-width:none">${esc(s.name)}</h2>${tool('delsc', 'Supprimer ' + s.name, 'del', `data-v="${i}"`)}</div><ol class="steps">${scSteps(s).map(x => `<li>${esc(x)}</li>`).join('')}</ol><div class="row">${act('runsc', ic('flash') + 'Lancer', 'p', `data-v="${i}" ${noScan() ? 'disabled' : ''}`)}${act('editsc', 'Modifier', '', `data-v="${i}"`)}</div></section>`).join('') || '<p>Aucun raccourci. Crées-en un pour tes scans habituels.</p>'}</div>${S.busy === 'short' ? `<div class="bar"><b>Raccourci en cours…</b><button data-a="stop">Annuler</button></div>` : ''}`;
let scI = -1;
function scForm(i) {
  scI = i;
  const s = S.cfg.shortcuts[i] || { name: '', source: 'vitre', color: 'Couleur', dpi: 300, kind: 'Texte et photo', fmt: 'PDF avec texte', docName: '', folder: '', fix: true };
  const op = (id, l, o, v) => `<label><span>${l}</span><select id="${id}">${o.map(x => { const [a, b] = Array.isArray(x) ? x : [x, x]; return `<option value="${a}" ${a == v ? 'selected' : ''}>${b}</option>`; }).join('')}</select></label>`;
  ask(`<h2>${i < 0 ? 'Nouveau raccourci' : 'Modifier le raccourci'}</h2><div class="col" style="margin:14px 0 18px;gap:10px"><label><span>Nom du raccourci</span><input id="scn" maxlength="40" value="${esc(s.name)}"></label><div class="row" style="flex-wrap:nowrap">${op('scs', 'Source', [['vitre', 'Vitre'], ['chargeur', 'Chargeur']], s.source)}${op('scc', 'Couleur', ['Couleur', 'Gris', ['Noir', 'Noir et blanc']], s.color)}</div><div class="row" style="flex-wrap:nowrap">${op('scd', 'Résolution', [150, 200, 300, 600], s.dpi)}${op('scf', 'Format', ['PDF avec texte', 'PDF', 'JPEG', 'PNG', 'TIFF'], s.fmt)}</div>${op('sck', 'Contenu', ['Texte et photo', 'Texte', 'Photo'], s.kind)}<div class="row" style="flex-wrap:nowrap"><label><span>Nom des documents</span><input id="scx" maxlength="80" placeholder="Facture" value="${esc(s.docName)}"></label><label><span>Sous-dossier</span><input id="scp" maxlength="60" placeholder="Factures" value="${esc(s.folder)}"></label></div><label class="sw"><div>Redresser et nettoyer</div><input type="checkbox" id="scz" ${s.fix ? 'checked' : ''}></label></div><div class="row">${act('savesc', i < 0 ? 'Créer' : 'Enregistrer', 'p')}${act('close', 'Annuler')}</div>`);
}
async function runShort(i) {
  const r = await work('short', () => call('shortcut', { index: i }));
  S.docs = null; docsLoad();
  if (r) toast(r.count > 1 ? `${r.count} fichiers enregistrés` : `Enregistré : ${r.name}`, ...(S.mini ? [] : ['Voir', () => { A.go('docs'); draw(); }]));
}
const setSc = async list => { S.cfg = await call('setShortcuts', { list }); };
const DOT = { ok: '', warn: 'w', bad: 'x' };

// ---- Mise à jour ----
const updMsg = () => S.upd.pct >= 100 ? 'Installation, PipouScan va se rouvrir…' : `Téléchargement : ${S.upd.pct} %`;
const updBar = () => {
  const u = S.upd;
  if (!u || u.pct < 0 && S.later === u.version) return '';
  return `<div class="alert upd" role="status"><div><h3>PipouScan ${esc(u.version)} est disponible</h3><p id="updp">${u.pct >= 0 ? updMsg() : `Tu as la version ${esc(S.version)}. Tes réglages seront gardés.`}</p></div>${u.pct >= 0 ? '' : `${act('update', u.installed ? 'Mettre à jour' : 'Télécharger', 'p')}${u.notes.length ? act('news', 'Nouveautés') : ''}${act('updlater', 'Plus tard')}`}</div>`;
};
const updMini = () => S.upd && (S.upd.pct >= 0 || S.later !== S.upd.version) ? `<div class="updm" role="status"><span id="updp">${S.upd.pct >= 0 ? updMsg() : `Version ${esc(S.upd.version)} disponible`}</span>${S.upd.pct >= 0 ? '' : act('update', S.upd.installed ? 'Mettre à jour' : 'Télécharger', 'p t2')}</div>` : '';

// ---- À propos ----
const NEWS = ['Dans À propos, un clic sur « C’est la dernière version » relance la recherche'];
let seen = 0, look = ''; // dernière vérification réussie ; look : '' | 'on' (en cours) | 'ko' (échec)
const abState = () => {
  const u = S.upd, tag = (c, t) => `<span class="tag"><i class="dot ${c}"></i>${t}</span>`;
  if (u && u.pct >= 0) return tag('w', updMsg());
  if (u) return tag('w', `Version ${esc(u.version)} disponible`) + act('update', u.installed ? 'Mettre à jour' : 'Télécharger', 'p t2');
  if (look === 'on') return tag('w', 'Vérification…');
  if (look === 'ko') return tag('x', 'Vérification impossible') + act('abchk', 'Réessayer', 't t2');
  return seen ? '<button class="tag" data-a="abchk" title="Chercher une mise à jour"><i class="dot"></i>C’est la dernière version</button>' : act('abchk', 'Vérifier les mises à jour', 't2');
};
const abDraw = () => { if ($('#abst')) $('#abst').innerHTML = abState(); };
const pause = t => new Promise(r => setTimeout(r, t));
async function abCheck() {
  if (look === 'on') return;
  const had = $('#abst')?.contains(document.activeElement);
  look = 'on'; abDraw();
  // Une réponse trop rapide donnerait l'impression que rien ne s'est passé.
  const [r] = await Promise.allSettled([call('checkUpdate'), pause(700)]);
  if (r.status === 'fulfilled') { seen = Date.now(); look = ''; } else { seen = 0; look = 'ko'; }
  abDraw();
  if (had) $('#abst button')?.focus();
}
const about = () => {
  if (Date.now() - seen > 6e5) seen = 0; // au-delà de 10 minutes, on revérifie
  ask(`<div class="ab"><img class="lg" src="logo.png" alt=""><h2>PipouScan</h2><p>Version ${esc(S.version || '')}</p><div id="abst" role="status"></div><p>Scanner, imprimer et copier, sans le logiciel du fabricant.</p>
<section><h3>Nouveautés de cette version</h3><ul>${NEWS.map(x => `<li>${x}</li>`).join('')}</ul></section>
<section class="cr"><img src="createur.png" alt=""><div><span class="m s">Créé par</span><b>S Ħ Y Ŕ Ï Λ</b><span class="s">@shivxrush</span></div><button class="b dc" data-a="discord">Ouvrir sur Discord</button></section>
<button class="b p big" data-a="close" autofocus>Fermer</button></div>`);
  abDraw();
  if (S.cfg.updates && !seen && !(S.upd?.pct >= 0)) abCheck(); // jamais sans accord si la recherche est coupée
};

// ---- Affichage ----
function draw() {
  const el = document.activeElement, id = el?.id, typing = el?.matches?.('#main input:not([type=checkbox],[type=range])') ? [el.value, el.type === 'text' || el.type === 'search' ? el.selectionStart : null] : null;
  document.body.classList.toggle('mini', S.mini);
  if (S.mini) { document.body.classList.remove('h'); $('#main').innerHTML = miniView(); themed(); return; }
  document.body.classList.toggle('h', S.v === 'home');
  $('#nav').innerHTML = NAV.map(n => n ? `<button data-a="go" data-v="${n[0]}" title="${n[1]}" aria-label="${n[1]}" ${S.v === n[0] ? 'aria-current="page"' : ''}>${ic(n[0])}<span>${n[1]}</span></button>` : '<div class="g"></div>').join('');
  const y = $('#main').scrollTop;
  $('#main').innerHTML = updBar() + (bad() ? `<div class="alert" role="alert"><div><h3>${ST[S.p.st][0]}</h3><p>${ST[S.p.st][1]}</p></div>${S.v === 'dev' ? '' : act('go', 'Voir l’imprimante', '', 'data-v="dev"')}</div>` : '') + V[S.v]();
  $('#main').scrollTop = y;
  themed();
  const now = id && document.getElementById(id);
  if (now) { if (typing && 'value' in now) { now.value = typing[0]; } now.focus({ preventScroll: true }); if (typing && typing[1] !== null) now.setSelectionRange(typing[1], typing[1]); }
}
function themed() { const t = { Clair: 'light', Sombre: 'dark' }[S.theme]; t ? document.documentElement.dataset.theme = t : delete document.documentElement.dataset.theme; }
let tt, onUndo;
function toast(m, label, f) {
  onUndo = f;
  $('#toast').innerHTML = `<span>${esc(m)}</span>${f ? `<button data-a="undo">${esc(label)}</button>` : ''}`;
  $('#toast').style.display = 'flex';
  clearTimeout(tt); tt = setTimeout(() => $('#toast').style.display = 'none', f ? 9000 : 5000);
}
function ask(h) { $('#dlg').innerHTML = h; if (!$('#dlg').open) $('#dlg').showModal(); }
const shut = () => $('#dlg').close();
async function work(k, f) {
  if (S.busy) return;
  S.busy = k; draw();
  try { return await f(); } catch (e) { toast(e.message); } finally { S.busy = ''; draw(); }
}
const quiet = f => async (...a) => { try { await f(...a); } catch (e) { toast(e.message); } };
function setPages(p) { S.pages = p; S.cur = Math.max(0, Math.min(S.cur, p.length - 1)); }

// ---- Aperçu d'impression ----
const pvBar = () => S.pv && !S.pverr ? `${S.pv.faces > 1 ? tool('fprev', 'Face précédente', 'left', S.face > 0 ? '' : 'disabled') + `<span class="s">${S.face + 1} / ${S.pv.faces}</span>` + tool('fnext', 'Face suivante', 'right', S.face < S.pv.faces - 1 ? '' : 'disabled') : ''}<span class="m s" style="padding-right:10px">${pl(S.pv.pages, 'page')}, ${pl(S.pv.sheets, 'feuille')}</span>` : '';
const pvBody = () => S.pverr ? `<p>${esc(S.pverr)}</p>` : S.pv ? `<img class="pvimg" src="${S.pv.img}" alt="Aperçu de la feuille">` : `<p>${S.fi ? 'Aperçu en cours…' : 'Ajoute un fichier pour voir l’aperçu.'}</p>`;
const popts = () => ({ file: S.fi, copies: +S.pcop, range: S.range, mono: S.pcol !== 'Couleur', sides: S.sides, orient: S.ori, size: S.pfmt, quality: S.qual, media: S.media, scale: S.scale, optimize: S.opt, nup: +S.nup || 1, booklet: S.nup === 'Livret', reverse: !!S.rev, borderless: !!S.bl });
let pvN = 0;
async function preview() {
  const n = ++pvN;
  if (!S.files.some(f => f.id === S.fi)) { S.fi = S.files.at(-1)?.id || ''; S.face = 0; }
  if (!S.fi) { S.pv = null; S.pverr = ''; draw(); return; }
  try { const r = await call('preview', { o: popts(), face: S.face }); if (n !== pvN) return; S.pv = r; S.face = r.face; S.pverr = ''; }
  catch (e) { if (n !== pvN) return; S.pverr = e.message; }
  if (S.v === 'print') draw();
}
const PV = ['pcop', 'range', 'pcol', 'sides', 'ori', 'pfmt', 'qual', 'media', 'scale', 'opt', 'nup', 'rev', 'bl'];
function gotFiles(r) {
  S.files = r.files;
  if (r.added) { S.fi = S.files.at(-1).id; S.face = 0; S.range = ''; S.pv = null; S.v = 'print'; $('#main').scrollTop = 0; }
  if (r.error) toast(r.error);
  draw(); if (r.added) preview();
}

// ---- Recadrage ----
const cropBox = () => `<div class="crop2" id="cb" style="${cropCss()}">${['nw', 'ne', 'sw', 'se'].map(h => `<i data-h="${h}"></i>`).join('')}</div>`;
const cropCss = () => { const c = S.crop; return `left:${c.x * 100}%;top:${c.y * 100}%;width:${c.w * 100}%;height:${c.h * 100}%`; };
let drag;
document.addEventListener('pointerdown', e => {
  const b = e.target.closest('#cb');
  if (!b) return;
  const r = $('#pg').getBoundingClientRect();
  drag = { h: e.target.dataset.h, x: e.clientX, y: e.clientY, r, c: { ...S.crop } };
  e.preventDefault();
});
document.addEventListener('pointermove', e => {
  if (!drag || !S.crop) return;
  const { h, r, c } = drag, dx = (e.clientX - drag.x) / r.width, dy = (e.clientY - drag.y) / r.height, lim = (v, a, b) => Math.min(b, Math.max(a, v));
  let x1 = c.x, y1 = c.y, x2 = c.x + c.w, y2 = c.y + c.h;
  if (!h) { const mx = lim(dx, -x1, 1 - x2), my = lim(dy, -y1, 1 - y2); x1 += mx; x2 += mx; y1 += my; y2 += my; }
  else {
    if (h[1] === 'w') x1 = lim(x1 + dx, 0, x2 - .04); else x2 = lim(x2 + dx, x1 + .04, 1);
    if (h[0] === 'n') y1 = lim(y1 + dy, 0, y2 - .04); else y2 = lim(y2 + dy, y1 + .04, 1);
  }
  S.crop = { x: x1, y: y1, w: x2 - x1, h: y2 - y1 };
  if ($('#cb')) $('#cb').style.cssText = cropCss();
});
document.addEventListener('pointerup', () => drag = null);

// ---- Actions ----
const scanArgs = () => ({ source: S.src, color: S.col, dpi: +S.dpi, size: S.size, kind: S.kind, blank: !!S.blank, skew: !!S.skew, clean: !!S.clean });
function applyOpt(k) {
  const i = S.o[k], c = cap();
  if (k === 'scan') Object.assign(S, { size: 'A4', col: 'Couleur' }, [{ src: 'vitre', kind: 'Texte et photo', fmt: 'PDF avec texte', dpi: '300', skew: 1, clean: 1 }, { src: 'chargeur', kind: 'Texte et photo', fmt: 'PDF avec texte', dpi: '300', skew: 1, clean: 1 }, { src: 'vitre', kind: 'Photo', fmt: 'JPEG', dpi: '600', skew: 0, clean: 0 }][i]);
  if (k === 'print') Object.assign(S, i == 1 ? { media: photoMedia(), pfmt: c.sizes.includes('10 × 15 cm') ? '10 × 15 cm' : c.sizes[0], sides: 'Non', qual: 'Supérieure', scale: 'Remplir', bl: 1, nup: '1', opt: 'Photo' } : { media: plain(), pfmt: 'A4', qual: 'Normale', scale: 'Ajuster', bl: 0, opt: 'Auto' });
  if (k === 'copy') Object.assign(S, { ccol: i == 1 ? 'Noir' : 'Couleur', cmode: i == 2 ? 'Carte' : 'Document', cz: 100, clight: 0 });
  fit();
}
const blankMsg = n => toast(`${pl(n, 'page')} blanche${n > 1 ? 's' : ''} retirée${n > 1 ? 's' : ''}`, 'Remettre', undoPages);
const undoPages = async () => { setPages(await call('undo')); draw(); };
async function scan() {
  S.crop = null;
  const r = await work('scan', async () => { const r = await call('scan', scanArgs()); S.pages = r.pages; S.cur = Math.max(0, S.pages.length - 1); return r; });
  if (!r) return;
  if (r.turn) ask(`<h2>Retourne la pile</h2><p style="margin:10px 0 18px">${pl(r.count, 'recto')} scanné${r.count > 1 ? 's' : ''}. Reprends la pile telle qu’elle est sortie et remets-la dans le chargeur pour lire l’autre face, sans changer l’ordre des feuilles.</p><div class="row">${act('verso', 'Scanner les versos', 'p')}${act('close', 'Garder les rectos')}</div>`);
  else if (r.removed) blankMsg(r.removed);
}
async function copy(step) {
  const r = await work('copy', () => call('copy', { mode: S.cmode, step, copies: S.cc, mono: S.ccol !== 'Couleur', zoom: S.cz, light: S.clight, quality: S.cq }));
  if (!r) return;
  if (r.turn) ask(`<h2>Retourne la carte</h2><p style="margin:10px 0 18px">Le recto est lu. Retourne la carte au même endroit sur la vitre, puis continue.</p><div class="row">${act('cardback', 'Copier le verso', 'p')}${act('close', 'Annuler')}</div>`);
  else toast(`${pl(S.cc, 'copie')} envoyée${S.cc > 1 ? 's' : ''} à l’imprimante`);
}
async function docsLoad() { try { S.docs = await call('docs'); S.sel = S.sel.filter(i => S.docs.some(d => d.id === i)); } catch (e) { S.docs = []; toast(e.message); } if (S.q) search(); if (S.v === 'docs' || S.mini) draw(); }
async function jobsLoad() { try { S.jobs = await call('jobs'); } catch { S.jobs = []; } if (S.v === 'dev') draw(); }
const page = async (cmd, x = {}) => { setPages(await call(cmd, { id: S.pages[S.cur].id, ...x })); draw(); };

const A = {
  go: v => { S.v = v; S.crop = null; $('#main').scrollTop = 0; if (v === 'docs') { S.sel = []; docsLoad(); } if (v === 'dev') jobsLoad(); if (v === 'print' && S.fi) preview(); },
  door: v => { if (S.busy || S.g === v) return 1; S.g = v; $$('.pn section').forEach(s => s.classList.toggle('on', s.dataset.v === v)); return 1; },
  opt: v => { const k = v.slice(0, -1); S.o[k] = +v.at(-1); applyOpt(k); },
  cop: v => { S.cc = Math.min(99, Math.max(1, S.cc + +v)); },
  full: v => { applyOpt(v); A.go(v); },
  hscan: () => { applyOpt('scan'); scan(); return 1; },
  hprint: () => { applyOpt('print'); if (S.o.print == 2) { A.go('docs'); return; } A.pick(); return 1; },
  hcopy: () => { applyOpt('copy'); copy(); return 1; },
  scan: () => { scan(); return 1; },
  stop: async () => { await call('cancelScan'); },
  verso: async () => {
    shut();
    const r = await work('scan', async () => { const r = await call('scanBacks', { ...scanArgs(), source: 'chargeur' }); S.pages = r.pages; S.cur = 0; return r; });
    if (!r) return;
    if (!r.same) toast(`${r.fronts} rectos mais ${r.backs} versos : vérifie l’ordre des pages`, 'Inverser les versos', flip);
    else if (r.removed) blankMsg(r.removed);
    else toast('Versos remis dans l’ordre', 'Inverser les versos', flip);
  },
  clear: async () => { S.pages = await call('clear'); S.cur = 0; toast('Scan abandonné', 'Annuler', undoPages); },
  pg: v => { S.cur = +v; S.crop = null; },
  rot: () => page('rotate'), uncrop: () => page('uncrop'),
  crop: () => { S.crop = { x: .06, y: .06, w: .88, h: .88 }; },
  cropno: () => { S.crop = null; },
  cropok: async () => { const c = S.crop; S.crop = null; await page('crop', c); },
  mvl: async () => { const c = S.cur - 1; setPages(await call('move', { id: S.pages[S.cur].id, by: -1 })); S.cur = c; },
  mvr: async () => { const c = S.cur + 1; setPages(await call('move', { id: S.pages[S.cur].id, by: 1 })); S.cur = c; },
  delp: async () => { await page('deletePage'); toast('Page supprimée', 'Annuler', undoPages); },
  save: async () => {
    const r = await work('save', () => call('save', { fmt: S.fmt, name: S.name, bri: S.bri, con: S.con }));
    if (!r) return;
    Object.assign(S, { pages: [], cur: 0, name: '', bri: 0, con: 0, crop: null });
    toast(r.count > 1 ? `${r.count} fichiers enregistrés` : `Enregistré${r.noText ? ' sans texte cherchable' : ''} : ${r.name}`, 'Voir', () => { A.go('docs'); draw(); });
  },
  pick: async () => { gotFiles(await call('pickPrint')); return 1; },
  pf: v => { S.fi = v; S.face = 0; S.range = ''; S.pv = null; preview(); },
  rmf: async v => { S.files = await call('removePrint', { id: v }); if (S.fi === v) { S.fi = ''; S.pv = null; } preview(); },
  fprev: () => { S.face--; preview(); }, fnext: () => { S.face++; preview(); },
  print: async () => { const r = await work('print', () => call('print', { o: popts() })); if (r) toast('Envoyé à l’imprimante', 'Voir la file', () => { A.go('dev'); draw(); }); },
  copy: () => { copy(); return 1; }, cardback: () => { shut(); copy('verso'); return 1; },
  sel: v => { S.sel = S.sel.includes(v) ? S.sel.filter(x => x !== v) : [...S.sel, v]; $('#res').innerHTML = res(); return 1; },
  opendoc: () => call('openDoc', { id: S.sel[0] }), reveal: () => call('revealDoc', { id: S.sel[0] }),
  dprint: async () => { const n = S.files.length, f = await call('printDocs', { ids: S.sel }); S.sel = []; gotFiles({ files: f, added: f.length - n }); return 1; },
  ren: () => { ask(`<h2>Renommer</h2><label style="margin:14px 0 18px"><span>Nom</span><input id="rn" maxlength="120" value="${esc(S.docs.find(d => d.id === S.sel[0]).name)}"></label><div class="row">${act('renok', 'Renommer', 'p')}${act('close', 'Annuler')}</div>`); $('#rn').select(); return 1; },
  renok: async () => { S.docs = await call('renameDoc', { id: S.sel[0], name: $('#rn').value }); S.sel = []; shut(); },
  deld: async () => { const n = S.sel.length; S.docs = await call('deleteDocs', { ids: S.sel }); S.sel = []; toast(`${pl(n, 'document')} mis à la corbeille de Windows`); },
  copydoc: async () => { await call('copyDoc', { id: S.sel[0] }); toast('Copié, prêt à coller'); },
  merge: async () => { const r = await work('merge', () => call('mergeDocs', { ids: S.sel })); if (r) { S.docs = r; S.sel = []; toast('Nouveau PDF créé dans l’ordre choisi, originaux conservés'); } },
  runsc: v => { runShort(+v); return 1; }, quick: () => { runShort(-1); return 1; },
  newsc: () => { scForm(-1); return 1; }, editsc: v => { scForm(+v); return 1; },
  savesc: async () => {
    const n = $('#scn').value.trim(); if (!n) { $('#scn').focus(); return 1; }
    const src = $('#scs').value, x = { name: n, source: src, color: $('#scc').value, dpi: src === 'chargeur' ? Math.min(300, +$('#scd').value) : +$('#scd').value, kind: $('#sck').value, fmt: $('#scf').value, docName: $('#scx').value.trim(), folder: $('#scp').value.trim(), fix: $('#scz').checked };
    const l = [...S.cfg.shortcuts]; scI < 0 ? l.push(x) : l[scI] = x; await setSc(l); shut();
  },
  delsc: async v => { const old = S.cfg.shortcuts; await setSc(old.filter((_, i) => i !== +v)); toast('Raccourci supprimé', 'Annuler', async () => { await setSc(old); draw(); }); },
  diag: () => { S.diag = []; work('diag', async () => { S.diag = await call('diag'); }).then(jobsLoad); return 1; },
  clearjobs: () => { ask(`<h2>Tout annuler ?</h2><p style="margin:10px 0 18px">Toutes les impressions en attente sur l’imprimante seront annulées, y compris celles lancées depuis un autre appareil.</p><div class="row">${act('clearok', 'Tout annuler', 'p')}${act('close', 'Garder')}</div>`); return 1; },
  clearok: async () => { shut(); const n = await call('clearJobs'); toast(n ? `${pl(n, 'impression')} annulée${n > 1 ? 's' : ''}` : 'Rien n’a pu être annulé'); jobsLoad(); },
  mini: () => call('mini', { on: true }), big: () => call('mini', { on: false }), hide: () => call('hide'),
  miniprint: async () => { S.g = 'print'; S.v = 'home'; await call('mini', { on: false }); },
  minicopy: () => { Object.assign(S, { cmode: 'Document', ccol: 'Couleur', cc: 1, cz: 100, clight: 0, cq: 'Normale' }); fit(); copy(); return 1; },
  mopen: () => call('openDoc', { id: S.docs[0].id }), mdir: () => call('revealDoc', { id: S.docs[0].id }), mcopy: async () => { await call('copyDoc', { id: S.docs[0].id }); toast('Copié, prêt à coller'); },
  folder: () => call('openFolder'),
  pickfolder: async () => { S.cfg = await call('pickFolder'); S.docs = null; },
  jobs: () => { jobsLoad(); return 1; }, canceljob: async v => { await call('cancelJob', { id: +v }); toast('Annulation demandée'); jobsLoad(); },
  find: () => { work('find', async () => { await call('find'); toast('Imprimante trouvée'); }); return 1; },
  use: v => { useP(v); return 1; },
  addp: () => { addForm(); return 1; }, again: () => { searchP(); return 1; }, addh: v => { addP(v); return 1; },
  addm: () => { const h = $('#host').value.trim(); if (!h) { $('#host').focus(); return 1; } addP(h); return 1; },
  renp: v => { const x = S.prs.list.find(p => p.id === v); ask(`<h2>Renommer l’imprimante</h2><label style="margin:14px 0 18px"><span>Nom</span><input id="pn" maxlength="40" placeholder="Bureau, Salon…" value="${esc(x.name)}"></label><div class="row">${act('renpok', 'Renommer', 'p', `data-v="${v}"`)}${act('close', 'Annuler')}</div>`); $('#pn').select(); return 1; },
  renpok: async v => { gotPrs(await call('renamePrinter', { id: v, name: $('#pn').value })); shut(); },
  delp2: v => { const x = S.prs.list.find(p => p.id === v); ask(`<h2>Retirer ${esc(x.name)} ?</h2><p style="margin:10px 0 18px">Elle disparaît seulement de PipouScan. Tu pourras l’ajouter à nouveau.</p><div class="row">${act('delpok', 'Retirer', 'p', `data-v="${v}"`)}${act('close', 'Garder')}</div>`); return 1; },
  delpok: async v => { shut(); gotPrs(await call('removePrinter', { id: v })); toast('Imprimante retirée'); },
  webpage: () => call('printerPage'),
  update: async () => { if ($('#dlg').open) shut(); if (!S.upd) return; await call('update'); return 1; },
  updlater: () => { S.later = S.upd?.version; if ($('#dlg').open) shut(); toast('La mise à jour reste disponible dans les réglages'); },
  news: () => { const u = S.upd; ask(`<h2>PipouScan ${esc(u.version)}</h2><ul class="nw">${u.notes.map(x => `<li>${esc(x)}</li>`).join('')}</ul><p class="m s" style="margin-bottom:16px">${u.installed ? `Téléchargement de ${u.mb} Mo, puis PipouScan se rouvre tout seul.` : 'La page de téléchargement s’ouvre dans ton navigateur.'}</p><div class="row">${act('update', u.installed ? 'Mettre à jour' : 'Télécharger', 'p')}${act('updlater', 'Plus tard')}</div>`); return 1; },
  chkupd: () => { S.later = ''; work('upd', async () => { if (!await call('checkUpdate')) toast('PipouScan est à jour'); else $('#main').scrollTop = 0; }); return 1; },
  icon: async v => { S.cfg = (await call('setCfg', { icon: v })).cfg; },
  about: () => { about(); return 1; }, abchk: () => { abCheck(); return 1; }, discord: async () => { await call('discord'); return 1; },
  undo: async () => { $('#toast').style.display = 'none'; await onUndo?.(); }, close: () => { shut(); }
};
const flip = async () => { setPages(await call('flipBacks')); draw(); };

document.addEventListener('click', quiet(async e => {
  const b = e.target.closest('[data-a],[data-set]');
  if (!b || b.disabled) return;
  const k = b.dataset.set;
  if (k) {
    S[k] = b.dataset.v;
    if (k === 'src') fit();
    if (k === 'theme') S.cfg = (await call('setCfg', { theme: S.theme })).cfg;
    draw();
    if (PV.includes(k)) preview();
  } else if (await A[b.dataset.a](b.dataset.v) !== 1) draw();
}));
document.addEventListener('input', e => {
  const t = e.target, k = t.dataset.r;
  if (k) {
    S[k] = +t.value; $('#' + k + 'o').value = t.value;
    if ($('#pg')) $('#pg').firstElementChild.style.cssText = cssLook();
    if ($('#cp')) $('#cp').style.cssText = 'height:100%;' + copyLook();
  }
  if (t.id === 'name') S.name = t.value;
  if (t.id === 'q') { S.q = t.value; clearTimeout(qt); qt = setTimeout(search, 150); }
  if (t.id === 'tpl') $('#ex').textContent = example();
});
let later;
document.addEventListener('change', quiet(async e => {
  const t = e.target, k = t.dataset.c || t.dataset.k;
  if (t.id === 'cur') { useP(t.value); return; }
  if (t.id === 'tray' || t.id === 'startup' || t.id === 'updates') { const r = await call('setCfg', { [t.id]: t.checked }); S.cfg = r.cfg; S.startup = r.startup; draw(); return; }
  if (k === 'skew' || k === 'clean') { S[k] = t.checked ? 1 : 0; setPages(await call('fix', { skew: !!S.skew, clean: !!S.clean })); draw(); return; }
  if (t.id === 'tpl') { S.cfg = (await call('setCfg', { template: t.value })).cfg; return; }
  if (!k) return;
  S[k] = t.dataset.c ? (t.checked ? 1 : 0) : t.type === 'number' ? Math.min(99, Math.max(1, Math.round(+t.value) || 1)) : t.value;
  // Un court délai : redessiner tout de suite ferait perdre le clic qui a fait quitter le champ.
  if (k !== 'name') { clearTimeout(later); later = setTimeout(() => { draw(); if (PV.includes(k)) preview(); }, 200); }
}));
document.addEventListener('toggle', e => { const d = e.target.dataset?.d; if (d) S.open[d] = e.target.open; }, true);
document.addEventListener('keydown', e => { if (e.key === 'Enter' && e.target.id === 'rn') $('[data-a=renok]').click(); if (e.key === 'Enter' && e.target.id === 'host') $('[data-a=addm]').click(); if (e.key === 'Enter' && e.target.id === 'pn') $('[data-a=renpok]').click(); });
document.addEventListener('dragover', e => { e.preventDefault(); $('.drop')?.classList.add('o'); });
document.addEventListener('dragleave', () => $('.drop')?.classList.remove('o'));
document.addEventListener('drop', quiet(async e => { e.preventDefault(); const f = [...e.dataTransfer.files]; if (f.length) gotFiles(await call('dropFiles', {}, f)); }));

call('init').then(r => { gotPrs(r.prs); Object.assign(S, { cfg: r.cfg, upd: r.upd, theme: r.cfg.theme, pages: r.pages, files: r.files, version: r.version, mini: r.mini, ocr: r.ocr, dir: r.dir, installed: r.installed, startup: r.startup }); draw(); if (S.mini) docsLoad(); if (r.note === 'faite') toast(`PipouScan est à jour, version ${S.version}`, 'Nouveautés', about); if (r.note === 'ratee') toast('La mise à jour n’a pas pu s’installer. Réessaie depuis les réglages.'); }, e => toast(e.message));
draw();
