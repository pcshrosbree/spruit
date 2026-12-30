// Browser check of the built site, served under /spruit/ as GitHub Pages serves it: every URL
// in urls.txt is served, the top bar links every section, search finds a page, and the 404 page
// loads its styles, fonts, logo and top bar at a nested missing address. It also checks that
// the brand palette, the logo and the documentation glyphs follow the reader's light or dark
// preference, that no elk layout chunk is served, that no page asks for the elk layout or
// loads an elk- file, that every DocFX page names its language, that diagrams are drawn, that wide tables are lists on
// narrow screens, and that each choice on the two drawings of the stream shows its own text and nothing else.
//
// Usage: node check-site.mjs <site dir> [chrome binary] [profile dir] [screenshot dir]
// Exit code 0 only if every check passes. Without a chrome binary (or with an empty one), it runs
// Chrome from its standard place on Windows and macOS, and google-chrome from PATH elsewhere.
// Without a profile dir, each run uses a new temporary profile. A profile dir that is given must
// not be in use by any other browser or run.
import { createServer } from 'node:http';
import { existsSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { readFile, readdir, writeFile, mkdtemp, mkdir, rm } from 'node:fs/promises';
import { spawn } from 'node:child_process';
import { basename, extname, join, normalize, relative, resolve, sep } from 'node:path';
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
const SECTIONS = ['Guide', 'Samples', 'Concepts', 'Specification', 'Decisions', 'API reference'];
// A search for this word must list this page.
const SEARCH = { query: 'invariants', page: 'concepts/invariants.html' };
// The brand's base and text colours (assets/README.md), as the browser reports them.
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
// A page that only this check sees: the home page with two diagrams in place of its article. Mermaid
// lays out a flowchart and a state diagram, among other kinds, with a layout engine, so a wrong engine
// shows here even if no page of the site has such a diagram.
const DIAGRAM_PAGE = 'check-site-diagrams.html';
const diagramPage = (await readFile(join(root, 'index.html'), 'utf8')).replace(/(<article[^>]*>)[\s\S]*?<\/article>/,
  (_, tag) => `${tag}${['flowchart LR', 'stateDiagram-v2'].map(d => `<pre><code class="lang-mermaid">${d}\n    A --&gt; B\n</code></pre>`).join('')}</article>`);
const server = createServer(async (req, res) => {
  // A request target that is not a valid URL, such as //[, gets a 400, not a crash of the check.
  let pathname;
  try { pathname = new URL(req.url, 'http://x').pathname; } catch { res.writeHead(400).end(); return; }
  if (pathname === prefix + DIAGRAM_PAGE) { res.writeHead(200, { 'content-type': 'text/html' }).end(diagramPage); return; }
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
// On Linux, Chrome 158 left about 400 KB in the temporary folder after this check.
// With --disable-default-apps and --disable-component-update, it left 0 bytes.
const chrome = spawn(chromeBin, ['--headless=new', '--remote-debugging-port=0', '--no-first-run',
  '--disable-default-apps', '--disable-component-update', `--user-data-dir=${profile}`, '--window-size=1200,1000', 'about:blank'], { stdio: 'ignore' });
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
    glyphs: shown('img.glyph'),
    ideas: [...document.querySelectorAll('.home .chip')].filter(c => [...c.querySelectorAll('img.glyph')]
      .filter(i => i.getClientRects().length > 0 && i.naturalWidth > 0).length === 1).length };
})()`;
// The logo each theme must show, and the end of each documentation glyph's file name.
const LOGO = { light: 'spruit-lockup-horizontal.svg', dark: 'spruit-lockup-horizontal-dark.svg' };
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

  // The elk layout chunk, elkjs, is not shipped: its licence terms are ones the site cannot meet
  // (decision 0021), and the site build deletes every file in public/ whose name starts with
  // elk-. Every file under the site folder is served, so the whole folder is searched, in case a
  // DocFX update puts the chunk somewhere else.
  const files = async dir => (await readdir(join(root, dir), { recursive: true, withFileTypes: true }))
    .filter(e => e.isFile()).map(e => relative(root, join(e.parentPath ?? e.path, e.name)).split(sep).join('/'));
  const elkFiles = (await files('.')).filter(f => basename(f).startsWith('elk-'));
  for (const f of elkFiles) fail(`an elk layout chunk is served: ${f}`);
  if (!elkFiles.length) console.log('ok   no elk layout chunk is served');

  // The footer of every DocFX page links to the third-party notices, which must be served.
  const notices = await fetch(`${base}/public/THIRD-PARTY-NOTICES.txt`, { redirect: 'manual' });
  if (notices.status !== 200) fail(`the third-party notices are not served (${notices.status})`);
  else console.log('ok   the third-party notices are served');

  // Nor may a page ask for the elk layout or load an elk- file. Only the HTML pages and the
  // site's own main.js are read: a mermaid chunk in public/ holds the lazy import of the elk
  // chunk, which runs when a diagram needs elk. Since mermaid 12, a flowchart or a state
  // diagram, for example, does so unless another layout is set, as main.js does; the check of the drawn diagrams below
  // finds a site that has lost that setting. The browser parses each page, so entities,
  // class lists and attributes are read as a browser reads them.
  const sweep = body => evaluate(`(() => {
    const d = new DOMParser().parseFromString(${JSON.stringify(body)}, 'text/html');
    const mermaid = /^(?:lang-|language-)?mermaid$/;
    return { docfx: !!d.querySelector('meta[name="docfx:navrel"]'), lang: d.documentElement.lang,
      fences: d.querySelectorAll('pre code.lang-mermaid, pre code.language-mermaid').length,
      base: d.querySelector('base[href]')?.getAttribute('href') ?? null,
      footer: [...d.querySelectorAll('footer a[href]')].map(a => a.getAttribute('href')),
      diagrams: [...d.querySelectorAll('[class]')].filter(e => [...e.classList].some(c => mermaid.test(c))).map(e => e.textContent),
      scripts: [...d.querySelectorAll('script:not([src])')].map(s => s.textContent),
      maps: [...d.querySelectorAll('script[type="importmap"]')].map(s => s.textContent),
      urls: [...d.querySelectorAll('[src], [href]')].flatMap(e => [e.getAttribute('src'), e.getAttribute('href')]).filter(v => v !== null) };
  })()`);
  // Mermaid takes its config from a diagram's front matter, from %%{init: ...}%% directives and
  // from the site's config (mermaid.initialize, or the mermaid options in a site script). The elk
  // renderer can also be named by the diagram's declaration. A label, a %% comment or a front
  // matter title that mentions elk asks for nothing; any other front matter line counts, in block
  // or inline form (config: { layout: elk }).
  const elkValue = /["']?\b(?:layout|defaultRenderer)\b["']?\s*:\s*["']?elk\b/i;
  const frontAsks = front => elkValue.test(front.split('\n').filter(l => !/^\s*title\s*:/i.test(l)).join('\n'));
  const diagramAsks = text => {
    const lines = text.replace(/\r/g, '').split('\n');
    let i = lines.findIndex(l => l.trim());
    let front = '';
    if (i >= 0 && lines[i].trim() === '---') {
      const end = lines.findIndex((l, j) => j > i && l.trim() === '---');
      if (end > i) { front = lines.slice(i + 1, end).join('\n'); i = end + 1; }
    }
    const directives = [...text.matchAll(/%%\{([\s\S]*?)\}%%/g)].map(m => m[1]);
    const declaration = lines.slice(Math.max(i, 0)).map(l => l.trim()).find(l => l && !l.startsWith('%%')) ?? '';
    return frontAsks(front) || directives.some(d => elkValue.test(d)) || /^flowchart-elk\b/i.test(declaration);
  };
  const configAsks = script => /\bmermaid\b/.test(script) && elkValue.test(script);
  // A URL loads an elk- file when its decoded path's last part starts with elk-; a query or a
  // fragment does not count. The whole path is decoded first, so an escaped slash cannot hide
  // the name, and a URL too malformed to parse loads nothing.
  const isElk = url => {
    let path;
    try { path = new URL(url, 'http://site/a/').pathname; } catch { return false; }
    try { path = decodeURIComponent(path); } catch { /* keep the path as it is */ }
    return path.replace(/\\/g, '/').split('/').pop().startsWith('elk-');
  };
  // An inline module's imports: static (import ... from, import '...', export ... from) and
  // dynamic (import('...')).
  const imports = script => [...script.matchAll(/\b(?:import|from)\s*\(?\s*(["'`])([^"'`]+)\1/g)].map(m => m[2]);
  // Every HTML file is swept, the table-of-contents fragments included; only a DocFX page (one
  // that carries docfx:navrel) has the footer. Its link must resolve, against the page's address and
  // any base, to the notices file under the site's base.
  const noticesPath = `${prefix}public/THIRD-PARTY-NOTICES.txt`;
  const linksNotices = (page, found) => {
    const at = new URL(page, `http://site${prefix}`);
    const from = found.base ? new URL(found.base, at) : at;
    return (found.footer ?? []).some(h => new URL(h, from).pathname === noticesPath);
  };
  // A browser can keep a file for ten minutes after an update. So every DocFX page must ask for the styles and scripts that make
  // it look right at an address with a hash of the content, or old ones meet a new page. A page names main.js in its
  // import map only. Without ./, ../ or / at the start, the browser would not take the map's relative names for addresses.
  const hashed = new Map();
  for (const name of ['docfx.min.css', 'main.css', 'docfx.min.js', 'main.js']) {
    const hash = createHash('sha256').update(await readFile(join(root, 'public', name))).digest('hex').slice(0, 12);
    hashed.set(name, `${prefix}public/${name}?v=${hash}`);
  }
  const wrongAddresses = (page, found) => {
    const at = new URL(page, `http://site${prefix}`);
    const from = found.base ? new URL(found.base, at) : at;
    const whole = url => { try { return new URL(url, from).href; } catch { return url; } };
    let map = [];
    try { map = found.maps.length === 1 ? Object.entries(JSON.parse(found.maps[0]).imports) : []; } catch { /* reported as missing */ }
    const mapped = map.filter(pair => pair.every(u => /^\.{0,2}\//.test(u)) && whole(pair[0]) === `http://site${prefix}public/main.js`);
    return [...hashed].filter(([name, address]) => {
      const asked = name === 'main.js' ? mapped.map(([, to]) => whole(to))
        : found.urls.map(whole).filter(u => u.split(/[?#]/)[0].endsWith(`/public/${name}`));
      return asked.length !== 1 || asked[0] !== `http://site${address}`;
    }).map(([name]) => name);
  };
  const pages = (await files('.')).filter(f => f.endsWith('.html')).sort();
  const elkPages = [], unnamed = [], diagramPages = [], unlinked = [], unhashed = [];
  let docfxPages = 0;
  for (const page of pages) {
    const html = await readFile(join(root, page), 'utf8');
    // DocFX writes a name that it cannot link into such a span. Three are no fault: the first part of the namespace, which
    // has no page, the page's own type, and a type parameter that the page lists.
    if (page.startsWith('api/dotnet/')) {
      const own = basename(page, '.html').split('.').pop().replace(/-\d+$/, '');
      const lists = html.split('>Type Parameters</h4>').slice(1).map(rest => rest.split('</dl>')[0]);
      const parameters = lists.flatMap(list => [...list.matchAll(/<dt><code>([^<]*)<\/code><\/dt>/g)].map(m => m[1]));
      const known = new Set(['Spruit', own, ...parameters]);
      unlinked.push(...[...html.matchAll(/<span class="xref">([^<]*)<\/span>/g)].map(m => m[1]).filter(n => !known.has(n)).map(n => `${n} on ${page}`));
    }
    const found = await sweep(html);
    if (!found) { elkPages.push(`${page} could not be read by the browser`); continue; }
    if (found.docfx) {
      docfxPages++;
      if (!linksNotices(page, found)) elkPages.push(`${page} has no footer link to the third-party notices`);
      if (found.lang !== 'en') unnamed.push(page);
      const wrong = wrongAddresses(page, found);
      if (wrong.length) unhashed.push(`${page} (${wrong.join(', ')})`);
      if (found.fences) diagramPages.push([page, found.fences]);
    }
    if ((found.diagrams ?? []).some(diagramAsks) || (found.scripts ?? []).some(configAsks)) {
      elkPages.push(`${page} asks for the elk layout`);
    }
    if ((found.urls ?? []).some(isElk) || (found.scripts ?? []).some(s => imports(s).some(isElk))) {
      elkPages.push(`${page} loads an elk- file`);
    }
  }
  // The site's own scripts (main.js and any other that is not one of the template's .min.js
  // bundles) are read the same way; the template's bundles hold the lazy loader and are skipped.
  for (const js of (await files('public')).filter(f => f.endsWith('.js') && !f.endsWith('.min.js'))) {
    const text = await readFile(join(root, js), 'utf8');
    if (configAsks(text)) elkPages.push(`${js} asks for the elk layout`);
    if (imports(text).some(isElk)) elkPages.push(`${js} loads an elk- file`);
  }
  if (!docfxPages) elkPages.push('no page carries docfx:navrel, so no footer was checked');
  for (const e of elkPages) fail(e);
  if (!elkPages.length) {
    console.log(`ok   none of ${pages.length} pages asks for the elk layout or loads an elk- file; all ${docfxPages} DocFX pages link to the notices`);
  }

  if (unlinked.length) fail(`DocFX could not link ${unlinked.length} names in the .NET reference, such as ${unlinked[0]}`);
  else console.log('ok   DocFX could link every name in the .NET reference');

  // A screen reader takes a page's language from its html element.
  if (unnamed.length) fail(`${unnamed.length} of ${docfxPages} DocFX pages do not say that they are in English (lang="en"), such as ${unnamed[0]}`);
  else if (docfxPages) console.log(`ok   all ${docfxPages} DocFX pages say that they are in English`);
  if (unhashed.length) fail(`${unhashed.length} of ${docfxPages} DocFX pages name a style or script without the hash of its content, such as ${unhashed[0]}`);
  else if (docfxPages) console.log(`ok   all ${docfxPages} DocFX pages name their styles and scripts with a hash of the content`);

  // Every diagram that shows must be drawn. The template turns a pre with a code block of the class lang-mermaid
  // into a pre.mermaid, and mermaid puts an svg there: its own error image if it cannot draw the diagram, even if
  // the fault is not in the diagram's text. A diagram in a tab that does not show is left as it is.
  const undrawn = [];
  for (const [page, count] of [[DIAGRAM_PAGE, 2], ...diagramPages]) {
    const loader = await open(page.split('/').map(encodeURIComponent).join('/'));
    const state = `(() => {
      const left = [...document.querySelectorAll('pre code')].filter(c => /^(?:lang|language)-mermaid$/m.test([...c.classList].join('\\n')));
      const drawn = [...document.querySelectorAll('pre.mermaid')];
      return { hidden: left.filter(c => !c.offsetParent).length, waiting: left.filter(c => c.offsetParent).length, drawn: drawn.filter(p => p.querySelector('svg')).length,
        errors: drawn.filter(p => p.querySelector('svg .error-icon, svg .error-text')).length };
    })()`;
    await settle(`document.readyState === 'complete' && (s => !s.waiting && s.drawn + s.hidden === ${count})(${state})`);
    const { hidden = 0, drawn = 0, errors: wrong = 0 } = await evaluate(state) ?? {};
    const own = requests.filter(r => r.loader === loader);
    if (own.find(r => r.type === 'Document')?.status !== 200) undrawn.push(`${page} did not load`);
    if (page === DIAGRAM_PAGE && hidden) undrawn.push(`${page}: ${hidden} diagrams do not show`);
    if (drawn + hidden !== count) undrawn.push(`${page}: ${count - hidden - drawn} of ${count - hidden} diagrams were not drawn within 10 seconds`);
    if (wrong) undrawn.push(`${page}: mermaid shows an error in place of ${wrong} diagram(s)`);
    for (const r of own.filter(r => r.status !== 200 && r.type !== 'Document')) undrawn.push(`${page}: not loaded: ${r.url} (${r.status})`);
    for (const e of pageErrors()) undrawn.push(`${page}: console error: ${e}`);
  }
  for (const u of new Set(undrawn)) fail(`diagrams: ${u}`);
  if (!undrawn.length) console.log(`ok   a flowchart and a state diagram are drawn, and so is every diagram that shows on ${diagramPages.length} pages`);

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

  // In a narrower window, down to the width at which the template puts the bar behind a button, every name still stands on one
  // line and nothing goes beyond the window's edge. The search box shows its hint whole, or not at all.
  const narrow = [];
  for (const width of [768, 800, 830, 860, 861, 1160, 1161]) {
    await cdp('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
    const seen = await evaluate(`(async () => { await document.fonts.ready; const links = [...document.querySelectorAll('#navbar .nav-link')].filter(a => a.textContent.trim());
      const parts = links.map(a => { const r = document.createRange(); r.selectNodeContents(a);
        return [a.textContent.trim(), a.checkVisibility({ visibilityProperty: true, opacityProperty: true }) ? [...r.getClientRects()].filter(x => x.width > 0) : []]; });
      const inside = x => x.left >= 0 && x.right <= innerWidth && x.top >= 0;
      const shown = parts.filter(([, rects]) => rects.length && rects.every(inside)).map(([name]) => name).join(', ');
      const over = document.documentElement.scrollWidth - innerWidth, box = document.querySelector('#search').getBoundingClientRect();
      const query = document.querySelector('#search-query'), look = getComputedStyle(query), hint = getComputedStyle(query, '::placeholder'), pen = document.createElement('canvas').getContext('2d');
      pen.font = hint.font;
      const cut = pen.measureText(query.placeholder).width > query.getBoundingClientRect().width - ['paddingLeft', 'paddingRight', 'borderLeftWidth', 'borderRightWidth'].reduce((sum, side) => sum + parseFloat(look[side]), 0);
      const hidden = hint.color === 'rgba(0, 0, 0, 0)' || hint.opacity === '0';
      const drawn = [query, document.querySelector('#search i')].every(e => e.checkVisibility({ visibilityProperty: true, opacityProperty: true }));
      return [...parts.filter(([, rects]) => new Set(rects.map(x => Math.round(x.top))).size > 1).map(([name]) => name + ' wraps'),
        ...(shown !== ${JSON.stringify(SECTIONS.join(', '))} ? ['the names that show are ' + shown] : []), ...(over > 0 ? ['the page is ' + over + 'px too wide'] : []),
        ...(box.width < 40 || !inside(box) ? ['the search box is ' + Math.round(box.width) + 'px wide and ends at ' + Math.round(box.right) + 'px'] : []),
        ...(drawn ? [] : ['the search box or its magnifying glass is not drawn']),
        ...(!query.placeholder || cut !== hidden ? ['the search box is ' + Math.round(box.width) + 'px wide, its hint "' + query.placeholder + '" is ' + (cut ? 'cut' : 'whole') + ' and ' + (hidden ? 'hidden' : 'shown')] : [])]; })()`);
    narrow.push(...(seen ?? ['nothing measured']).map(x => `at ${width}px, ${x}`));
  }
  await cdp('Emulation.clearDeviceMetricsOverride');
  for (const n of narrow) fail(`top bar: ${n}`);
  if (!narrow.length) console.log('ok   the top bar fits from 768px on: each name on one line, and the search box beside them');

  // Up to 640px, a wide table with longer texts is a list: every cell shows its whole text and names its column, and a screen
  // reader still gets the same tables, rows and cells. From 641px on it is a table. One of short words, or with a link
  // in its headings, is a table everywhere. Each page is named with what its wide tables become, in their order.
  const tables = [];
  const become = { 'concepts/security-model.html': [true], 'concepts/telemetry.html': [true, true], 'concepts/performance.html': [false], 'decisions/0060-the-testing-packages-and-their-reach.html': [false, true] };
  for (const [page, lists] of Object.entries(become)) {
    for (const width of [320, 640, 641]) {
      await cdp('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
      await open(page);
      await settle(navReady, `${page}: the top bar did not load within 10 seconds`);
      const want = lists.map(list => list && width <= 640);
      const seen = await evaluate(`(() => { const wide = [...document.querySelectorAll('article table')].filter(t => t.querySelectorAll('thead th').length >= 4);
        const want = ${JSON.stringify(want)};
        if (wide.length !== want.length) return [wide.length + ' wide tables, not ' + want.length];
        return wide.flatMap((t, i) => { const names = [...t.querySelectorAll('thead th')].map(th => th.textContent.trim());
          if ((getComputedStyle(t).display === 'block') !== want[i]) return ['the table "' + names.join(', ') + '" is ' + (want[i] ? 'no' : 'a') + ' list'];
          return want[i] ? [...t.querySelectorAll('tbody td')].flatMap(td => { const box = td.getBoundingClientRect(), label = getComputedStyle(td, '::before').content, name = names[td.cellIndex];
            return [...(!td.checkVisibility() ? ['a cell of "' + name + '" is hidden'] : []), ...(box.left < 0 || box.right > innerWidth ? ['a cell of "' + name + '" is out of the window'] : []),
              ...(td.scrollWidth > td.clientWidth ? ['a cell of "' + name + '" is wider than its box'] : []), ...(label !== (td.cellIndex ? JSON.stringify(name) : 'none') ? ['a cell of "' + name + '" has the label ' + label] : [])]; }) : []; }); })()`);
      const inPage = await evaluate("['table', 'tr', 'td', 'th'].map(e => document.querySelectorAll(e).length).join(', ')");
      const nodes = ((await cdp('Accessibility.getFullAXTree')).result?.nodes ?? []).filter(n => !n.ignored).map(n => n.role?.value);
      const toReader = ['table', 'row', 'cell', 'columnheader'].map(role => nodes.filter(r => r === role).length).join(', ');
      if (inPage !== toReader) seen?.push(`a screen reader gets ${toReader} tables, rows, cells and headings, not ${inPage}`);
      tables.push(...new Set((seen ?? ['nothing measured']).map(x => `${page} at ${width}px: ${x}`)));
    }
  }
  await cdp('Emulation.clearDeviceMetricsOverride');
  for (const t of tables) fail(`tables: ${t}`);
  if (!tables.length) console.log('ok   up to 640px, a wide table with longer texts is a list that shows every column, and stays a table for a screen reader');

  // The browser must also ask for the addresses with a hash, and for no others: on the home page and on a page one folder down.
  // This looks at the requests, since a check that starts with an empty cache, as this one does, never shows an old file.
  for (const page of ['index.html', 'concepts/README.html']) {
    const loader = await open(page);
    await settle(navReady, `${page}: the top bar did not load within 10 seconds`);
    const stale = [];
    for (const [name, address] of hashed) {
      const asked = requests.filter(r => r.loader === loader && r.url.split('?')[0].endsWith(`/public/${name}`)).map(r => `${r.url} (${r.status})`);
      const want = `${new URL(address, base).href} (200)`;
      if (asked.length !== 1 || asked[0] !== want) stale.push(`"${asked.join(', ')}", not "${want}"`);
    }
    for (const s of stale) fail(`${page} asked for ${s}`);
    if (!stale.length) console.log(`ok   ${page}: the browser asked for its styles and scripts with a hash of the content`);
    for (const e of pageErrors()) fail(`${page}: console error: ${e}`);
  }

  // The drawings of the stream: each idea and each state that is chosen shows the text that has its name, and no other.
  // Each language shows the example in that language.
  for (const [page, name, count] of [['index.html', 'idea', 9], ['index.html', 'lang', 3], ['concepts/reader.html', 'state', 5]]) {
    await open(page);
    await settle(navReady, `${page}: the top bar did not load within 10 seconds`);
    const wrong = await evaluate(`[...document.querySelectorAll('input[name="${name}"]')].map(i => { i.click();
      const box = i.closest('label'), label = (box.querySelector('.chip-name') ?? box.querySelector('span')).textContent;
      const shown = [...document.querySelectorAll('[data-${name}]')].filter(e => e.checkVisibility({ visibilityProperty: true, opacityProperty: true })).map(e =>
        '${name}' !== 'lang' ? (e.textContent.trim().length > label.length + 10 ? e.querySelector('strong').textContent : 'no text for ' + label)
        : e.querySelector('code.lang-' + i.value)?.textContent.trim() ? e.dataset.name + '.' : 'no code in ' + label);
      return i.checked && shown.length === 1 && shown[0] === label + '.' ? '' : label + ' shows ' + (shown.join(' and ') || 'nothing'); })`);
    if (wrong?.length !== count) fail(`${page}: ${wrong?.length ?? 0} choices named ${name}, not ${count}`);
    else if (wrong.some(Boolean)) fail(`${page}: ${wrong.filter(Boolean).join('; ')}`);
    else console.log(`ok   ${page}: each of the ${count} choices named ${name} shows its own text`);
    if (name === 'state') {
      const round = await evaluate(`(() => { const states = [...document.querySelectorAll('input[name="state"]')]; states[0].click();
        return states.map(() => { document.querySelector('.next-state')?.click(); return states.find(s => s.checked).value; }).join(' '); })()`);
      if (round !== '2 3 4 5 1') fail(`${page}: the button for the next state goes to ${round}, not to 2 3 4 5 1`);
      else console.log(`ok   ${page}: the button goes through all the states and back to the first`);
    }
    for (const e of pageErrors()) fail(`${page}: console error: ${e}`);
  }

  // The palette, the logo and the home page's glyphs follow the reader's preference. Each of the nine ideas has its own.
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
      ...(b.ideas === 9 ? [] : [`${b.ideas} ideas on the home page show one glyph, not 9`]),
      ...(glyphs.length === 12 ? [] : [`${glyphs.length} glyphs show on the home page, not 12: three on the lane, and one for each idea`]),
      ...glyphs.filter(g => !g.loaded || !GLYPH[scheme].test(g.src)).map(g => `glyph ${g.src}: ${g.loaded ? 'not this theme\'s' : 'did not load'}`),
      ...pageErrors().map(e => `console error: ${e}`),
    ];
    for (const p of problems) fail(`brand, ${scheme} theme: ${p}`);
    if (!problems.length) console.log(`ok   brand, ${scheme} theme: palette, IBM Plex Sans, the logo and the glyphs`);
    await shot(`index-${scheme}`);
    // The other drawing has three glyphs on its lane.
    await open('concepts/reader.html');
    await settle(navReady, `concepts/reader.html (${scheme}): the top bar did not load within 10 seconds`);
    const lane = (await evaluate(brand))?.glyphs ?? [];
    const names = lane.map(g => g.src.match(/([a-z-]+)-24/)?.[1]).join(' ');
    if (names.replaceAll('-dark', '') === 'archive seam live-stream' && lane.every(g => g.loaded && GLYPH[scheme].test(g.src))) console.log(`ok   concepts/reader.html, ${scheme} theme: the glyphs`);
    else fail(`concepts/reader.html, ${scheme} theme: the glyphs are ${lane.map(g => `${g.src}${g.loaded ? '' : ' (did not load)'}`).join(', ') || 'missing'}`);
  }

  // Code: each kind of word that the template's styles name has a contrast of at least 4.5 to its ground in both themes
  // (WCAG 2, level AA), also inside a preprocessor line. All kinds are put into a block for this, on two pages.
  // Keywords, strings, comments and plain code differ in colour, or the highlighting would be lost.
  const kinds = [...new Set([...(await readFile(join(root, 'public/docfx.min.css'), 'utf8')).matchAll(/\.(hljs-[a-z_-]+)/g)].map(m => m[1]))];
  const codeColours = `(() => {
    // A colour in another form than rgb() or rgba() gives no number, and so counts as too weak.
    const parts = c => { const v = c.startsWith('rgb') ? c.match(/[\\d.]+/g).map(Number) : [NaN, NaN, NaN]; return v.length < 4 ? [...v, 1] : v; };
    const over = (c, below) => below.map((b, i) => c[i] * c[3] + b * (1 - c[3]));
    const ground = e => {
      const layers = [];
      for (let n = e; n; n = n.parentElement) { const c = parts(getComputedStyle(n).backgroundColor); if (c[3]) layers.push(c); if (c[3] === 1) break; }
      return layers.reverse().reduce((below, c) => over(c, below), [255, 255, 255]);
    };
    const light = c => [0.2126, 0.7152, 0.0722].reduce((sum, share, i) => { const x = c[i] / 255; return sum + share * (x <= 0.04045 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4); }, 0);
    const contrast = e => { const g = ground(e), [a, b] = [light(over(parts(getComputedStyle(e).color), g)), light(g)]; return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05); };
    const block = document.querySelector('pre > code.hljs');
    const add = (kind, to) => { const e = document.createElement('span'); e.className = kind; e.textContent = kind; to.append(e); return e; };
    const marked = document.querySelectorAll('pre > code .hljs-keyword').length;
    if (!block) return { marked };
    for (const kind of ${JSON.stringify(kinds)}) { add(kind, block); add(kind, add('hljs-meta', block)); }
    const weak = [...document.querySelectorAll('pre > code, pre > code span, :not(pre) > code, .code-action')].map(e => [e.className || 'code in a sentence', contrast(e)])
      .filter(([, c]) => !(c >= 4.5)).map(([kind, c]) => kind + ' ' + c.toFixed(2));
    const colours = ['keyword', 'string', 'comment'].map(k => getComputedStyle(block.querySelector(':scope > .hljs-' + k)).color);
    return { marked, weak: [...new Set(weak)], different: new Set([...colours, getComputedStyle(block).color]).size };
  })()`;
  for (const scheme of ['light', 'dark']) {
    await cdp('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] });
    for (const page of ['index.html', 'concepts/api.html']) {
      await open(page);
      await settle(`${navReady} && document.querySelector('pre > code .hljs-keyword')`, `${page} (${scheme}): no keyword in the code was marked within 10 seconds`);
      const c = await evaluate(codeColours) ?? {};
      const problems = [
        ...(kinds.length >= 20 ? [] : [`the template's styles name ${kinds.length} kinds of words, so this check proves little`]),
        ...(c.weak?.length === 0 ? [] : [`too little contrast: ${c.weak?.join(', ') ?? 'not measured'}`]),
        ...(c.different === 4 ? [] : [`keywords, strings, comments and plain code have ${c.different ?? 0} colours, not 4`]),
        ...pageErrors().map(e => `console error: ${e}`),
      ];
      for (const p of problems) fail(`code on ${page}, ${scheme} theme: ${p}`);
      if (!problems.length) console.log(`ok   code on ${page}, ${scheme} theme: ${kinds.length} kinds of words have enough contrast (${c.marked} keywords on the page)`);
    }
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
