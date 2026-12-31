# wslop

A native Windows 11 screen region selector — a drop-in replacement for Linux's
[`slop`](https://github.com/naelstrof/slop) for scripts and Neovim workflows.

It dims the whole desktop, lets you drag a rectangle with the left mouse button,
prints the selection geometry on stdout, and exits. Press `ESC` to cancel.

```
wslop.exe -f '{"x":%x,"y":%y,"w":%w,"h":%h}'
{"x":100,"y":200,"w":800,"h":600}
```

- **Single self-contained EXE** — no .NET runtime needed on the target machine.
- **No console window, no taskbar button**, no focus stealing when launched from
  an editor or terminal.
- **Multi-monitor** — one overlay spans the entire virtual desktop, so a
  selection can start on one monitor and end on another, and coordinates are
  reported in the virtual desktop space (negative values included).
- **Mixed DPI** — the process is Per-Monitor-V2 DPI aware, so every coordinate
  is a physical pixel on every monitor regardless of its scale factor.
- **Plain Win32** — no WPF, no WinForms, no third-party libraries, no external
  screenshot tool.

## Download

The current release is **v0.1.0**. Grab the single-file executable straight
from GitHub (no .NET runtime needed):

| File | Link |
| --- | --- |
| `wslop-v0.1.0-win-x64.exe` | [download](https://github.com/wsdjeg/wslop/releases/download/v0.1.0/wslop-v0.1.0-win-x64.exe) |
| `SHA256SUMS.txt` | [download](https://github.com/wsdjeg/wslop/releases/download/v0.1.0/SHA256SUMS.txt) |

```powershell
# verify, then rename so it can live on PATH as wslop.exe
(Get-FileHash .\wslop-v0.1.0-win-x64.exe -Algorithm SHA256).Hash.ToLower()
Rename-Item .\wslop-v0.1.0-win-x64.exe wslop.exe
wslop.exe --version          # wslop 0.1.0
```

All releases (including the rolling `prerelease` build of `master`) are on the
[releases page](https://github.com/wsdjeg/wslop/releases).

## Requirements

- Windows 10 1803+ / Windows 11
- To build: [.NET 10 SDK](https://dotnet.microsoft.com/download) (Windows x64)

The published executable has no runtime prerequisites.

## Build

```powershell
# from the repository root
dotnet publish src\wslop.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:PublishReadyToRun=true
```

or use the publish profile:

```powershell
dotnet publish src\wslop.csproj -p:PublishProfile=win-x64
```

or the helper script:

```powershell
.\build.ps1 -Publish
```

The result is a single file:

```
src\bin\Release\net10.0-windows\win-x64\publish\wslop.exe
```

Copy it anywhere (for example onto your `PATH`) — it is fully self-contained.

### Debug build

```powershell
dotnet build src\wslop.csproj -c Debug
```

## Releases

Every package is built by GitHub Actions
([`.github/workflows/release.yml`](.github/workflows/release.yml)) on
`windows-latest` and attached to a release, so nobody has to have the .NET 10
SDK installed to get a binary.

| Trigger | Result |
| --- | --- |
| pull request to `master` | build + `--self-test` must pass, no release |
| push to `master` | updates the rolling **`prerelease`** with a `-dev-<sha>` build |
| push a `v*` tag | **Release** for that tag (`v1.2.0` → version `1.2.0`) |
| push a commit containing `chore: release` | **Release** using `<Version>` from `src/wslop.csproj`, tag created by the workflow |

Each release carries:

- `wslop-v<version>-win-x64.exe` — the single-file, self-contained build;
- `SHA256SUMS.txt` — its SHA-256 checksum.

The version baked into the binary comes from the same place as the file name,
and `wslop.exe --version` prints it — CI asserts on that
(`wslop <version>`), so a build that reports the wrong version fails instead of
being published. The version is therefore never hard coded in the source; it
comes from `src/wslop.csproj`'s `<Version>` (or the pushed tag).

To cut a release by hand, bump `<Version>` in `src/wslop.csproj` and either
push the matching tag:

```bash
git tag v0.1.0 && git push origin v0.1.0
```

or commit with `chore: release` in the message and let the workflow print the
tag.

## Usage

```
wslop.exe [OPTIONS]
```

| Option | Description |
| --- | --- |
| `-f`, `--format <FORMAT>` | Output format. Default: `{"x":%x,"y":%y,"w":%w,"h":%h}` |
| `--min <WxH>` | Minimum selection size in pixels. `10` means `10x10`, `10x20` sets them separately. Default `1x1`. |
| `-b`, `--bordersize <N>` | Selection border thickness in device pixels (scaled by monitor DPI). Default `2`. |
| `-n`, `--nodecorations` | Do not draw the inner line or the size label. |
| `--highlight` | Accepted for `slop` compatibility (no effect). |
| `-h`, `--help` | Print help and exit 0. |
| `-v`, `--version` | Print version and exit 0. |
| `--self-test` | Run the built-in logic checks (no display needed) and exit 0. |

Long options also accept the `--option=value` form, and short options accept
attached values (`-f%x,%y`). Unknown options and stray operands are rejected
(exit code 2) rather than silently ignored.

### Format placeholders

| Placeholder | Meaning |
| --- | --- |
| `%x` | Left edge of the selection, in virtual desktop X (may be negative) |
| `%y` | Top edge of the selection, in virtual desktop Y (may be negative) |
| `%w` | Selection width in pixels |
| `%h` | Selection height in pixels |
| `%%` | A literal `%` |

Everything else is copied through verbatim, so a JSON template works as-is.
As in `slop`, the escapes `\n`, `\r`, `\t` and `\\` in the format string are
expanded (so `-f '%x,%y\n'` really emits a newline).

Output is always UTF-8 and always terminated with a single newline.

### Exit codes

| Code | Meaning |
| --- | --- |
| `0` | A region was selected and printed on stdout |
| `1` | Selection cancelled (`ESC` or right click) — nothing on stdout |
| `2` | Invalid command line |
| `3` | Fatal error (e.g. no display available) |

Diagnostics go to stderr, results go to stdout, so `wslop > out.txt` stays clean.

### Examples

```powershell
# JSON (the format slop users usually want)
wslop.exe -f '{"x":%x,"y":%y,"w":%w,"h":%h}'

# Plain numbers
wslop.exe -f '%x,%y,%w,%h'
wslop.exe -f '%w %h'

# Run a command with the result (PowerShell)
$r = wslop.exe -f '%x %y %w %h' | ForEach-Object { $_ -split ' ' }
```

## Neovim integration

`wslop` is a plain stdout program with a GUI-subsystem binary, which is exactly
what `jobstart()` / `system()` need: no console window flashes, output is
captured through the pipe, and the exit code tells you whether the user
cancelled.

A ready-made helper module is in [`examples/wslop.lua`](examples/wslop.lua).

```lua
local wslop = require('wslop')

-- asynchronous: Neovim stays responsive while you drag
wslop.select(function(region, err)
  if not region then
    vim.notify(err, vim.log.levels.WARN)
    return
  end
  print(string.format('x=%d y=%d w=%d h=%d', region.x, region.y, region.w, region.h))
end)
```

Or with a hand-written job, if you prefer not to use the example module:

```lua
local out = {}
vim.fn.jobstart({ 'wslop.exe', '-f', '{"x":%x,"y":%y,"w":%w,"h":%h}' }, {
  stdout_buffered = true,
  on_stdout = function(_, data) out = data end,
  on_exit = function(_, code)
    if code ~= 0 then
      vim.notify('selection cancelled', vim.log.levels.WARN)
      return
    end
    local region = vim.json.decode(table.concat(out, ''))
    -- use region.x / region.y / region.w / region.h
  end,
})
```

Note: **use the `stdout_buffered = true` option** (or `system()`), otherwise a
very short reply can arrive in several chunks. The example module handles this.

## How it works

### Coordinate system

All output is in **physical pixels of the Windows virtual desktop**:

- `(0,0)` is the top-left corner of the primary monitor;
- monitors to the left of / above the primary produce **negative** coordinates;
- a selection spanning two monitors yields the bounding rectangle, e.g.
  `x=-200,y=100,w=500,h=300` for a selection crossing from a left monitor onto
  the primary one.

The overlay window is created at the virtual screen origin with the virtual
screen size, and is Per-Monitor-V2 DPI aware, so client coordinates map 1:1 to
physical pixels. `GetSystemMetrics(SM_*VIRTUALSCREEN)` is used to compute the
virtual screen (with the monitor enumeration as a fallback).

### DPI

Per-Monitor V2 awareness is declared in [`src/app.manifest`](src/app.manifest),
which the Windows loader applies **before** the first window is created (that is
what makes the overlay pixel-exact across monitors with different scale
factors). [`src/DpiAwareness.cs`](src/DpiAwareness.cs) additionally calls
`SetProcessDpiAwarenessContext` as a fallback in case the manifest section is
ever stripped.

The selection border, label and internal padding are scaled by the effective DPI
of the monitor under the selection (`GetDpiForMonitor`), so the UI looks right
at 100 %, 125 %, 150 %, 175 % and mixed setups.

### Rendering

Two layered topmost popup windows cover the virtual screen:

1. **dim window** — filled black with a window alpha of ~55 % (`LWA_ALPHA`),
   which produces the semi-transparent mask. The rectangle currently being
   selected is re-filled with the window's colour key (`LWA_COLORKEY`), so those
   pixels become fully transparent and the real desktop shows through at full
   brightness while you drag.

2. **frame window** — a colour-keyed (no alpha) window on top of the dim one
   that draws the crisp opaque border and the size label
   (`X:… Y:… W:… H:…`). It has `WS_EX_TRANSPARENT` so it never receives input;
   all mouse input goes to the dim window.

Both windows use `WS_EX_TOOLWINDOW` (no taskbar button, no Alt+Tab entry) and
`WS_EX_TOPMOST` (above the taskbar and other topmost windows).
`WS_EX_NOACTIVATE` keeps focus with the window you came from, so launching from
Neovim does not steal your cursor.

Painting is pure GDI (`FillRect` + `DrawTextW` with `Segoe UI`) — no bitmap
allocation, no animation, so a drag repaints only the small dirty rectangle and
the UI stays smooth even on large multi-monitor desktops.

### Cancelling

The overlay is created without activation, so it never receives `WM_KEYDOWN`
for `ESC`. A low-level keyboard hook (`WH_KEYBOARD_LL`) catches `ESC` regardless
of which window has focus and posts a private message to the overlay; if the
hook cannot be installed (for example when the process is sandboxed), a 100 ms
timer polls `GetAsyncKeyState(VK_ESCAPE)` instead. In both cases the hook/timer
only posts a message — no real work happens inside the hook callback.

A right click also cancels.

### Output plumbing

The project is a **GUI subsystem** executable (`OutputType=WinExe`): that is
what guarantees no console window is created when it is launched from
Explorer, a shortcut, or a job runner. `System.Console` is therefore unusable,
so [`src/ConsoleIo.cs`](src/ConsoleIo.cs) writes directly to the standard
handles:

- redirected stdout/stderr (pipe or file — the Neovim / script case) is written
  with `WriteFile`, UTF-8 without BOM;
- a real console handle (running it by hand in cmd/PowerShell) is written with
  `WriteConsoleW` after a best-effort `AttachConsole(ATTACH_PARENT_PROCESS)`;
- the standard handles are snapshotted **before** `AttachConsole`, because the
  call rewrites the process' handle table — reading them afterwards would
  silently replace a redirected stdout/stderr with the console;
- `AttachConsole` is only attempted when a stream would otherwise be unusable,
  so a redirected run never touches the caller's console.

Write failures (closed pipe) are swallowed — the tool never crashes because the
reader went away.

#### Why an interactive `cmd.exe` needs an extra Enter

`cmd.exe` decides whether to wait for a program from the **PE subsystem field**
of the executable, before the program starts: a GUI-subsystem process is *not*
waited for. So when you type `wslop.exe -f ...` at a `cmd.exe` prompt, cmd
prints the next prompt immediately and then blocks in `ReadConsole`. That leaves
two artefacts, and `ConsoleIo` deals with both:

```
C:\dir>wslop.exe
C:\dir>            <- stray prompt, printed before wslop had even started
{"x":...}
```

1. **The stray prompt line is reclaimed.** `PromptAlreadyPrinted` records the row
   and column where that prompt ends, and `ReclaimPromptLine` blanks exactly
   those cells and moves the cursor back to column 0, so the result takes the
   prompt's place instead of turning up below a prompt nobody answered. The
   cursor position is what makes this safe: the console cursor is shared with
   every other program on that console, so if it moved (the user typed, a
   background job printed) the row is left alone and the output starts on a fresh
   line below it instead.
2. **The Enter cmd is blocked on is supplied.** On the way out (in
   `ConsoleIo.Dispose`) wslop queues an `Enter` keypress — key-down plus key-up,
   with CR as the character — into the console input buffer with
   `WriteConsoleInputW`. Both records are required: a lone key-down only moves
   the cursor and leaves the prompt unprinted. `WriteConsoleInput` only reaches
   the console wslop attached to — it is not global key injection and can never
   hit another window — and it is further gated on all of:

   - nothing was redirected **and** the prompt is already on screen (cursor
     column > 0), which is what tells an interactive prompt apart from a batch
     file (cmd *does* wait in a batch file, where the cursor is still at
     column 0);
   - the console input buffer is empty, so there is no half-typed command the
     Enter would submit;
   - the parent process is `cmd.exe`.

   The console echoes that Enter back as a line break, and that echo is what
   ends our last line, so the newline of the final `WriteOut` is withheld: writing
   it as well would leave a blank line between the result and the fresh prompt.
   If the echo does not turn up within a short wait (a console with echo switched
   off), the withheld newline is written by hand rather than losing it.

The console input *mode* is deliberately not checked: under Windows Terminal /
ConPTY those mode bits belong to the pseudoconsole, so testing them would
silently switch the fix off on the most common setup.

Redirected / piped runs (Neovim's `jobstart()`, `system()`, `wslop | ...`,
scripts) never trigger any of this: there the shell *is* waiting for wslop, no
prompt is on screen, and the byte stream keeps its single trailing newline.
PowerShell is deliberately not handled — its prompt is driven by PSReadLine,
which keeps the line being edited in its own buffer, so a queued Enter could
submit a partially typed command. Use a pipeline
(`wslop.exe ... | Write-Output`) or `Start-Process -Wait -PassThru` there.

## Project layout

```
wslop.sln
build.ps1                          build / publish / self-test helper
README.md
LICENSE                            GPL-3.0 (project license)
.github/
  workflows/release.yml            CI: build, --self-test, prerelease / release
examples/
  wslop.lua                        Neovim helper module (async + sync)
src/
  wslop.csproj                     .NET 10, WinExe, single file publish defaults
  app.manifest                     Per-Monitor-V2 DPI awareness + Win10/11 support
  Program.cs                       entry point: parse → select → format → exit code
  Cli.cs                           command line parsing + help text
  Selection.cs                     Selection record + slop-compatible format expansion
  ConsoleIo.cs                     stdout/stderr for a GUI-subsystem process
  DpiAwareness.cs                  SetProcessDpiAwarenessContext fallback
  MonitorLayout.cs                 monitor enumeration, virtual screen, per-monitor DPI
  SelectionOverlay.cs              the two-window Win32 selector (input + painting)
  NativeMethods.cs                 all P/Invoke declarations and RECT helpers
  SelfTest.cs                      dependency-free logic checks (--self-test)
  Properties/PublishProfiles/win-x64.pubxml   Release / single file / self-contained
```

## Testing

```powershell
wslop.exe --self-test
```

This exercises the parts that coordinate accuracy depends on — format expansion
(including negatives and escapes), argument parsing, rectangle/virtual-screen
math and the client→virtual coordinate conversion for single-monitor,
multi-monitor and reverse-drag cases — without creating a window, so it can run
on a build agent or in CI.

It also resolves every P/Invoke declared in `NativeMethods.cs` against its DLL,
so a symbol declared against the wrong library (e.g. `FillRect`, which lives in
`user32.dll`) fails the self-test instead of crashing the first time the overlay
paints.

Manual checks worth doing on a real machine:

1. Select a region on the primary monitor; verify the printed numbers match a
   screenshot pixel ruler at 100 % and 150 % scaling.
2. On a mixed-DPI setup, select across the boundary between two monitors and
   verify `x/y/w/h` describe the same visual rectangle.
3. With a monitor placed to the left of the primary, verify you get negative
   `x` values.
4. Press `ESC` mid-drag → exit code 1, nothing on stdout, message on stderr.
5. Start it from Neovim with `jobstart` → no console window appears, no taskbar
   button, and the editor keeps focus.
6. Run it by hand at an interactive `cmd.exe` prompt → after the selection the
   prompt comes back on its own, without pressing Enter; the result replaces the
   stray prompt line cmd printed ahead of it and is followed directly by the
   fresh prompt (no blank line in between).
7. In a `.bat` file, `wslop.exe ...` is waited for and its output captured; the
   queued Enter must never appear there.
8. `wslop.exe -f '%x %y %w %h' > out.txt` at a `cmd.exe` prompt still writes the
   file (the redirection must survive `AttachConsole`).
9. `wslop.exe -f '%x %y %w %h' | more` and `jobstart()` from Neovim still print
   exactly one line with a single trailing newline — the withheld newline and the
   prompt-line reclaim must not reach a redirected stream.

## Troubleshooting

| Symptom | Cause / fix |
| --- | --- |
| Nothing is printed when run from cmd/PowerShell | wslop is a GUI-subsystem binary; if the terminal does not grant a console, redirect explicitly: `wslop.exe -f '%x %y %w %h' > out.txt`. From Neovim/`jobstart` the pipe is used and this is a non-issue. |
| An extra Enter is needed at an interactive `cmd.exe` prompt | Fixed: `ConsoleIo` queues the Enter cmd is blocked on (see *Why an interactive `cmd.exe` needs an extra Enter*). If it still happens, the parent process is not `cmd.exe` (a wrapper/launcher) or the input buffer was not empty; check with `cmd /c wslop.exe -f '%x %y %w %h'`, which makes cmd wait. |
| The result shows up below a second `C:\dir>` prompt | That prompt was printed by cmd before wslop had started; `ConsoleIo.ReclaimPromptLine` blanks it and reuses the row. It only does so when the console cursor is still exactly where that prompt ended, so if the user typed or another job printed in the meantime the row is left alone and this is the fallback. |
| From PowerShell the prompt still returns early | PowerShell is intentionally not handled (PSReadLine keeps the line in its own buffer, so a queued Enter could submit a half-typed command). Use `wslop.exe ... \| Write-Output` or `Start-Process wslop.exe -ArgumentList '...' -Wait -PassThru`. |
| Coordinates look doubled/halved | A third-party manifest or launcher overrode DPI awareness. Run `wslop.exe --self-test` and check `app.manifest` is embedded in the built EXE. |
| `ESC` does not cancel | Another program owns a keyboard hook that swallows `ESC`, or the process runs at a different integrity level. Right click always cancels. |
| Selection snapped to a monitor | That is not implemented — the overlay spans the whole virtual desktop; the snap-to-window behaviour of `slop` is intentionally absent. |

## License

Licensed under GPL-3.0 — see [LICENSE](LICENSE).

Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>

`wslop` is free software: you can redistribute it and/or modify it under the
terms of the GNU General Public License as published by the Free Software
Foundation, either version 3 of the License, or (at your option) any later
version.

It is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY;
without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR
PURPOSE. See the GNU General Public License for more details.

