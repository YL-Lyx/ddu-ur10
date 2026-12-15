# Recovery after a bad release

Facts from McNeel's docs (2026-09-04 / 2026-12-10): versions on the server can never be deleted or overwritten; `yak yank
<package> <version>` hides a version from searches and installs, and the same version can never be pushed again
(`yak unyank` restores it); the command takes only name and version, so it applies **to every distribution (rh8 and
rh9) of that version at once** (inferred from the CLI; confirm in the rehearsal); users who already installed it keep it until they update; only owners can yank. The test server is wiped nightly.

## Severity 1 (crash, data loss, unsafe behaviour, broken required workflow)

1. Stop: no further pushes, no promotion of other files.
2. Record in `RELEASE_LOG.md`: UTC time, version, affected distribution(s), symptom, evidence, who decided.
3. Decide yank (owner only): `& $Yak yank DDU-UR10 <version>` with the publishing account. Never yank another version.
   Check with `& $Yak search --source https://yak.rhino3d.com --all --prerelease DDU-UR10` and in the Package Manager.
4. Tell users (DDU channel): which version, what to do — "Package Manager → DDU-UR10 → choose the previous version →
   Install, restart Rhino" — and that their station profiles in `%APPDATA%\DDU_UR10` are unaffected.
5. Fix on `release`, bump to a higher patch version (never reuse a number, never rely on `+build` metadata), repeat
   Gate A–C on the new hashes, publish, verify (Gate D), then decide whether to keep the yank.

## Partial publication (one of two distributions failed)

`Publish-Package.ps1` stops at the first failure and logs every step in `publish-log.jsonl`. Record the public state
immediately ("rh8 published, rh9 not"), inspect the server (`yak search --all`), and push only the missing distribution
of the same version once its cause is fixed. Never report the release as complete until both are listed and verified.

## Rehearsal (QA37, before the first public push)

On the test server: push version `0.0.1-rc.1` (rh8), install it in a clean profile, push `0.0.2-rc.1`, update, yank
`0.0.2-rc.1`, check that `0.0.1-rc.1` is still installable and that the installed `0.0.2-rc.1` keeps working, then
downgrade. Record each step's output. Not run yet: Yak.exe is firewalled on the dev PC and no publishing account is set (R06, R13).
