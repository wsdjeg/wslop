// wslop - a slop compatible screen region selector for Windows 11
// Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Reflection;
using System.Text;

namespace Wslop;

internal sealed class CliOptions
{
    public string Format { get; init; } = OutputFormatter.DefaultFormat;
    public int MinWidth { get; init; } = 1;
    public int MinHeight { get; init; } = 1;
    public int BorderSize { get; init; } = 2;
    public bool NoDecorations { get; init; }
    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }
    public bool SelfTest { get; init; }
}

internal sealed class CliParseException : Exception
{
    public CliParseException(string message) : base(message)
    {
    }
}

/// <summary>
/// Hand written command line parser.  The option names follow Linux <c>slop</c>
/// so scripts can be ported by replacing the binary.  The handful of slop
/// flags that have no meaning for a Win32 selector are accepted as no-ops
/// (so existing command lines keep working) while genuinely unknown options
/// are rejected: a typo must never silently change behaviour.
/// </summary>
internal static class Cli
{
    public const string ProgramName = "wslop";

    /// <summary>
    /// The version reported by <c>--version</c> and in the help header.  Read
    /// from the assembly so that whatever the build baked in (<c>-p:Version=...</c>,
    /// e.g. <c>1.0.0-dev-abc1234</c> for a CI dev build) is exactly what the
    /// binary prints.  A hard coded constant would silently disagree with the
    /// artifact that was actually published.
    /// </summary>
    public static string VersionString { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        // The SDK sets InformationalVersion from $(Version).  It may carry a
        // "+<source revision>" suffix when source revision info is embedded.
        string? info = typeof(Cli).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            if (plus >= 0)
            {
                info = info[..plus];
            }

            if (info.Length > 0)
            {
                return info;
            }
        }

        Version? version = typeof(Cli).Assembly.GetName().Version;
        if (version is null)
        {
            return "0.0.0";
        }

        return $"{version.Major}.{Math.Max(version.Minor, 0)}.{Math.Max(version.Build, 0)}";
    }

    public static CliOptions Parse(string[] args)
    {
        string format = OutputFormatter.DefaultFormat;
        int minWidth = 1;
        int minHeight = 1;
        int borderSize = 2;
        bool noDecorations = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (arg == "--")
            {
                if (i + 1 < args.Length)
                {
                    throw new CliParseException($"unexpected argument '{args[i + 1]}'");
                }

                break;
            }

            if (arg.Length == 0 || arg[0] != '-')
            {
                throw new CliParseException($"unexpected argument '{arg}'");
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                string name = arg;
                string? inlineValue = null;
                int eq = arg.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0)
                {
                    name = arg[..eq];
                    inlineValue = arg[(eq + 1)..];
                }

                switch (name)
                {
                    case "--format":
                        format = inlineValue ?? TakeValue(args, ref i, name);
                        break;

                    case "--min":
                        (minWidth, minHeight) = ParseSize(inlineValue ?? TakeValue(args, ref i, name));
                        break;

                    case "--bordersize":
                        borderSize = ParseBorder(inlineValue ?? TakeValue(args, ref i, name));
                        break;

                    case "--nodecorations":
                        if (inlineValue is not null) throw unexpectedValue(name);
                        noDecorations = true;
                        break;

                    case "--highlight":
                        // slop: only draw the selection, not the mask.  We keep
                        // the mask (it is what makes the tool usable); accept
                        // the flag so ported command lines still parse.
                        if (inlineValue is not null) throw unexpectedValue(name);
                        break;

                    case "--help":
                        if (inlineValue is not null) throw unexpectedValue(name);
                        return new CliOptions { ShowHelp = true };

                    case "--version":
                        if (inlineValue is not null) throw unexpectedValue(name);
                        return new CliOptions { ShowVersion = true };

                    case "--self-test":
                        if (inlineValue is not null) throw unexpectedValue(name);
                        return new CliOptions { SelfTest = true };

                    default:
                        throw new CliParseException($"unknown option '{name}'");
                }

                continue;
            }

            // Short option(s): -f VALUE, -fVALUE, -h, -v, -b N, -n
            for (int j = 1; j < arg.Length; j++)
            {
                char flag = arg[j];
                string? attached = j + 1 < arg.Length ? arg[(j + 1)..] : null;

                switch (flag)
                {
                    case 'f':
                        format = attached ?? TakeValue(args, ref i, "-f");
                        j = arg.Length; // value consumed
                        break;

                    case 'b':
                        borderSize = ParseBorder(attached ?? TakeValue(args, ref i, "-b"));
                        j = arg.Length;
                        break;

                    case 'n':
                        noDecorations = true;
                        break;

                    case 'h':
                        return new CliOptions { ShowHelp = true };

                    case 'v':
                        return new CliOptions { ShowVersion = true };

                    default:
                        throw new CliParseException($"unknown option '-{flag}'");
                }
            }
        }

        return new CliOptions
        {
            Format = format,
            MinWidth = minWidth,
            MinHeight = minHeight,
            BorderSize = borderSize,
            NoDecorations = noDecorations,
        };
    }

    private static string TakeValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw new CliParseException($"option '{option}' requires a value");
        }

        return args[++index];
    }

    private static CliParseException unexpectedValue(string option) =>
        new($"option '{option}' does not take a value");

    private static int ParseBorder(string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
        {
            throw new CliParseException($"invalid border size '{value}' (expected a non-negative integer)");
        }

        return parsed;
    }

    /// <summary>Accepts "10" (both sides) or "10x20".</summary>
    private static (int Width, int Height) ParseSize(string value)
    {
        string[] parts = value.Split(['x', 'X'], StringSplitOptions.None);

        switch (parts.Length)
        {
            case 1:
            {
                int v = ParsePositive(parts[0], value);
                return (v, v);
            }

            case 2:
                return (ParsePositive(parts[0], value), ParsePositive(parts[1], value));

            default:
                throw new CliParseException($"invalid size '{value}' (expected WIDTHxHEIGHT)");
        }
    }

    private static int ParsePositive(string text, string original)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < 1)
        {
            throw new CliParseException($"invalid size '{original}' (expected positive integers)");
        }

        return value;
    }

    public static string HelpText { get; } = BuildHelpText();

    private static string BuildHelpText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{ProgramName} {VersionString} - select a screen region and print its geometry");
        sb.AppendLine();
        sb.AppendLine("Usage:");
        sb.AppendLine($"  {ProgramName} [OPTIONS]");
        sb.AppendLine();
        sb.AppendLine("The whole virtual desktop (all monitors) is dimmed.  Drag with the left");
        sb.AppendLine("mouse button to select a region; the region is un-dimmed live and its");
        sb.AppendLine("geometry is shown next to it.  Releasing the button prints the result on");
        sb.AppendLine("stdout.  ESC (or a right click) cancels with a non-zero exit code.");
        sb.AppendLine();
        sb.AppendLine("Options:");
        sb.AppendLine("  -f, --format <FORMAT>   Output format (default:");
        sb.AppendLine("                            " + OutputFormatter.DefaultFormat + ")");
        sb.AppendLine("      --min <WxH>         Minimum selection size in pixels (default: 1x1)");
        sb.AppendLine("  -b, --bordersize <N>    Selection border thickness in device pixels (default: 2)");
        sb.AppendLine("  -n, --nodecorations     Do not draw the inner line / size label");
        sb.AppendLine("      --highlight         Accepted for slop compatibility (ignored)");
        sb.AppendLine("  -h, --help              Show this help and exit");
        sb.AppendLine("  -v, --version           Show version and exit");
        sb.AppendLine("      --self-test         Run the built in checks and exit (needs no display)");
        sb.AppendLine();
        sb.AppendLine("Format placeholders:");
        sb.AppendLine("  %x   left edge of the selection   (virtual desktop X, may be negative)");
        sb.AppendLine("  %y   top edge of the selection    (virtual desktop Y, may be negative)");
        sb.AppendLine("  %w   selection width  in pixels");
        sb.AppendLine("  %h   selection height in pixels");
        sb.AppendLine("  %%   a literal percent sign");
        sb.AppendLine();
        sb.AppendLine("Coordinates are physical pixels in the Windows virtual desktop coordinate");
        sb.AppendLine("space, so they can be negative when a monitor sits left of or above the");
        sb.AppendLine("primary monitor.  Monitors with different DPI scaling are handled.");
        sb.AppendLine();
        sb.AppendLine("Exit codes:");
        sb.AppendLine("  0   a region was selected and printed on stdout");
        sb.AppendLine("  1   selection cancelled (ESC, right click)");
        sb.AppendLine("  2   invalid command line");
        sb.AppendLine("  3   fatal error");
        sb.AppendLine();
        sb.AppendLine("Examples:");
        sb.AppendLine($"  {ProgramName} -f '{{\"x\":%x,\"y\":%y,\"w\":%w,\"h\":%h}}'");
        sb.AppendLine($"  {ProgramName} -f '%x,%y,%w,%h'");
        sb.AppendLine($"  {ProgramName} --format '%w %h' --min 10x10");
        return sb.ToString();
    }
}

