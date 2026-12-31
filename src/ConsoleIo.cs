// wslop - a slop compatible screen region selector for Windows 11
// Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Text;
using static Wslop.NativeMethods;

namespace Wslop;

/// <summary>
/// Output plumbing for a GUI subsystem executable.
///
/// wslop is built as a GUI process so that no console window is created for it
/// (no extra console window, no taskbar button).  The side effect is that
/// <see cref="System.Console"/> cannot be used: it needs an attached console.
///
/// Instead we write straight to the standard handles:
///
///   * redirected stdout/stderr (a pipe or a file) - the usual case when the
///     tool is started by Neovim's <c>jobstart</c>/<c>system()</c>, by cmd.exe
///     with <c>|</c>, or by any script - is written with <c>WriteFile</c>;
///   * a real console handle (running <c>wslop.exe -f ...</c> by hand) is
///     written with <c>WriteConsoleW</c> after a best effort
///     <c>AttachConsole</c> so the text actually shows up in the parent
///     terminal.
///
/// An interactive cmd.exe does not wait for a GUI subsystem process: it prints
/// the next prompt the moment wslop is created and then blocks reading a
/// command line.  Whether the shell waits is decided from the PE subsystem
/// field before wslop even runs and cannot be changed from here, but the two
/// consequences of it can:
///
///   * that stray prompt line is erased and our output takes its place - see
///     <see cref="ReclaimPromptLine"/>, otherwise the result would turn up
///     below a prompt nobody ever answered:
///     <code>
///     C:\dir&gt;wslop.exe
///     C:\dir&gt;            &lt;- printed by cmd before wslop had started
///     {"x":...}
///     </code>
///   * the Enter cmd is blocked on is queued into the console input buffer on
///     the way out - see <see cref="RestoreShellPrompt"/> - and its echo is
///     what ends our last line, so that newline is not written twice.
///
/// Write errors are swallowed: a caller that closed the pipe early must not
/// make the tool crash.
/// </summary>
internal static class ConsoleIo
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Shells that print a prompt and then block on the console input buffer.
    ///
    /// Only cmd.exe is listed.  PowerShell is deliberately absent: it also runs
    /// GUI-subsystem processes asynchronously, but its prompt is driven by
    /// PSReadLine, which keeps the line being edited in its own buffer.  A
    /// queued Enter would be fed to that buffer and could submit a half typed
    /// command instead of merely redrawing the prompt.  From PowerShell the
    /// documented forms (pipe to <c>Write-Output</c>, or
    /// <c>Start-Process -Wait -PassThru</c>) make the shell wait properly.
    /// </summary>
    private static readonly string[] KnownShells = { "cmd.exe" };

    // cmd.exe prints the next prompt immediately after CreateProcess returns,
    // but that still races with our own startup (a single-file host has to
    // unpack itself first).  Give the prompt a short grace period so the
    // decision does not depend on who wins that race; the budget is kept small
    // because a batch file (where cmd does wait for us) spends all of it.
    private const int PromptWaitMs = 30;
    private const int PromptPollMs = 10;

    // How long to wait for the console to echo the queued Enter as a line break.
    // The console host writes the echo as soon as it picks the record up, so
    // this window is generous; it only runs out when input echo is switched
    // off, in which case the withheld newline has to be written by hand.
    private const int EchoWaitMs = 60;
    private const int EchoPollMs = 10;

    private static HandleWriter? _stdout;
    private static HandleWriter? _stderr;

    /// <summary>
    /// True when the caller typed the command at an interactive prompt and that
    /// prompt is already on screen, i.e. the shell is sitting in ReadConsole
    /// waiting for a key.  Decided once in <see cref="Initialize"/> (our own
    /// output would move the cursor) and consumed by
    /// <see cref="RestoreShellPrompt"/>.
    /// </summary>
    private static bool _restorePrompt;

    /// <summary>
    /// The console output handle, kept for the cursor operations cmd's stray
    /// prompt needs (<see cref="ReclaimPromptLine"/>).  Only set when
    /// <see cref="_restorePrompt"/> is true, i.e. when both streams are a real
    /// console and a prompt is already on screen.
    /// </summary>
    private static IntPtr _consoleOut;

    /// <summary>
    /// Where cmd's premature prompt ends: its row, and its width in cells.  The
    /// width is what makes the row safe to blank - see
    /// <see cref="ReclaimPromptLine"/>.
    /// </summary>
    private static short _promptRow = -1;
    private static short _promptLength;

    /// <summary>
    /// True once cmd's stray prompt has been dealt with.  One flag for both
    /// streams: stdout and stderr share a console, so they share its single
    /// cursor, and the second write must not repeat the dance.  The streams
    /// only ever get here together, because a redirected stream leaves
    /// <see cref="_restorePrompt"/> false.
    /// </summary>
    private static bool _promptLineHandled;

    /// <summary>
    /// The line break withheld from the last write, because the echo of the
    /// Enter queued in <see cref="RestoreShellPrompt"/> provides it: cmd echoes
    /// the key as a line break and then prints its fresh prompt behind it.
    /// Writing our own break as well would leave an empty line between the
    /// result and that prompt.  Null when nothing is being withheld.
    /// </summary>
    private static string? _deferredBreak;

    /// <summary>Where the withheld write left the cursor, i.e. where the echo has to move it away from.</summary>
    private static COORD _deferredCursor;

    /// <summary>The stream the break is withheld from; the fallback writes it back there.</summary>
    private static HandleWriter? _deferredWriter;

    /// <summary>Called once, before anything is written.</summary>
    public static void Initialize()
    {
        ResetState();

        // Snapshot the handles *before* touching the console: AttachConsole
        // rewrites the process' standard handle table, so a redirected
        // stdout/stderr would be replaced by a console handle and the
        // redirection would silently be lost.
        IntPtr outHandle = GetStdHandle(STD_OUTPUT_HANDLE);
        IntPtr errHandle = GetStdHandle(STD_ERROR_HANDLE);

        bool needOut = NeedsConsole(outHandle);
        bool needErr = NeedsConsole(errHandle);

        // Only attach to the parent console when at least one stream would
        // otherwise be unusable.  When both are redirected (Neovim / pipes) the
        // process must stay detached so it never touches the caller's console.
        if (needOut || needErr)
        {
            TryAttachParentConsole();

            // Only the streams that had nothing usable before the attach are
            // re-read; the ones that were already redirected keep their handle.
            if (needOut)
            {
                outHandle = GetStdHandle(STD_OUTPUT_HANDLE);
            }

            if (needErr)
            {
                errHandle = GetStdHandle(STD_ERROR_HANDLE);
            }
        }

        // Both streams are console handles (nothing redirected) and a prompt is
        // already on screen: cmd printed it because it does not wait for a GUI
        // process, so it needs its Enter back (see RestoreShellPrompt) and its
        // prompt line reclaimed (see ReclaimPromptLine).
        //
        // This is deliberately not tied to whether AttachConsole was needed:
        // when cmd launches us with handle inheritance the console handles are
        // already valid on entry, AttachConsole is never called, and a
        // condition based on it would silently switch the fix off in the most
        // common case.
        _restorePrompt = IsConsoleHandle(outHandle)
            && IsConsoleHandle(errHandle)
            && PromptAlreadyPrinted(outHandle);

        _stdout = OpenWriter(outHandle);
        _stderr = OpenWriter(errHandle);
    }

    public static void WriteOut(string text) => WriteTo(_stdout, text);

    public static void WriteError(string text) => WriteTo(_stderr, text);

    /// <summary>Writes to a stream, making room for the text on the console first.</summary>
    private static void WriteTo(HandleWriter? writer, string text)
    {
        if (writer is null || text.Length == 0)
        {
            return;
        }

        // A break withheld by the previous write has to land before this text:
        // an error and its "try --help" hint are two writes and must stay on
        // two lines.
        WriteDeferredBreak();

        bool strayPrompt = _restorePrompt && writer.IsConsole;

        if (strayPrompt)
        {
            BeginOutput(writer);
        }

        // On the interactive-console path the Enter queued on the way out is
        // echoed as a line break by the console host, and that echo is what
        // ends the last line - cmd prints its fresh prompt behind it.  So the
        // trailing break is withheld here and only written if the echo never
        // arrives (see FinishDeferredBreak).
        if (strayPrompt && TrailingBreak(text) is { } tail)
        {
            writer.Write(text[..^tail.Length]);

            if (GetConsoleScreenBufferInfo(_consoleOut, out CONSOLE_SCREEN_BUFFER_INFO after))
            {
                _deferredCursor = after.dwCursorPosition;
                _deferredWriter = writer;
                _deferredBreak = tail;
                return;
            }

            // The cursor cannot be read, so the echo cannot be waited for:
            // write the break ourselves rather than risk losing a newline.
            writer.Write(tail);
            return;
        }

        writer.Write(text);
    }

    /// <summary>
    /// Gives the text the row cmd's stray prompt is sitting on, or starts it on
    /// a fresh line below that prompt.
    ///
    /// Only the interactive-console path gets here: a redirected run never sets
    /// <see cref="_restorePrompt"/>, so what Neovim, pipes and files read is
    /// untouched.
    /// </summary>
    private static void BeginOutput(HandleWriter writer)
    {
        if (_promptLineHandled)
        {
            return;
        }

        _promptLineHandled = true;

        if (ReclaimPromptLine())
        {
            // The cursor now sits at column 0 of the reclaimed row.
            return;
        }

        // The prompt is still on the current line and could not be reclaimed, so
        // start below it instead of running the numbers into prompt text.
        writer.Write("\r\n");
    }

    /// <summary>
    /// Blanks the prompt cmd printed before wslop started and moves the cursor
    /// back to the start of that row, so the result takes the prompt's place
    /// instead of turning up below a prompt nobody answered:
    /// <code>
    /// C:\dir&gt;wslop.exe
    /// C:\dir&gt;          &lt;- printed by cmd before wslop had started
    /// {"x":...}        &lt;- would land here, below a stray prompt line
    /// </code>
    ///
    /// The console cursor is shared with every other program attached to that
    /// console, so its position is what proves the row is still ours: cmd left
    /// it at the end of the prompt and nothing has written since.  If it moved
    /// (the user typed, a background job printed something) the row is left
    /// alone and the output starts on a fresh line below it.  A prompt longer
    /// than the window width wraps and leaves its first half on the row above;
    /// only the row the cursor is on is blanked, so that half stays visible -
    /// nothing that is not ours is touched.
    ///
    /// Returns false when the row was not reclaimed.
    /// </summary>
    private static bool ReclaimPromptLine()
    {
        if (_promptLength <= 0 || !IsValidHandle(_consoleOut))
        {
            return false;
        }

        if (!GetConsoleScreenBufferInfo(_consoleOut, out CONSOLE_SCREEN_BUFFER_INFO info)
            || info.dwCursorPosition.X != _promptLength
            || info.dwCursorPosition.Y != _promptRow)
        {
            return false;
        }

        var start = new COORD { X = 0, Y = _promptRow };

        // Blanked with spaces rather than "erased": the row keeps its attributes
        // and a result shorter than the prompt cannot leave its tail showing.
        if (!FillConsoleOutputCharacterW(_consoleOut, ' ', (uint)_promptLength, start, out uint blanked)
            || blanked != _promptLength)
        {
            return false;
        }

        return SetConsoleCursorPosition(_consoleOut, start);
    }

    /// <summary>
    /// Writes the withheld break right now, because more text follows it in the
    /// same run.
    /// </summary>
    private static void WriteDeferredBreak()
    {
        if (_deferredBreak is null)
        {
            return;
        }

        string tail = _deferredBreak;
        HandleWriter? writer = _deferredWriter;

        _deferredBreak = null;
        _deferredWriter = null;

        writer?.Write(tail);
    }

    /// <summary>
    /// Writes the withheld break unless the echo of the queued Enter provides
    /// it.
    ///
    /// That echo moves the cursor off the cell the text left it on, so the
    /// movement is the signal that the line is already broken.  Echo is on in
    /// every normal cmd.exe console, so this normally succeeds immediately; the
    /// timeout only covers a console that has echo switched off, where the
    /// result would otherwise lose its terminating newline and run into cmd's
    /// prompt.
    /// </summary>
    private static void FinishDeferredBreak(bool echoExpected)
    {
        if (_deferredBreak is null)
        {
            return;
        }

        if (echoExpected)
        {
            for (int waited = 0; waited <= EchoWaitMs; waited += EchoPollMs)
            {
                // A failed query tells us nothing about the cursor, so keep
                // waiting: dropping the newline on a read error would be worse
                // than writing one too many.
                if (GetConsoleScreenBufferInfo(_consoleOut, out CONSOLE_SCREEN_BUFFER_INFO info)
                    && (info.dwCursorPosition.X != _deferredCursor.X
                        || info.dwCursorPosition.Y != _deferredCursor.Y))
                {
                    _deferredBreak = null;
                    _deferredWriter = null;
                    return;
                }

                Thread.Sleep(EchoPollMs);
            }
        }

        WriteDeferredBreak();
    }

    public static void Dispose()
    {
        // Everything has been written by now, so this is the last chance to
        // hand the shell back its prompt.
        bool enterQueued = RestoreShellPrompt();

        // The Enter is in the console input buffer now; the withheld break is
        // only written if its echo does not turn up.
        FinishDeferredBreak(enterQueued);

        ResetState();
        _stdout = null;
        _stderr = null;
    }

    private static void ResetState()
    {
        _restorePrompt = false;
        _consoleOut = IntPtr.Zero;
        _promptRow = -1;
        _promptLength = 0;
        _promptLineHandled = false;
        _deferredBreak = null;
        _deferredWriter = null;
    }

    /// <summary>
    /// True when something (a shell prompt) is already on the current line,
    /// which is what tells an interactive cmd.exe apart from a batch file:
    /// cmd waits for a GUI process in a batch file, so the cursor is still at
    /// column 0 there, while interactively it has printed a fresh prompt.
    ///
    /// Records where that prompt ends as a side effect, which is what
    /// <see cref="ReclaimPromptLine"/> later needs.
    /// </summary>
    private static bool PromptAlreadyPrinted(IntPtr consoleOutput)
    {
        if (!IsValidHandle(consoleOutput))
        {
            return false;
        }

        for (int waited = 0; waited <= PromptWaitMs; waited += PromptPollMs)
        {
            if (GetConsoleScreenBufferInfo(consoleOutput, out CONSOLE_SCREEN_BUFFER_INFO info)
                && info.dwCursorPosition.X > 0)
            {
                _consoleOut = consoleOutput;
                _promptRow = info.dwCursorPosition.Y;
                _promptLength = info.dwCursorPosition.X;
                return true;
            }

            Thread.Sleep(PromptPollMs);
        }

        return false;
    }

    /// <summary>
    /// Queues the Enter an interactive cmd.exe is blocked on, and reports
    /// whether it was actually queued (its echo is then expected as the line
    /// break of our last write).
    ///
    /// cmd.exe does not wait for a GUI subsystem process: it prints the next
    /// prompt immediately and then sits in ReadConsole.  wslop's output is
    /// written behind that prompt, so the terminal looks dead until the user
    /// presses a key.  The wait decision is made from the PE subsystem field
    /// before wslop starts and cannot be influenced from here, but the keypress
    /// itself can be put into the console input buffer directly.
    ///
    /// This only ever fires when every one of these holds, so it can never type
    /// into an unrelated program:
    ///
    ///   * <see cref="_restorePrompt"/>: the caller typed the command at an
    ///     interactive prompt (nothing redirected, prompt already printed).  A
    ///     redirected or piped run leaves the shell waiting for us, and a batch
    ///     file leaves the cursor at column 0, so neither is touched - Neovim
    ///     and scripts are unaffected;
    ///   * the input buffer is empty, so there is no half typed command behind
    ///     the prompt that this Enter would submit;
    ///   * the parent process is a known shell.
    ///
    /// The console input mode is deliberately not consulted: cmd.exe keeps the
    /// console in line-input mode, but under Windows Terminal / ConPTY the
    /// mode bits belong to the pseudoconsole, so checking them would silently
    /// disable the fix on exactly the most common setup.
    ///
    /// WriteConsoleInput only reaches the console this process attached to - it
    /// is not a global key injection and cannot hit another window.
    /// </summary>
    private static bool RestoreShellPrompt()
    {
        if (!_restorePrompt)
        {
            return false;
        }

        _restorePrompt = false;

        IntPtr input = GetStdHandle(STD_INPUT_HANDLE);
        if (!IsValidHandle(input) || GetFileType(input) != FILE_TYPE_CHAR)
        {
            return false;
        }

        if (!GetNumberOfConsoleInputEvents(input, out uint pending) || pending != 0)
        {
            return false;
        }

        if (!ParentIsShell())
        {
            return false;
        }

        // cmd.exe only registers a completed line when it sees the key *up* as
        // well (a lone key-down just moves the cursor), and the character has
        // to be CR rather than LF - '\r' is what the conhost line editor
        // treats as "end of line".  Sending just one record leaves the prompt
        // unprinted, which is the bug this code exists to fix.
        var down = new INPUT_RECORD
        {
            EventType = KEY_EVENT,
            bKeyDown = 1,
            wRepeatCount = 1,
            wVirtualKeyCode = VK_RETURN,
            wVirtualScanCode = VK_RETURN_SCANCODE,
            UnicodeChar = VK_RETURN_CHAR,
        };

        var up = down;
        up.bKeyDown = 0;

        return WriteConsoleInputW(input, new[] { down, up }, 2, out _);
    }

    /// <summary>The line break a piece of text ends with, or null.</summary>
    internal static string? TrailingBreak(string text)
    {
        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            return "\r\n";
        }

        return text.EndsWith('\n') ? "\n" : null;
    }

    /// <summary>True when our parent process is one of the known shells.</summary>
    private static bool ParentIsShell()
    {
        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == INVALID_HANDLE_VALUE)
        {
            return false;
        }

        try
        {
            var entry = new PROCESSENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>(),
                szExeFile = string.Empty,
            };

            uint self = (uint)Environment.ProcessId;
            uint parentId = 0;
            var names = new Dictionary<uint, string>(256);

            for (bool ok = Process32FirstW(snapshot, ref entry);
                 ok;
                 ok = Process32NextW(snapshot, ref entry))
            {
                names[entry.th32ProcessID] = entry.szExeFile ?? string.Empty;
                if (entry.th32ProcessID == self)
                {
                    parentId = entry.th32ParentProcessID;
                }
            }

            return parentId != 0
                && names.TryGetValue(parentId, out string? parentName)
                && IsShellName(parentName);
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    /// <summary>True for the executables that present a command line prompt.</summary>
    internal static bool IsShellName(string processName)
    {
        foreach (string shell in KnownShells)
        {
            if (string.Equals(shell, processName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the handle is a real console handle.  A GUI process may hold a
    /// handle that is a character device but not an attached console, so the
    /// type alone is not enough - GetConsoleMode only succeeds on a console.
    /// </summary>
    private static bool IsConsoleHandle(IntPtr handle) =>
        IsValidHandle(handle) && GetFileType(handle) == FILE_TYPE_CHAR && GetConsoleMode(handle, out _);

    private static bool NeedsConsole(IntPtr handle)
    {
        // No handle at all: only a console attachment can help.
        if (!IsValidHandle(handle))
        {
            return true;
        }

        // Pipes and files are already fully usable.
        uint type = GetFileType(handle);
        if (type == FILE_TYPE_PIPE || type == FILE_TYPE_DISK)
        {
            return false;
        }

        // A character device that is not an attached console (a GUI process
        // inherits the parent console handle without being attached to it).
        return !GetConsoleMode(handle, out _);
    }

    private static bool TryAttachParentConsole()
    {
        try
        {
            return AttachConsole(ATTACH_PARENT_PROCESS);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static HandleWriter? OpenWriter(IntPtr handle)
    {
        if (!IsValidHandle(handle))
        {
            return null;
        }

        uint type = GetFileType(handle);
        if (type == FILE_TYPE_UNKNOWN)
        {
            return null;
        }

        // GetConsoleMode only succeeds for real console handles; other
        // character devices (NUL, ...) must go through WriteFile.
        bool isConsole = GetConsoleMode(handle, out _);
        return new HandleWriter(handle, isConsole);
    }

    /// <summary>A minimal writer over a raw Win32 handle.</summary>
    private sealed class HandleWriter
    {
        private readonly IntPtr _handle;
        private readonly bool _isConsole;

        public HandleWriter(IntPtr handle, bool isConsole)
        {
            _handle = handle;
            _isConsole = isConsole;
        }

        /// <summary>True when the handle is a console, i.e. its cursor can be queried and moved.</summary>
        public bool IsConsole => _isConsole;

        public void Write(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            try
            {
                if (_isConsole)
                {
                    WriteConsole(text);
                }
                else
                {
                    WriteBytes(Utf8NoBom.GetBytes(text));
                }
            }
            catch
            {
                // Broken pipe / closed handle: nothing sensible to do.
            }
        }

        private void WriteConsole(string text)
        {
            IntPtr buffer = Marshal.StringToHGlobalUni(text);
            try
            {
                int offset = 0;
                while (offset < text.Length)
                {
                    var current = new IntPtr(buffer.ToInt64() + (long)offset * 2);
                    uint remaining = (uint)(text.Length - offset);
                    if (!WriteConsoleW(_handle, current, remaining, out uint written, IntPtr.Zero) || written == 0)
                    {
                        break;
                    }

                    offset += (int)written;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private void WriteBytes(byte[] bytes)
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                byte[] chunk = offset == 0 ? bytes : bytes[offset..];
                if (!WriteFile(_handle, chunk, (uint)chunk.Length, out uint written, IntPtr.Zero) || written == 0)
                {
                    break;
                }

                offset += (int)written;
            }
        }
    }
}

