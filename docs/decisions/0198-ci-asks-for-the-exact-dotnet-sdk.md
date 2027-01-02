# 0198. CI asks for the exact .NET SDK

> *CI installs exactly the .NET 11 SDK that `global.json` names. Before, it asked for the newest patch, and two jobs failed because the installer couldn't find out which one that was. The price: on `main`, CI uses a new patch, which can have security fixes, only once a pull request with it is merged.*

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0005](0005-dotnet-sdk-and-targets.md): the setting `rollForward: latestPatch`
- **Issue:** none

## Context

Decision 0005 set the SDK to 11.0.101 and `rollForward` to `latestPatch`. With that setting, the action `setup-dotnet` asked for the newest patch of 11.0.1xx, and not for 11.0.101.

**To find the newest patch, the installer depends on `aka.ms`.** If that fails, it asks two other addresses for a file `latest.version`. Neither had one for 11.0.1xx when we looked. So the step ends with "Failed to resolve the exact version number". On 1 January 2027 that happened on `main` to the .NET job on macOS and to the build of the documentation site, before their tests began. The logs don't show why the installer got no usable link from `aka.ms`.

CI sets up .NET 10 too. For that, one of the two addresses has the file, so the installer goes on when `aka.ms` fails.

## Decision

1. **`global.json` says `rollForward: patch`.** The action then asks for exactly the version that the file names, and skips the search for the newest patch. CI takes the version from this one file, and the workflows don't repeat it.
2. **A contributor can still build with a later patch.** .NET uses 11.0.101 if it is installed. Otherwise it uses the newest installed patch of 11.0.1xx that is later than 11.0.101. If there is none, the build fails.
3. **Dependabot looks for a new SDK every weekday,** and no longer once a week. It still waits until a version is three days old. `dependabot.yml` now says so for the SDK too.

## Consequences

- **A failed search for the newest 11.0.1xx can't stop a job any more.** The download still needs the network. The installer retries failed downloads unless it gets a 404 or runs out of attempts or time.
- **CI uses a new patch of the .NET 11 SDK only once `global.json` names it.** Before, it used each one as soon as the installer found it. Now Dependabot can propose it at its first weekday look after the three days, and CI on `main` uses the new patch once that pull request is merged. We don't know whether Dependabot treats a release of the SDK with a security fix as a security update, which wouldn't wait.
- **An urgent fix needn't wait for Dependabot.** Anybody can open a pull request that names the new version in `global.json` at once.
- **With 11.0.101 and a later patch installed, a contributor now builds with the older one.** In return, it is the one that CI uses.
- **Dependabot has not yet had a new SDK to propose here.** Until it has done so once, the maintainer compares `global.json` with Microsoft's newest patch each week.

## Alternatives considered

- **The exact version in each workflow.** It avoids the search too. But the version would stand in eight steps besides `global.json`, and a check would have to keep them equal.
- **A second try of the step.** CI would go on getting patches by itself. But it would still depend on `aka.ms`, and a second try can fail too.
- **`rollForward: disable`.** CI would ask for the exact version as well. But a contributor who has only a later patch couldn't build.
- **No wait of three days for the SDK.** Dependabot could propose a patch at its next weekday look. But the three days give time for a faulty or harmful release to be found, for the SDK as for everything else.
