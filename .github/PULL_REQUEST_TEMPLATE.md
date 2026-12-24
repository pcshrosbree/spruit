## Summary

<!-- What changes and why. Not how: the diff shows that. -->

## Related issues

<!-- "Fixes #123" closes the issue when this merges; "Relates to #123" links it. -->

## Areas affected

- [ ] `spec/` or `testdata/`
- [ ] `rust/`
- [ ] `dotnet/`
- [ ] `spikes/`
- [ ] `tools/`
- [ ] Documentation or decision records
- [ ] CI, hooks or repository configuration

## Change log

<!-- The maintainer writes the change-log entries. If this changes behaviour a user can see,
     suggest wording for the entry here. -->

- [ ] This changes behaviour a user can see
- [ ] This change is breaking, as [CONTRIBUTING.md](https://github.com/pcshrosbree/spruit/blob/main/CONTRIBUTING.md#making-a-change) defines it

## Testing

<!-- How was this tested? If you ran `just check`, tick it; otherwise, tick each recipe you ran. -->

- [ ] `just check` (`repo-check`, `rust-check` and `dotnet-check`)
- [ ] `just rust-check`
- [ ] `just dotnet-check`
- [ ] `just spikes-check`
- [ ] `just repo-check`
- [ ] `just links`
- [ ] `just docs-check` (documentation changes)

## Checklist

- [ ] The title follows [Conventional Commits](https://www.conventionalcommits.org/), for example `fix(rust): ...`
- [ ] New or changed behaviour has tests, and a new test was seen to fail without the change
- [ ] If this changes a rule in `spec/` or a golden case in `testdata/`, this pull request, which lands as one commit, also makes the changes needed in every implementation that already has the behaviour (rules and golden data for behaviour that neither language has yet may land before the code)
- [ ] Any design decision in this change has a record in `docs/decisions/`
