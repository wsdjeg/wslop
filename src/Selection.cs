// wslop - a slop compatible screen region selector for Windows 11
// Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;

namespace Wslop;

/// <summary>
/// The selected region, in <b>physical pixels of the Windows virtual desktop</b>.
/// X/Y may be negative when the selection lives on a monitor placed to the left
/// of (or above) the primary one.
/// </summary>
internal readonly record struct Selection(int X, int Y, int Width, int Height)
{
    public override string ToString() => $"x={X} y={Y} w={Width} h={Height}";
}

/// <summary>
/// Expands a slop style format string.
///
/// Placeholders: <c>%x</c> <c>%y</c> <c>%w</c> <c>%h</c>, and <c>%%</c> for a
/// literal percent sign.  Like slop, the backslash escapes <c>\n</c>,
/// <c>\r</c>, <c>\t</c> and <c>\\</c> are expanded as well, so
/// <c>-f '{"x":%x}\n'</c> behaves the same as it does under Linux.
///
/// Anything unrecognised is copied verbatim: a JSON template such as
/// <c>{"x":%x,"y":%y,"w":%w,"h":%h}</c> therefore works as-is, and an option
/// this tool does not implement can never corrupt the output.
/// </summary>
internal static class OutputFormatter
{
    public const string DefaultFormat = "{\"x\":%x,\"y\":%y,\"w\":%w,\"h\":%h}";

    public static string Format(string format, Selection sel)
    {
        if (string.IsNullOrEmpty(format))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(format.Length + 32);

        for (int i = 0; i < format.Length; i++)
        {
            char c = format[i];

            if (c == '\\' && i + 1 < format.Length)
            {
                switch (format[i + 1])
                {
                    case 'n':
                        sb.Append('\n');
                        i++;
                        continue;
                    case 'r':
                        sb.Append('\r');
                        i++;
                        continue;
                    case 't':
                        sb.Append('\t');
                        i++;
                        continue;
                    case '\\':
                        sb.Append('\\');
                        i++;
                        continue;
                    default:
                        // Unknown escape: keep the backslash as typed.
                        sb.Append(c);
                        continue;
                }
            }

            if (c == '%' && i + 1 < format.Length)
            {
                char spec = format[++i];
                switch (spec)
                {
                    case 'x': AppendNumber(sb, sel.X); break;
                    case 'y': AppendNumber(sb, sel.Y); break;
                    case 'w': AppendNumber(sb, sel.Width); break;
                    case 'h': AppendNumber(sb, sel.Height); break;
                    case '%': sb.Append('%'); break;
                    default:
                        // Unknown placeholder: keep it verbatim instead of guessing.
                        sb.Append('%').Append(spec);
                        break;
                }

                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static void AppendNumber(StringBuilder sb, int value) =>
        sb.Append(value.ToString(CultureInfo.InvariantCulture));
}

