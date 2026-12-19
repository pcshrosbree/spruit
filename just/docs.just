# Documentation site recipes. The root justfile imports this file, and every recipe runs from the
# repository root. docs/site/README.md describes the site, its build and its checks.
#
# Tools: the .NET SDK (DocFX is restored from docs/site/.config/dotnet-tools.json), the Rust
# toolchain for rustdoc, and for docs-check also Node 22 or later and Chrome or Chromium. docs-check
# is not part of `just check`, because it needs a browser.
#
# A recipe argument is written into the command line in single quotes, which Bash and PowerShell
# both take literally. A value that contains a single quote is not supported.

# Run the docs tests: the navigation, urls.txt, and every relative link, anchor and code include.
[group('docs')]
docs-test:
    dotnet test --project docs/site/Spruit.Docs.Tests -c Release --minimum-expected-tests 1

# Build the site into docs/site/_site: rustdoc, then DocFX; any warning fails.
[group('docs')]
docs-build:
    dotnet run --file tools/tasks.cs -c Release -- docs-build

# Test, build, then check the built site in headless Chrome. CHROME is the browser to run; without
# it, Chrome from its standard place on Windows and macOS, and google-chrome from PATH elsewhere.
[group('docs')]
docs-check chrome="": docs-test docs-build
    node docs/site/check-site.mjs docs/site/_site '{{ chrome }}'

# Serve the built site at http://localhost:PORT/ to read it (run docs-build first).
[group('docs')]
[working-directory('docs/site')]
docs-serve port="8080":
    dotnet tool restore
    dotnet docfx serve _site --port '{{ port }}'
