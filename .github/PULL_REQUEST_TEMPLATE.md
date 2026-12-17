## Summary

<!-- What changes and why. Not how: the diff shows that. -->

## Related issues

<!-- "Fixes #123" closes the issue when this merges; "Relates to #123" links it. -->

## Areas affected

- [ ] `spec/` or `testdata/` (both implementations must follow)
- [ ] `rust/`
- [ ] `dotnet/`
- [ ] `tools/`
- [ ] Documentation or decision records
- [ ] CI, hooks or repository configuration

## Change log

<!-- The maintainer writes the change-log entries; tell them what to say. -->

- [ ] This changes behaviour a user can see
- [ ] This change is breaking (code that built and ran before now fails to build, throws, or gives a different result)

## Testing

<!-- How was this tested? Tick what you ran. -->

- [ ] `just check` (everything), or:
- [ ] `just rust-check`
- [ ] `just dotnet-check`
- [ ] `just repo-check`
- [ ] New or changed behaviour has tests, and a new test was seen to fail without the change

## Checklist

- [ ] The title follows [Conventional Commits](https://www.conventionalcommits.org/), for example `fix(rust): ...`
- [ ] A change to `spec/` or `testdata/` updates both implementations in this pull request
- [ ] A design decision has a record in `docs/decisions/`
