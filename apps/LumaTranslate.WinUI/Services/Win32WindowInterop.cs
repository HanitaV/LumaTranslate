using System.Runtime.InteropServices;

namespace LumaTranslate_WinUI.Services;

internal static partial class Win32WindowInterop
{
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;

    public static readonly nint WS_CAPTION = 0x00C00000;
    public static readonly nint WS_THICKFRAME = 0x00040000;
    public static readonly nint WS_SYSMENU = 0x00080000;
    public static readonly nint WS_POPUP = unchecked((nint)0x80000000L);

    public static readonly nint WS_EX_TRANSPARENT = 0x00000020;
    public static readonly nint WS_EX_TOOLWINDOW = 0x00000080;
    public static readonly nint WS_EX_TOPMOST = 0x00000008;
    public static readonly nint WS_EX_LAYERED = 0x00080000;
    public static readonly nint WS_EX_NOACTIVATE = 0x08000000;

    public const uint WDA_NONE = 0x00000000;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    public static readonly nint HWND_TOPMOST = -1;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;

    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_HIDE = 0;

    public const uint LWA_ALPHA = 0x00000002;

    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    public const uint WM_NCLBUTTONDOWN = 0x00A1;
    public const uint WM_HOTKEY = 0x0312;
    public const nint HTCAPTION = 2;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_NOREPEAT = 0x4000;

    public const int HOTKEY_ID_TOGGLE_TRANSLATE = 9001;
    public const int HOTKEY_ID_TRANSLATE_ONCE = 9002;
    public const int HOTKEY_ID_EDITOR_MODE = 9003;
    public const int HOTKEY_ID_TOGGLE_BORDER = 9004;

    public const uint VK_B = 0x42;
    public const uint VK_D = 0x44;
    public const uint VK_E = 0x45;
    public const uint VK_S = 0x53;

    private const uint DWM_BB_ENABLE = 0x00000001;
    private const uint DWM_BB_BLURREGION = 0x00000002;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_DONOTROUND = 1;
    private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_BLURBEHIND
    {
        public uint dwFlags;
        public int fEnable;
        public nint hRgnBlur;
        public int fTransitionOnMaximized;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static partial nint GetWindowLongPtr(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static partial nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetLayeredWindowAttributes(nint hWnd, uint crKey, byte bAlpha, uint dwFlags);

    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetrics(int nIndex);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReleaseCapture();

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial nint SendMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out POINT lpPoint);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterHotKey(nint hWnd, int id);

    public delegate nint SubclassProcDelegate(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    [LibraryImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowSubclass(nint hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [LibraryImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RemoveWindowSubclass(nint hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass);

    [LibraryImport("comctl32.dll")]
    public static partial nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmEnableBlurBehindWindow(nint hWnd, ref DWM_BLURBEHIND pBlurBehind);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref uint pvAttribute, int cbAttribute);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateRectRgn(int x1, int y1, int x2, int y2);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint hObject);

    public static bool TryExcludeFromCapture(nint hwnd)
    {
        if (hwnd == 0)
        {
            return false;
        }
        return SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    /// <summary>
    /// Enable true per-pixel alpha DWM composition without rectangular window shadow/border/blur,
    /// allowing completely transparent floating subtitle text or custom rounded Anime frames.
    /// </summary>
    public static void EnablePerPixelTransparentWindow(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }

        uint cornerPref = DWMWCP_DONOTROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(uint));

        uint borderNone = DWMWA_COLOR_NONE;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderNone, sizeof(uint));

        nint emptyRgn = CreateRectRgn(-2, -2, -1, -1);
        try
        {
            var bb = new DWM_BLURBEHIND
            {
                dwFlags = DWM_BB_ENABLE | DWM_BB_BLURREGION,
                fEnable = 1,
                hRgnBlur = emptyRgn,
                fTransitionOnMaximized = 0,
            };
            _ = DwmEnableBlurBehindWindow(hwnd, ref bb);
        }
        finally
        {
            if (emptyRgn != 0)
            {
                _ = DeleteObject(emptyRgn);
            }
        }
    }

    public static void ConfigureSubtitleOverlayStyles(nint hwnd, bool clickThrough, double opacity)
    {
        if (hwnd == 0)
        {
            return;
        }

        nint style = GetWindowLongPtr(hwnd, GWL_STYLE);
        style &= ~(WS_CAPTION | WS_THICKFRAME | WS_SYSMENU);
        style |= WS_POPUP;
        SetWindowLongPtr(hwnd, GWL_STYLE, style);

        nint exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        exStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED;
        if (clickThrough)
        {
            exStyle |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
        }
        else
        {
            exStyle &= ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
        }
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, exStyle);

        byte alpha = (byte)Math.Clamp(Math.Round(opacity * 255.0), 75.0, 255.0);
        SetLayeredWindowAttributes(hwnd, 0, alpha, LWA_ALPHA);
        EnablePerPixelTransparentWindow(hwnd);

        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    public static (int X, int Y, int Width, int Height) GetVirtualScreenBounds()
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = Math.Max(GetSystemMetrics(SM_CXVIRTUALSCREEN), 800);
        int h = Math.Max(GetSystemMetrics(SM_CYVIRTUALSCREEN), 600);
        return (x, y, w, h);
    }
}

internal sealed class GlobalHotkeyManager : IDisposable
{
    private const nuint SubclassId = 0x4C554D41;
    private readonly nint _hwnd;
    private readonly Win32WindowInterop.SubclassProcDelegate _subclassDelegate;
    private readonly Action<int> _onHotkeyPressed;
    private readonly List<int> _registeredIds = [];
    private bool _disposed;

    public GlobalHotkeyManager(nint hwnd, Action<int> onHotkeyPressed)
    {
        _hwnd = hwnd;
        _onHotkeyPressed = onHotkeyPressed;
        _subclassDelegate = SubclassWndProc;

        if (_hwnd != 0)
        {
            _ = Win32WindowInterop.SetWindowSubclass(_hwnd, _subclassDelegate, SubclassId, 0);
            TryRegister(Win32WindowInterop.HOTKEY_ID_TOGGLE_TRANSLATE, Win32WindowInterop.MOD_ALT | Win32WindowInterop.MOD_NOREPEAT, Win32WindowInterop.VK_S);
            TryRegister(Win32WindowInterop.HOTKEY_ID_TRANSLATE_ONCE, Win32WindowInterop.MOD_ALT | Win32WindowInterop.MOD_NOREPEAT, Win32WindowInterop.VK_D);
            TryRegister(Win32WindowInterop.HOTKEY_ID_EDITOR_MODE, Win32WindowInterop.MOD_ALT | Win32WindowInterop.MOD_NOREPEAT, Win32WindowInterop.VK_E);
            TryRegister(Win32WindowInterop.HOTKEY_ID_TOGGLE_BORDER, Win32WindowInterop.MOD_ALT | Win32WindowInterop.MOD_NOREPEAT, Win32WindowInterop.VK_B);
        }
    }

    public IReadOnlyList<int> RegisteredHotkeyIds => _registeredIds;

    private void TryRegister(int id, uint modifiers, uint vk)
    {
        if (Win32WindowInterop.RegisterHotKey(_hwnd, id, modifiers, vk))
        {
            _registeredIds.Add(id);
        }
    }

    private nint SubclassWndProc(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == Win32WindowInterop.WM_HOTKEY)
        {
            int hotkeyId = (int)wParam;
            _onHotkeyPressed(hotkeyId);
            return 0;
        }
        return Win32WindowInterop.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_hwnd != 0)
        {
            foreach (int id in _registeredIds)
            {
                _ = Win32WindowInterop.UnregisterHotKey(_hwnd, id);
            }
            _registeredIds.Clear();
            _ = Win32WindowInterop.RemoveWindowSubclass(_hwnd, _subclassDelegate, SubclassId);
        }
        GC.KeepAlive(_subclassDelegate);
    }
}
