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
/// command line.  Our output lands behind that prompt, so the terminal looks
/// wedged until a key is pressed.  Whether the shell waits is decided from the
/// PE subsystem field before wslop even runs and cannot be changed from here,
/// but the Enter it is waiting for can be queued into the console input buffer
/// on the way out - see <see cref="RestoreShellPrompt"/>.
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
    /// True once the matching stream has been moved off cmd's prompt line, so
    /// the newline is written at most once per handle.  Kept per stream: an
    /// error on stderr must still let stdout start on its own line.
    /// </summary>
    private static bool _stdoutLineBroken;
    private static bool _stderrLineBroken;

    /// <summary>Called once, before anything is written.</summary>
    public static void Initialize()
    {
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
        // process, so it needs its Enter back (see RestoreShellPrompt).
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

    public static void WriteOut(string text)
    {
        EnsureOwnLine(_stdout, ref _stdoutLineBroken);
        _stdout?.Write(text);
    }

    public static void WriteError(string text)
    {
        EnsureOwnLine(_stderr, ref _stderrLineBroken);
        _stderr?.Write(text);
    }

    /// <summary>
    /// Starts our output on a fresh line when cmd's prompt is already sitting
    /// on the current one (<see cref="_restorePrompt"/>), so the numbers do not
    /// run into the prompt text.  Only ever happens on an attached console -
    /// a redirected run never sets the flag, so the byte stream is untouched.
    /// </summary>
    private static void EnsureOwnLine(HandleWriter? writer, ref bool alreadyBroken)
    {
        if (!_restorePrompt || alreadyBroken || writer is null)
        {
            return;
        }

        alreadyBroken = true;
        writer.Write("\r\n");
    }

    public static void Dispose()
    {
        // Everything has been written by now, so this is the last chance to
        // hand the shell back its prompt.
        RestoreShellPrompt();

        _stdout = null;
        _stderr = null;
        _stdoutLineBroken = false;
        _stderrLineBroken = false;
    }

    /// <summary>
    /// True when something (a shell prompt) is already on the current line,
    /// which is what tells an interactive cmd.exe apart from a batch file:
    /// cmd waits for a GUI process in a batch file, so the cursor is still at
    /// column 0 there, while interactively it has printed a fresh prompt.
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
                return true;
            }

            Thread.Sleep(PromptPollMs);
        }

        return false;
    }

    /// <summary>
    /// Queues the Enter an interactive cmd.exe is blocked on.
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
    private static void RestoreShellPrompt()
    {
        if (!_restorePrompt)
        {
            return;
        }

        _restorePrompt = false;

        IntPtr input = GetStdHandle(STD_INPUT_HANDLE);
        if (!IsValidHandle(input) || GetFileType(input) != FILE_TYPE_CHAR)
        {
            return;
        }

        if (!GetNumberOfConsoleInputEvents(input, out uint pending) || pending != 0)
        {
            return;
        }

        if (!ParentIsShell())
        {
            return;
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

        WriteConsoleInputW(input, new[] { down, up }, 2, out _);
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

