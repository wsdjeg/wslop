// wslop - a slop compatible screen region selector for Windows 11
// Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace Wslop;

internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitCancelled = 1;
    private const int ExitUsage = 2;
    private const int ExitFatal = 3;

    [STAThread]
    private static int Main(string[] args)
    {
        ConsoleIo.Initialize();

        try
        {
            CliOptions options = Cli.Parse(args);

            if (options.ShowHelp)
            {
                ConsoleIo.WriteOut(Cli.HelpText);
                return ExitOk;
            }

            if (options.ShowVersion)
            {
                ConsoleIo.WriteOut($"{Cli.ProgramName} {Cli.VersionString}\n");
                return ExitOk;
            }

            if (options.SelfTest)
            {
                return SelfTest.Run();
            }

            // Must happen before any window exists; the manifest already declares
            // PerMonitorV2, this only covers the case where it was stripped.
            DpiAwareness.TryEnablePerMonitorV2();

            using var overlay = new SelectionOverlay(options);
            if (!overlay.Run())
            {
                ConsoleIo.WriteError($"{Cli.ProgramName}: selection cancelled\n");
                return ExitCancelled;
            }

            string output = OutputFormatter.Format(options.Format, overlay.Result);
            if (!output.EndsWith('\n'))
            {
                output += "\n";
            }

            ConsoleIo.WriteOut(output);
            return ExitOk;
        }
        catch (CliParseException ex)
        {
            ConsoleIo.WriteError($"{Cli.ProgramName}: {ex.Message}\n");
            ConsoleIo.WriteError($"try '{Cli.ProgramName} --help' for usage\n");
            return ExitUsage;
        }
        catch (Exception ex)
        {
            ConsoleIo.WriteError($"{Cli.ProgramName}: {ex.Message}\n");
            return ExitFatal;
        }
        finally
        {
            ConsoleIo.Dispose();
        }
    }
}

