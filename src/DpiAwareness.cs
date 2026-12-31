// wslop - a slop compatible screen region selector for Windows 11
// Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
// SPDX-License-Identifier: GPL-3.0-or-later

using static Wslop.NativeMethods;

namespace Wslop;

/// <summary>
/// Makes sure the process really is per-monitor DPI aware before any window
/// exists.  The application manifest already declares
/// <c>PerMonitorV2</c>; this is a belt-and-braces fallback for the (rare) case
/// where the manifest was stripped or an older loader ignored it.
/// </summary>
internal static class DpiAwareness
{
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE = new(-3);

    public static void TryEnablePerMonitorV2()
    {
        try
        {
            if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
            {
                // Fails with ERROR_ACCESS_DENIED when the manifest already
                // applied it, which is the normal path.
                SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE);
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Pre Windows 10 1703: nothing sensible to do.
        }
        catch (DllNotFoundException)
        {
        }
    }
}

