## Summary

<!-- Describe what this PR changes and why. -->

## Type of Change

- [ ] Bug fix
- [ ] New feature
- [ ] Protocol / Relay change
- [ ] Documentation / Skill update
- [ ] Refactor / Build / CI

## Verification

- [ ] `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)` passes
- [ ] `dotnet build Dotrack.Plugins.sln -c Release` passes with 0 warnings (`net8.0` & `net10.0`)
- [ ] `dotnet test Dotrack.Plugins.sln -c Release --no-build` passes
- [ ] `python scripts/agent.py check` passes (if `agent.json` or `agent-plugins/` changed)
- [ ] Updated English and Simplified Chinese docs if user-facing behavior changed
