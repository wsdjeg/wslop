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
/// Write errors are swallowed: a caller that closed the pipe early must not
/// make the tool crash.
/// </summary>
internal static class ConsoleIo
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static HandleWriter? _stdout;
    private static HandleWriter? _stderr;

    /// <summary>Called once, before anything is written.</summary>
    public static void Initialize()
    {
        IntPtr outHandle = GetStdHandle(STD_OUTPUT_HANDLE);
        IntPtr errHandle = GetStdHandle(STD_ERROR_HANDLE);

        // Only attach to the parent console when at least one stream would
        // otherwise be unusable.  When both are redirected (Neovim / pipes) the
        // process must stay detached so it never touches the caller's console.
        if (NeedsConsole(outHandle) || NeedsConsole(errHandle))
        {
            TryAttachParentConsole();
        }

        _stdout = OpenWriter(GetStdHandle(STD_OUTPUT_HANDLE));
        _stderr = OpenWriter(GetStdHandle(STD_ERROR_HANDLE));
    }

    public static void WriteOut(string text) => _stdout?.Write(text);

    public static void WriteError(string text) => _stderr?.Write(text);

    public static void Dispose()
    {
        _stdout = null;
        _stderr = null;
    }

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

    private static void TryAttachParentConsole()
    {
        try
        {
            AttachConsole(ATTACH_PARENT_PROCESS);
        }
        catch (EntryPointNotFoundException)
        {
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

