// What the site adds to a page as DocFX builds it: links to the repository's other files, the look of a page's summary
// and status, and the drawing on the page of the reader.
//
// Links from a page to a repository file that is not part of the site, such as a contributor
// guide, go to that file on GitHub.
//
// DocFX turns each link to a file in the build into a "~/" path, which it later makes relative
// to the page, and leaves every other relative link as written. So a relative link still
// written as it was here names a file outside the site. It is resolved against the page's
// source file and pointed at the repository on GitHub. docfx.json lowers DocFX's
// InvalidFileLink warning, which these links raise, to information; the docs tests
// (LinkTests) check instead that every such link names a file or folder that exists.

var statesLane = require('./states-lane.js');

// The folder that holds docfx.json, from the repository root. Page paths are relative to it.
var siteFolder = 'docs/site';

function normalize(path) {
  var out = [];
  path.split('/').forEach(function (part) {
    if (part === '' || part === '.') return;
    if (part === '..') out.pop();
    else out.push(part);
  });
  return out.join('/');
}

function githubUrl(model, href) {
  var git = model._gitContribute;
  var hash = href.indexOf('#');
  var path = hash < 0 ? href : href.slice(0, hash);
  var fragment = hash < 0 ? '' : href.slice(hash);
  var pageFolder = model.path.lastIndexOf('/') < 0 ? '' : model.path.slice(0, model.path.lastIndexOf('/'));
  var target = normalize(siteFolder + '/' + pageFolder + '/' + path);
  var kind = path === '' || path.slice(-1) === '/' ? 'tree' : 'blob';
  return git.repo + '/' + kind + '/' + git.branch + '/' + target + (path.slice(-1) === '/' ? '/' : '') + fragment;
}

// A link's address, in either quote form, since HTML allows both. The values of the attributes before it are passed
// over whole, because a title can hold the text of a link. LinkTests reads this line.
var linkAddress = /(<a\b(?:[^>"']|"[^"]*"|'[^']*')*?\shref\s*=\s*(["']))([\s\S]*?)\2/gi;

// A relative link left as written: not "~/", not a fragment, not rooted, and with no scheme.
function leftAsWritten(href) {
  return href !== '' && !/^(~\/|#|\/|[A-Za-z][A-Za-z0-9+.-]*:)/.test(href);
}

// Whether this piece of HTML cuts through no tag, and closes each element that it opens.
function whole(piece) {
  var open = [];
  var rest = piece.replace(/<(\/?)([a-z][a-z0-9]*)\b[^<>]*>/gi, function (tag, closes, name) {
    if (!closes && !/^(br|img|wbr)$/i.test(name)) open.push(name);
    else if (closes && open.pop() !== name) open.push('?');
    return '';
  });
  return open.length === 0 && !/[<>]/.test(rest);
}

// The summary at the top of a page, a block quote in italics, becomes a list with one sentence to a line. If a
// sentence cannot be cut out cleanly, it stays one paragraph.
function summary(all, before, text) {
  var sentences = text.replace(/([.?!])\s+(?=[A-Z])/g, '$1\n\n').split('\n\n');
  if (sentences.length < 2 || !sentences.every(whole)) return before + '<div class="page-summary"><p>' + text + '</p></div>';
  return before + '<ul class="page-summary" aria-label="Summary">' + sentences.map(function (s) { return '<li>' + s + '</li>'; }).join('\n') + '</ul>';
}

// Only what stands before the first section is a page's own summary and status.
function dressTop(html) {
  var end = html.indexOf('<h2');
  var top = end < 0 ? html : html.slice(0, end);
  var rest = end < 0 ? '' : html.slice(end);
  // Nothing but the title can stand before the summary, and nothing but these two before the status.
  top = top.replace(/^(\s*(?:<h1\b[\s\S]*?<\/h1>)?\s*)<blockquote[^>]*>\s*<p[^>]*><em[^>]*>((?:(?!<\/?p\b)[\s\S])*)<\/em><\/p>\s*<\/blockquote>/, summary);
  top = top.replace(/^(\s*(?:<h1\b[\s\S]*?<\/h1>)?\s*(?:<(ul|div) class="page-summary"[\s\S]*?<\/\2>)?\s*)<blockquote[^>]*>\s*<p[^>]*><strong[^>]*>(Status:)<\/strong>((?:(?!<\/?p\b)[\s\S])*)<\/p>((?:(?!<\/?blockquote\b)[\s\S])*)<\/blockquote>/,
    '$1<div class="page-status"><strong>$3</strong><div><p>$4</p>$5</div></div>');
  return top + rest;
}

// The drawing takes the place of the comment, and a list that follows at once gets the look of steps.
function drawStates(html, root) {
  var mark = '<!-- states-lane -->';
  var at = html.indexOf(mark);
  if (at < 0 || !/^\s*<ol\b(?![^>]*\sclass=)/.test(html.slice(at + mark.length))) return html;
  return html.slice(0, at) + statesLane.html(root) + html.slice(at + mark.length).replace(/^\s*<ol\b/, '\n<ol class="steps"');
}

// A link to another page of ours is a reference, and looks like one, if its whole text is the name of a decision, an
// invariant or a rule.
function markReferences(html) {
  return html.replace(/<a\b([^>]*)>((?:(?:decision |record )?(\d{4}))|invariant \d+|[A-Z]+-\d+)<\/a>/gi, function (all, attributes, text, number) {
    var ours = !/\sclass=|\shref="(?:[a-z]+:|\/\/)/i.test(attributes) && (!number || attributes.indexOf(number + '-') >= 0);
    return ours ? '<a class="ref"' + attributes + '>' + text + '</a>' : all;
  });
}

exports.preTransform = function (model) {
  return model;
};

exports.postTransform = function (model) {
  if (model.conceptual) {
    model.conceptual = markReferences(drawStates(dressTop(model.conceptual), model._rel || ''));
  }
  if (model.conceptual && model.path && model._gitContribute) {
    model.conceptual = model.conceptual.replace(linkAddress, function (all, start, quote, href) {
      return leftAsWritten(href) ? start + githubUrl(model, href) + quote : all;
    });
  }
  return model;
};
