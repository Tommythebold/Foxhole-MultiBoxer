# Release readiness: Foxhole MultiBoxer 2.0

## Checked in this pass

- The current WPF application compiles in Release with the .NET 10.0.405 SDK: 0 warnings, 0 errors.
- `git diff --check` passed before preparing this branch.
- The root executable is a self-contained Windows x64 build and is about 75 MiB. It is already tracked in Git; GitHub's per-file limit is 100 MiB, but keeping future binaries in Git makes every clone and history heavier. Prefer attaching the executable to a tagged GitHub Release and consider removing it from source history in a later cleanup.
- The root README now identifies the 2.0 app, the retained AutoHotkey app, and the source/artwork license boundary.
- The source repository previously stated that code is MIT-licensed but had no license file. This branch adds the MIT license for source code; the Foxhole artwork remains excluded.

## Checks still needed before calling 2.0 a stable public release

1. **Run the current automated suite.** `FoxholeMultiboxer/TESTING.md` records 33 passing tests, but this pass only compiled the application; it did not execute tests.
2. **Complete user-facing integration checks.** Existing notes still list Steam Guard, cross-user window discovery, concurrent shared-library update behavior, Steam shutdown, mixed-DPI layouts, linked multi-client previews, and 20-client performance as unverified or requiring broader validation.
3. **Validate managed Windows-user lifecycle on a clean test machine.** Creation and deletion use elevated Windows helpers and profile removal. The notes explicitly say this lifecycle has not been exercised against a live SAM/profile. Do not advertise managed account deletion as release-proven until it is.
4. **Verify a clean-machine install and launch.** Test download, SmartScreen behavior, first startup, configuration creation, upgrade from an existing configuration, and uninstall/manual cleanup. The executable is not code-signed, so Windows may show an unknown-publisher warning.
5. **Publish versioned release metadata.** Create a `v2.0.0` tag/release with concise release notes, exact Windows x64 requirements, a SHA-256 checksum, and a clear list of known limitations. The executable currently has no signature or reproducible-build attestation.
6. **Review release claims against the feature matrix.** Keep experimental, blocked, and integration-dependent behavior labeled honestly. Existing live native launch results are specific to the documented machine and accounts.

## Known release risks and limits

- Native multi-user Steam/Foxhole behavior has successful two-account live evidence on one PC, but Steam Guard, shared update contention, and several window/preview scenarios remain open.
- The managed local-user/profile lifecycle has safety checks but lacks live end-to-end validation.
- The test suite is Windows-specific and the app requires Windows x64; Windows version minimums are not stated by the project yet.
- `Build.ps1` closes a matching app process, runs tests, replaces the root executable, and starts it. Use that script only when intentionally doing the local publish workflow; it is not a CI/release automation script.
- The current root executable is tracked in Git and is roughly 75 MiB. A GitHub Release asset is a better distribution channel for future binaries.
- There is no automated GitHub Actions build/test pipeline or signed release process.

## Recorded test evidence

`FoxholeMultiboxer/TESTING.md` records a prior 33-test Release pass and one-client DWM/layout checks. Those notes are historical evidence, not results from this audit. This audit performed a Release compile only.
