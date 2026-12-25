// Options for DocFX's modern template: an icon link to the repository in the top bar, a logo
// for each theme, and the layout of diagrams.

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
  start: addDarkLogo,
};
