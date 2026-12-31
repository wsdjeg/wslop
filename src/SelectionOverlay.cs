// wslop - a slop compatible screen region selector for Windows 11
// Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using static Wslop.NativeMethods;

namespace Wslop;

/// <summary>
/// The screen region selector.
///
/// Two layered, topmost, taskbar-less popup windows cover the whole virtual
/// desktop (every monitor):
///
///   * <b>dim window</b>  - filled with black under a window alpha of
///     <see cref="DimAlpha"/>, so the desktop shows through darkened.  The
///     rectangle currently being selected is re-filled with the colour key,
///     which makes exactly those pixels fully transparent: the selected area is
///     seen at full brightness, live, while dragging.
///
///   * <b>frame window</b> - a colour-keyed (no alpha) window on top of the dim
///     one that draws the selection border and the size label.  Because it is
///     not alpha-blended, the border is fully opaque and stays crisp.
///
/// The frame window is <c>WS_EX_TRANSPARENT</c> so it never receives mouse
/// input; all input goes to the dim window.  Both are topmost tool windows,
/// which is what keeps them out of the taskbar and the Alt+Tab list.
/// </summary>
internal sealed class SelectionOverlay : IDisposable
{
    private const string WindowClassName = "WslopOverlayWindow";

    /// <summary>Dimming strength of the mask, 0..255.</summary>
    private const byte DimAlpha = 140;

    private static readonly uint DimKeyColor = Rgb(0x01, 0x02, 0x03);
    private static readonly uint FrameKeyColor = Rgb(0x05, 0x06, 0x07);

    private static readonly uint AccentColor = Rgb(0x4C, 0xC2, 0xFF);   // #4CC2FF light blue
    private static readonly uint WhiteColor = Rgb(0xFF, 0xFF, 0xFF);
    private static readonly uint LabelBackgroundColor = Rgb(0x1A, 0x1A, 0x1A);

    private const int TimerIdEscapePoll = 1;
    private const int EscapePollIntervalMs = 100;

    // ------------------------------------------------------------ handles

    private IntPtr _dimHwnd;
    private IntPtr _frameHwnd;
    private IntPtr _hInstance;
    private ushort _classAtom;

    private readonly WndProcDelegate _wndProcDelegate;   // must stay alive

    private LowLevelKeyboardProc? _hookProc;
    private IntPtr _hook;

    private IntPtr _crossCursor;

    // ------------------------------------------------------------ geometry

    private RECT _virtualScreen;
    private int _clientWidth;
    private int _clientHeight;

    // ------------------------------------------------------------ gdi objects

    private IntPtr _dimBrush;
    private IntPtr _dimKeyBrush;
    private IntPtr _frameKeyBrush;
    private IntPtr _accentBrush;
    private IntPtr _whiteBrush;
    private IntPtr _labelBackgroundBrush;
    private IntPtr _font;
    private int _fontPixelHeight;
    private IntPtr _measureDc;

    // ------------------------------------------------------------ scaled metrics

    private double _scale = 1.0;
    private int _padX = 8;
    private int _padY = 5;
    private int _gap = 6;
    private int _borderThickness = 2;

    // ------------------------------------------------------------ selection state

    private int _minWidth = 1;
    private int _minHeight = 1;
    private int _baseBorderThickness = 2;
    private bool _noDecorations;

    private bool _dragging;
    private bool _hasRect;
    private POINT _dragStart;
    private POINT _dragCurrent;

    private RECT _selRect;      // in overlay client coordinates
    private RECT _labelRect;    // in overlay client coordinates
    private string _labelText = string.Empty;

    private Selection _selection;
    private bool _finished;
    private bool _cancelled;
    private bool _disposed;

    public SelectionOverlay(CliOptions options)
    {
        _minWidth = Math.Max(1, options.MinWidth);
        _minHeight = Math.Max(1, options.MinHeight);
        _baseBorderThickness = Math.Max(0, options.BorderSize);
        _noDecorations = options.NoDecorations;
        _wndProcDelegate = WndProc;
    }

    /// <summary>True when a region was confirmed with the left button.</summary>
    public bool HasSelection => _finished && !_cancelled;

    /// <summary>True when the user aborted (ESC / right click).</summary>
    public bool WasCancelled => _cancelled;

    /// <summary>The confirmed region, in virtual desktop coordinates.</summary>
    public Selection Result => _selection;

    // ============================================================ lifecycle

    /// <summary>
    /// Shows the selector and pumps messages until the user finishes.
    /// </summary>
    /// <returns>true when a region was selected, false when cancelled.</returns>
    public bool Run()
    {
        _virtualScreen = MonitorLayout.GetVirtualScreen();
        if (_virtualScreen.IsEmpty)
        {
            throw new InvalidOperationException("Windows did not report any display monitor.");
        }

        _clientWidth = _virtualScreen.Width;
        _clientHeight = _virtualScreen.Height;

        CreateGdiResources();
        try
        {
            RegisterWindowClass();
            CreateWindows();
            InstallKeyboardHook();
            StartEscapePollTimer();

            MessageLoop();
        }
        finally
        {
            StopEscapePollTimer();
            UninstallKeyboardHook();
            DestroyWindows();
            UnregisterWindowClass();
        }

        return _finished && !_cancelled;
    }

    private void RegisterWindowClass()
    {
        _hInstance = GetModuleHandleW(null);
        _crossCursor = LoadSystemCursor(IDC_CROSS);

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            cbClsExtra = 0,
            cbWndExtra = 0,
            hInstance = _hInstance,
            hIcon = IntPtr.Zero,
            hCursor = _crossCursor,
            hbrBackground = IntPtr.Zero,
            lpszMenuName = null,
            lpszClassName = WindowClassName,
            hIconSm = IntPtr.Zero,
        };

        _classAtom = RegisterClassExW(ref wc);
        if (_classAtom == 0)
        {
            int err = Marshal.GetLastWin32Error();
            const int ERROR_CLASS_ALREADY_EXISTS = 1410;
            if (err != ERROR_CLASS_ALREADY_EXISTS)
            {
                throw new InvalidOperationException($"RegisterClassExW failed (error {err}).");
            }
        }
    }

    private void UnregisterWindowClass()
    {
        if (_classAtom != 0)
        {
            UnregisterClassW(WindowClassName, _hInstance);
            _classAtom = 0;
        }
    }

    private void CreateWindows()
    {
        // The dim window: owns the input.  WS_EX_NOACTIVATE keeps focus with the
        // window the user came from (terminal / editor), which is what a tool
        // launched from Neovim wants.
        uint dimExStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;

        _dimHwnd = CreateWindowExW(
            dimExStyle,
            WindowClassName,
            "wslop",
            WS_POPUP,
            _virtualScreen.Left,
            _virtualScreen.Top,
            _clientWidth,
            _clientHeight,
            IntPtr.Zero,
            IntPtr.Zero,
            _hInstance,
            IntPtr.Zero);

        if (_dimHwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"CreateWindowExW (dim) failed (error {Marshal.GetLastWin32Error()}).");
        }

        // Colour key + window alpha: key-coloured pixels become fully transparent
        // (the punched-out selection) and everything else is dimmed black.
        if (!SetLayeredWindowAttributes(_dimHwnd, DimKeyColor, DimAlpha, LWA_COLORKEY | LWA_ALPHA))
        {
            // Fall back to a plain colour key if alpha layering is unavailable.
            SetLayeredWindowAttributes(_dimHwnd, DimKeyColor, 0, LWA_COLORKEY);
        }

        // The frame window: drawn on top of the dim one, never takes input.
        // Passing the dim window as the owner keeps it above its owner.
        uint frameExStyle =
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;

        _frameHwnd = CreateWindowExW(
            frameExStyle,
            WindowClassName,
            "wslop-frame",
            WS_POPUP,
            _virtualScreen.Left,
            _virtualScreen.Top,
            _clientWidth,
            _clientHeight,
            _dimHwnd,
            IntPtr.Zero,
            _hInstance,
            IntPtr.Zero);

        if (_frameHwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"CreateWindowExW (frame) failed (error {Marshal.GetLastWin32Error()}).");
        }

        // Colour key only: non-key pixels keep full opacity, so the border and
        // the label are crisp instead of semi-transparent.
        SetLayeredWindowAttributes(_frameHwnd, FrameKeyColor, 0, LWA_COLORKEY);

        ShowWindow(_dimHwnd, SW_SHOWNA);
        ShowWindow(_frameHwnd, SW_SHOWNA);

        SetWindowPos(_dimHwnd, HWND_TOPMOST, _virtualScreen.Left, _virtualScreen.Top,
            _clientWidth, _clientHeight, SWP_NOACTIVATE);
        SetWindowPos(_frameHwnd, HWND_TOPMOST, _virtualScreen.Left, _virtualScreen.Top,
            _clientWidth, _clientHeight, SWP_NOACTIVATE | SWP_NOSIZE);
    }

    private void DestroyWindows()
    {
        if (_frameHwnd != IntPtr.Zero)
        {
            DestroyWindow(_frameHwnd);
            _frameHwnd = IntPtr.Zero;
        }

        if (_dimHwnd != IntPtr.Zero)
        {
            DestroyWindow(_dimHwnd);
            _dimHwnd = IntPtr.Zero;
        }
    }

    private void CreateGdiResources()
    {
        _dimBrush = CreateSolidBrush(Rgb(0x00, 0x00, 0x00));
        _dimKeyBrush = CreateSolidBrush(DimKeyColor);
        _frameKeyBrush = CreateSolidBrush(FrameKeyColor);
        _accentBrush = CreateSolidBrush(AccentColor);
        _whiteBrush = CreateSolidBrush(WhiteColor);
        _labelBackgroundBrush = CreateSolidBrush(LabelBackgroundColor);

        _measureDc = CreateCompatibleDC(IntPtr.Zero);

        _scale = 1.0;
        EnsureFont();
        ApplyScaledMetrics();
    }

    private void EnsureFont()
    {
        int height = (int)Math.Round(13 * _scale);
        if (height < 11)
        {
            height = 11;
        }

        if (_font != IntPtr.Zero && height == _fontPixelHeight)
        {
            return;
        }

        IntPtr newFont = CreateFontW(
            -height, 0, 0, 0, FW_SEMIBOLD,
            0, 0, 0,
            DEFAULT_CHARSET, 0, 0, ANTIALIASED_QUALITY,
            0, "Segoe UI");

        if (newFont == IntPtr.Zero)
        {
            return;
        }

        if (_font != IntPtr.Zero)
        {
            DeleteObject(_font);
        }

        _font = newFont;
        _fontPixelHeight = height;
    }

    private void ApplyScaledMetrics()
    {
        _padX = (int)Math.Round(8 * _scale);
        _padY = (int)Math.Round(5 * _scale);
        _gap = (int)Math.Round(6 * _scale);
        _borderThickness = Math.Max(0, (int)Math.Round(_baseBorderThickness * _scale));
    }

    // ============================================================ keyboard

    private void InstallKeyboardHook()
    {
        // The overlay is never activated, so it can never receive WM_KEYDOWN for
        // ESC.  A low level hook sees the key regardless of which window has
        // focus, and posts the cancel message to the overlay.
        _hookProc = LowLevelKeyboardHook;
        _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _hookProc!, GetModuleHandleW(null), 0);
    }

    private void UninstallKeyboardHook()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        _hookProc = null;
    }

    private void StartEscapePollTimer()
    {
        if (_dimHwnd != IntPtr.Zero)
        {
            SetTimer(_dimHwnd, new UIntPtr((uint)TimerIdEscapePoll), EscapePollIntervalMs, IntPtr.Zero);
        }
    }

    private void StopEscapePollTimer()
    {
        if (_dimHwnd != IntPtr.Zero)
        {
            KillTimer(_dimHwnd, new UIntPtr((uint)TimerIdEscapePoll));
        }
    }

    private IntPtr LowLevelKeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 &&
            (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN) &&
            _dimHwnd != IntPtr.Zero && !_finished)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (info.vkCode == VK_ESCAPE)
            {
                // Never do real work inside a hook: post and swallow the key.
                PostMessageW(_dimHwnd, WM_APP_CANCEL, IntPtr.Zero, IntPtr.Zero);
                return new IntPtr(1);
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    // ============================================================ message loop

    private void MessageLoop()
    {
        while (true)
        {
            int result = GetMessageW(out MSG msg, IntPtr.Zero, 0, 0);
            if (result <= 0)
            {
                break;
            }

            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    // ============================================================ wndproc

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return new IntPtr(1);              // painted in WM_PAINT

            case WM_SETCURSOR:
                SetCursor(_crossCursor);
                return new IntPtr(1);

            case WM_PAINT:
                if (hWnd == _dimHwnd)
                {
                    PaintDimWindow(hWnd);
                }
                else if (hWnd == _frameHwnd)
                {
                    PaintFrameWindow(hWnd);
                }
                else
                {
                    break;
                }
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                OnLeftButtonDown();
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                OnMouseMove();
                return IntPtr.Zero;

            case WM_LBUTTONUP:
                OnLeftButtonUp();
                return IntPtr.Zero;

            case WM_RBUTTONDOWN:
                Cancel();
                return IntPtr.Zero;

            case WM_CAPTURECHANGED:
                if (_dragging)
                {
                    _dragging = false;
                    ClearSelection();
                }
                return IntPtr.Zero;

            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                if ((int)wParam == VK_ESCAPE)
                {
                    Cancel();
                    return IntPtr.Zero;
                }
                break;

            case WM_TIMER:
                // Safety net for the case where the low level hook could not be
                // installed: poll ESC instead.
                if (_hook == IntPtr.Zero && !_finished && (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0)
                {
                    Cancel();
                }
                return IntPtr.Zero;

            case WM_DPICHANGED:
                // The overlay always spans the whole virtual screen in physical
                // pixels; letting DefWindowProc apply the suggested rectangle
                // could shrink it, so swallow the message and repaint instead.
                InvalidateRect(hWnd, IntPtr.Zero, false);
                return IntPtr.Zero;

            case WM_APP_CANCEL:
                Cancel();
                return IntPtr.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    // ============================================================ input handling

    /// <summary>
    /// Cursor position in overlay client coordinates.  The overlay window sits
    /// on the virtual screen origin and is 1:1 with physical pixels (per-monitor
    /// DPI aware), so client coordinates map directly onto the virtual desktop.
    /// </summary>
    private POINT GetClientCursor()
    {
        GetCursorPos(out POINT p);
        if (_dimHwnd != IntPtr.Zero && ScreenToClient(_dimHwnd, ref p))
        {
            return p;
        }

        return new POINT(p.X - _virtualScreen.Left, p.Y - _virtualScreen.Top);
    }

    private void OnLeftButtonDown()
    {
        if (_finished)
        {
            return;
        }

        POINT p = GetClientCursor();
        _dragging = true;
        _dragStart = p;
        _dragCurrent = p;

        SetCapture(_dimHwnd);
        ClearSelection();
    }

    private void OnMouseMove()
    {
        if (!_dragging)
        {
            return;
        }

        POINT p = GetClientCursor();
        if (p.X == _dragCurrent.X && p.Y == _dragCurrent.Y)
        {
            return;
        }

        _dragCurrent = p;
        UpdateSelectionRect();
    }

    private void OnLeftButtonUp()
    {
        if (!_dragging)
        {
            return;
        }

        POINT p = GetClientCursor();
        _dragCurrent = p;
        _dragging = false;

        if (GetCapture() == _dimHwnd)
        {
            ReleaseCapture();
        }

        UpdateSelectionRect();

        if (_selection.Width >= _minWidth && _selection.Height >= _minHeight)
        {
            _finished = true;
            PostQuitMessage(0);
        }
        else
        {
            // A click without a real drag is not a selection: stay in selection
            // mode so the user can simply try again.
            ClearSelection();
        }
    }

    private void UpdateSelectionRect()
    {
        RECT oldDirty = CurrentDirtyRect();

        int left = Math.Clamp(Math.Min(_dragStart.X, _dragCurrent.X), 0, _clientWidth);
        int top = Math.Clamp(Math.Min(_dragStart.Y, _dragCurrent.Y), 0, _clientHeight);
        int right = Math.Clamp(Math.Max(_dragStart.X, _dragCurrent.X), 0, _clientWidth);
        int bottom = Math.Clamp(Math.Max(_dragStart.Y, _dragCurrent.Y), 0, _clientHeight);

        _selRect = new RECT(left, top, right, bottom);
        _hasRect = _selRect.Width > 0 && _selRect.Height > 0;

        // Virtual desktop coordinates: add the (possibly negative) origin.
        _selection = new Selection(
            _selRect.Left + _virtualScreen.Left,
            _selRect.Top + _virtualScreen.Top,
            _selRect.Width,
            _selRect.Height);

        UpdateScaleForSelection();
        UpdateLabel();

        InvalidateDirty(RECT.Union(oldDirty, CurrentDirtyRect()));
    }

    private void ClearSelection()
    {
        RECT oldDirty = CurrentDirtyRect();

        _hasRect = false;
        _selRect = default;
        _labelRect = default;
        _labelText = string.Empty;

        InvalidateDirty(RECT.Union(oldDirty, CurrentDirtyRect()));
    }

    private void Cancel()
    {
        if (_finished)
        {
            return;
        }

        _dragging = false;
        _finished = true;
        _cancelled = true;

        if (GetCapture() == _dimHwnd)
        {
            ReleaseCapture();
        }

        PostQuitMessage(1);
    }

    // ============================================================ layout

    private void UpdateScaleForSelection()
    {
        if (!_hasRect)
        {
            return;
        }

        int screenX = _selection.X + _selection.Width / 2;
        int screenY = _selection.Y + _selection.Height / 2;

        uint dpi = MonitorLayout.GetDpiAt(screenX, screenY);
        double scale = dpi / 96.0;
        if (scale < 1.0)
        {
            scale = 1.0;
        }

        if (Math.Abs(scale - _scale) > 0.01)
        {
            _scale = scale;
            ApplyScaledMetrics();
            EnsureFont();
        }
    }

    private void UpdateLabel()
    {
        if (!_hasRect)
        {
            _labelText = string.Empty;
            _labelRect = default;
            return;
        }

        _labelText = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"X:{_selection.X}  Y:{_selection.Y}  W:{_selection.Width}  H:{_selection.Height}");

        // Measure with the same font the label is drawn with.
        int textWidth;
        int textHeight;
        if (_measureDc != IntPtr.Zero)
        {
            IntPtr oldFont = SelectObject(_measureDc, _font);
            GetTextExtentPoint32W(_measureDc, _labelText, _labelText.Length, out SIZE size);
            if (oldFont != IntPtr.Zero)
            {
                SelectObject(_measureDc, oldFont);
            }

            textWidth = size.Width;
            textHeight = size.Height;
        }
        else
        {
            // Fallback estimate if the measuring DC could not be created.
            textWidth = (int)Math.Ceiling(_labelText.Length * _fontPixelHeight * 0.62);
            textHeight = _fontPixelHeight;
        }

        int boxWidth = textWidth + _padX * 2;
        int boxHeight = textHeight + _padY * 2;

        // Above the selection, or inside it when there is no room.
        int boxLeft = _selRect.Left;
        int boxTop = _selRect.Top - boxHeight - _gap;
        if (boxTop < 0)
        {
            boxTop = _selRect.Top + _gap;
        }

        if (boxLeft + boxWidth > _clientWidth)
        {
            boxLeft = _clientWidth - boxWidth;
        }

        if (boxLeft < 0)
        {
            boxLeft = 0;
        }

        if (boxTop + boxHeight > _clientHeight)
        {
            boxTop = Math.Max(0, _clientHeight - boxHeight);
        }

        _labelRect = new RECT(boxLeft, boxTop, boxLeft + boxWidth, boxTop + boxHeight);
    }

    /// <summary>Bounding box of everything that has to be repainted.</summary>
    private RECT CurrentDirtyRect()
    {
        RECT dirty = default;

        if (_hasRect)
        {
            dirty = RECT.Union(dirty, _selRect);
        }

        if (!_labelRect.IsEmpty)
        {
            dirty = RECT.Union(dirty, _labelRect);
        }

        if (dirty.IsEmpty)
        {
            return dirty;
        }

        dirty = dirty.Inflate(_borderThickness + 2, _borderThickness + 2);

        // Clamp to the client area.
        return new RECT(
            Math.Max(0, dirty.Left),
            Math.Max(0, dirty.Top),
            Math.Min(_clientWidth, dirty.Right),
            Math.Min(_clientHeight, dirty.Bottom));
    }

    private void InvalidateDirty(RECT dirty)
    {
        if (dirty.IsEmpty)
        {
            return;
        }

        // Inflate defensively: the border and the label sit just outside the
        // rectangles we track.
        RECT r = dirty.Inflate(_borderThickness + 4, _borderThickness + 4);
        r = new RECT(
            Math.Max(0, r.Left),
            Math.Max(0, r.Top),
            Math.Min(_clientWidth, r.Right),
            Math.Min(_clientHeight, r.Bottom));

        if (_dimHwnd != IntPtr.Zero)
        {
            InvalidateRect(_dimHwnd, ref r, false);
        }

        if (_frameHwnd != IntPtr.Zero)
        {
            InvalidateRect(_frameHwnd, ref r, false);
        }
    }

    // ============================================================ painting

    private void PaintDimWindow(IntPtr hWnd)
    {
        IntPtr hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
        try
        {
            // GDI honours the paint clip region, so filling the whole client
            // only touches the invalidated part.
            RECT all = new(0, 0, _clientWidth, _clientHeight);
            FillRect(hdc, ref all, _dimBrush);

            if (_hasRect)
            {
                // Re-fill the selection with the colour key: those pixels become
                // fully transparent, showing the real desktop un-dimmed.
                RECT hole = _selRect;
                FillRect(hdc, ref hole, _dimKeyBrush);
            }
        }
        finally
        {
            EndPaint(hWnd, ref ps);
        }
    }

    private void PaintFrameWindow(IntPtr hWnd)
    {
        IntPtr hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
        try
        {
            // Clear the invalidated area to the colour key (i.e. transparent).
            RECT clear = ps.rcPaint;
            if (!clear.IsEmpty)
            {
                FillRect(hdc, ref clear, _frameKeyBrush);
            }

            if (!_hasRect)
            {
                return;
            }

            DrawSelectionBorder(hdc);
            DrawLabel(hdc);
        }
        finally
        {
            EndPaint(hWnd, ref ps);
        }
    }

    private void DrawSelectionBorder(IntPtr hdc)
    {
        RECT rect = _selRect;
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        int t = Math.Min(_borderThickness, Math.Max(1, Math.Min(rect.Width, rect.Height) / 2));

        // Opaque accent frame, drawn just inside the selection so that the
        // reported rectangle is exactly what the user sees.
        DrawRectOutline(hdc, rect, _accentBrush, t);

        // 1px white inner line keeps the border readable over bright content.
        if (!_noDecorations)
        {
            RECT inner = rect.Inflate(-t, -t);
            if (inner.Width > 2 && inner.Height > 2)
            {
                DrawRectOutline(hdc, inner, _whiteBrush, 1);
            }
        }
    }

    private static void DrawRectOutline(IntPtr hdc, RECT rect, IntPtr brush, int thickness)
    {
        // top
        RECT r = new(rect.Left, rect.Top, rect.Right, rect.Top + thickness);
        FillRect(hdc, ref r, brush);

        // bottom
        r = new RECT(rect.Left, rect.Bottom - thickness, rect.Right, rect.Bottom);
        FillRect(hdc, ref r, brush);

        // left
        r = new RECT(rect.Left, rect.Top + thickness, rect.Left + thickness, rect.Bottom - thickness);
        FillRect(hdc, ref r, brush);

        // right
        r = new RECT(rect.Right - thickness, rect.Top + thickness, rect.Right, rect.Bottom - thickness);
        FillRect(hdc, ref r, brush);
    }

    private void DrawLabel(IntPtr hdc)
    {
        // --nodecorations: keep the mask and the frame, drop the text label.
        if (_noDecorations || _labelRect.IsEmpty || _labelText.Length == 0)
        {
            return;
        }

        RECT box = _labelRect;
        FillRect(hdc, ref box, _labelBackgroundBrush);
        DrawRectOutline(hdc, box, _accentBrush, 1);

        IntPtr oldFont = SelectObject(hdc, _font);
        try
        {
            SetBkMode(hdc, TRANSPARENT);
            SetTextColor(hdc, WhiteColor);

            RECT textRect = new(box.Left + _padX, box.Top, box.Right - _padX, box.Bottom);
            DrawTextW(hdc, _labelText, _labelText.Length, ref textRect,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
        }
        finally
        {
            if (oldFont != IntPtr.Zero)
            {
                SelectObject(hdc, oldFont);
            }
        }
    }

    // ============================================================ cleanup

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        SafeDelete(ref _dimBrush);
        SafeDelete(ref _dimKeyBrush);
        SafeDelete(ref _frameKeyBrush);
        SafeDelete(ref _accentBrush);
        SafeDelete(ref _whiteBrush);
        SafeDelete(ref _labelBackgroundBrush);
        SafeDelete(ref _font);

        if (_measureDc != IntPtr.Zero)
        {
            DeleteDC(_measureDc);
            _measureDc = IntPtr.Zero;
        }
    }

    private static void SafeDelete(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            DeleteObject(handle);
            handle = IntPtr.Zero;
        }
    }
}

