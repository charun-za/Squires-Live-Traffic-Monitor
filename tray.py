"""A notification-area ("system tray") icon for Windows.

Written straight against the Windows API with ctypes, so the monitor still
needs nothing beyond the standard library. On other systems AVAILABLE is False
and nothing here should be called.

    icon = Tray("Tooltip", "app.ico", items=[("Open", open_it), None, ("Exit", lambda: icon.stop())])
    icon.run()          # blocks, running the menu, until icon.stop() is called
"""
import ctypes
import sys
import traceback

AVAILABLE = sys.platform == "win32"

if AVAILABLE:
    from ctypes import wintypes as wt

    user32 = ctypes.WinDLL("user32", use_last_error=True)
    shell32 = ctypes.WinDLL("shell32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

    LRESULT = ctypes.c_ssize_t
    WNDPROC = ctypes.WINFUNCTYPE(LRESULT, wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)

    class WNDCLASSW(ctypes.Structure):
        _fields_ = [("style", wt.UINT), ("lpfnWndProc", WNDPROC), ("cbClsExtra", ctypes.c_int),
                    ("cbWndExtra", ctypes.c_int), ("hInstance", wt.HINSTANCE), ("hIcon", wt.HICON),
                    ("hCursor", wt.HANDLE), ("hbrBackground", wt.HBRUSH),
                    ("lpszMenuName", wt.LPCWSTR), ("lpszClassName", wt.LPCWSTR)]

    class NOTIFYICONDATAW(ctypes.Structure):
        _fields_ = [("cbSize", wt.DWORD), ("hWnd", wt.HWND), ("uID", wt.UINT), ("uFlags", wt.UINT),
                    ("uCallbackMessage", wt.UINT), ("hIcon", wt.HICON), ("szTip", wt.WCHAR * 128),
                    ("dwState", wt.DWORD), ("dwStateMask", wt.DWORD), ("szInfo", wt.WCHAR * 256),
                    ("uVersion", wt.UINT), ("szInfoTitle", wt.WCHAR * 64), ("dwInfoFlags", wt.DWORD),
                    ("guidItem", ctypes.c_byte * 16), ("hBalloonIcon", wt.HICON)]

    # Declared in full: on 64-bit Windows a handle does not fit the default int.
    def _api(function, restype, *argtypes):
        function.restype, function.argtypes = restype, argtypes

    _api(kernel32.GetModuleHandleW, wt.HMODULE, wt.LPCWSTR)
    _api(user32.DefWindowProcW, LRESULT, wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)
    _api(user32.RegisterClassW, wt.ATOM, ctypes.POINTER(WNDCLASSW))
    _api(user32.CreateWindowExW, wt.HWND, wt.DWORD, wt.LPCWSTR, wt.LPCWSTR, wt.DWORD, ctypes.c_int, ctypes.c_int,
         ctypes.c_int, ctypes.c_int, wt.HWND, wt.HMENU, wt.HINSTANCE, wt.LPVOID)
    _api(user32.DestroyWindow, wt.BOOL, wt.HWND)
    _api(user32.LoadImageW, wt.HANDLE, wt.HINSTANCE, wt.LPCWSTR, wt.UINT, ctypes.c_int, ctypes.c_int, wt.UINT)
    _api(user32.LoadIconW, wt.HICON, wt.HINSTANCE, wt.LPCWSTR)
    _api(user32.GetMessageW, ctypes.c_int, ctypes.POINTER(wt.MSG), wt.HWND, wt.UINT, wt.UINT)
    _api(user32.TranslateMessage, wt.BOOL, ctypes.POINTER(wt.MSG))
    _api(user32.DispatchMessageW, LRESULT, ctypes.POINTER(wt.MSG))
    _api(user32.PostMessageW, wt.BOOL, wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)
    _api(user32.PostQuitMessage, None, ctypes.c_int)
    _api(user32.CreatePopupMenu, wt.HMENU)
    _api(user32.AppendMenuW, wt.BOOL, wt.HMENU, wt.UINT, ctypes.c_size_t, wt.LPCWSTR)
    _api(user32.TrackPopupMenu, ctypes.c_int, wt.HMENU, wt.UINT, ctypes.c_int, ctypes.c_int, ctypes.c_int,
         wt.HWND, wt.LPVOID)
    _api(user32.DestroyMenu, wt.BOOL, wt.HMENU)
    _api(user32.GetCursorPos, wt.BOOL, ctypes.POINTER(wt.POINT))
    _api(user32.SetForegroundWindow, wt.BOOL, wt.HWND)
    _api(user32.SetTimer, ctypes.c_size_t, wt.HWND, ctypes.c_size_t, wt.UINT, wt.LPVOID)
    _api(user32.RegisterWindowMessageW, wt.UINT, wt.LPCWSTR)
    _api(user32.MessageBoxW, ctypes.c_int, wt.HWND, wt.LPCWSTR, wt.LPCWSTR, wt.UINT)
    _api(shell32.Shell_NotifyIconW, wt.BOOL, wt.DWORD, ctypes.POINTER(NOTIFYICONDATAW))

WM_NULL, WM_DESTROY, WM_CLOSE, WM_TIMER = 0x0000, 0x0002, 0x0010, 0x0113
WM_LBUTTONDBLCLK, WM_RBUTTONUP, WM_CONTEXTMENU = 0x0203, 0x0205, 0x007B
WM_TRAY = 0x8000 + 1                    # our own message: the icon reporting a mouse event
NIM_ADD, NIM_MODIFY, NIM_DELETE = 0, 1, 2
NIF_MESSAGE, NIF_ICON, NIF_TIP = 1, 2, 4
MF_STRING, MF_SEPARATOR = 0x0000, 0x0800
TPM_RIGHTBUTTON, TPM_NONOTIFY, TPM_RETURNCMD = 0x0002, 0x0080, 0x0100
IMAGE_ICON, LR_LOADFROMFILE, LR_DEFAULTSIZE = 1, 0x0010, 0x0040
IDI_APPLICATION = 32512                 # the stock Windows program icon, if ours cannot be loaded
MB_ICONERROR = 0x10
TIP_REFRESH_MS = 2000
CLASS_NAME = "TrafficMonitorTray"


def message_box(title, text):
    """Show an error in a dialog: a program with no console has nowhere else to say it."""
    if AVAILABLE:
        user32.MessageBoxW(None, text, title, MB_ICONERROR)


class Tray:
    """An icon in the notification area with a tooltip and a right-click menu.

    items is a list of (label, callback) pairs, with None for a separator. A
    label may be a function returning the text, read each time the menu opens,
    for an item whose wording changes. tooltip may likewise be a function; it
    is re-read every couple of seconds.
    """

    def __init__(self, tooltip, icon_path, items, on_double_click=None):
        self.tooltip, self.icon_path, self.items = tooltip, icon_path, items
        self.on_double_click = on_double_click
        self.hwnd = None
        self._stopping = False
        self._proc = WNDPROC(self._handle)      # kept on self: Windows holds only a raw pointer to it
        self._data = None
        self._taskbar_created = 0

    # --- public ----------------------------------------------------------
    def run(self):
        """Show the icon and serve its menu until stop() is called."""
        instance = kernel32.GetModuleHandleW(None)
        window_class = WNDCLASSW(lpfnWndProc=self._proc, hInstance=instance, lpszClassName=CLASS_NAME)
        user32.RegisterClassW(ctypes.byref(window_class))
        # A window nobody sees: it exists only to receive the icon's messages.
        self.hwnd = user32.CreateWindowExW(0, CLASS_NAME, CLASS_NAME, 0, 0, 0, 0, 0, None, None, instance, None)
        if not self.hwnd:
            raise OSError(ctypes.get_last_error(), "could not create the tray icon's window")
        # Explorer announces itself with this message when it restarts, and
        # forgets every icon; ours is added back when that happens.
        self._taskbar_created = user32.RegisterWindowMessageW("TaskbarCreated")
        self._show(NIM_ADD)
        user32.SetTimer(self.hwnd, 1, TIP_REFRESH_MS, None)
        if self._stopping:                      # stop() was called before the window existed
            user32.PostMessageW(self.hwnd, WM_CLOSE, 0, 0)
        message = wt.MSG()
        while user32.GetMessageW(ctypes.byref(message), None, 0, 0) > 0:
            user32.TranslateMessage(ctypes.byref(message))
            user32.DispatchMessageW(ctypes.byref(message))

    def stop(self):
        """Remove the icon and make run() return. Safe to call from any thread."""
        self._stopping = True
        if self.hwnd:
            user32.PostMessageW(self.hwnd, WM_CLOSE, 0, 0)

    # --- internals -------------------------------------------------------
    def _text(self, value):
        return value() if callable(value) else value

    def _icon(self):
        handle = user32.LoadImageW(None, self.icon_path, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE)
        return handle or user32.LoadIconW(None, ctypes.cast(IDI_APPLICATION, wt.LPCWSTR))

    def _show(self, action):
        if self._data is None:
            self._data = NOTIFYICONDATAW(cbSize=ctypes.sizeof(NOTIFYICONDATAW), hWnd=self.hwnd, uID=1,
                                         uFlags=NIF_MESSAGE | NIF_ICON | NIF_TIP,
                                         uCallbackMessage=WM_TRAY, hIcon=self._icon())
        self._data.szTip = self._text(self.tooltip)[:127]
        shell32.Shell_NotifyIconW(action, ctypes.byref(self._data))

    def _menu(self):
        menu = user32.CreatePopupMenu()
        for number, item in enumerate(self.items, 1):
            if item is None:
                user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
            else:
                user32.AppendMenuW(menu, MF_STRING, number, self._text(item[0]))
        point = wt.POINT()
        user32.GetCursorPos(ctypes.byref(point))
        # Without these two calls around it the menu will not close when the
        # user clicks elsewhere; a long-standing quirk of tray menus.
        user32.SetForegroundWindow(self.hwnd)
        chosen = user32.TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD,
                                       point.x, point.y, 0, self.hwnd, None)
        user32.PostMessageW(self.hwnd, WM_NULL, 0, 0)
        user32.DestroyMenu(menu)
        if chosen:
            self._call(self.items[chosen - 1][1])

    @staticmethod
    def _call(callback):
        try:
            callback()
        except Exception:                       # a failing menu item must not take the icon down with it
            traceback.print_exc()

    def _handle(self, hwnd, message, wparam, lparam):
        if message == WM_TRAY:
            event = lparam & 0xFFFF
            if event in (WM_RBUTTONUP, WM_CONTEXTMENU):
                self._menu()
            elif event == WM_LBUTTONDBLCLK and self.on_double_click:
                self._call(self.on_double_click)
            return 0
        if message == WM_TIMER:
            self._show(NIM_MODIFY)
            return 0
        if message == self._taskbar_created and message:
            self._show(NIM_ADD)
            return 0
        if message == WM_CLOSE:
            user32.DestroyWindow(hwnd)
            return 0
        if message == WM_DESTROY:
            if self._data is not None:
                shell32.Shell_NotifyIconW(NIM_DELETE, ctypes.byref(self._data))
            user32.PostQuitMessage(0)
            return 0
        return user32.DefWindowProcW(hwnd, message, wparam, lparam)
