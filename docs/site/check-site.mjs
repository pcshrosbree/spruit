// Browser check of the built site, served under /spruit/ as GitHub Pages serves it: every URL
// in urls.txt is served, the top bar links every section, search finds a page, and the 404 page
// loads its styles, fonts, logo and top bar at a nested missing address. It also checks that
// the brand palette, the logo and the documentation glyphs follow the reader's light or dark
// preference.
//
// Usage: node check-site.mjs <site dir> [chrome binary] [profile dir] [screenshot dir]
// Exit code 0 only if every check passes. Without a chrome binary (or with an empty one), it runs
// Chrome from its standard place on Windows and macOS, and google-chrome from PATH elsewhere.
// Without a profile dir, each run uses a new temporary profile. A profile dir that is given must
// not be in use by any other browser or run.
import { createServer } from 'node:http';
import { existsSync } from 'node:fs';
import { readFile, writeFile, mkdtemp, mkdir, rm } from 'node:fs/promises';
import { spawn } from 'node:child_process';
import { extname, join, normalize, resolve, sep } from 'node:path';
import { tmpdir } from 'node:os';

const [siteArg, chromeArg, profileArg, shotDir] = process.argv.slice(2);
const defaultChrome = () => {
  const places = process.platform === 'darwin'
    ? ['/Applications/Google Chrome.app/Contents/MacOS/Google Chrome']
    : process.platform === 'win32'
      ? [process.env.PROGRAMFILES, process.env['PROGRAMFILES(X86)'], process.env.LOCALAPPDATA]
          .filter(Boolean).map(dir => join(dir, 'Google', 'Chrome', 'Application', 'chrome.exe'))
      : [];
  return places.find(place => existsSync(place)) ?? 'google-chrome';
};
const chromeBin = chromeArg || defaultChrome();
if (!siteArg) {
  console.error('usage: node check-site.mjs <site dir> [chrome binary] [profile dir] [screenshot dir]');
  process.exit(2);
}
const root = resolve(siteArg);
const profile = profileArg ?? await mkdtemp(join(tmpdir(), 'spruit-docs-'));
const MIME = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.json': 'application/json',
  '.svg': 'image/svg+xml', '.png': 'image/png', '.ico': 'image/x-icon', '.woff2': 'font/woff2', '.txt': 'text/plain',
  '.xml': 'application/xml' };
const sleep = ms => new Promise(r => setTimeout(r, ms));

// The sections of the top bar, in order: docs/site/src/toc.yml.
const SECTIONS = ['Guide', 'Concepts', 'Specification', 'Decisions', 'API reference'];
// A search for this word must list this page.
const SEARCH = { query: 'invariants', page: 'concepts/invariants.html' };
// The brand's base and text colours (docs/brand/README.md), as the browser reports them.
const PALETTE = { light: { bg: 'rgb(245, 244, 238)', text: 'rgb(16, 43, 44)' }, dark: { bg: 'rgb(16, 43, 44)', text: 'rgb(245, 244, 238)' } };

// GitHub Pages publishes the site under /spruit/ and answers any missing address under it with
// 404.html and status 404. The server does the same, so every link is checked as it resolves
// on Pages. The site build (just docs-build) gives 404.html this base; the 404 check requires it.
const prefix = '/spruit/';
const base404 = (await readFile(join(root, '404.html'), 'utf8')).match(/<base href="([^"]*)">/)?.[1];
const fileFor = pathname => {
  if (!pathname.startsWith(prefix)) return null;
  // A malformed escape such as a stray '%' gets a 404, not a crash of the whole check.
  let decoded;
  try { decoded = decodeURIComponent(pathname.slice(prefix.length)); } catch { return null; }
  const path = normalize(join(root, decoded));
  if (path !== root && !path.startsWith(root + sep)) return null;
  return path.endsWith(sep) || path === root ? join(path, 'index.html') : path;
};
const server = createServer(async (req, res) => {
  // A request target that is not a valid URL, such as //[, gets a 400, not a crash of the check.
  let pathname;
  try { pathname = new URL(req.url, 'http://x').pathname; } catch { res.writeHead(400).end(); return; }
  const path = fileFor(pathname);
  if (!path) { res.writeHead(404).end(); return; }
  let body;
  try { body = await readFile(path); } catch {
    res.writeHead(404, { 'content-type': 'text/html' }).end(await readFile(join(root, '404.html')));
    return;
  }
  res.writeHead(200, { 'content-type': MIME[extname(path)] ?? 'application/octet-stream' }).end(body);
}).listen(0, '127.0.0.1');
await new Promise(r => server.on('listening', r));
const base = `http://127.0.0.1:${server.address().port}${prefix.slice(0, -1)}`;

// Chrome picks a free debugging port itself and writes it to DevToolsActivePort in the profile,
// so the check never attaches to another browser listening on a guessed port. A file left by an
// earlier run in a reused profile is removed first.
const portFile = join(profile, 'DevToolsActivePort');
await rm(portFile, { force: true });
let chromeError;
const chrome = spawn(chromeBin, ['--headless=new', '--remote-debugging-port=0', '--no-first-run',
  `--user-data-dir=${profile}`, '--window-size=1200,1000', 'about:blank'], { stdio: 'ignore' });
// A browser that cannot be started (a wrong path, say) is reported below, after clean-up.
chrome.on('error', e => { chromeError = e; });
// Settles when the browser exits, or at once if it never started.
const chromeExited = new Promise(r => { chrome.once('exit', r); chrome.once('error', r); });
const cleanUp = async () => {
  chrome.kill('SIGTERM');
  server.close();
  // Windows keeps the profile's files locked until the browser has exited, so wait for it (a
  // browser that never started never exits, hence the limit), and retry a locked file briefly.
  const exited = await Promise.race([chromeExited.then(() => true), sleep(5000).then(() => false)]);
  if (!exited) { chrome.kill('SIGKILL'); await Promise.race([chromeExited, sleep(2000)]); }
  if (!profileArg) {
    await rm(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }).catch(() => {});
  }
};
// A page that never settles would make every wait run to its limit. Stop the whole check, and
// the browser with it, after 3 minutes.
const watchdog = setTimeout(async () => {
  console.error('check-site: gave up after 3 minutes');
  await cleanUp();
  process.exit(3);
}, 180000);
let target;
for (let i = 0; i < 150 && !target && !chromeError; i++) {
  try {
    const port = (await readFile(portFile, 'utf8')).split('\n')[0].trim();
    target = (await (await fetch(`http://127.0.0.1:${port}/json/list`)).json()).find(t => t.type === 'page');
  } catch { await sleep(200); }
}
if (!target) {
  console.error(`could not start ${chromeBin}${chromeError ? `: ${chromeError.message}` : ''}`);
  clearTimeout(watchdog);
  await cleanUp();
  process.exit(2);
}

const ws = new WebSocket(target.webSocketDebuggerUrl);
await new Promise(r => ws.addEventListener('open', r));
// Console errors and exceptions since the last navigation, and every response or failed load,
// each tagged with the navigation (loader) that made it.
let id = 0; const waiting = new Map(); let errors = []; let requests = []; const requestUrls = new Map();
ws.addEventListener('message', m => {
  const msg = JSON.parse(m.data);
  if (msg.id && waiting.has(msg.id)) { waiting.get(msg.id)(msg); waiting.delete(msg.id); }
  const p = msg.params;
  if (msg.method === 'Network.requestWillBeSent') requestUrls.set(p.requestId, { url: p.request.url, loader: p.loaderId });
  if (msg.method === 'Network.responseReceived')
    requests.push({ url: p.response.url, type: p.type, status: p.response.status, loader: p.loaderId });
  if (msg.method === 'Network.loadingFailed') {
    const sent = requestUrls.get(p.requestId);
    requests.push({ url: sent?.url ?? p.requestId, type: p.type, status: p.errorText, loader: sent?.loader });
  }
  if (msg.method === 'Runtime.exceptionThrown') errors.push(p.exceptionDetails.exception?.description ?? 'exception');
  if (msg.method === 'Runtime.consoleAPICalled' && p.type === 'error') errors.push(p.args.map(a => a.value ?? a.description).join(' '));
});
const cdp = (method, params = {}) => new Promise(r => { const i = ++id; waiting.set(i, r);
  ws.send(JSON.stringify({ id: i, method, params })); });
const evaluate = async expr => (await cdp('Runtime.evaluate', { expression: expr, returnByValue: true, awaitPromise: true })).result?.result?.value;

let failures = 0;
const fail = msg => { failures++; console.log(`FAIL ${msg}`); };
// Waits up to 10 seconds for a JavaScript expression to be true.
const settle = async (ready, failure) => {
  const deadline = performance.now() + 10000;
  for (;;) {
    if (await evaluate(ready)) return true;
    if (performance.now() > deadline) break;
    await sleep(100);
  }
  if (failure) fail(failure);
  return false;
};
// Opens a page; returns the navigation's loader id. Errors from the previous page are dropped
// only after they have been reported.
const open = async path => {
  for (const e of errors) fail(`console error before ${path}: ${e}`);
  errors = []; requests = [];
  return (await cdp('Page.navigate', { url: `${base}/${path}` })).result?.loaderId;
};
const pageErrors = () => { const own = errors; errors = []; return own; };
async function shot(name) {
  if (!shotDir) return;
  await mkdir(shotDir, { recursive: true });
  const r = await cdp('Page.captureScreenshot', { format: 'png' });
  await writeFile(join(shotDir, `${name}.png`), Buffer.from(r.result.data, 'base64'));
}
// The top bar is drawn by the template's script; the search box is enabled once the index is ready.
const navReady = "document.readyState === 'complete' && document.querySelectorAll('#navbar a[href]').length > 0";
// The top bar's page links, as [full URL, label], without the menu toggles ("#") and the
// icon link to GitHub.
const topBar = `[...document.querySelectorAll('#navbar a[href]')]
  .filter(a => !a.getAttribute('href').startsWith('#') && new URL(a.href).origin === location.origin)
  .map(a => [a.href, a.textContent.trim(), a.getClientRects().length > 0 && a.getBoundingClientRect().width > 0])`;
// The palette and type the page uses, whether the fonts loaded, and the logo and glyphs that
// show: each must have loaded. A logo or glyph shows if it takes up space.
const brand = `(async () => {
  await document.fonts.ready;
  const s = getComputedStyle(document.body);
  const shown = sel => [...document.querySelectorAll(sel)].filter(i => i.getClientRects().length > 0)
    .map(i => ({ src: i.getAttribute('src'), loaded: i.complete && i.naturalWidth > 0 }));
  const logos = shown('.navbar-brand img');
  return { bg: s.backgroundColor, text: s.color, font: s.fontFamily,
    sans: document.fonts.check('16px "IBM Plex Sans"') && [...document.fonts].some(f => f.family.includes('IBM Plex Sans') && f.status === 'loaded'),
    logo: logos.length === 1 && logos[0].loaded, logoSrc: logos.map(l => l.src).join(', ') || 'none',
    glyphs: shown('img.glyph') };
})()`;
// The logo each theme must show, and the end of each documentation glyph's file name.
const LOGO = { light: 'lockup-horizontal.svg', dark: 'lockup-horizontal-dark.svg' };
const GLYPH = { light: /-24\.svg$/, dark: /-24-dark\.svg$/ };

try {
  await cdp('Runtime.enable'); await cdp('Page.enable'); await cdp('Network.enable');
  await cdp('Network.setCacheDisabled', { cacheDisabled: true });
  await cdp('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] });

  // Every URL in urls.txt (beside this script) must still be served: links elsewhere point at
  // them. Add to the list; never remove from it. A DocFX page must hold one article with text,
  // and no page may redirect; a page under api/rust/ is rustdoc's and must be its HTML.
  const urls = (await readFile(new URL('urls.txt', import.meta.url), 'utf8')).split('\n').map(u => u.trim()).filter(Boolean);
  const parse = body => evaluate(`(() => {
    const d = new DOMParser().parseFromString(${JSON.stringify(body)}, 'text/html');
    return { refresh: d.querySelectorAll('meta[http-equiv="refresh" i]').length, articles: [...d.querySelectorAll('article')].map(a => a.textContent.trim().length),
      rustdoc: !!d.querySelector('meta[name=generator][content^=rustdoc]') };
  })()`);
  const gone = [], wrong = [];
  for (const u of urls) {
    // A redirect is not served: the status is checked as it comes, not after following it.
    const r = await fetch(`${base}/${u}`, { redirect: 'manual' });
    if (r.status !== 200) { gone.push(`${u} (${r.status})`); continue; }
    const page = await parse(await r.text()) ?? {};
    if (page.refresh) wrong.push(`${u} redirects`);
    else if (u.startsWith('api/rust/')) { if (!page.rustdoc) wrong.push(`${u} is not a rustdoc page`); }
    else if (page.articles?.length !== 1 || page.articles[0] === 0) wrong.push(`${u} has ${page.articles?.length ? 'an empty article' : 'no article'}`);
  }
  if (gone.length) fail(`${gone.length} of ${urls.length} URLs are not served: ${gone.join(', ')}`);
  for (const w of wrong) fail(w);
  if (!gone.length && !wrong.length) console.log(`ok   all ${urls.length} URLs in urls.txt are served`);

  // The top bar, drawn from toc.json, must link to every section, in order, and each link must
  // show at this window width.
  const nav = JSON.parse(await readFile(join(root, 'toc.json'), 'utf8')).items ?? [];
  const names = nav.map(i => i.name);
  if (JSON.stringify(names) !== JSON.stringify(SECTIONS)) fail(`toc.json lists ${JSON.stringify(names)}, not ${JSON.stringify(SECTIONS)}`);
  await open('index.html');
  await settle(navReady, 'index.html: the top bar did not load within 10 seconds');
  const bar = await evaluate(topBar) ?? [];
  const want = nav.map(i => [`${base}/${i.href}`, i.name]);
  const barProblems = [
    ...want.filter(([h, n]) => !bar.some(([bh, bn]) => bh === h && bn === n)).map(([h, n]) => `"${n}" (${h}) is not linked`),
    ...bar.filter(([bh]) => !want.some(([h]) => h === bh)).map(([bh, bn]) => `"${bn}" (${bh}) is linked but is no section`),
    ...bar.filter(([, , shown]) => !shown).map(([bh, bn]) => `"${bn}" (${bh}) does not show`),
  ];
  // Each link once, in section order: membership alone would pass a reordered or doubled bar.
  const shownOrder = bar.map(([bh, bn]) => `${bn} (${bh})`);
  const wantOrder = want.map(([h, n]) => `${n} (${h})`);
  if (!barProblems.length && JSON.stringify(shownOrder) !== JSON.stringify(wantOrder)) {
    barProblems.push(`links are ${shownOrder.join(', ')}, not ${wantOrder.join(', ')}`);
  }
  for (const p of barProblems) fail(`top bar: ${p}`);
  if (!barProblems.length && want.length === SECTIONS.length) console.log(`ok   the top bar links every section: ${SECTIONS.join(', ')}`);
  for (const e of pageErrors()) fail(`index.html: console error: ${e}`);
  await shot('home');

  // The palette, the logo and the home page's nine glyphs follow the reader's preference.
  for (const scheme of ['light', 'dark']) {
    await cdp('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] });
    await open('index.html');
    await settle(`${navReady} && document.querySelectorAll('.navbar-brand img').length === 2`,
      `index.html (${scheme}): the top bar and both logos did not load within 10 seconds`);
    const b = await evaluate(brand) ?? {};
    const glyphs = b.glyphs ?? [];
    const problems = [
      ...(b.bg === PALETTE[scheme].bg ? [] : [`background ${b.bg}, not ${PALETTE[scheme].bg}`]),
      ...(b.text === PALETTE[scheme].text ? [] : [`text colour ${b.text}, not ${PALETTE[scheme].text}`]),
      ...(b.font?.startsWith('"IBM Plex Sans"') ? [] : [`font family ${b.font}`]),
      ...(b.sans ? [] : ['IBM Plex Sans did not load']),
      ...(b.logo ? [] : [`the logo shown (${b.logoSrc}) is not one that loaded`]),
      ...(b.logoSrc?.endsWith(`/${LOGO[scheme]}`) ? [] : [`the logo shown is ${b.logoSrc}, not ${LOGO[scheme]}`]),
      ...(glyphs.length === 9 ? [] : [`${glyphs.length} glyphs show on the home page, not 9`]),
      ...glyphs.filter(g => !g.loaded || !GLYPH[scheme].test(g.src)).map(g => `glyph ${g.src}: ${g.loaded ? 'not this theme\'s' : 'did not load'}`),
      ...pageErrors().map(e => `console error: ${e}`),
    ];
    for (const p of problems) fail(`brand, ${scheme} theme: ${p}`);
    if (!problems.length) console.log(`ok   brand, ${scheme} theme: palette, IBM Plex Sans, the logo and the glyphs`);
    await shot(`index-${scheme}`);
  }
  await cdp('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] });

  // Search: once the index is ready the template enables the box; a query typed into it must
  // list the expected page.
  const box = "document.querySelector('#search-query')";
  await open('concepts/README.html');
  await settle(navReady, 'search: concepts/README.html did not load within 10 seconds');
  const ready = await settle(`${box}?.disabled === false`);
  await evaluate(`${box}.focus()`);
  await cdp('Input.insertText', { text: SEARCH.query });
  const wantResult = `${base}/${SEARCH.page}`;
  const results = `[...document.querySelectorAll('#search-results .sr-item a[href]')].map(a => { const u = new URL(a.href); return u.origin + u.pathname; })`;
  let found = [];
  for (let i = 0; i < 100 && !found.includes(wantResult); i++) { found = await evaluate(results) ?? []; if (!found.includes(wantResult)) await sleep(100); }
  const searchProblems = [
    ...(ready ? [] : ['the search box was not enabled within 10 seconds']),
    ...(found.includes(wantResult) ? [] : [`a search for "${SEARCH.query}" lists ${JSON.stringify(found)}, not ${wantResult}`]),
    ...pageErrors().map(e => `console error: ${e}`),
  ];
  for (const p of searchProblems) fail(`search: ${p}`);
  if (!searchProblems.length) console.log(`ok   search for "${SEARCH.query}" lists ${SEARCH.page} (${found.length} results)`);
  await shot('search');

  // Pages answers a missing address with 404.html, and the address may be nested, so the page's
  // own relative links would resolve in the wrong folder. At a nested missing address the page
  // must still say what happened, and load its styles, scripts, fonts, logo and top bar: every
  // request but the page itself succeeds, every stylesheet has rules, and the top bar has the
  // same links as on the home page.
  const missingPath = 'concepts/no/such/page.html';
  const loader = await open(missingPath);
  const loaded = await settle(navReady);
  const b = await evaluate(brand) ?? {};
  const missing = {
    heading: await evaluate("document.querySelector('article h1')?.textContent.trim()"),
    sheets: await evaluate("[...document.styleSheets].map(s => { try { return s.cssRules.length; } catch { return 0; } })") ?? [],
    bar: await evaluate(topBar) ?? [],
  };
  await sleep(300);
  const own = requests.filter(r => r.loader === loader);
  const doc = own.find(r => r.type === 'Document');
  const failed = own.filter(r => r !== doc && r.status !== 200).map(r => `${r.url} (${r.status})`);
  const barOf = rows => rows.map(([h, n]) => `${n} ${h}`).sort().join(', ');
  const problems404 = [
    ...(base404 === prefix ? [] : [`its base is ${base404 ?? 'missing'}, not ${prefix}`]),
    ...(doc?.status === 404 ? [] : [`the page was answered with ${doc?.status}, not 404`]),
    ...(missing.heading === 'Document not found (404)' ? [] : [`the heading is "${missing.heading}"`]),
    ...(own.length >= 5 ? [] : [`only ${own.length} requests were tied to the page, so this check proves little`]),
    ...failed.map(f => `request failed: ${f}`),
    ...(missing.sheets.length >= 2 && missing.sheets.every(n => n > 0) ? [] : [`stylesheet rules ${JSON.stringify(missing.sheets)}`]),
    ...(loaded && barOf(missing.bar) === barOf(bar) ? [] : [`top bar "${barOf(missing.bar)}", on the home page "${barOf(bar)}"`]),
    ...(b.sans ? [] : ['IBM Plex Sans did not load']),
    ...(b.logo ? [] : [`the logo (${b.logoSrc}) did not load`]),
    ...pageErrors().map(e => `console error: ${e}`),
  ];
  for (const p of problems404) fail(`404 page at ${missingPath}: ${p}`);
  if (!problems404.length) console.log(`ok   404 page at ${missingPath}: styles, fonts, logo and top bar load`);
  await shot('404');
} finally {
  clearTimeout(watchdog); ws.close(); await cleanUp();
}
console.log(failures ? `${failures} check(s) failed` : 'all checks passed');
process.exit(failures ? 1 : 0);
