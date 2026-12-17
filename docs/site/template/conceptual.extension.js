// Links from a page to a repository file that is not part of the site, such as a contributor
// guide, go to that file on GitHub.
//
// DocFX turns each link to a file in the build into a "~/" path, which it later makes relative
// to the page, and leaves every other relative link as written. So a relative link still
// written as it was here names a file outside the site. It is resolved against the page's
// source file and pointed at the repository on GitHub. docfx.json lowers DocFX's
// InvalidFileLink warning, which these links raise, to information; the docs tests
// (LinkTests) check instead that every such link names a file or folder that exists.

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

// A relative link left as written: not "~/", not a fragment, not rooted, and with no scheme.
function leftAsWritten(href) {
  return href !== '' && !/^(~\/|#|\/|[A-Za-z][A-Za-z0-9+.-]*:)/.test(href);
}

exports.preTransform = function (model) {
  return model;
};

exports.postTransform = function (model) {
  if (model.conceptual && model.path && model._gitContribute) {
    model.conceptual = model.conceptual.replace(/(<a\b[^>]*?\shref=")([^"]*)"/g, function (all, start, href) {
      return leftAsWritten(href) ? start + githubUrl(model, href) + '"' : all;
    });
  }
  return model;
};
