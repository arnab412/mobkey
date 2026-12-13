## Summary
<!-- Briefly describe what this PR fixes or adds -->

## Related Issue
<!-- Link issue: Closes # -->

## Verification Checklist
- [ ] `node --check web/sw.js` and `web/js/*.js` pass without errors
- [ ] `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1` builds cleanly
- [ ] `.\MobKey.exe --self-test` exits with `SELF-TEST OK` (`0`)
- [ ] Bumped `CACHE_NAME` in `web/sw.js` (if any `web/` file changed)
- [ ] No private certs (`certs/`, `*.pfx`, `*.crt`) or `.exe` binaries included in diff
