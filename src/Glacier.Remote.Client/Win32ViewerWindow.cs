using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Glacier.Remote.Protocol.Wire;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.BI;
using static TerraFX.Interop.Windows.CS;
using static TerraFX.Interop.Windows.IDC;
using static TerraFX.Interop.Windows.SW;
using static TerraFX.Interop.Windows.WM;
using static TerraFX.Interop.Windows.WS;
using static TerraFX.Interop.Windows.Windows;

namespace Glacier.Remote.Client;

/// <summary>
/// Lightweight Win32 viewer window using TerraFX.Interop.Windows.
/// Renders decoded BGRA32 frames via top-down StretchDIBits and forwards normalized mouse + scan-code keyboard events.
/// </summary>
[SupportedOSPlatform("windows6.2")]
internal sealed unsafe class Win32ViewerWindow : IDisposable
{
    private const uint WM_APP_FRAME_READY = 0x8001;
    private const uint WM_APP_UPDATE_TITLE = 0x8002;
    private const uint WM_APP_UPDATE_CURSOR = 0x8003;
    private const uint WM_APP_MONITOR_CHANGED = 0x8004;
    private const int ToolbarHeight = 34;
    private const int HTCLIENT = 1;
    private const int HALFTONE = 4;
    private const uint SRCCOPY = 0x00CC0020;

    private readonly record struct ToolbarButton(RECT Bounds, string Label, int ActionId, int Param);

    private static Win32ViewerWindow? s_instance;

    private readonly object _frameLock = new();
    private readonly ManualResetEventSlim _rendererReady = new(false);
    private int _videoWidth;
    private int _videoHeight;
    private readonly bool _viewOnly;
    private int _monitorCount;
    private int _activeMonitorIndex;
    private bool _isFullscreen;
    private RECT _savedWindowRect;
    private int _savedWindowStyle;
    private readonly List<ToolbarButton> _toolbarButtons = [];
    private byte[]? _gdiPresentBuffer;
    private D3D11SwapChainRenderer? _d3dRenderer;
    private byte[]? _pendingCursorPacket;
    private HCURSOR _remoteCursor;
    private bool _hasFrame;
    private HWND _hwnd;
    private HWND _videoHwnd;
    private string _pendingTitle = "Glacier.Remote";
    private string _toolbarTelemetry = "";
    private bool _disposed;

    public string RendererName => _d3dRenderer is { } r
        ? (r.AllowTearing ? "D3D11-Tearing" : "D3D11")
        : "GDI";

    public D3D11SwapChainRenderer? WaitForRenderer(CancellationToken ct)
    {
        try
        {
            _rendererReady.Wait(ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        return Volatile.Read(ref _d3dRenderer);
    }

    public event Action<MouseMovePayload>? OnMouseMove;
    public event Action<MouseButtonPayload>? OnMouseButton;
    public event Action<MouseWheelPayload>? OnMouseWheel;
    public event Action<KeyEventPayload>? OnKeyEvent;
    public event Action<byte>? OnSwitchMonitor;
    public event Action? OnRequestIdr;
    public event Action? OnClosed;

    public Win32ViewerWindow(int videoWidth, int videoHeight, bool viewOnly, string initialTitle, int monitorCount = 1, int activeMonitorIndex = 0)
    {
        _videoWidth = videoWidth;
        _videoHeight = videoHeight;
        _viewOnly = viewOnly;
        _pendingTitle = initialTitle;
        _monitorCount = Math.Max(1, monitorCount);
        _activeMonitorIndex = Math.Clamp(activeMonitorIndex, 0, _monitorCount - 1);
        s_instance = this;
    }

    public void NotifyMonitorSwitched(int activeIndex, int monitorCount, int newWidth, int newHeight)
    {
        if (newWidth <= 0 || newHeight <= 0 || newWidth > 16384 || newHeight > 16384)
        {
            return;
        }
        long bytes64 = (long)newWidth * newHeight * 4L;
        if (bytes64 > Array.MaxLength)
        {
            return;
        }
        _activeMonitorIndex = activeIndex;
        _monitorCount = Math.Max(1, monitorCount);
        lock (_frameLock)
        {
            _videoWidth = newWidth;
            _videoHeight = newHeight;
            _gdiPresentBuffer = new byte[(int)bytes64];
            _hasFrame = false;
        }
        Volatile.Read(ref _d3dRenderer)?.UpdateVideoSize(newWidth, newHeight);
        if (_hwnd != HWND.NULL)
        {
            PostMessageW(_hwnd, WM_APP_MONITOR_CHANGED, 0, 0);
        }
    }

    public void UpdateTelemetry(string summary)
    {
        Volatile.Write(ref _toolbarTelemetry, summary);
        if (_hwnd != HWND.NULL)
        {
            var rc = new RECT { left = 0, top = 0, right = 4096, bottom = ToolbarHeight };
            InvalidateRect(_hwnd, &rc, FALSE);
        }
    }

    public void UpdateFrame(ReadOnlySpan<byte> bgraFrame)
    {
        var d3d = Volatile.Read(ref _d3dRenderer);
        if (d3d is not null)
        {
            d3d.PresentBgraFrame(bgraFrame);
            return;
        }

        lock (_frameLock)
        {
            if (_gdiPresentBuffer is null)
            {
                if (_videoWidth <= 0 || _videoHeight <= 0 || _videoWidth > 16384 || _videoHeight > 16384)
                {
                    return;
                }
                long bytes64 = checked((long)_videoWidth * _videoHeight * 4L);
                if (bytes64 > Array.MaxLength)
                {
                    return;
                }
                _gdiPresentBuffer = new byte[(int)bytes64];
            }
            if (bgraFrame.Length >= _gdiPresentBuffer.Length)
            {
                bgraFrame.Slice(0, _gdiPresentBuffer.Length).CopyTo(_gdiPresentBuffer);
                _hasFrame = true;
            }
        }

        if (_hwnd != HWND.NULL)
        {
            PostMessageW(_hwnd, WM_APP_FRAME_READY, 0, 0);
        }
    }

    public void UpdateTitle(string title)
    {
        Volatile.Write(ref _pendingTitle, title);
        if (_hwnd != HWND.NULL)
        {
            PostMessageW(_hwnd, WM_APP_UPDATE_TITLE, 0, 0);
        }
    }

    /// <summary>
    /// Updates the native Win32 hardware cursor from a remote DXGI CursorShape packet (0 ms pointer lag).
    /// </summary>
    public void UpdateRemoteCursor(ReadOnlySpan<byte> cursorPacket)
    {
        if (cursorPacket.Length < Unsafe.SizeOf<CursorShapeHeader>()) return;
        byte[] copy = cursorPacket.ToArray();

        // Also upload BGRA pixels to D3D11 GPU cursor overlay when in view-only mode
        if (_viewOnly && Volatile.Read(ref _d3dRenderer) is { } d3d)
        {
            UploadCursorToGpuOverlay(d3d, copy);
        }

        Interlocked.Exchange(ref _pendingCursorPacket, copy);
        if (_hwnd != HWND.NULL)
        {
            PostMessageW(_hwnd, WM_APP_UPDATE_CURSOR, 0, 0);
        }
    }

    public void UpdateRemoteCursorPosition(in CursorPositionPayload pos)
    {
        Volatile.Read(ref _d3dRenderer)?.UpdateCursorOverlayPosition(pos.X, pos.Y, pos.Visible != 0);
    }

    public void RequestClose()
    {
        if (_hwnd != HWND.NULL)
        {
            PostMessageW(_hwnd, WM_CLOSE, 0, 0);
        }
    }

    public void RunMessageLoop()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
        {
            SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        HMODULE hInstance = GetModuleHandleW(null);
        const string className = "GlacierRemoteViewerClass";

        fixed (char* pClassName = className)
        fixed (char* pTitle = _pendingTitle)
        {
            // Load embedded Win32 application icon (resource ID 32512) for title bar & taskbar
            HICON appIcon = LoadIconW(hInstance, (char*)32512);
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = CS_HREDRAW | CS_VREDRAW,
                lpfnWndProc = &WndProcStatic,
                hInstance = hInstance,
                hIcon = appIcon,
                hIconSm = appIcon,
                hCursor = LoadCursorW(HINSTANCE.NULL, IDC_ARROW),
                lpszClassName = pClassName
            };

            RegisterClassExW(&wc);

            int initWidth = Math.Min(_videoWidth, 1280);
            int initHeight = Math.Min(_videoHeight, 720);

            _hwnd = CreateWindowExW(
                0,
                pClassName,
                pTitle,
                WS_OVERLAPPEDWINDOW | WS_VISIBLE,
                CW_USEDEFAULT,
                CW_USEDEFAULT,
                initWidth,
                initHeight,
                HWND.NULL,
                HMENU.NULL,
                hInstance,
                null);

            if (_hwnd == HWND.NULL)
            {
                throw new InvalidOperationException($"CreateWindowExW failed (err={Marshal.GetLastWin32Error()}).");
            }

            ShowWindow(_hwnd, SW_SHOW);
            UpdateWindow(_hwnd);

            // Create child video viewport HWND below the 34px RustDesk-style toolbar
            RECT rc;
            GetClientRect(_hwnd, &rc);
            int cw = Math.Max(1, rc.right - rc.left);
            int ch = Math.Max(1, (rc.bottom - rc.top) - ToolbarHeight);

            const string videoClassName = "GlacierRemoteVideoViewportClass";
            fixed (char* pVideoClass = videoClassName)
            {
                var vwc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    style = CS_HREDRAW | CS_VREDRAW,
                    lpfnWndProc = &VideoWndProcStatic,
                    hInstance = hInstance,
                    hCursor = LoadCursorW(HINSTANCE.NULL, IDC_ARROW),
                    lpszClassName = pVideoClass
                };
                RegisterClassExW(&vwc);

                _videoHwnd = CreateWindowExW(
                    0,
                    pVideoClass,
                    null,
                    WS_CHILD | WS_VISIBLE,
                    0,
                    ToolbarHeight,
                    cw,
                    ch,
                    _hwnd,
                    HMENU.NULL,
                    hInstance,
                    null);
            }

            if (OperatingSystem.IsWindowsVersionAtLeast(6, 2) && _videoHwnd != HWND.NULL)
            {
                try
                {
                    var renderer = new D3D11SwapChainRenderer(_videoHwnd, _videoWidth, _videoHeight, cw, ch, showCursorOverlay: _viewOnly);
                    Volatile.Write(ref _d3dRenderer, renderer);
                    Console.WriteLine($"[Client] Renderer: {RendererName} ({cw}x{ch} swapchain)");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Client] D3D11 SwapChain unavailable ({ex.Message}); falling back to GDI StretchDIBits.");
                }
                finally
                {
                    _rendererReady.Set();
                }
            }
            else
            {
                _rendererReady.Set();
            }
        }

        MSG msg;
        while (GetMessageW(&msg, HWND.NULL, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }

    [UnmanagedCallersOnly]
    private static LRESULT WndProcStatic(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        var inst = s_instance;
        if (inst is not null)
        {
            return inst.WndProc(hwnd, msg, wParam, lParam);
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [UnmanagedCallersOnly]
    private static LRESULT VideoWndProcStatic(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        var inst = s_instance;
        if (inst is not null)
        {
            return inst.VideoWndProc(hwnd, msg, wParam, lParam);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private LRESULT VideoWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return 1;

            case WM_SETCURSOR:
                if (((int)(lParam & 0xFFFF)) == HTCLIENT && _remoteCursor != HCURSOR.NULL)
                {
                    SetCursor(_remoteCursor);
                    return 1;
                }
                break;

            case WM_PAINT:
                var d3d = Volatile.Read(ref _d3dRenderer);
                if (d3d is not null)
                {
                    ValidateRect(hwnd, null);
                    d3d.RedrawLastFrame();
                }
                else
                {
                    PaintFrameGdi(hwnd);
                }
                return 0;

            case WM_MOUSEMOVE when !_viewOnly:
                HandleMouseMove(hwnd, lParam);
                return 0;
            case WM_LBUTTONDOWN when !_viewOnly:
                SetFocus(_hwnd);
                HandleMouseButton(hwnd, lParam, MouseButtonId.Left, true);
                return 0;
            case WM_LBUTTONUP when !_viewOnly:
                HandleMouseButton(hwnd, lParam, MouseButtonId.Left, false);
                return 0;
            case WM_RBUTTONDOWN when !_viewOnly:
                SetFocus(_hwnd);
                HandleMouseButton(hwnd, lParam, MouseButtonId.Right, true);
                return 0;
            case WM_RBUTTONUP when !_viewOnly:
                HandleMouseButton(hwnd, lParam, MouseButtonId.Right, false);
                return 0;
            case WM_MBUTTONDOWN when !_viewOnly:
                HandleMouseButton(hwnd, lParam, MouseButtonId.Middle, true);
                return 0;
            case WM_MBUTTONUP when !_viewOnly:
                HandleMouseButton(hwnd, lParam, MouseButtonId.Middle, false);
                return 0;
            case WM_MOUSEWHEEL when !_viewOnly:
                short wheelY = unchecked((short)((wParam >> 16) & 0xFFFF));
                OnMouseWheel?.Invoke(new MouseWheelPayload { DeltaX = 0, DeltaY = wheelY });
                return 0;
            case WM_MOUSEHWHEEL when !_viewOnly:
                short wheelX = unchecked((short)((wParam >> 16) & 0xFFFF));
                OnMouseWheel?.Invoke(new MouseWheelPayload { DeltaX = wheelX, DeltaY = 0 });
                return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return 1;

            case WM_APP_FRAME_READY:
                if (_videoHwnd != HWND.NULL) InvalidateRect(_videoHwnd, null, FALSE);
                return 0;

            case WM_APP_UPDATE_TITLE:
                string title = Volatile.Read(ref _pendingTitle);
                fixed (char* pTitle = title)
                {
                    SetWindowTextW(hwnd, pTitle);
                }
                return 0;

            case WM_APP_UPDATE_CURSOR:
                ApplyPendingCursor();
                return 0;

            case WM_APP_MONITOR_CHANGED:
                InvalidateRect(hwnd, null, FALSE);
                return 0;

            case WM_SIZE:
                int newW = (int)(lParam & 0xFFFF);
                int newH = (int)((lParam >> 16) & 0xFFFF);
                int videoH = Math.Max(1, newH - ToolbarHeight);
                if (_videoHwnd != HWND.NULL)
                {
                    MoveWindow(_videoHwnd, 0, ToolbarHeight, Math.Max(1, newW), videoH, FALSE);
                }
                Volatile.Read(ref _d3dRenderer)?.Resize(Math.Max(1, newW), videoH);
                InvalidateRect(hwnd, null, FALSE);
                return 0;

            case WM_PAINT:
                PaintToolbar(hwnd);
                return 0;

            case WM_LBUTTONDOWN:
                int clickX = unchecked((short)(lParam & 0xFFFF));
                int clickY = unchecked((short)((lParam >> 16) & 0xFFFF));
                if (clickY < ToolbarHeight)
                {
                    HandleToolbarClick(clickX, clickY);
                }
                return 0;

            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                if (wParam == 0x7A /* VK_F11 */)
                {
                    ToggleFullscreen();
                    return 0;
                }
                if (!_viewOnly) HandleKey(lParam, isDown: true);
                return 0;

            case WM_KEYUP:
            case WM_SYSKEYUP:
                if (wParam == 0x7A) return 0;
                if (!_viewOnly) HandleKey(lParam, isDown: false);
                return 0;

            case WM_DESTROY:
                if (_remoteCursor != HCURSOR.NULL)
                {
                    DestroyIcon((HICON)_remoteCursor);
                    _remoteCursor = HCURSOR.NULL;
                }
                var renderer = Interlocked.Exchange(ref _d3dRenderer, null);
                renderer?.Dispose();
                _videoHwnd = HWND.NULL;
                _hwnd = HWND.NULL;
                OnClosed?.Invoke();
                PostQuitMessage(0);
                return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void PaintToolbar(HWND hwnd)
    {
        PAINTSTRUCT ps;
        HDC hdc = BeginPaint(hwnd, &ps);
        try
        {
            RECT rc;
            GetClientRect(hwnd, &rc);
            int width = rc.right - rc.left;
            if (width <= 0) return;

            // Dark Glacier toolbar background (#0F172A -> RGB(15, 23, 42) -> COLORREF 0x002A170F)
            var barRect = new RECT { left = 0, top = 0, right = width, bottom = ToolbarHeight };
            HBRUSH bgBrush = CreateSolidBrush(0x002A170F);
            FillRect(hdc, &barRect, bgBrush);
            DeleteObject(bgBrush);

            // Subtle bottom divider (#1E293B -> 0x003B291E)
            var lineRect = new RECT { left = 0, top = ToolbarHeight - 1, right = width, bottom = ToolbarHeight };
            HBRUSH lineBrush = CreateSolidBrush(0x003B291E);
            FillRect(hdc, &lineRect, lineBrush);
            DeleteObject(lineBrush);

            SetBkMode(hdc, 1 /* TRANSPARENT */);
            HFONT font = CreateFontW(-13, 0, 0, 0, 600, 0, 0, 0, 0, 0, 0, 5 /* CLEARTYPE_QUALITY */, 0, null);
            HGDIOBJ oldFont = SelectObject(hdc, font);

            _toolbarButtons.Clear();
            int x = 10;

            // Monitor buttons: Screen 1, Screen 2, ...
            int monCount = Math.Max(1, _monitorCount);
            for (int i = 0; i < monCount; i++)
            {
                string label = $"Screen {i + 1}";
                int btnW = 74;
                var btnRect = new RECT { left = x, top = 5, right = x + btnW, bottom = ToolbarHeight - 5 };
                bool active = i == _activeMonitorIndex;
                DrawToolbarPill(hdc, btnRect, label, active ? 0x00E9A50Eu /* #0EA5E9 */ : 0x003B291Eu /* #1E293B */, 0x00FFFFFFu);
                _toolbarButtons.Add(new ToolbarButton(btnRect, label, ActionId: 1, Param: i));
                x += btnW + 6;
            }

            x += 8;
            // Fullscreen button
            var fsRect = new RECT { left = x, top = 5, right = x + 92, bottom = ToolbarHeight - 5 };
            DrawToolbarPill(hdc, fsRect, _isFullscreen ? "Exit Full" : "Fullscreen", 0x003B291Eu, 0x00F0E8E2u);
            _toolbarButtons.Add(new ToolbarButton(fsRect, "Fullscreen", ActionId: 2, Param: 0));
            x += 98;

            // Refresh IDR button
            var idrRect = new RECT { left = x, top = 5, right = x + 68, bottom = ToolbarHeight - 5 };
            DrawToolbarPill(hdc, idrRect, "Refresh", 0x003B291Eu, 0x00F0E8E2u);
            _toolbarButtons.Add(new ToolbarButton(idrRect, "Refresh", ActionId: 3, Param: 0));
            x += 78;

            // Right-aligned live telemetry text
            string telem = Volatile.Read(ref _toolbarTelemetry);
            if (!string.IsNullOrEmpty(telem) && width > x + 80)
            {
                SetTextColor(hdc, 0x00B8A394u); // #94A3B8
                var telemRect = new RECT { left = x, top = 0, right = width - 12, bottom = ToolbarHeight - 1 };
                fixed (char* pText = telem)
                {
                    DrawTextW(hdc, pText, telem.Length, &telemRect, 0x2 | 0x4 | 0x20 /* DT_RIGHT | DT_VCENTER | DT_SINGLELINE */);
                }
            }

            SelectObject(hdc, oldFont);
            DeleteObject(font);
        }
        finally
        {
            EndPaint(hwnd, &ps);
        }
    }

    private static void DrawToolbarPill(HDC hdc, RECT rect, string text, uint bgColorRef, uint textColorRef)
    {
        HBRUSH b = CreateSolidBrush(bgColorRef);
        FillRect(hdc, &rect, b);
        DeleteObject(b);

        SetTextColor(hdc, textColorRef);
        fixed (char* pText = text)
        {
            DrawTextW(hdc, pText, text.Length, &rect, 0x1 | 0x4 | 0x20 /* DT_CENTER | DT_VCENTER | DT_SINGLELINE */);
        }
    }

    private void HandleToolbarClick(int x, int y)
    {
        foreach (var btn in _toolbarButtons)
        {
            if (x >= btn.Bounds.left && x <= btn.Bounds.right && y >= btn.Bounds.top && y <= btn.Bounds.bottom)
            {
                if (btn.ActionId == 1)
                {
                    _activeMonitorIndex = btn.Param;
                    OnSwitchMonitor?.Invoke((byte)btn.Param);
                    InvalidateRect(_hwnd, null, FALSE);
                }
                else if (btn.ActionId == 2)
                {
                    ToggleFullscreen();
                }
                else if (btn.ActionId == 3)
                {
                    OnRequestIdr?.Invoke();
                }
                break;
            }
        }
    }

    private void ToggleFullscreen()
    {
        if (_hwnd == HWND.NULL) return;

        if (!_isFullscreen)
        {
            _savedWindowStyle = GetWindowLongW(_hwnd, -16 /* GWL_STYLE */);
            RECT saved;
            GetWindowRect(_hwnd, &saved);
            _savedWindowRect = saved;

            HMONITOR mon = MonitorFromWindow(_hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            if (GetMonitorInfoW(mon, &mi) != FALSE)
            {
                SetWindowLongW(_hwnd, -16, unchecked((int)(WS_POPUP | WS_VISIBLE)));
                SetWindowPos(
                    _hwnd, HWND.NULL,
                    mi.rcMonitor.left, mi.rcMonitor.top,
                    mi.rcMonitor.right - mi.rcMonitor.left,
                    mi.rcMonitor.bottom - mi.rcMonitor.top,
                    0x0020 | 0x0040 /* SWP_FRAMECHANGED | SWP_SHOWWINDOW */);
                _isFullscreen = true;
            }
        }
        else
        {
            SetWindowLongW(_hwnd, -16, _savedWindowStyle);
            SetWindowPos(
                _hwnd, HWND.NULL,
                _savedWindowRect.left, _savedWindowRect.top,
                _savedWindowRect.right - _savedWindowRect.left,
                _savedWindowRect.bottom - _savedWindowRect.top,
                0x0020 | 0x0040);
            _isFullscreen = false;
        }
    }

    private void ApplyPendingCursor()
    {
        byte[]? packet = Interlocked.Exchange(ref _pendingCursorPacket, null);
        if (packet is null) return;

        int headerSize = Unsafe.SizeOf<CursorShapeHeader>();
        if (packet.Length <= headerSize) return;

        var header = MemoryMarshal.Read<CursorShapeHeader>(packet);
        if (header.Width == 0 || header.Height == 0 || header.Width > 256 || header.Height > 512) return;

        HCURSOR newCursor = CreateCursorFromDxgiShape(in header, packet.AsSpan(headerSize));
        if (newCursor == HCURSOR.NULL) return;

        if (_remoteCursor != HCURSOR.NULL)
        {
            DestroyIcon((HICON)_remoteCursor);
        }

        _remoteCursor = newCursor;
        SetCursor(_remoteCursor);
    }

    private static HCURSOR CreateCursorFromDxgiShape(in CursorShapeHeader header, ReadOnlySpan<byte> pixels)
    {
        HBITMAP hbmMask = HBITMAP.NULL;
        HBITMAP hbmColor = HBITMAP.NULL;

        try
        {
            if (header.ShapeType == CursorShapeType.Monochrome)
            {
                // DXGI monochrome shape is double-height (top=AND mask, bottom=XOR mask, 1bpp)
                if (header.Width <= 0 || header.Height <= 0 || header.Width > 512 || header.Height > 512)
                {
                    return HCURSOR.NULL;
                }
                long stride = ((long)header.Width + 7L) / 8L;
                long requiredBytes = checked(stride * header.Height * 2L);
                if (pixels.Length < requiredBytes)
                {
                    return HCURSOR.NULL;
                }
                fixed (byte* pBits = pixels)
                {
                    hbmMask = CreateBitmap(header.Width, header.Height, 1, 1, pBits);
                }
                if (hbmMask == HBITMAP.NULL) return HCURSOR.NULL;
            }
            else
            {
                // 32-bit BGRA Color or MaskedColor cursor
                int w = header.Width;
                int h = header.Height;
                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)sizeof(BITMAPINFOHEADER),
                        biWidth = w,
                        biHeight = -h, // top-down DIB
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB
                    }
                };

                void* dibBits = null;
                HDC screenDc = GetDC(HWND.NULL);
                try
                {
                    hbmColor = CreateDIBSection(screenDc, &bmi, DIB_RGB_COLORS, &dibBits, HANDLE.NULL, 0);
                }
                finally
                {
                    ReleaseDC(HWND.NULL, screenDc);
                }

                if (hbmColor == HBITMAP.NULL || dibBits == null) return HCURSOR.NULL;

                byte* dst = (byte*)dibBits;
                int dstRowBytes = w * 4;
                int srcPitch = Math.Max(dstRowBytes, (int)header.Pitch);

                fixed (byte* srcBase = pixels)
                {
                    for (int y = 0; y < h; y++)
                    {
                        if ((y + 1) * srcPitch > pixels.Length) break;
                        byte* srcRow = srcBase + y * srcPitch;
                        byte* dstRow = dst + y * dstRowBytes;

                        if (header.ShapeType == CursorShapeType.Color)
                        {
                            Buffer.MemoryCopy(srcRow, dstRow, dstRowBytes, dstRowBytes);
                        }
                        else
                        {
                            // MaskedColor: alpha byte 0x00 = opaque pixel, non-zero = XOR/transparent
                            for (int x = 0; x < w; x++)
                            {
                                int off = x * 4;
                                dstRow[off] = srcRow[off];
                                dstRow[off + 1] = srcRow[off + 1];
                                dstRow[off + 2] = srcRow[off + 2];
                                dstRow[off + 3] = srcRow[off + 3] == 0 ? (byte)0xFF : (byte)0x00;
                            }
                        }
                    }
                }

                byte[] zeroMask = new byte[((w + 15) / 16) * 2 * h];
                fixed (byte* pZeroMask = zeroMask)
                {
                    hbmMask = CreateBitmap(w, h, 1, 1, pZeroMask);
                }
                if (hbmMask == HBITMAP.NULL) return HCURSOR.NULL;
            }

            var iconInfo = new ICONINFO
            {
                fIcon = FALSE,
                xHotspot = (uint)Math.Max(0, (int)header.HotSpotX),
                yHotspot = (uint)Math.Max(0, (int)header.HotSpotY),
                hbmMask = hbmMask,
                hbmColor = hbmColor
            };

            return (HCURSOR)CreateIconIndirect(&iconInfo);
        }
        finally
        {
            if (hbmMask != HBITMAP.NULL) DeleteObject(hbmMask);
            if (hbmColor != HBITMAP.NULL) DeleteObject(hbmColor);
        }
    }

    private static void UploadCursorToGpuOverlay(D3D11SwapChainRenderer d3d, ReadOnlySpan<byte> packet)
    {
        int headerSize = Unsafe.SizeOf<CursorShapeHeader>();
        if (packet.Length <= headerSize) return;

        var header = MemoryMarshal.Read<CursorShapeHeader>(packet);
        var pixels = packet.Slice(headerSize);
        if (header.Width == 0 || header.Height == 0 || header.Width > 256 || header.Height > 512) return;

        int w = header.Width;
        int h = header.ShapeType == CursorShapeType.Monochrome ? header.Height / 2 : header.Height;
        if (h <= 0) return;

        byte[] bgra = new byte[w * h * 4];
        if (header.ShapeType == CursorShapeType.Monochrome)
        {
            int pitch = Math.Max((w + 7) / 8, (int)header.Pitch);
            for (int y = 0; y < h; y++)
            {
                int andRow = y * pitch;
                int xorRow = (y + h) * pitch;
                if (xorRow + (w + 7) / 8 > pixels.Length) break;

                for (int x = 0; x < w; x++)
                {
                    int bit = 7 - (x & 7);
                    bool andBit = ((pixels[andRow + (x >> 3)] >> bit) & 1) != 0;
                    bool xorBit = ((pixels[xorRow + (x >> 3)] >> bit) & 1) != 0;
                    int dst = (y * w + x) * 4;
                    if (!andBit && !xorBit)
                    {
                        bgra[dst] = 0; bgra[dst + 1] = 0; bgra[dst + 2] = 0; bgra[dst + 3] = 255; // Black
                    }
                    else if (!andBit && xorBit)
                    {
                        bgra[dst] = 255; bgra[dst + 1] = 255; bgra[dst + 2] = 255; bgra[dst + 3] = 255; // White
                    }
                    else if (andBit && xorBit)
                    {
                        bgra[dst] = 255; bgra[dst + 1] = 255; bgra[dst + 2] = 255; bgra[dst + 3] = 220; // Inverted -> visible white
                    }
                }
            }
        }
        else
        {
            int srcPitch = Math.Max(w * 4, (int)header.Pitch);
            for (int y = 0; y < h; y++)
            {
                if ((y + 1) * srcPitch > pixels.Length) break;
                for (int x = 0; x < w; x++)
                {
                    int src = y * srcPitch + x * 4;
                    int dst = (y * w + x) * 4;
                    bgra[dst] = pixels[src];
                    bgra[dst + 1] = pixels[src + 1];
                    bgra[dst + 2] = pixels[src + 2];
                    bgra[dst + 3] = header.ShapeType == CursorShapeType.Color
                        ? pixels[src + 3]
                        : (pixels[src + 3] == 0 ? (byte)255 : (byte)0);
                }
            }
        }

        d3d.UpdateCursorOverlayShape(w, h, header.HotSpotX, header.HotSpotY, bgra);
    }

    private void PaintFrameGdi(HWND hwnd)
    {
        PAINTSTRUCT ps;
        HDC hdc = BeginPaint(hwnd, &ps);
        try
        {
            RECT rc;
            GetClientRect(hwnd, &rc);
            int clientW = rc.right - rc.left;
            int clientH = rc.bottom - rc.top;
            if (clientW <= 0 || clientH <= 0) return;

            lock (_frameLock)
            {
                if (!_hasFrame || _gdiPresentBuffer is null) return;

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)sizeof(BITMAPINFOHEADER),
                        biWidth = _videoWidth,
                        biHeight = -_videoHeight, // Negative height = top-down DIB (matches DXGI BGRA layout)
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB
                    }
                };

                SetStretchBltMode(hdc, HALFTONE);
                fixed (byte* pPixels = _gdiPresentBuffer)
                {
                    StretchDIBits(
                        hdc,
                        0, 0, clientW, clientH,
                        0, 0, _videoWidth, _videoHeight,
                        pPixels,
                        &bmi,
                        DIB_RGB_COLORS,
                        SRCCOPY);
                }
            }
        }
        finally
        {
            EndPaint(hwnd, &ps);
        }
    }

    private void HandleMouseMove(HWND hwnd, LPARAM lParam)
    {
        var (nx, ny) = NormalizeMouse(hwnd, lParam);
        OnMouseMove?.Invoke(new MouseMovePayload { NormalizedX = nx, NormalizedY = ny, Flags = 0 });
    }

    private void HandleMouseButton(HWND hwnd, LPARAM lParam, MouseButtonId button, bool isDown)
    {
        var (nx, ny) = NormalizeMouse(hwnd, lParam);
        OnMouseButton?.Invoke(new MouseButtonPayload
        {
            Button = button,
            IsDown = isDown ? (byte)1 : (byte)0,
            NormalizedX = nx,
            NormalizedY = ny
        });
    }

    private static (ushort NormalizedX, ushort NormalizedY) NormalizeMouse(HWND hwnd, LPARAM lParam)
    {
        int x = unchecked((short)(lParam & 0xFFFF));
        int y = unchecked((short)((lParam >> 16) & 0xFFFF));

        RECT rc;
        GetClientRect(hwnd, &rc);
        int w = Math.Max(1, rc.right - rc.left);
        int h = Math.Max(1, rc.bottom - rc.top);

        int clampedX = Math.Clamp(x, 0, w - 1);
        int clampedY = Math.Clamp(y, 0, h - 1);

        ushort nx = (ushort)((clampedX * 65535L) / Math.Max(1, w - 1));
        ushort ny = (ushort)((clampedY * 65535L) / Math.Max(1, h - 1));
        return (nx, ny);
    }

    private void HandleKey(LPARAM lParam, bool isDown)
    {
        long lp = lParam;
        ushort scanCode = (ushort)((lp >> 16) & 0xFF);
        byte isExtended = (byte)((lp >> 24) & 1);
        OnKeyEvent?.Invoke(new KeyEventPayload
        {
            ScanCode = scanCode,
            IsDown = isDown ? (byte)1 : (byte)0,
            IsExtended = isExtended
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var renderer = Interlocked.Exchange(ref _d3dRenderer, null);
        renderer?.Dispose();
        _rendererReady.Set();
        _rendererReady.Dispose();
        if (ReferenceEquals(s_instance, this))
        {
            s_instance = null;
        }
    }
}
