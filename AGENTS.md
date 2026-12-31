# AGENTS.md

Guidance for AI agents (and humans) working in this repository.

## What this project is

`wslop` is a **native Windows 11 screen region selector** — a drop-in
replacement for Linux's [`slop`](https://github.com/naelstrof/slop). It dims the
desktop, lets you drag a rectangle, prints the selection geometry on stdout and
exits.

- One self-contained `wslop.exe` (`WinExe` + single-file publish, no .NET runtime
  on the target machine).
- Plain Win32 P/Invoke only: **no WPF, no WinForms, no third-party NuGet
  packages**. Do not add dependencies.
- GUI subsystem (`OutputType=WinExe`), so stdout/stderr go through
  `src/ConsoleIo.cs`, never `System.Console`.
- Authoritative docs: [`README.md`](README.md). Keep it in sync when behaviour,
  CLI flags, exit codes, or the build/publish flow change.

## Environment constraints

- **The build requires Windows + .NET 10 SDK** (`net10.0-windows`, `win-x64`).
  `dotnet build` / `dotnet publish` cannot run on Linux/macOS; CI builds on
  `windows-latest`.
- `wslop.exe --self-test` is the only thing that runs without a display — use it
  (or `.\build.ps1 -Test`) as the smoke test whenever a binary is available.
- The UI cannot be validated by an agent: anything touching
  `SelectionOverlay.cs`, DPI, or multi-monitor coordinates needs the manual
  checklist in README's *Testing* section.

## Layout

```
wslop.sln
build.ps1                          build / publish / self-test helper
LICENSE                            GPL-3.0 (project license)
.github/workflows/release.yml      CI: build + --self-test, prerelease / release
examples/wslop.lua                 Neovim helper module (async + sync)
src/wslop.csproj                   .NET 10, WinExe, single-file publish defaults
src/app.manifest                   Per-Monitor-V2 DPI awareness + Win10/11
src/Program.cs                     entry: parse → select → format → exit code
src/Cli.cs                         option parsing, help text, version string
src/Selection.cs                   Selection record + slop-compatible formatting
src/ConsoleIo.cs                   stdout/stderr for a GUI-subsystem process
src/DpiAwareness.cs                SetProcessDpiAwarenessContext fallback
src/MonitorLayout.cs               monitor enumeration, virtual screen, per-monitor DPI
src/SelectionOverlay.cs            the two-window Win32 selector (input + painting)
src/NativeMethods.cs               all P/Invoke declarations + RECT helpers
src/SelfTest.cs                    dependency-free logic checks (--self-test)
src/Properties/PublishProfiles/win-x64.pubxml
```

## Invariants — do not break

1. **Exit codes are a public API**: `0` selected, `1` cancelled, `2` invalid
   command line, `3` fatal error. Results on **stdout**, diagnostics on
   **stderr**, output always UTF-8 + single trailing newline.
2. **`slop` compatibility**: option names (`-f/--format`, `--min`, `-b/--bordersize`,
   `-n/--nodecorations`, `--highlight`, `-h`, `-v`), `--opt=value` and attached
   short values (`-f%x,%y`), format placeholders `%x %y %w %h %%` plus the `\n`,
   `\r`, `\t`, `\\` escapes. Unknown options and stray operands must be
   **rejected (exit 2)**, never silently ignored. Unrecognised placeholders are
   copied verbatim (JSON templates must survive untouched).
3. **Coordinates are physical pixels of the Windows virtual desktop**; they may
   be negative when a monitor sits left of / above the primary. The overlay
   spans the whole virtual screen; there is no snap-to-window/snap-to-monitor.
4. **DPI awareness must be declared before any window exists** — `app.manifest`
   does this (Per-Monitor-V2) and `DpiAwareness.cs` is only a fallback for when
   the manifest is stripped. Never move this after window creation.
5. **No console, no focus stealing**: windows stay `WS_EX_TOOLWINDOW |
   WS_EX_TOPMOST | WS_EX_NOACTIVATE`; the frame window keeps `WS_EX_TRANSPARENT`
   so all input goes to the dim window. `ESC` is caught by a low-level keyboard
   hook with a `GetAsyncKeyState` timer fallback; the hook callback must only
   post a message.
   The only thing allowed to touch the console input buffer is
   `ConsoleIo.RestoreShellPrompt`: an interactive `cmd.exe` does not wait for a
   GUI-subsystem process, so wslop queues the single Enter it is blocked on.
   Keep that path gated exactly as it is (nothing redirected, prompt already
   printed, empty input buffer, parent is `cmd.exe`) — relaxing any one of
   those gates starts typing into other programs. The console input *mode* must
   not be consulted: under ConPTY those bits belong to the pseudoconsole.
   `powershell.exe` / `pwsh.exe` must stay out of `KnownShells`: PSReadLine
   keeps the edited line in its own buffer, so a queued Enter could submit a
   half-typed command.
   The other half of the same fix, `ConsoleIo.ReclaimPromptLine`, may only blank
   the prompt row when the console cursor is still exactly where cmd's stray
   prompt ended (that check is the proof the row was not reused by anything
   else); it must never blank rows above it. On that path the trailing newline
   of stdout is withheld, because the echo of the queued Enter provides it —
   writing both leaves a blank line between the result and the fresh prompt.
   Any redirected stream (Neovim, pipes, files) must keep its exact bytes,
   including the single trailing newline.
6. **Standard handles are read before `AttachConsole`**, never after: the call
   rewrites the process' handle table, so re-reading `GetStdHandle` would
   replace a redirected stdout/stderr with the console handle and lose the
   redirection (breaking `wslop.exe -f ... > out.txt`).
7. **The version is never hard coded in source.** `Cli.VersionString` reads the
   assembly's `InformationalVersion`, which comes from `<Version>` in
   `src/wslop.csproj` or from `-p:Version=...` injected by CI;
   `IncludeSourceRevisionInInformationalVersion=false` keeps it free of any
   `+<sha>` suffix, because CI asserts on the exact string `wslop <version>`.

## Build & test

```powershell
dotnet build src\wslop.csproj -c Debug
.\build.ps1 -Publish          # single-file self-contained exe
.\build.ps1 -Test             # run the self-test
wslop.exe --self-test         # pure-logic checks, no window needed
```

Publish output: `src\bin\Release\net10.0-windows\win-x64\publish\wslop.exe`.

When you change parsing, formatting, or coordinate math, **add or extend a case
in `src/SelfTest.cs`** — it is the only automated test in the repo. Keep it
dependency-free (no test framework), and make sure it still exits `0` on success
and `3` on failure.

## Release flow

Driven entirely by `.github/workflows/release.yml`; the version logic, asset
name (`wslop-v<version>-win-x64.exe`) and download URLs are duplicated in
several places — change them together.

| Trigger | Result |
| --- | --- |
| PR to `master` | build + `--self-test` + version assertion, no release |
| push to `master` | updates the rolling `prerelease` with `<version>-dev-<sha>` |
| push a `v*` tag | Release for that tag (`v1.2.0` → `1.2.0`) |
| commit containing `chore: release` | Release using `<Version>` from the csproj |

To cut a release by hand: bump `<Version>` in `src/wslop.csproj`, then either
push a matching `v*` tag or commit with `chore: release` in the message.

## Conventions

- C# latest, nullable enabled, `ImplicitUsings` on, root namespace `Wslop`,
  `internal` types, English comments and user-facing strings.
- Comments explain **why** (Win32/DPI constraints, CI quirks, compatibility
  reasons). The workflow file carries Chinese comments — match the style of the
  file you are editing.
- Keep the tool single-purpose: no screenshot capture, no OCR, no GUI toolkit
  migration, no extra CLI surface beyond `slop` compatibility.

