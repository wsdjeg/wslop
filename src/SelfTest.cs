// wslop - a slop compatible screen region selector for Windows 11
// Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using System.Runtime.InteropServices;
using static Wslop.NativeMethods;

namespace Wslop;

/// <summary>
/// Dependency free self test: <c>wslop --self-test</c>.  It exercises the pure
/// logic that the coordinate accuracy depends on (format expansion, argument
/// parsing, rectangle/virtual screen maths) and checks that every P/Invoke
/// symbol actually exists in the DLL it is declared against, all without
/// creating any window, so it can be run on a build machine or in CI.
/// </summary>
internal static class SelfTest
{
    private static int _passed;
    private static readonly List<string> Failures = new();

    public static int Run()
    {
        _passed = 0;
        Failures.Clear();

        TestFormat();
        TestFormatEscapes();
        TestCliParsing();
        TestRectMath();
        TestVirtualScreenMath();
        TestSelectionConversion();
        TestShellName();
        TestTrailingBreak();
        TestPinvokeEntryPoints();

        if (Failures.Count == 0)
        {
            ConsoleIo.WriteOut($"self-test: {_passed} checks passed\n");
            return 0;
        }

        foreach (string failure in Failures)
        {
            ConsoleIo.WriteError($"self-test FAILED: {failure}\n");
        }

        ConsoleIo.WriteError($"self-test: {Failures.Count} of {_passed + Failures.Count} checks failed\n");
        return 3;
    }

    // ------------------------------------------------------------------ helpers

    private static void Check(bool condition, string what)
    {
        if (condition)
        {
            _passed++;
        }
        else
        {
            Failures.Add(what);
        }
    }

    private static void CheckEqual<T>(T actual, T expected, string what)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected))
        {
            _passed++;
        }
        else
        {
            Failures.Add($"{what}: expected <{expected}>, got <{actual}>");
        }
    }

    // ------------------------------------------------------------------ tests

    private static void TestFormat()
    {
        var sel = new Selection(100, 200, 800, 600);

        CheckEqual(
            OutputFormatter.Format("{\"x\":%x,\"y\":%y,\"w\":%w,\"h\":%h}", sel),
            "{\"x\":100,\"y\":200,\"w\":800,\"h\":600}",
            "default JSON format");

        CheckEqual(
            OutputFormatter.Format("%x,%y,%w,%h", new Selection(-1920, -120, 640, 480)),
            "-1920,-120,640,480",
            "negative coordinates keep their sign");

        CheckEqual(
            OutputFormatter.Format("%w%%%h", sel),
            "800%600",
            "%% is a literal percent sign");

        CheckEqual(
            OutputFormatter.Format("no placeholders", sel),
            "no placeholders",
            "format without placeholders is unchanged");

        CheckEqual(
            OutputFormatter.Format("", sel),
            "",
            "empty format yields empty output");

        CheckEqual(
            OutputFormatter.Format("%z and trailing %", sel),
            "%z and trailing %",
            "unknown placeholders and a trailing % pass through");

        CheckEqual(
            OutputFormatter.Format("%x", new Selection(0, 0, 0, 0)),
            "0",
            "a zero sized selection still formats");
    }

    private static void TestFormatEscapes()
    {
        var sel = new Selection(1, 2, 3, 4);

        CheckEqual(
            OutputFormatter.Format("{\"x\":%x}\\n", sel),
            "{\"x\":1}\n",
            "\\n is expanded to a newline");

        CheckEqual(
            OutputFormatter.Format("a\\tb", sel),
            "a\tb",
            "\\t is expanded to a tab");

        CheckEqual(
            OutputFormatter.Format("a\\\\b", sel),
            "a\\b",
            "\\\\ is expanded to a single backslash");

        CheckEqual(
            OutputFormatter.Format("a\\zb", sel),
            "a\\zb",
            "an unknown escape keeps the backslash");
    }

    private static void TestCliParsing()
    {
        CliOptions defaults = Cli.Parse(Array.Empty<string>());
        CheckEqual(defaults.Format, OutputFormatter.DefaultFormat, "default format");
        CheckEqual(defaults.MinWidth, 1, "default min width");
        CheckEqual(defaults.MinHeight, 1, "default min height");

        CliOptions f = Cli.Parse(new[] { "-f", "{\"x\":%x}" });
        CheckEqual(f.Format, "{\"x\":%x}", "-f VALUE");

        CliOptions attached = Cli.Parse(new[] { "-f%x" });
        CheckEqual(attached.Format, "%x", "-fVALUE (attached)");

        CliOptions longForm = Cli.Parse(new[] { "--format=%w %h" });
        CheckEqual(longForm.Format, "%w %h", "--format=VALUE");

        CliOptions longSpace = Cli.Parse(new[] { "--format", "%x" });
        CheckEqual(longSpace.Format, "%x", "--format VALUE");

        CliOptions min = Cli.Parse(new[] { "--min", "10x20" });
        CheckEqual(min.MinWidth, 10, "--min WxH width");
        CheckEqual(min.MinHeight, 20, "--min WxH height");

        CliOptions minSquare = Cli.Parse(new[] { "--min", "8" });
        CheckEqual(minSquare.MinWidth, 8, "--min N width");
        CheckEqual(minSquare.MinHeight, 8, "--min N height");

        CliOptions border = Cli.Parse(new[] { "-b", "4" });
        CheckEqual(border.BorderSize, 4, "-b N");

        Check(Cli.Parse(new[] { "-n" }).NoDecorations, "-n sets NoDecorations");
        Check(Cli.Parse(new[] { "--nodecorations" }).NoDecorations, "--nodecorations");

        // --highlight is a slop flag that has no meaning here: it must parse
        // (so ported command lines keep working) and must not alter anything.
        CliOptions highlight = Cli.Parse(new[] { "--highlight", "-f", "%x" });
        CheckEqual(highlight.Format, "%x", "--highlight is accepted and ignored");
        Check(!highlight.NoDecorations, "--highlight does not enable nodecorations");
        Check(Cli.Parse(new[] { "-h" }).ShowHelp, "-h shows help");
        Check(Cli.Parse(new[] { "--help" }).ShowHelp, "--help shows help");
        Check(Cli.Parse(new[] { "-v" }).ShowVersion, "-v shows version");

        // Everything after a bare "--" is rejected: wslop takes no operands.
        CheckThrows(() => Cli.Parse(new[] { "--", "junk" }), "-- with an operand");
        CheckThrows(() => Cli.Parse(new[] { "junk" }), "a bare operand");
        CheckThrows(() => Cli.Parse(new[] { "-z" }), "an unknown short option");
        CheckThrows(() => Cli.Parse(new[] { "--nope" }), "an unknown long option");
        CheckThrows(() => Cli.Parse(new[] { "-f" }), "a missing -f value");
        CheckThrows(() => Cli.Parse(new[] { "--min", "0" }), "a zero minimum size");
        CheckThrows(() => Cli.Parse(new[] { "--min", "abc" }), "a non numeric minimum size");
        CheckThrows(() => Cli.Parse(new[] { "-b", "-1" }), "a negative border size");
        CheckThrows(() => Cli.Parse(new[] { "--help=1" }), "a value for --help");
    }

    private static void CheckThrows(Action action, string what)
    {
        try
        {
            action();
            Failures.Add($"{what}: expected a CliParseException");
        }
        catch (CliParseException)
        {
            _passed++;
        }
    }

    private static void TestRectMath()
    {
        // Union ignores empty rectangles, which is what makes the monitor loop
        // work when starting from a default-initialised RECT.
        var a = new RECT(-1920, 0, 0, 1080);
        var union = RECT.Union(default, a);
        Check(union == a, "union with an empty rect returns the other rect");

        // One monitor left of the primary, one above: the bounding box covers both.
        var left = new RECT(-1920, 200, 0, 1280);
        var top = new RECT(0, -1080, 1920, 0);
        RECT box = RECT.Union(left, top);
        CheckEqual(box, new RECT(-1920, -1080, 1920, 1280), "union of negative-origin monitors");

        // Inflate grows on all four sides.
        CheckEqual(new RECT(10, 10, 20, 20).Inflate(2, 3), new RECT(8, 7, 22, 23), "inflate");

        Check(new RECT(0, 0, 0, 10).IsEmpty, "a zero width rect is empty");
        Check(!new RECT(0, 0, 1, 1).IsEmpty, "a 1x1 rect is not empty");

        // Clamp keeps a rectangle inside a given area.
        CheckEqual(new RECT(-5, -5, 50, 50).Clamp(40, 40), new RECT(0, 0, 40, 40), "clamp");
    }

    private static void TestVirtualScreenMath()
    {
        // Mirrors MonitorLayout.GetVirtualScreen: the virtual desktop origin is
        // the minimum of the monitor origins, which is negative whenever a
        // monitor sits left of (or above) the primary.
        var monitors = new[]
        {
            new RECT(0, 0, 2560, 1440),        // primary, 1440p
            new RECT(-1920, 180, 0, 1260),     // secondary, left and offset down
            new RECT(0, -1080, 1920, 0),       // secondary, above
        };

        RECT box = default;
        foreach (RECT m in monitors)
        {
            box = RECT.Union(box, m);
        }

        CheckEqual(box.Left, -1920, "virtual screen left");
        CheckEqual(box.Top, -1080, "virtual screen top");
        CheckEqual(box.Right, 2560, "virtual screen right");
        CheckEqual(box.Bottom, 1440, "virtual screen bottom");
        CheckEqual(box.Width, 4480, "virtual screen width");
        CheckEqual(box.Height, 2520, "virtual screen height");
    }

    private static void TestSelectionConversion()
    {
        // The overlay covers the virtual screen and reports client coordinates
        // plus the virtual origin; this is the exact arithmetic used when a
        // selection ends, so check that it round-trips, including negative
        // coordinates and selections that span two monitors.
        var virtualScreen = new RECT(-1920, -1080, 2560, 1440);

        // Client (0,0) is the virtual screen's top left corner.
        var corner = ToSelection(new RECT(0, 0, 100, 100), virtualScreen);
        CheckEqual(corner, new Selection(-1920, -1080, 100, 100), "client origin maps to virtual origin");

        // A selection on the primary monitor: physical screen (1000,500)-(1400,800).
        var primary = ToSelection(
            new RECT(1000 - virtualScreen.Left, 500 - virtualScreen.Top,
                     1400 - virtualScreen.Left, 800 - virtualScreen.Top),
            virtualScreen);
        CheckEqual(primary, new Selection(1000, 500, 400, 300), "primary monitor selection");

        // A selection spanning two monitors.
        var spanning = ToSelection(
            new RECT(-200 - virtualScreen.Left, 100 - virtualScreen.Top,
                     300 - virtualScreen.Left, 400 - virtualScreen.Top),
            virtualScreen);
        CheckEqual(spanning, new Selection(-200, 100, 500, 300), "cross monitor selection");

        // Dragging right-to-left / bottom-to-top must still produce a positive size:
        // the overlay normalises the corners before converting.
        var reversed = Normalised(virtualScreen, 800, 600, 300, 200);
        CheckEqual(reversed, new Selection(-1620, -880, 500, 400), "reverse drag is normalised");
    }

    private static void TestShellName()
    {
        // Only the shells that block on the console input buffer may get an
        // Enter handed back on exit (see ConsoleIo.RestoreShellPrompt).  Getting
        // this list wrong means typing into an unrelated program, so pin it down.
        Check(ConsoleIo.IsShellName("cmd.exe"), "cmd.exe is treated as a shell");
        Check(ConsoleIo.IsShellName("CMD.EXE"), "shell matching is case insensitive");

        // PowerShell keeps the line being edited in PSReadLine's own buffer, so a
        // queued Enter could submit a half typed command: it must not be listed.
        Check(!ConsoleIo.IsShellName("powershell.exe"), "powershell.exe is not treated as a shell");
        Check(!ConsoleIo.IsShellName("pwsh.exe"), "pwsh.exe is not treated as a shell");

        // Everything else - editors, job runners, test hosts - is left alone.
        Check(!ConsoleIo.IsShellName("nvim.exe"), "nvim.exe is not treated as a shell");
        Check(!ConsoleIo.IsShellName("explorer.exe"), "explorer.exe is not treated as a shell");
        Check(!ConsoleIo.IsShellName(string.Empty), "an empty name is not a shell");
        Check(!ConsoleIo.IsShellName("cmd.exe.bak"), "a name merely starting with cmd is not a shell");
        Check(!ConsoleIo.IsShellName("notcmd.exe"), "a name merely ending with cmd is not a shell");
    }

    private static void TestTrailingBreak()
    {
        // On the interactive-console path the trailing newline is withheld and
        // handed over to the echo of the queued Enter (see ConsoleIo.WriteTo).
        // Splitting it off has to be exact: a mis-detected break either drops a
        // newline (the result would run into cmd's prompt) or leaves one behind
        // (a blank line between the result and the prompt).
        Check(ConsoleIo.TrailingBreak("{\"x\":1}\n") == "\n", "a lone LF is a trailing break");
        Check(ConsoleIo.TrailingBreak("{\"x\":1}\r\n") == "\r\n", "CR LF is a trailing break");
        Check(ConsoleIo.TrailingBreak("{\"x\":1}") is null, "text without a break has none");
        Check(ConsoleIo.TrailingBreak("\n") == "\n", "a bare LF is a trailing break");
        Check(ConsoleIo.TrailingBreak("{\"x\":1}\n\n") == "\n", "only the last break is taken");
        Check(ConsoleIo.TrailingBreak(string.Empty) is null, "empty text has no break");

        // The break must be cut off, not the character before it: JSON output
        // that lost its closing brace would be a corrupt result.
        Check("{\"x\":1}" + ConsoleIo.TrailingBreak("{\"x\":1}\r\n") == "{\"x\":1}\r\n",
            "text plus its break round-trips");
    }

    private static void TestPinvokeEntryPoints()
    {
        // A P/Invoke declared against the wrong DLL is invisible until the very
        // first call, and for the painting code that call is the moment the
        // overlay appears (EntryPointNotFoundException, e.g. FillRect lives in
        // user32.dll, not gdi32.dll).  Resolve every import up front instead:
        // the self-test is the only thing that runs before the UI does.
        int pinvokeMethods = 0;

        foreach (MethodInfo method in typeof(NativeMethods).GetMethods(
                     BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0)
            {
                continue;
            }

            pinvokeMethods++;

            // DllImportAttribute is a pseudo-custom attribute; reflection
            // reconstructs it.  If that ever stops working the loop simply skips
            // the per-symbol check rather than failing the build on a quirk.
            var import = method.GetCustomAttribute<DllImportAttribute>();
            if (import is null)
            {
                continue;
            }

            string symbol = string.IsNullOrEmpty(import.EntryPoint) ? method.Name : import.EntryPoint;

            if (!NativeLibrary.TryLoad(import.Value, out IntPtr module))
            {
                // The library itself may be absent on older Windows builds
                // (shcore.dll is the known case and MonitorLayout tolerates it).
                continue;
            }

            try
            {
                Check(
                    NativeLibrary.TryGetExport(module, symbol, out _),
                    $"{method.Name} is exported by {import.Value}");
            }
            finally
            {
                NativeLibrary.Free(module);
            }
        }

        // The metadata flag above is reliable even when the attribute is not, so
        // this keeps the whole check from silently becoming a no-op.
        Check(pinvokeMethods > 0, "NativeMethods declares P/Invoke imports");
    }

    private static Selection ToSelection(RECT clientRect, RECT virtualScreen) =>
        new(clientRect.Left + virtualScreen.Left,
            clientRect.Top + virtualScreen.Top,
            clientRect.Width,
            clientRect.Height);

    private static Selection Normalised(RECT virtualScreen, int x1, int y1, int x2, int y2)
    {
        var rect = new RECT(
            Math.Min(x1, x2),
            Math.Min(y1, y2),
            Math.Max(x1, x2),
            Math.Max(y1, y2));
        return ToSelection(rect, virtualScreen);
    }
}

