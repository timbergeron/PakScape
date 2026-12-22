# PakScape for Linux

PakScape for Linux is an Avalonia desktop application for browsing and editing Quake `.pak`, `.pk3`, and KEX Engine `.kpf` archives. It reuses the tested, platform-neutral C# archive core from the Windows edition while keeping Linux desktop integration and file handling in dedicated projects.

## Supported systems

Ubuntu 24.04 LTS on x86-64 and ARM64 is the baseline and CI release gate. Ubuntu 26.04 LTS is a supported forward target; it remains a manual compatibility check until GitHub's 26.04 hosted runner leaves preview. Other current Debian-based distributions should work when they provide the same native libraries, but they are not release gates yet.

The production default is Avalonia's mature X11 backend, which works directly on X11 and through XWayland on Wayland desktops. Avalonia's native Wayland backend remains experimental and is not enabled by default.

Debian packages are self-contained and do not require a system-wide .NET installation. The package still declares the native libraries required by .NET and Avalonia, including ICU, OpenSSL, Fontconfig, X11, ICE, and SM; `apt` resolves the exact Ubuntu versions.

## Development

Install the .NET 10 SDK, then restore, build, and run the tests:

```bash
native/scripts/build-linux.sh
dotnet restore linux/PakScape.Linux.slnx
dotnet build linux/PakScape.Linux.slnx --configuration Release --no-restore
dotnet run --project linux/PakScape.Linux.Tests/PakScape.Linux.Tests.csproj --configuration Release --no-build
dotnet run --project windows/PakStudio.Tests/PakStudio.Tests.csproj --configuration Release --no-build
```

Run the application during development:

```bash
dotnet run --project linux/PakScape.Linux/PakScape.Linux.csproj
```

An archive path may be supplied on the command line. The installed desktop entry uses the same path to open `.pak`, `.pk3`, and `.kpf` files from Files/Nautilus.

The desktop UI follows the Linux system light/dark preference. Archive browsing includes
inline image and Quake-format thumbnails, sortable and reorderable
name/type/details/size/modified columns that remember their layout,
back/forward/up navigation, cut/copy/paste/select-all shortcuts, and file drag-and-drop
both into and out of PakScape. Archive edits support up to 100 levels of Undo/Redo,
including adds, pastes and moves, folder creation, renames, and deletion.
Items rename inline from `F2`, the context menu, or a click on the name of an
already-selected item, and a new folder starts out being renamed. Clicking the
archive's name above the item list renames the file on disk.
Context menus expose model-skin, BSP-texture, and WAD-texture conversion only for
the matching selected file type.
Search spans the entire archive, including item names, full paths, types, and
format metadata; multiple terms and `*`/`?` wildcards are supported. `Ctrl+F` focuses the
search box and Escape clears it.
For saved archives, **File > Open PAK Folder** shows the archive in the desktop's
default file manager, selected when the file manager supports it.
**Get Info** (`Alt+Enter`) opens modeless per-item windows with exact sizes,
folder summaries, paths, timestamps, and format-specific metadata. Context menus
can add files, add a folder, or create a folder inside the selected folder.
Renaming is inline in every view, and the Large Icons view has three zoom levels
(`Ctrl++` and `Ctrl+-`).
Complete six-face Quake skyboxes can be explored in Quick Preview, from its
**View Skybox** button or the context menu, with drag-to-look, wheel zoom, and
reset controls.
New, Open, and Open Recent create independent archive windows; opening an archive
that is already open activates its existing window, and one opened from a window
that is still blank takes that window over. Each window owns its document,
undo history, preview caches, dialogs, and temporary transfers.

## Quick Preview

Select one or more archive items and press Space, or choose **View > Quick Preview**. For a playable `.dem`, Space plays the demo in the browser instead. Press Space or Escape to close the preview; use the arrow keys or the on-screen controls to move through a multi-item selection.

Rich previews are available for:

- Plain text: `.cfg`, `.txt`, `.log`, `.md`, `.json`, `.xml`, `.yaml`, `.yml`, `.ini`, `.csv`, `.qc`, `.map`, `.ent`, `.rc`, `.shader`, `.def`, `.menu`, and `.arena`.
- Common images: `.png`, `.jpg`, `.jpeg`, `.gif`, `.bmp`, `.tif`, and `.tiff`.
- Audio: `.wav`, `.mp3`, `.flac`, `.ogg`, `.opus`, `.it`, `.s3m`, `.xm`, `.mod`, and `.umx`, with bundled decoding plus native play/pause, seeking, and elapsed-time controls.
- Quake content: `.bsp`, `.lmp`, `.mdl`, `.pcx`, `.spr`, `.tga`, and `gfx.wad`. Quick Preview checkboxes can label major BSP items and CTF flags.

Folders and unsupported or malformed files receive a metadata preview rather than being extracted or launched. Preview preparation is limited to 1,000 items, 128 MB per file, and 256 MB per selection. Text is truncated after 2 MB, and decoded images are limited to 8,192 pixels per dimension and 16,777,216 total pixels.

The Debian package and portable archive include PakScape's native audio component, so audio preview does not require `mpv` or a system codec pack.

## Build an Ubuntu package

On an Ubuntu or Debian build host with CMake, a C/C++ toolchain, and `dpkg-deb` installed:

```bash
native/scripts/build-linux.sh
linux/packaging/build-deb.sh 1.0.2 linux-x64
```

Use `linux-arm64` for ARM64. The script creates a self-contained `.deb` and portable `.tar.gz` under `linux/artifacts/`. Install the Debian package with `sudo apt install ./linux/artifacts/pakscape_1.0.2_amd64.deb` so dependencies are resolved.

The package follows the XDG Base Directory, desktop-entry, icon-theme, and shared-MIME-info conventions. Recent files and the details-column layout are stored under `$XDG_STATE_HOME/pakscape`; temporary previews use a private directory under `$XDG_RUNTIME_DIR` when it is usable.

## Engineering standards

- MVVM keeps archive workflows testable and UI event code thin.
- Nullable analysis, recommended analyzers, deterministic builds, and warnings-as-errors are enabled.
- Imports reject symbolic links and enforce 50,000-entry, 256-component path-depth, 1 GiB per-file, and 2 GiB total limits across the existing document and each import.
- Archive and export writes are atomic; existing exported files are never overwritten silently.
- Ubuntu 24.04 CI builds x86-64 and ARM64 Release configurations, runs the portable and Linux-specific tests, and validates Debian packaging.

## Licensing

The repository does not yet include a standalone license. The generated package is marked for development and evaluation; confirm redistribution rights before publishing it as a release or submitting it to a package repository.
