using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LiveShelf;

internal static class NativeMethods
{
    internal const int WM_HOTKEY = 0x0312;
    internal const int WM_NCHITTEST = 0x0084;
    internal const int WM_DISPLAYCHANGE = 0x007E;
    internal const int WM_SYSCOMMAND = 0x0112;
    internal const int SC_CLOSE = 0xF060;
    internal const int WM_DPICHANGED = 0x02E0;
    internal const int WM_CLOSE = 0x0010;
    internal const int WM_SETFOCUS = 0x0007;
    internal const int WM_KEYDOWN = 0x0100;
    internal const int WM_KEYUP = 0x0101;
    internal const int WM_CHAR = 0x0102;
    internal const int WM_GETICON = 0x007F;
    internal const int WM_MOUSEMOVE = 0x0200;

    internal const int ICON_SMALL = 0;
    internal const int ICON_BIG = 1;
    internal const int ICON_SMALL2 = 2;
    internal const int GCLP_HICON = -14;
    internal const int GCLP_HICONSM = -34;
    internal const uint SMTO_ABORTIFHUNG = 0x0002;
    internal const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    internal const uint TOKEN_QUERY = 0x0008;
    internal const int TokenIntegrityLevel = 25;
    internal const int ERROR_ACCESS_DENIED = 5;
    internal const uint SECURITY_MANDATORY_MEDIUM_RID = 0x2000;
    internal const uint SECURITY_MANDATORY_HIGH_RID = 0x3000;
    internal const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    internal const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    internal const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    internal const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    internal const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    internal const int WM_LBUTTONDOWN = 0x0201;
    internal const int WM_LBUTTONUP = 0x0202;
    internal const int WM_RBUTTONDOWN = 0x0204;
    internal const int WM_RBUTTONUP = 0x0205;
    internal const int WM_MOUSEWHEEL = 0x020A;

    internal const int VK_LBUTTON = 0x01;

    internal const int MOD_SHIFT = 0x0004;

    internal const int MOD_ALT = 0x0001;
    internal const int MOD_CONTROL = 0x0002;
    internal const int MOD_NOREPEAT = 0x4000;

    internal const int MK_LBUTTON = 0x0001;
    internal const int MK_RBUTTON = 0x0002;
    internal const int MK_SHIFT = 0x0004;
    internal const int MK_CONTROL = 0x0008;

    internal const int HTCLIENT = 1;
    internal const int HTTRANSPARENT = -1;

    internal const int SW_SHOWNORMAL = 1;
    internal const int SW_SHOWMINIMIZED = 2;
    internal const int SW_SHOWMAXIMIZED = 3;
    internal const int SW_SHOWNOACTIVATE = 4;
    internal const int SW_SHOW = 5;
    internal const int SW_MINIMIZE = 6;
    internal const int SW_SHOWMINNOACTIVE = 7;
    internal const int SW_SHOWNA = 8;
    internal const int SW_RESTORE = 9;

    internal const int GWL_EXSTYLE = -20;
    internal const int WS_EX_APPWINDOW = 0x00040000;
    internal const int WS_EX_TOOLWINDOW = 0x00000080;
    internal const int WS_EX_NOACTIVATE = 0x08000000;

    internal const int GW_OWNER = 4;
    internal const int GA_ROOT = 2;

    internal const int SM_XVIRTUALSCREEN = 76;
    internal const int SM_YVIRTUALSCREEN = 77;
    internal const int SM_CXVIRTUALSCREEN = 78;
    internal const int SM_CYVIRTUALSCREEN = 79;
    internal const uint MONITOR_DEFAULTTONEAREST = 2;
    internal const int MONITORINFOF_PRIMARY = 1;

    internal const int SWP_NOSIZE = 0x0001;
    internal const int SWP_NOMOVE = 0x0002;
    internal const int SWP_NOZORDER = 0x0004;
    internal const int SWP_NOACTIVATE = 0x0010;
    internal const int SWP_SHOWWINDOW = 0x0040;
    internal const int SWP_NOCOPYBITS = 0x0100;
    internal const int SWP_NOOWNERZORDER = 0x0200;

    internal const uint CWP_SKIPINVISIBLE = 0x0001;
    internal const uint CWP_SKIPDISABLED = 0x0002;

    internal const int DWM_TNP_RECTDESTINATION = 0x00000001;
    internal const int DWM_TNP_RECTSOURCE = 0x00000002;
    internal const int DWM_TNP_OPACITY = 0x00000004;
    internal const int DWM_TNP_VISIBLE = 0x00000008;
    internal const int DWM_TNP_SOURCECLIENTAREAONLY = 0x00000010;

    internal const int RGN_OR = 2;

    internal static readonly IntPtr HWND_TOPMOST = new(-1);
    internal static readonly IntPtr HWND_NOTOPMOST = new(-2);
    internal static readonly IntPtr HWND_TOP = new(0);
    internal static readonly IntPtr HWND_BOTTOM = new(1);

    private static readonly HashSet<string> BlockedWindowClasses = new(StringComparer.Ordinal)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "DV2ControlHost",
        "Windows.UI.Core.CoreWindow"
    };

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetMessagePos();

    // Cursor position stamped on the message being handled (signed 16-bit screen coordinates).
    internal static POINT GetMessageCursorPos()
    {
        var packed = GetMessagePos();
        return new POINT { X = unchecked((short)packed), Y = unchecked((short)(packed >> 16)) };
    }

    [DllImport("user32.dll")]
    internal static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsZoomed(IntPtr hWnd);

    internal static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        int uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetActiveWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    internal static extern int GetSystemMetrics(int nIndex);

    internal delegate bool MonitorEnumProc(
        IntPtr hMonitor,
        IntPtr hdcMonitor,
        ref RECT lprcMonitor,
        IntPtr dwData);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumDisplayMonitors(
        IntPtr hdc,
        IntPtr lprcClip,
        MonitorEnumProc lpfnEnum,
        IntPtr dwData);

    [DllImport("user32.dll")]
    internal static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    internal static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    internal static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    internal static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW", SetLastError = true)]
    internal static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    internal static extern IntPtr ChildWindowFromPointEx(IntPtr hwndParent, POINT pt, uint flags);

    [DllImport("user32.dll")]
    internal static extern int MapWindowPoints(IntPtr hWndFrom, IntPtr hWndTo, ref POINT lpPoints, uint cPoints);

    [DllImport("gdi32.dll", SetLastError = true)]
    internal static extern IntPtr CreateRoundRectRgn(
        int nLeftRect,
        int nTopRect,
        int nRightRect,
        int nBottomRect,
        int nWidthEllipse,
        int nHeightEllipse);

    [DllImport("gdi32.dll", SetLastError = true)]
    internal static extern IntPtr CreateRectRgn(
        int nLeftRect,
        int nTopRect,
        int nRightRect,
        int nBottomRect);

    [DllImport("gdi32.dll", SetLastError = true)]
    internal static extern int CombineRgn(IntPtr hrgnDst, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int iMode);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("dwmapi.dll", SetLastError = true)]
    internal static extern int DwmRegisterThumbnail(IntPtr hwndDestination, IntPtr hwndSource, out IntPtr phThumbnailId);

    [DllImport("dwmapi.dll", SetLastError = true)]
    internal static extern int DwmUnregisterThumbnail(IntPtr hThumbnailId);

    [DllImport("dwmapi.dll", SetLastError = true)]
    internal static extern int DwmUpdateThumbnailProperties(IntPtr hThumbnailId, ref DWM_THUMBNAIL_PROPERTIES ptnProperties);

    [DllImport("dwmapi.dll", SetLastError = true)]
    internal static extern int DwmQueryThumbnailSourceSize(IntPtr hThumbnail, out SIZE pSize);

    [DllImport("dwmapi.dll")]
    internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    internal static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentThreadId();

    internal delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    internal static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern IntPtr GetClassLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetClassLongW")]
    private static extern IntPtr GetClassLong32(IntPtr hWnd, int nIndex);

    internal static IntPtr GetClassLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetClassLongPtr64(hWnd, nIndex) : GetClassLong32(hWnd, nIndex);

    internal delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    private static uint _cachedSelfIntegrityRid;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref uint lpdwSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(
        IntPtr hProcess,
        ref uint applicationUserModelIdLength,
        StringBuilder? applicationUserModelId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    internal static string GetWindowTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(length + 1);
        GetWindowText(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    internal static string GetWindowClassName(IntPtr hwnd)
    {
        var builder = new StringBuilder(256);
        GetClassName(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    internal static string GetProcessName(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var processId);
            return processId == 0 ? "Unknown" : Process.GetProcessById((int)processId).ProcessName;
        }
        catch
        {
            return "Unknown";
        }
    }

    internal static string GetProcessExePath(int processId)
    {
        if (processId <= 0)
        {
            return string.Empty;
        }

        var hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (hProcess != IntPtr.Zero)
        {
            try
            {
                uint capacity = 1024;
                var buffer = new StringBuilder((int)capacity);
                if (QueryFullProcessImageNameW(hProcess, 0, buffer, ref capacity) && capacity > 0)
                {
                    return buffer.ToString();
                }
            }
            finally
            {
                CloseHandle(hProcess);
            }
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return process.MainModule?.FileName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static string GetProcessAppUserModelId(int processId)
    {
        if (processId <= 0)
        {
            return string.Empty;
        }

        var hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (hProcess == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            uint length = 0;
            var rc = GetApplicationUserModelId(hProcess, ref length, null);
            if (rc != 122 /* ERROR_INSUFFICIENT_BUFFER */ || length == 0 || length > 512)
            {
                return string.Empty;
            }

            var sb = new StringBuilder((int)length);
            return GetApplicationUserModelId(hProcess, ref length, sb) == 0
                ? sb.ToString().TrimEnd('\0')
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    internal static (IntPtr EffectiveHwnd, int EffectivePid, string ExePath, string AppUserModelId) ResolveApplicationIdentity(
        IntPtr sourceHwnd,
        int sourceProcessId)
    {
        var exePath = GetProcessExePath(sourceProcessId);
        var aumid = GetProcessAppUserModelId(sourceProcessId);
        var effectiveHwnd = sourceHwnd;
        var effectivePid = sourceProcessId;

        if (sourceHwnd != IntPtr.Zero &&
            exePath.EndsWith(@"\ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            var hostedChild = IntPtr.Zero;
            var hostedPid = 0;
            EnumChildWindows(sourceHwnd, (childHwnd, _) =>
            {
                GetWindowThreadProcessId(childHwnd, out var pid);
                if (pid != 0 && pid != (uint)sourceProcessId)
                {
                    hostedChild = childHwnd;
                    hostedPid = (int)pid;
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            if (hostedPid != 0)
            {
                effectiveHwnd = hostedChild;
                effectivePid = hostedPid;
                var childExe = GetProcessExePath(hostedPid);
                if (!string.IsNullOrWhiteSpace(childExe))
                {
                    exePath = childExe;
                }

                var childAumid = GetProcessAppUserModelId(hostedPid);
                if (!string.IsNullOrWhiteSpace(childAumid))
                {
                    aumid = childAumid;
                }
            }
        }

        return (effectiveHwnd, effectivePid, exePath, aumid);
    }

    internal static IntPtr TryGetWindowIconHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return IntPtr.Zero;
        }

        if (SendMessageTimeout(hwnd, WM_GETICON, new IntPtr(ICON_BIG), IntPtr.Zero, SMTO_ABORTIFHUNG, 50, out var bigIcon) != IntPtr.Zero &&
            bigIcon != IntPtr.Zero)
        {
            return bigIcon;
        }

        if (SendMessageTimeout(hwnd, WM_GETICON, new IntPtr(ICON_SMALL2), IntPtr.Zero, SMTO_ABORTIFHUNG, 50, out var small2Icon) != IntPtr.Zero &&
            small2Icon != IntPtr.Zero)
        {
            return small2Icon;
        }

        var classBig = GetClassLongPtr(hwnd, GCLP_HICON);
        if (classBig != IntPtr.Zero)
        {
            return classBig;
        }

        if (SendMessageTimeout(hwnd, WM_GETICON, new IntPtr(ICON_SMALL), IntPtr.Zero, SMTO_ABORTIFHUNG, 50, out var smallIcon) != IntPtr.Zero &&
            smallIcon != IntPtr.Zero)
        {
            return smallIcon;
        }

        return GetClassLongPtr(hwnd, GCLP_HICONSM);
    }

    internal static uint GetSelfIntegrityRid()
    {
        if (_cachedSelfIntegrityRid != 0)
        {
            return _cachedSelfIntegrityRid;
        }

        if (TryGetProcessIntegrityRid(Environment.ProcessId, out var rid, out _))
        {
            _cachedSelfIntegrityRid = rid;
        }

        return _cachedSelfIntegrityRid;
    }

    internal static bool TryGetProcessIntegrityRid(int processId, out uint integrityRid, out int win32Error)
    {
        integrityRid = 0;
        win32Error = 0;
        if (processId <= 0)
        {
            return false;
        }

        var hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (hProcess == IntPtr.Zero)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            if (!OpenProcessToken(hProcess, TOKEN_QUERY, out var hToken))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            try
            {
                GetTokenInformation(hToken, TokenIntegrityLevel, IntPtr.Zero, 0, out var requiredLength);
                if (requiredLength <= 0)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                var buffer = Marshal.AllocHGlobal(requiredLength);
                try
                {
                    if (!GetTokenInformation(hToken, TokenIntegrityLevel, buffer, requiredLength, out _))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }

                    var label = Marshal.PtrToStructure<TOKEN_MANDATORY_LABEL>(buffer);
                    var subAuthorityCountPtr = GetSidSubAuthorityCount(label.Sid);
                    if (subAuthorityCountPtr == IntPtr.Zero)
                    {
                        return false;
                    }

                    var subAuthorityCount = Marshal.ReadByte(subAuthorityCountPtr);
                    if (subAuthorityCount == 0)
                    {
                        return false;
                    }

                    var ridPtr = GetSidSubAuthority(label.Sid, (uint)(subAuthorityCount - 1));
                    if (ridPtr == IntPtr.Zero)
                    {
                        return false;
                    }

                    integrityRid = unchecked((uint)Marshal.ReadInt32(ridPtr));
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseHandle(hToken);
            }
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    internal static bool CanManipulateProcessWindow(
        int targetProcessId,
        out uint selfRid,
        out uint targetRid,
        out int win32Error,
        out string diagnosticDetail)
    {
        selfRid = GetSelfIntegrityRid();
        targetRid = 0;
        win32Error = 0;
        diagnosticDetail = string.Empty;

        if (targetProcessId <= 0)
        {
            diagnosticDetail = "Target process ID unavailable";
            return false;
        }

        if (!TryGetProcessIntegrityRid(targetProcessId, out targetRid, out win32Error))
        {
            if (win32Error == ERROR_ACCESS_DENIED)
            {
                diagnosticDetail = "Target process token access denied (elevated or protected process; GetLastError=5)";
                return false;
            }

            return true;
        }

        if (selfRid != 0 && targetRid > selfRid)
        {
            diagnosticDetail =
                $"Target integrity level 0x{targetRid:X} exceeds Nook integrity level 0x{selfRid:X} (UIPI blocks cross-elevation SetWindowPos)";
            return false;
        }

        return true;
    }

    internal static int GetProcessId(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var processId);
        return (int)processId;
    }

    internal static bool IsNormalAppWindow(IntPtr hwnd, IntPtr shelfHwnd, out string reason)
    {
        if (hwnd == IntPtr.Zero)
        {
            reason = "No active window";
            return false;
        }

        if (hwnd == shelfHwnd || GetAncestor(hwnd, GA_ROOT) == shelfHwnd)
        {
            reason = "Nook cannot shelf itself";
            return false;
        }

        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd))
        {
            reason = "Active window is not visible";
            return false;
        }

        if (GetAncestor(hwnd, GA_ROOT) != hwnd)
        {
            reason = "Only top-level windows can be shelved";
            return false;
        }

        var className = GetWindowClassName(hwnd);
        if (BlockedWindowClasses.Contains(className))
        {
            reason = "This Windows shell surface cannot be shelved";
            return false;
        }

        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TOOLWINDOW) != 0 && (exStyle & WS_EX_APPWINDOW) == 0)
        {
            reason = "Tool windows are not supported";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    // HWND_TOP from a background process does not rise above the focused app's window. Going topmost and
    // straight back does, without activating anything. A window that was already topmost stays so.
    // It enters the topmost band underneath Nook's own windows, so it never flashes over the dock or preview.
    internal static bool RaiseWithoutActivating(IntPtr hwnd)
    {
        const int wsExTopmost = 0x00000008;
        const int flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        var wasTopmost = (GetWindowLong(hwnd, GWL_EXSTYLE) & wsExTopmost) != 0;
        var below = IntPtr.Zero;
        for (var other = GetWindow(hwnd, 0 /* GW_HWNDFIRST */);
             other != IntPtr.Zero && (GetWindowLong(other, GWL_EXSTYLE) & wsExTopmost) != 0;
             other = GetWindow(other, 2 /* GW_HWNDNEXT */))
        {
            GetWindowThreadProcessId(other, out var processId);
            if (processId == (uint)Environment.ProcessId && other != hwnd && IsWindowVisible(other))
            {
                below = other;
            }
        }

        var raised = SetWindowPos(hwnd, below == IntPtr.Zero ? HWND_TOPMOST : below, 0, 0, 0, 0, flags);
        if (!wasTopmost)
        {
            raised &= SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, flags);
        }

        return raised;
    }

    internal static void MakeClickThrough(IntPtr hwnd)
    {
        const int wsExTransparent = 0x00000020;
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | wsExTransparent);
    }

    internal static void MarkAsToolWindow(IntPtr hwnd)
    {
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        exStyle &= ~WS_EX_APPWINDOW;
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
    }

    internal static RECT GetVirtualScreenRect()
    {
        var left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return new RECT(left, top, left + width, top + height);
    }

    internal static IReadOnlyList<DisplayMonitor> GetDisplayMonitors()
    {
        var monitors = new List<DisplayMonitor>();
        EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (IntPtr hMonitor, IntPtr hdcMonitor, ref RECT monitorRect, IntPtr data) =>
            {
                var info = MONITORINFOEX.Create();
                if (GetMonitorInfo(hMonitor, ref info))
                {
                    var dpiX = 96u;
                    var dpiY = 96u;
                    try
                    {
                        GetDpiForMonitor(hMonitor, 0, out dpiX, out dpiY);
                    }
                    catch
                    {
                        dpiX = 96u;
                        dpiY = 96u;
                    }

                    var deviceName = info.szDevice ?? string.Empty;
                    monitors.Add(new DisplayMonitor(
                        hMonitor,
                        deviceName,
                        info.rcMonitor,
                        info.rcWork,
                        (info.dwFlags & MONITORINFOF_PRIMARY) != 0,
                        dpiX,
                        dpiY,
                        BuildMonitorKey(deviceName, info.rcMonitor, (info.dwFlags & MONITORINFOF_PRIMARY) != 0, dpiX, dpiY)));
                }

                return true;
            },
            IntPtr.Zero);

        if (monitors.Count == 0)
        {
            var virtualScreen = GetVirtualScreenRect();
            monitors.Add(new DisplayMonitor(
                IntPtr.Zero,
                string.Empty,
                virtualScreen,
                virtualScreen,
                true,
                96,
                96,
                BuildMonitorKey(string.Empty, virtualScreen, true, 96, 96)));
        }

        return monitors;
    }

    private static string BuildMonitorKey(string deviceName, RECT bounds, bool isPrimary, uint dpiX, uint dpiY)
    {
        var device = string.IsNullOrWhiteSpace(deviceName) ? "unknown" : deviceName;
        return $"{device}:{bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom}:{(isPrimary ? 1 : 0)}:{dpiX}x{dpiY}";
    }

    internal static RECT FitInside(RECT bounds, SIZE sourceSize)
    {
        if (sourceSize.Width <= 0 || sourceSize.Height <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return bounds;
        }

        var sourceRatio = sourceSize.Width / (double)sourceSize.Height;
        var boundsRatio = bounds.Width / (double)bounds.Height;

        if (sourceRatio > boundsRatio)
        {
            var height = (int)Math.Round(bounds.Width / sourceRatio);
            var top = bounds.Top + ((bounds.Height - height) / 2);
            return new RECT(bounds.Left, top, bounds.Right, top + height);
        }

        var width = (int)Math.Round(bounds.Height * sourceRatio);
        var left = bounds.Left + ((bounds.Width - width) / 2);
        return new RECT(left, bounds.Top, left + width, bounds.Bottom);
    }

    internal static bool Intersects(RECT first, RECT second)
    {
        return first.Left < second.Right &&
               first.Right > second.Left &&
               first.Top < second.Bottom &&
               first.Bottom > second.Top;
    }

    internal static void ThrowLastWin32Error(string operation)
    {
        var errorCode = Marshal.GetLastWin32Error();
        throw new Win32InteropException(
            $"{operation} failed (error {errorCode}): {new Win32Exception(errorCode).Message}",
            errorCode);
    }

    internal static void ThrowForHResult(string operation, int hresult)
    {
        if (hresult >= 0)
        {
            return;
        }

        throw new Win32InteropException($"{operation} failed: 0x{hresult:X8}", hresult);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SIZE
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public RECT(int left, int top, int right, int bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }

        public int Width => Right - Left;

        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WINDOWPLACEMENT
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public POINT MinPosition;
        public POINT MaxPosition;
        public RECT NormalPosition;

        public static WINDOWPLACEMENT Create()
        {
            return new WINDOWPLACEMENT
            {
                Length = Marshal.SizeOf<WINDOWPLACEMENT>()
            };
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;

        public static MONITORINFOEX Create()
        {
            return new MONITORINFOEX
            {
                cbSize = Marshal.SizeOf<MONITORINFOEX>(),
                szDevice = string.Empty
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DWM_THUMBNAIL_PROPERTIES
    {
        public int dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fSourceClientAreaOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MARGINS
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;

        public MARGINS(int all)
        {
            Left = Right = Top = Bottom = all;
        }
    }

    internal static void EnableMicaBackdrop(IntPtr hwnd)
    {
        var darkMode = 1;
        DwmSetWindowAttribute(hwnd, 20, ref darkMode, sizeof(int));

        var backdropType = 4;
        DwmSetWindowAttribute(hwnd, 38, ref backdropType, sizeof(int));

        var margins = new MARGINS(-1);
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    internal static void EnableDarkWindowMode(IntPtr hwnd)
    {
        var darkMode = 1;
        DwmSetWindowAttribute(hwnd, 20, ref darkMode, sizeof(int));

        var backdropType = 1;
        DwmSetWindowAttribute(hwnd, 38, ref backdropType, sizeof(int));

        var margins = new MARGINS(-1);
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    internal static void ForceSetForegroundWindow(IntPtr hwnd)
    {
        if (GetForegroundWindow() == hwnd)
        {
            return;
        }

        var currentThread = GetCurrentThreadId();
        var foregroundHwnd = GetForegroundWindow();
        var foregroundThread = foregroundHwnd != IntPtr.Zero
            ? GetWindowThreadProcessId(foregroundHwnd, out _)
            : 0u;

        var attached = foregroundThread != 0 &&
                       foregroundThread != currentThread &&
                       AttachThreadInput(currentThread, foregroundThread, true);

        SetForegroundWindow(hwnd);

        if (attached)
        {
            AttachThreadInput(currentThread, foregroundThread, false);
        }
    }
}
