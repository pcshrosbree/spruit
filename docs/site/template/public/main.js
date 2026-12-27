// Options for DocFX's modern template: an icon link to the repository in the top bar, a logo
// for each theme, and the layout of diagrams. Also two small helps on pages with a drawing of the stream, which work
// without this script too, and wide tables as lists on narrow screens.

// The template draws one logo, the light-theme lockup (docfx.json, _appLogoPath). Beside it,
// start() adds the dark-theme lockup, whose file name is the light one's with "-dark"; main.css
// shows the one that matches the theme. Without scripts, the light lockup stays.
function addDarkLogo() {
  const light = document.getElementById('logo');
  const src = light?.getAttribute('src');
  if (!src || !src.endsWith('.svg')) return;
  const dark = light.cloneNode();
  dark.removeAttribute('id');
  dark.setAttribute('src', src.replace(/\.svg$/, '-dark.svg'));
  light.classList.add('logo-light');
  dark.classList.add('logo-dark');
  light.after(dark);
}

// The home page's example keeps the language that the reader chose last.
function rememberLanguage() {
  const key = 'spruit-example-language';
  const read = () => { try { return localStorage.getItem(key); } catch { return null; } };
  const wanted = read();
  for (const input of document.querySelectorAll('.home input[name="lang"]')) {
    if (input.value === wanted) input.checked = true;
    input.addEventListener('change', () => { try { localStorage.setItem(key, input.value); } catch { /* No storage: the choice lasts for this page. */ } });
  }
}

// A button that goes through the states on the drawing of the reader's page.
function addNextState() {
  const states = [...document.querySelectorAll('.model-states input[name="state"]')];
  const foot = document.querySelector('.model-states .model-foot');
  if (!foot || states.length < 2) return;
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'next-state';
  button.textContent = 'Next state';
  button.addEventListener('click', () => { states[(states.findIndex(s => s.checked) + 1) % states.length].checked = true; });
  foot.append(button);
}

// On a narrow screen, main.css shows a wide table with longer texts as a list, so that no column is out of sight. Each cell then
// needs its column's name. A table of numbers and short words is read across and stays as it is, and so does one with a link in
// its headings, which a list would hide. Without this script, every wide table scrolls sideways.
function markWideTables() {
  for (const table of document.querySelectorAll('article table')) {
    const names = [...table.querySelectorAll('thead th')].map(th => th.textContent.trim());
    const cells = [...table.querySelectorAll('tbody td')];
    if (names.length < 4 || table.querySelector('thead a') || !cells.some(td => td.textContent.length > 60)) continue;
    table.classList.add('as-list');
    for (const td of cells) td.dataset.column = names[td.cellIndex];
  }
}

export default {
  iconLinks: [
    {
      icon: 'github',
      href: 'https://github.com/pcshrosbree/spruit',
      title: 'GitHub',
    },
  ],
  // Without this, mermaid lays out flowcharts and state diagrams with elk, which the site does not
  // ship (docs/decisions/0021-third-party-code-on-the-documentation-site.md), and draws none of them.
  mermaid: { layout: 'dagre' },
  start() {
    addDarkLogo();
    rememberLanguage();
    addNextState();
    markWideTables();
  },
};
