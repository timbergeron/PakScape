# Changelog

Notable user-visible changes are documented here.

## Unreleased

## 1.0.3 - 2026-12-24

### Added

- Linux catches up with Windows and macOS. New on Linux:
  - Click the archive's name above the item list to rename the file on disk.
  - New Folder creates the folder at once and starts an inline rename. Inline
    renames select the name without its extension and hand the keyboard back to
    the list when they end.
  - The details view sorts by any column, folders first, and keeps that order
    across folders and views. Its column order and widths are remembered.
  - Ctrl+F jumps to the search box, Escape clears it, and a search without
    matches says so. Ctrl+Plus and Ctrl+Minus zoom the large icons.
  - Skyboxes open inside Quick Preview, with buttons to switch between the flat
    image and the skybox. Space on a playable demo opens it in the browser.
  - Get Info shows the item's thumbnail, places its windows side by side, and
    closes them when their item leaves the archive.
  - Open PAK Folder selects the archive in file managers that support it, and
    dragging near the edge of a list or the folder tree scrolls it.

### Changed

- On Linux, menus and toolbar buttons now switch off when they do not apply,
  the View menu marks the current view, icons are drawn rather than emoji, and
  the context menu, dialogs, and window title read as they do on Windows. Opening
  an archive from a window that is still blank reuses that window.
- Searching is faster in large archives. macOS prepares an archive's search text
  once and reuses it until the archive changes, instead of searching again each
  time the window redraws. Windows and Linux wait for a short pause in typing
  and build list rows only for the files that match.
- Windows and Linux open archives with large folders faster, use less memory
  while opening and saving, and rebuild the file list once per edit, not twice.
- Windows and Linux stay responsive while a large PAK is saved or backed up. An
  item renamed during a save stays marked as unsaved, and the archive itself
  cannot be renamed until the save is done.
- macOS keeps thumbnails when an archive is edited. Only a file that was renamed,
  or whose neighbouring preview image changed, is drawn again.
- Closing an edited archive on macOS always asks whether to save it. macOS
  otherwise writes the file and says nothing unless "Ask to keep changes when
  closing documents" is on, and saving an archive rewrites the whole file.

### Fixed

- The Linux skybox viewer shows the skybox. It waited for a size before drawing
  and had no size until it had drawn, so it always stayed empty.
- macOS pastes files copied in Finder again. The paste command's enabled state
  was read only while a window redrew, so a file copied while PakScape sat in
  the background left Edit > Paste, and with it Command-V, switched off until
  something else in the window changed. PakScape now follows the clipboard's
  change count and revalidates when it is activated.
- A second macOS paste after Cut and Paste no longer adds duplicates of the
  moved items: the pasteboard copies exported for Finder are cleared along with
  the cut, as Finder does after a move.
- Grouped sprite frames now play at Quake's own pace on every platform: an SPR
  group's intervals are cumulative timestamps, so each member is shown for the
  step up from the one before it rather than for the whole stamp.
- Pure black now survives a save to LMP on Windows, Linux, and macOS. The
  encoder skipped palette index 0, which pushed black to the nearest dark grey;
  only index 255 is the transparent one.
- Model previews now pick one Quake III skin the way the engine does, preferring
  the model's "default" skin and reading every sibling skin file rather than
  stopping at the first gap and letting the highest-numbered file win.
- Linux model previews ask for an OpenGL context that still has the
  fixed-function pipeline the native renderer draws with, and hand the preview
  back to the software renderer when the driver has none, instead of leaving an
  empty viewport. Their GL textures are also released while the context is still
  current, so previews no longer accumulate textures in Avalonia's shared
  context.
- Windows no longer deadlocks when Get Info builds a text or audio thumbnail
  while background thumbnails are waiting on the UI thread.
- Staged replacement imports on Windows and Linux measure the archive's entry,
  size, and depth limits against the real document, less the item being
  replaced, so an oversized replacement is refused while it reads instead of
  after the whole tree is in memory.
- macOS writes backups beside each archive using separate .pakbak, .pk3bak
  and .kpfbak extensions. Saving leaves existing .bak files and directories
  alone. Windows and Linux now report failed backups.
- Fixed the Windows build after removing the unused logging package.
- Windows and Linux reject PK3 and KPF entries that fail their CRC32 checks.
- macOS reopens empty PK3 and KPF archives, reads Windows-style ZIP paths
  and extracts the selected archive even when its name contains brackets.
- Invalid PCX dimensions no longer crash the macOS details view.
- Editing search text or a filename on macOS and Linux no longer triggers
  archive shortcuts. Opening a folder in Linux search clears the search.
- Windows and Linux keep the current folder in view across Undo and Redo.
  Enter opens supported models in the same viewer as a double-click.
- macOS cleans up older temporary copies used for drag, Copy and Open
  while preserving files still on the clipboard.
- Linux settings and file manager prompts now include KPF archives.
- The macOS app builds again: the previous release left behind call sites for a
  renamed helper, deleted inline-rename state, and a file-private image renderer
  used from another file.

## 1.0.2 - 2026-11-18

### Added

- Move one or more archive items by dragging them onto a folder in the main
  pane or sidebar on macOS, Windows, and Linux. The target folder is
  highlighted while dragging, and moved items keep their on-screen order. Undo
  restores the whole selection.
- Files dragged in from Finder, Explorer, or the Linux file manager import into
  the folder under the pointer, including sidebar folders.
- Interactive IQM v2 model previews with embedded skeletal animations and
  archive texture lookup on macOS, Windows, and Linux.

### Changed

- Windows now ships as a single portable `PakScape.exe` with the .NET runtime
  and native preview libraries bundled, replacing the installer. File
  associations are registered from inside the app.

### Fixed

- Linux can now drag items out of the archive from every view, not only
  Details, and pressing a selected item no longer drops the rest of a
  multi-item selection before the drag starts.
- Fixed Linux icon views not drawing the selected item's border.
- Fixed Windows drag-out losing a multi-item selection when pressing a selected
  file or folder, so the whole selection can be copied to the desktop or Explorer.

## 1.0.1 - 2026-10-07

### Added

- Duplicate-item prompts when dragging, adding, or pasting files from disk:
  Keep Both, Stop, or Replace on macOS; Keep Both, Skip, Cancel, or Replace
  on Windows and Linux. Replacement preserves undo history and only removes
  the original after the incoming item is read successfully.
- Windows and Linux click-pause-click inline rename on an already-selected
  item's name, matching macOS and the system file managers.
- Linux Undo/Redo parity with bounded history for archive additions, pastes,
  moves, folder creation, renames, and deletion, including saved-revision tracking.
- Linux search expanded from the current folder to every archive path, with
  metadata, multi-term, compact-text, and wildcard matching.
- Linux **File > Open PAK Folder** integration through the desktop's default
  file manager.
- Modeless Linux Get Info windows with multi-selection support and shared
  format metadata, available from context menus and `Alt+Enter`.
- Linux contextual Add Files, Add Folder, and New Folder actions that target
  the selected folder, plus inline rename across all four views and three-level
  Large Icons zoom controls.
- Linux interactive six-face skybox preview with drag look, wheel zoom, bounded
  decoding, and view reset.
- Linux multi-window document support with isolated per-window state,
  last-window shutdown, duplicate-open activation, and `Ctrl+W` close behavior.
- Cross-platform read/write support for KEX Engine `.kpf` resource archives,
  including document creation, native file associations, and safe ZIP validation.
- macOS BSP level previews now open fitted to the panel instead of running under
  the marker controls, and zoom with the scroll wheel or a trackpad pinch, with
  drag to pan and double-click to reset. Each marker checkbox now appears only
  when the level actually places that item, and the first level preview of a
  session opens in a larger panel.
- Portable Swift tests for PAK round trips, unsafe paths, missing payloads, format limits, document mutation, and PK3 preflight checks.
- Windows regression tests for unsafe paths, unsupported PAK names, and atomic replacement.
- Archive-wide Windows search now matches names, full paths, types, metadata, compact names, and wildcard patterns.
- Windows Undo and Redo retain up to 50 archive mutations while tracking the last saved revision.
- Native Windows PK3 read/write support with path, symlink, duplicate, and expanded-size validation.
- Windows build-and-test coverage in GitHub Actions.
- Registered macOS Finder Services and an app Settings window.
- Contributor, changelog, and security-reporting documentation.
- Ubuntu-focused Linux desktop app with PAK/PK3 editing, search, drag-and-drop import, recent files, keyboard navigation, and unsaved-change protection.
- Self-contained x86-64/ARM64 Debian packaging with XDG desktop and MIME integration.
- Linux-specific regression tests and Ubuntu 24.04 CI coverage.
- Finder-style Spacebar Quick Preview on macOS, Windows, and Linux, including text, common image, and Quake asset previews.
- Native audio controls in Quick Preview on Windows and Linux for common music and sound formats.
- Native Finder-style inline thumbnails for common files and content-aware fallback icons on macOS.
- A system-provided macOS toolbar search field backed by PakScape's archive-wide matching.
- Finder-style Get Info details for macOS archive files and folders, available from menus and Command-I.
- Standard Undo and Redo support for macOS archive edits.
- Bundled cross-platform Quick Preview audio for the QSS-M WAV, MP3, FLAC, Ogg Vorbis, Ogg Opus, IT, S3M, XM, MOD, and UMX formats.
- An interactive model viewer in Quick Preview for the QSS-M model formats — MDL, MD3, and MD5 — with an orbit camera, pan, wheel and pinch zoom, keyboard control, idle turntable, and studio lighting, shared by all three editions.
- MD3 and MD5 skins are resolved from the open archive, including Quake III `.skin` files, and surfaces without a skin fall back to a neutral material.
- Double-clicking a model opens it in the viewer instead of handing it to another application.
- Image context menus on macOS, Windows, and Linux can save `.lmp`, `.jpg`, `.png`, and `.tga` files in any of those four formats.
- Model archive context menus can export every embedded MDL skin as LMP, JPEG, PNG, or TGA; viewer context menus save the currently selected skin.
- BSP archive context menus can export every embedded mip texture as LMP, JPEG, PNG, or TGA while preserving safe texture names.
- WAD archive context menus can export every uncompressed WAD2 or WAD3 mip texture as LMP, JPEG, PNG, or TGA, following the WADCleaver-style batch workflow.
- Demo details on macOS, Windows, and Linux now come from reading the recorded server messages, reporting the levels played, the level title, length, game mode, mod directory, players, closing scores, and network protocol.
- Quake `.sav` headers now populate metadata on macOS, Windows, and Linux with the save comment, map, skill, elapsed time, version, and remaster mod directory; the Details column shows the map and skill.
- "Play Demo in Browser…" hands a `.dem` to the q1tools web player, along with the open archive when it holds the demo's maps. The demo is not uploaded: PakScape publishes it on a loopback socket under an unguessable path that expires, and the browser fetches it back from this machine. Double-clicking a demo plays it too, instead of handing the file to an application that cannot open it.
- Get Info on macOS opens in its own window instead of a centered sheet, so the archive stays usable behind it and several items can be compared side by side. Each window is placed off the top-left of its archive window and cascades from the last one, a second Get Info on the same item brings its window forward, and Escape, Return, or Command-W closes it. Windows for items deleted from the archive close themselves.
- Get Info on macOS and the details pane on Windows and Linux now say what a file is for, not only what format it is. `progs.dat` and the other compiled QuakeC programs report their version, progdefs CRC, function and statement counts, entity field count, and string size; `end1.bin` and `end2.bin` are read as the 80 × 25 DOS text screens the DOS release printed on exit, headline included; and `quake.rc`, `default.cfg`, `config.cfg`, `autoexec.cfg`, `progs.src`, `palette.lmp`, `colormap.lmp`, `pop.lmp`, `gfx.wad`, and a dozen other well-known names and extensions each carry a line explaining what they do. The sentence stays out of the narrow details column, which keeps showing counts.
- `.rc` scripts are named as Quake console scripts.
- BSP brush models — the ammo boxes, health kits, and prefab props Quake stores as `.bsp` — open in the model viewer on macOS, Windows, and Linux, textured from the faces and textures in the file itself. They are told apart from playable levels by content rather than by the `b_` naming habit: a brush model is a BSP with one hull, no visibility data, and no spawn point. Levels keep their flat overview preview.
- `.spr` and `.spr32` sprites open in the model viewer on macOS, Windows, and Linux, playing every frame at the intervals stored in the file as a fullbright card the camera starts square to and can still be orbited. Frame groups and eight-way angled frames are unrolled into the same flipbook, and a sprite the viewer cannot read — a Half-Life sprite, for one — still falls back to its flat first frame.
- Multi-frame MDL and MD3 models animate in the model viewer, with a play/pause control and speeds from 0.25× to 4× on macOS, Windows, and Linux.
- BSP level overviews can mark green, yellow, and red armor, megahealth, Quad, Ring, Pentagram, rocket launchers, lightning guns, and CTF flags. Markers stay out of archive thumbnails by default; Quick Preview checkboxes turn each group on when wanted.
- Complete Quake skybox image sets on macOS can be opened from any face through its context menu or the **View Skybox** button in Quick Look, using an interactive drag-to-look preview with scroll zoom, view reset, and a direct return to the original image.
- Complete Quake skybox image sets on Windows now offer the same **View Skybox** context-menu and Quick Preview actions, with drag-to-look, scroll zoom, view reset, and a direct return to the original image.
- Windows Get Info now opens modeless per-item windows with thumbnails, exact sizes, archive paths, folder summaries, modified dates, and format metadata; multiple selections open offset windows for side-by-side comparison.
- The Windows item context menu now includes destination-aware **Add Files**, **Add Folder**, and **New Folder** actions; invoking them on a folder targets that folder, while files and empty space target the current folder.
- Windows renaming now happens inline in every view: F2 or **Rename** edits the visible name, Enter commits, Escape cancels, and new folders enter rename mode immediately. Large-icon view also has three zoom levels via **View > Zoom In/Out** or Ctrl++/Ctrl+-.
- Windows now supports multiple archive windows. New and Open create independent document windows with separate undo history, previews, temporary files, and unsaved-change handling; reopening an already-open archive activates its existing window.
- Get Info and the Details column now recognize BSP2 and Quake 64 levels, MD3 and MD5 models, LIT and VIS map sidecars, NAV2 bot navigation, DDS images, Ogg/Opus/FLAC audio, IT/S3M/XM/MOD/UMX music, and additional Quake text formats such as FGD, PTS, RTLIGHTS, SCR, and SKIN.

### Changed

- Linux contextual conversion menus are now file-specific, removing the generic
  contextual Save As submenu.
- Audio preview thumbnails now use a warm rust/olive/grey gradient in place of
  the previous purple-to-blue one on Windows, Linux, and macOS.
- Model previews no longer draw a contact shadow beneath the model.
- macOS 14 is now the minimum deployment target.
- Save As now updates the active document location.
- Archive and export writes use atomic replacement where appropriate.
- Imports report failures instead of silently skipping unreadable items.
- Finder Services request a sandbox-approved output folder before writing results.
- The Windows edition now supports archive editing, import/export, recent files, navigation, keyboard shortcuts, and unsaved-change prompts.
- Windows tests use the maintained xUnit.net v3 packages.
- Linux builds use .NET 10 LTS and Avalonia 12 with warnings-as-errors and recommended analyzer rules.
- Windows and Linux now share the same modern archive shell, including integrated navigation, collapsible folder panes, contextual search, full-row selection, path tooltips, and light/dark styling.
- macOS sources, tests, project metadata, and documentation now live under `macos/`.
- Generated Xcode `DerivedData` is no longer tracked in the repository.
- macOS document saving, Save As, edited-window state, and close confirmation are now managed by SwiftUI's native document lifecycle.
- macOS file drops now use SwiftUI's typed Transferable API.
- macOS Undo stores operation-sized changes with a 50-action limit instead of retaining a full archive tree per edit.
- Cross-document cut/paste safely copies into the destination so Undo remains scoped to one archive.
- Native macOS thumbnails stage bounded payload ranges off the main thread, queue at most 32 requests, and limit Quick Look generation to four concurrent jobs.
- Windows and Linux audio preview no longer depends on optional system codecs or an external `mpv` process.

### Fixed

- Windows replacement exports prepare the complete output before replacing the
  original; Windows and Linux exports reject missing file payloads.
- Replacement imports on every platform validate the resulting archive's entry
  and size limits, allowing replacements at capacity while preserving originals
  if reading or validation fails.
- macOS clipboard copies reject unreadable files, omit descendants of selected
  folders, and preserve live edits made after Cut when moving within a document.
  Deleted cut items are rejected before modifying the destination.
- macOS ZIP saving accepts empty folders at the maximum supported path depth.
- Demo playback now includes a bounded snapshot of the open archive on every
  platform, including new documents, PK3/KPF maps, and unsaved edits.
- macOS PAK loading merges folder paths case-insensitively and counts implicit
  folders toward the entry limit; ZIP preflight also counts implicit folders and
  rejects directory entries containing file data.
- macOS imports, pastes, moves, and new folders validate destination path depth
  before modifying the document.
- Windows and Linux direct additions enforce archive entry and size limits, and
  moves validate the entire selection and cross-archive limits before detaching
  any items.
- Windows and Linux bulk imports reuse their validated import budget when
  building child items, avoiding repeated full-archive scans.
- Windows file browsing now supports typing a filename prefix to select an item
  in all four views, including cycling matches by repeating the first letter.
- Windows and Linux imports and new items now include the destination folder in
  path-depth validation, preventing edits that exceed the save limit.
- Windows and Linux archive readers count implicit folders toward the entry
  limit. PK3 and KPF readers validate all directory entries before decoding file
  data and reject directory entries containing file payloads.
- Moving a selection from multiple folders now preserves names of items already
  in the destination folder on Windows and Linux.
- Windows and Linux wildcard searches no longer use regex backtracking, and
  `.loc` and `.src` files receive text previews.
- Linux Undo and Redo release thumbnails belonging to replaced archive nodes.
- Native audio regression assertions now remain active in Release builds.

### Security

- Reject unsafe, duplicate, conflicting, overlong, and control-character archive paths.
- Reject overlapping PAK payload ranges and symlink traversal during directory imports.
- Inspect PK3 paths, features, symlinks, and declared expanded sizes before extraction.
- Refuse to serialize missing payload data instead of producing corrupt zero-byte entries.
- Reject Linux symlink imports, enforce bounded folder imports, use atomic exports, and isolate temporary previews in private XDG runtime storage.
- Apply shared 50,000-entry, 256-component path-depth, 1 GiB per-file, and 2 GiB total limits to macOS, Windows, and Linux imports and archive writers.
- Account for existing document contents during batch imports and clipboard paste operations.
- Reject Windows device names, alternate data stream paths, reparse points, and unstable source files during transfer operations.
- Bound macOS image, WAD, and BSP preview allocations before decoding untrusted assets.
- Bound Windows and Linux preview selections, text reads, image dimensions, and Quake asset decoding.
- Avoid mutating the macOS document model before a generated save is committed.
