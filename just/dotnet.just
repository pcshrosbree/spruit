# .NET recipes. The root justfile imports this file, and every recipe runs from the repository
# root. Each build and test recipe passes the configuration explicitly: the .NET 11 SDK reads a
# Configuration environment variable as the default for -c.

dotnet_solution := "dotnet/Spruit.slnx"
dotnet_results := justfile_directory() / "dotnet/TestResults"
dotnet_packages := justfile_directory() / "dotnet/artifacts/packages"

# Restore the local .NET tools: CSharpier, Fantomas, FSharpLint and ReportGenerator.
dotnet-tool-restore:
    dotnet tool restore

# Restore the .NET solution's packages and the local tools.
dotnet-restore: dotnet-tool-restore
    dotnet restore {{ dotnet_solution }}

# Build the .NET solution in Release for every target framework, warnings as errors.
dotnet-build: dotnet-restore
    dotnet build {{ dotnet_solution }} -c Release --no-restore

# Format C# (and the MSBuild files) with CSharpier, and F# with Fantomas.
dotnet-format: dotnet-tool-restore
    dotnet tool run csharpier format .
    dotnet tool run fantomas .

# Check C# and F# formatting without changing files. Fantomas exits 99 when a file needs formatting.
dotnet-format-check: dotnet-tool-restore
    dotnet tool run csharpier check .
    dotnet tool run fantomas check .

# Run every .NET test project on every target framework. --minimum-expected-tests counts the
# whole run, not each project: it fails a run in which no test ran at all.
dotnet-test: dotnet-build
    dotnet test --solution {{ dotnet_solution }} -c Release --no-build --minimum-expected-tests 1 --report-trx --results-directory "{{ dotnet_results }}"

# Run the .NET tests with coverlet coverage, then write an HTML report and a summary with
# ReportGenerator under dotnet/TestResults/coverage-report. The test modules run one at a time:
# coverlet names each report by its finishing time to the millisecond, so two modules finishing
# together would overwrite one report. The run fails if any test module left no report.
dotnet-coverage: dotnet-build
    #!/usr/bin/env bash
    set -euo pipefail
    raw="{{ dotnet_results }}/coverage"
    report="{{ dotnet_results }}/coverage-report"
    rm -rf "$raw" "$report"
    dotnet test --solution {{ dotnet_solution }} -c Release --no-build --minimum-expected-tests 1 \
        --max-parallel-test-modules 1 --results-directory "$raw" \
        --coverlet --coverlet-output-format cobertura \
        --coverlet-include '[Spruit.*]*' --coverlet-exclude '[*.Tests]*'
    modules=$(find dotnet/tests -path '*/bin/Release/*' -name '*.Tests.dll' -not -path '*/ref/*' | wc -l)
    reports=$(find "$raw" -name '*cobertura*.xml' | wc -l)
    if [ "$reports" -ne "$modules" ]; then
        echo "error: $modules test modules ran but $reports coverage reports were written" >&2
        exit 1
    fi
    dotnet tool run reportgenerator "-reports:$raw/*cobertura*.xml" "-targetdir:$report" \
        "-reporttypes:Html;Cobertura;TextSummary"
    cat "$report/Summary.txt"
    echo ".NET coverage report: $report/index.html"

# Check .NET formatting, build and test: what CI runs for .NET.
dotnet-check: dotnet-format-check dotnet-build dotnet-test

# Run one .NET test project's tests whose method name contains FILTER.
# Example: just dotnet-test-method dotnet/tests/Spruit.Core.Tests Smoke
dotnet-test-method project filter: dotnet-build
    dotnet test --project {{ project }} -c Release --no-build -- --filter-method "*{{ filter }}*"

# Run one .NET test project's tests whose class name contains FILTER.
# Example: just dotnet-test-class dotnet/tests/Spruit.Core.Tests SmokeTests
dotnet-test-class project filter: dotnet-build
    dotnet test --project {{ project }} -c Release --no-build -- --filter-class "*{{ filter }}*"

# Pack every packable .NET project into dotnet/artifacts/packages.
dotnet-pack: dotnet-build
    dotnet pack {{ dotnet_solution }} -c Release --no-build -o "{{ dotnet_packages }}"
