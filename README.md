# ReShade Manager

A [Playnite](https://playnite.link) extension that installs and manages [ReShade](https://reshade.me/) per game.

**Do not use it in online games with anti-cheat.**

## Features

- **Inject and remove** from the game menu, with optional auto-inject.
- **Builds:** standard ReShade or the add-on build.
- **Shaders and add-ons:** download shader packs and add-ons, set global add-ons, or add your own.
- **Presets:** import and edit them, set a default, or set rules by platform.
- **HDR:** RenoDX mods, matched to your library, installed automatically if you want.
- **DLSS 5:** through `renodx-dlss5` or DLSS5-Feeder. You import the RenoDX add-on yourself.
- **Updates** for installed components and injected games.
- **Hotkeys** for the ReShade menu, effects and screenshots, plus Playnite shortcuts.
- **Looks:** Follow Playnite (default), Steam, Steam Dark or Windows 11, with an optional glass effect.
- Works together with OptiScaler Manager.

## Install

1. Download the `.pext` file from [Releases](https://github.com/pahan3000/ReShadeManager/releases/latest).
2. Drag it onto Playnite and restart Playnite.

The extension checks for new versions itself. Set how often under **Updates** in its settings.

## Use

1. Open the extension settings and get ReShade and the shaders you want under **Downloads**.
2. Right-click a game > **ReShade Manager** > **Manage ReShade**.
3. Pick your options and press **Inject ReShade**.

## Build

Needs Windows, the .NET SDK and the .NET Framework 4.6.2 targeting pack. Run `build-extension.bat`; the result is in `dist\`.

## Credits

ReShade, RenoDX, DLSS and the shader packs belong to their authors. 7-Zip is included under its own license (`Tools\7-Zip-License.txt`).

Changes are listed in [CHANGELOG.txt](CHANGELOG.txt).

## My other projects

- [Playnite Overlay 3000](https://github.com/pahan3000/PlayniteGameOverlay): in-game overlay for keyboard and controller
- [OptiScaler Manager](https://github.com/pahan3000/OptiScalerManager): installs and manages OptiScaler per game
- [DXVK Manager](https://github.com/pahan3000/Playnite-DXVK-Manager): adds or removes DXVK per game
- [FPS Limiter 3000](https://github.com/pahan3000/fps-limiter-3000): per-game and global FPS limits
- [Darker Helium](https://github.com/pahan3000/Darker-Helium): dark desktop theme for Playnite
- [Morpheus](https://github.com/pahan3000/Morpheus): game launcher for Linux
