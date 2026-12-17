#!/usr/bin/env bash
# Build the documentation site into docs/site/_site/.
#
#   1. Build the Rust API reference with rustdoc into obj/cargo/doc; any rustdoc warning fails.
#      DocFX copies it to _site/api/rust/ as a resource, so the site's links into it are checked.
#   2. Generate the .NET API reference from dotnet/src with DocFX's metadata step, and build the
#      site with DocFX (pinned in dotnet-tools.json); any DocFX warning fails.
#   3. Remove the template's source maps, which no page loads.
#   4. Make the 404 page's links work at any address under the site's base, /spruit/.
#
# Run the docs tests first (just docs-test): they check the navigation, urls.txt and the links.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"

# A reused output folder could keep the pages of a crate that no longer exists; start clean.
rm -rf "$here/obj/cargo/doc" "$here/obj/api" "$here/_site"
(cd "$repo/rust" && cargo doc --workspace --all-features --no-deps --locked \
  --target-dir "$here/obj/cargo" --config "build.rustdocflags=['-D', 'warnings']")
(cd "$here" && dotnet tool restore && dotnet docfx docfx.json --warningsAsErrors)
find "$here/_site/public" -name '*.map' -delete

# GitHub Pages answers every missing address under the site, such as /spruit/concepts/missing.html, with
# 404.html, so that page's links must not depend on the address. A base fixes the page's own links; the
# template's script resolves the two contents paths against the address itself, so those become absolute.
site_base=/spruit/
sed -i -e "s|^\( *\)<head>\$|&\n\1  <base href=\"$site_base\">|" \
  -e "s#<meta name=\"docfx:\(navrel\|tocrel\)\" content=\"toc.html\">#<meta name=\"docfx:\1\" content=\"${site_base}toc.html\">#g" \
  "$here/_site/404.html"
for want in "<base href=\"$site_base\">" "<meta name=\"docfx:navrel\" content=\"${site_base}toc.html\">" \
    "<meta name=\"docfx:tocrel\" content=\"${site_base}toc.html\">"; do
  # grep -o prints each occurrence on its own line, so two on one line count as two.
  # Compared as a number: some wc implementations pad the count with spaces.
  if [ "$(grep -o -F -e "$want" "$here/_site/404.html" | wc -l)" -ne 1 ]; then
    echo "build.sh: the template's 404 page changed; could not write $want into it once" >&2
    exit 1
  fi
done
echo "Built $here/_site"
