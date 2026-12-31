// wslop - a slop compatible screen region selector for Windows 11
// Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using static Wslop.NativeMethods;

namespace Wslop;

/// <summary>One physical monitor, in physical (DPI aware) pixels.</summary>
internal readonly record struct MonitorInfo(
    IntPtr Handle,
    string DeviceName,
    RECT Bounds,
    RECT WorkArea,
    bool IsPrimary,
    uint Dpi)
{
    public double ScaleFactor => Dpi / 96.0;
}

/// <summary>
/// Monitor geometry helpers.  All coordinates are physical pixels in the
/// Windows virtual desktop space, which is the only coordinate space that makes
/// sense for a screen region selector on a mixed-DPI multi-monitor setup.
/// </summary>
internal static class MonitorLayout
{
    // The enumeration callback is a plain static method (a lambda cannot have a
    // `ref` parameter), so the results are collected here while EnumDisplayMonitors
    // runs synchronously on this thread.
    [ThreadStatic]
    private static List<MonitorInfo>? _collector;

    private static bool CollectMonitor(IntPtr hMonitor, IntPtr hdc, ref RECT lprcMonitor, IntPtr dwData)
    {
        var info = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
        if (GetMonitorInfoW(hMonitor, ref info))
        {
            _collector?.Add(new MonitorInfo(
                hMonitor,
                info.szDevice ?? string.Empty,
                info.rcMonitor,
                info.rcWork,
                (info.dwFlags & MONITORINFOF_PRIMARY) != 0,
                GetDpi(hMonitor)));
        }

        return true; // keep enumerating
    }

    private static readonly MonitorEnumProc MonitorEnumCallback = CollectMonitor;

    public static IReadOnlyList<MonitorInfo> EnumerateMonitors()
    {
        var monitors = new List<MonitorInfo>(4);
        List<MonitorInfo>? previous = _collector;
        _collector = monitors;

        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, MonitorEnumCallback, IntPtr.Zero);
            GC.KeepAlive(MonitorEnumCallback);
        }
        finally
        {
            _collector = previous;
        }

        return monitors;
    }

    /// <summary>
    /// Bounding box of every monitor - the "virtual screen".  Left/Top are
    /// negative whenever a monitor sits left of or above the primary one, which
    /// is exactly the coordinate space wslop reports.
    /// </summary>
    public static RECT GetVirtualScreen()
    {
        RECT box = default;

        foreach (MonitorInfo monitor in EnumerateMonitors())
        {
            box = RECT.Union(box, monitor.Bounds);
        }

        if (!box.IsEmpty)
        {
            return box;
        }

        // Fallback: should not normally be needed, but never fail on a machine
        // that reports odd monitor data.
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);

        return w > 0 && h > 0 ? new RECT(x, y, x + w, y + h) : default;
    }

    /// <summary>Effective DPI of a monitor, or 96 when it cannot be queried.</summary>
    public static uint GetDpi(IntPtr hMonitor)
    {
        if (hMonitor != IntPtr.Zero)
        {
            try
            {
                if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
                {
                    return dpiX;
                }
            }
            catch (DllNotFoundException)
            {
                // shcore.dll is missing (pre Windows 8.1): treat as 100 %.
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        return 96;
    }

    /// <summary>Effective DPI of the monitor closest to a virtual-screen point.</summary>
    public static uint GetDpiAt(int virtualX, int virtualY)
    {
        IntPtr hMonitor = MonitorFromPoint(new POINT(virtualX, virtualY), MONITOR_DEFAULTTONEAREST);
        return GetDpi(hMonitor);
    }
}

