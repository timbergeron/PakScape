# PakScape

PakScape is a Quake `.pak`, `.pk3`, and KEX Engine `.kpf` archive browser and editor for macOS, Windows, and Linux, inspired by the original PakScape developed by Peter Engström.

![A PAK archive open in PakScape on macOS, with models and sprites shown as thumbnails](docs/images/archive-icons.png)

<table>
  <tr>
    <td width="45%"><img src="docs/images/model-viewer.png" alt="A Quake MDL barrel in the interactive model viewer"></td>
    <td width="55%" rowspan="2"><img src="docs/images/level-overview.png" alt="Overview of a BSP level with armor, megahealth, powerup, and weapon markers"></td>
  </tr>
  <tr>
    <td><img src="docs/images/skybox-viewer.png" alt="A sunset skybox in the interactive skybox viewer"></td>
  </tr>
</table>

<sub>Shown on macOS with a sample archive. The level is “Hounds of The Depths” by Nolcoz, from [LibreQuake](https://github.com/lavenderdotpet/LibreQuake).</sub>

## Platform editions

| Platform | Desktop stack | Supported systems | Documentation |
| --- | --- | --- | --- |
| macOS | Swift, SwiftUI, and AppKit | macOS 14 or later | [macOS development guide](macos/README.md) |
| Windows | C# and WPF on .NET 8 | Windows 10 and 11 | [Windows development guide](windows/README.md) |
| Linux | C# and Avalonia on .NET 10 | Ubuntu 24.04 and 26.04, x86-64 and ARM64 | [Linux development guide](linux/README.md) |

Each edition uses the platform's native desktop conventions while sharing the same archive-safety principles and core feature set.

## Features

- Browse archives as a folder tree, list, or icon grid with inline thumbnails and platform-appropriate file-type icons.
- Add, rename, move, copy, remove, and export files and folders, with Undo and Redo across macOS, Windows, and Linux.
- Press Space to preview selected text, common images, and Quake assets, including BSP, LMP, MDL, PCX, SPR, TGA, and WAD files. Optional Quick Preview checkboxes label major BSP items and objectives.
- Inspect MDL, MD3, MD5, and IQM v2 models in an interactive viewer: drag to orbit, right-drag to pan, scroll or pinch to zoom, and leave it alone to watch it turn. Double-click a model to open it. The viewer plays MDL, MD3, and IQM animations and looks up MD3, MD5, and IQM textures in the archive.
- Watch SPR and SPR32 sprites animate in the same viewer, frame by frame at the rate the file asks for, on a fullbright card you can still orbit.
- Turn BSP brush models — ammo boxes, health kits, and prefab props — in the same viewer, textured from the file. PakScape spots them by their content, not their name, so a playable level keeps its flat overview instead.
- Preview QSS-M audio consistently on every platform: WAV, MP3, FLAC, Ogg Vorbis, Ogg Opus, IT, S3M, XM, MOD, and UMX.
- Find out what a file is for. `progs.dat` reports its progdefs CRC and how much code it holds, `end1.bin` is read as the DOS text screen it is, and `quake.rc`, `palette.lmp`, `gfx.wad`, and other well-known names each explain themselves in a line.
- Read and write PAK, PK3, and ZIP-based KPF archives with traversal, duplicate-path, symlink, and size validation.
- Integrate with platform file pickers, recent files, drag and drop, and native keyboard navigation.

On every push and pull request to `main`, GitHub Actions builds and tests the editions the change can affect; start the Build workflow by hand to build all three. See [CONTRIBUTING.md](CONTRIBUTING.md) for the development checklist, [CHANGELOG.md](CHANGELOG.md) for unreleased changes, and [SECURITY.md](SECURITY.md) for vulnerability reporting.

## Licensing

This repository does not currently include a standalone license file. Confirm the licensing of the original PakScape work and the current source before redistributing the app.
