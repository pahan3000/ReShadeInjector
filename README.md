# ReShade Manager

A [Playnite](https://playnite.link) extension that installs and manages [ReShade](https://reshade.me/) per game.

## Features

- Per-game install and removal of ReShade (standard or add-on build), with optional auto-inject
- Downloads and manages shader packs, add-ons and presets, with a preset editor and per-platform default presets
- RenoDX HDR mods and library matching
- DLSS 5 through `renodx-dlss5` or DLSS5-Feeder (the RenoDX add-on is imported by hand, not downloaded)
- Works with OptiScaler Injector

Do not use ReShade in online games with anti-cheat.

## Building

Needs Windows with the .NET SDK and the .NET Framework 4.6.2 targeting pack. Run `build-extension.bat`;
the packed extension is written to `dist\`. The Playnite SDK and Newtonsoft.Json are in `lib\`.

## Third-party

`Tools\` contains 7-Zip, under its own license (`Tools\7-Zip-License.txt`).
ReShade, RenoDX, DLSS and the shader packs belong to their authors.

See `CHANGELOG.txt` for changes.
