## What changed

Describe the user-visible outcome and the concrete failure it prevents.

## Verification

- [ ] `./scripts/verify.ps1 -Profile focused`
- [ ] `./scripts/verify.ps1 -Profile public-beta` for shared core, data contracts, release, or cross-module changes
- [ ] No GUI automation, long soak, or production-data test was added to CI

## Safety

- [ ] No raw Codex session, prompt, response, credential, personal path, or production database is included
- [ ] Token totals, session identity, project identity, and exact/estimated evidence semantics remain explicit
- [ ] The change is scoped to the stated outcome
