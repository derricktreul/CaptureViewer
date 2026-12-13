using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace CaptureViewer.Controls;

/// <summary>
/// Win32 child HWND host allowing Direct3D 11 DXGI flip-model swap chain presentation inside WPF.
/// </summary>
public sealed class D3D11VideoHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsClipChildren = 0x02000000;
    private const int SsNotify = 0x00000100;

    private const int WmEraseBkgnd = 0x0014;
    private const int WmSetCursor = 0x0020;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonDblClk = 0x0203;
    private const int IdcArrow = 32512;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private IntPtr _hwnd;
    private bool _hideCursor;
    private int _lastX = int.MinValue;
    private int _lastY = int.MinValue;
    private long _lastClickTick;
    private int _lastClickX;
    private int _lastClickY;

    public bool HideCursor
    {
        get => _hideCursor;
        set
        {
            if (_hideCursor == value)
            {
                return;
            }

            _hideCursor = value;
            if (IsCursorOverVideo())
            {
                SetCursor(value ? IntPtr.Zero : LoadCursor(IntPtr.Zero, new IntPtr(IdcArrow)));
            }
        }
    }

    public bool IsCursorOverVideo()
    {
        return _hwnd != IntPtr.Zero &&
               GetCursorPos(out NativePoint pt) &&
               WindowFromPoint(pt) == _hwnd;
    }

    public event Action<IntPtr, uint, uint>? SurfaceReady;
    public event Action<uint, uint>? SurfaceResized;
    public event Action? VideoMouseMove;
    public event Action? VideoClick;
    public event Action? VideoDoubleClick;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        GetClientRect(hwndParent.Handle, out NativeRect parentRect);
        int width = Math.Max(1, parentRect.Right - parentRect.Left);
        int height = Math.Max(1, parentRect.Bottom - parentRect.Top);

        _hwnd = CreateWindowEx(
            0,
            "STATIC",
            string.Empty,
            WsChild | WsVisible | WsClipSiblings | WsClipChildren | SsNotify,
            0,
            0,
            width,
            height,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        SurfaceReady?.Invoke(_hwnd, (uint)width, (uint)height);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != IntPtr.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }

        _hwnd = IntPtr.Zero;
    }

    protected override void OnWindowPositionChanged(System.Windows.Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);

        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        if (GetClientRect(_hwnd, out NativeRect rect))
        {
            uint w = (uint)Math.Max(1, rect.Right - rect.Left);
            uint h = (uint)Math.Max(1, rect.Bottom - rect.Top);
            SurfaceResized?.Invoke(w, h);
        }
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmEraseBkgnd:
                handled = true;
                return new IntPtr(1);

            case WmSetCursor:
                if (HideCursor)
                {
                    SetCursor(IntPtr.Zero);
                    handled = true;
                    return new IntPtr(1);
                }
                break;

            case WmMouseMove:
            {
                int x = unchecked((short)((long)lParam & 0xFFFF));
                int y = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
                if (Math.Abs(x - _lastX) >= 2 || Math.Abs(y - _lastY) >= 2)
                {
                    _lastX = x;
                    _lastY = y;
                    VideoMouseMove?.Invoke();
                }
                break;
            }

            case WmLButtonDown:
            {
                int x = unchecked((short)((long)lParam & 0xFFFF));
                int y = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
                long now = Environment.TickCount64;
                uint dblTime = GetDoubleClickTime();

                if (now - _lastClickTick <= dblTime &&
                    Math.Abs(x - _lastClickX) <= 6 &&
                    Math.Abs(y - _lastClickY) <= 6)
                {
                    _lastClickTick = 0;
                    VideoDoubleClick?.Invoke();
                }
                else
                {
                    _lastClickTick = now;
                    _lastClickX = x;
                    _lastClickY = y;
                    VideoClick?.Invoke();
                }
                break;
            }

            case WmLButtonDblClk:
                _lastClickTick = 0;
                VideoDoubleClick?.Invoke();
                break;
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }
}
