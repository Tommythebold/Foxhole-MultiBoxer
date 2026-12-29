# Foxhole MultiBoxer 2.0

Foxhole MultiBoxer 2.0 is a Windows x64 desktop app built with C#, .NET 10 and WPF. The 2.0 app is a separate rewrite of the original AutoHotkey v2 application, which remains in this repository as `FoxholeMultiboxer.ahk`.

## Download and run

Download `FoxholeMultiboxer.exe` from the [2.0 release](https://github.com/Tommythebold/Foxhole-MultiBoxer/releases). It is a self-contained Windows x64 executable and does not require a separate .NET installation. Windows may show a SmartScreen warning because the executable is not code signed.

For setup instructions and feature details, see [the 2.0 app README](FoxholeMultiboxer/README.md). See [release readiness and remaining checks](RELEASE-READINESS.md) for known validation gaps.

## Project files

- `FoxholeMultiboxer/` contains the C# WPF app, build scripts, tests, and implementation notes.
- `FoxholeMultiboxer.ahk` and `Bin/` retain the original AutoHotkey application and artwork.
- `FoxholeMultiboxer.exe` is the current self-contained 2.0 build.

## License and artwork

The source code is released under the MIT License in [LICENSE](LICENSE). Foxhole artwork and game assets remain the property of Siege Camp and are not covered by that license.
