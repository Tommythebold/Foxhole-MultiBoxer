# Release readiness: Foxhole MultiBoxer 2.0

## Current package

- Windows x64 WPF app, targeting .NET 10.
- `FoxholeMultiboxer.exe` is published as a self-contained single-file executable. Users do not need to install .NET separately.
- `Bin/` contains only the icon and wallpaper consumed by the app build.
- Source, tests, build script, and the published executable are kept in this repository. `FoxholeMultiboxer/Build.ps1` runs the tests, publishes the executable, replaces the root build, and starts it.

## Verified locally

- Release test suite: 33 passed, 0 failed.
- The workflow page and workflow editor were opened in the published executable and visually inspected.
- Workflow startup checks confirm an account-owned Steam process and detect Steam's exact unresponsive webhelper dialog. Foxhole launch completion is confirmed by detecting the account-associated game window. Steam sign-in and full game readiness cannot be confirmed automatically.
- `git diff --check` passed during the current cleanup.

## Release checks still needed

1. Run clean-machine tests for first launch, configuration creation and upgrade, SmartScreen behavior, and manual removal.
2. Validate managed Windows-user creation and removal end to end on a disposable Windows machine.
3. Broaden integration checks for Steam Guard, cross-user process/window discovery, shared Steam updates, Steam shutdown, mixed-DPI layouts, linked previews, and high account counts.
4. Review user-facing claims against `FoxholeMultiboxer/FEATURE-PARITY.md` and `FoxholeMultiboxer/TESTING.md`.
5. Create a versioned GitHub Release with release notes, Windows x64 requirements, and a SHA-256 checksum. The executable is unsigned; Windows may show an unknown-publisher warning.

## Distribution notes

- The root executable is tracked in Git and is about 75 MiB. GitHub Releases are the preferred download channel; source history will remain heavier while the binary stays tracked.
- There is no automated GitHub Actions build/test pipeline, code signature, or reproducible-build attestation.
- The current live native multi-account evidence is specific to the documented machine and accounts. The suite does not replace broad hardware and account integration testing.
