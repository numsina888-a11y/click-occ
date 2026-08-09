using System.Runtime.InteropServices;

namespace ClickDoc.Capture.Interop;

internal delegate nint HookProc(int nCode, nint wParam, nint lParam);

/// <summary>
/// 全部 P/Invoke 集中于此。优先 [LibraryImport]（.NET 8 源生成），
/// 需要回调委托/复杂封送时才退回 [DllImport]。
/// </summary>
internal static partial class NativeMethods
{
    private const string User32 = "user32.dll";
    private const string Kernel32 = "kernel32.dll";
    private const string Gdi32 = "gdi32.dll";
    private const string Shcore = "shcore.dll";
    private const string Advapi32 = "advapi32.dll";

    // ---------------- 钩子 ----------------

    [DllImport(User32, SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern nint SetWindowsHookExW(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);

    [LibraryImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnhookWindowsHookEx(nint hhk);

    [LibraryImport(User32)]
    internal static partial nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    // ---------------- 消息循环 ----------------

    [DllImport(User32, SetLastError = true)]
    internal static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport(User32)]
    internal static extern nint DispatchMessageW(ref MSG lpMsg);

    [LibraryImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);

    [LibraryImport(Kernel32)]
    internal static partial uint GetCurrentThreadId();

    // ---------------- 全局热键 ----------------

    [LibraryImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnregisterHotKey(nint hWnd, int id);

    // ---------------- 自我排除 ----------------

    [LibraryImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    [LibraryImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetWindowDisplayAffinity(nint hWnd, out uint pdwAffinity);

    // ---------------- 窗口与进程 ----------------

    [LibraryImport(User32)]
    internal static partial nint WindowFromPoint(POINT point);

    [LibraryImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out POINT lpPoint);

    [LibraryImport(User32)]
    internal static partial nint GetAncestor(nint hwnd, uint gaFlags);

    internal const uint GA_ROOT = 2;

    [LibraryImport(User32, SetLastError = true)]
    internal static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport(User32, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern int GetWindowTextW(nint hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport(User32, CharSet = CharSet.Unicode)]
    internal static extern int GetWindowTextLengthW(nint hWnd);

    [LibraryImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetWindowRect(nint hWnd, out RECT lpRect);

    [LibraryImport(User32)]
    internal static partial nint GetForegroundWindow();

    [LibraryImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindow(nint hWnd);

    [LibraryImport(User32)]
    internal static partial int GetSystemMetrics(int nIndex);

    [DllImport(User32, CharSet = CharSet.Unicode)]
    internal static extern int GetClassNameW(nint hWnd, [Out] char[] lpClassName, int nMaxCount);

    // ---------------- DPI / 显示器 ----------------

    [LibraryImport(User32)]
    internal static partial nint MonitorFromPoint(POINT pt, uint dwFlags);

    [LibraryImport(User32)]
    internal static partial nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport(User32, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [LibraryImport(User32)]
    internal static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport(Shcore)]
    internal static partial int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    internal delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, ref RECT lprcMonitor, nint dwData);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    // ---------------- 刷新率探测 ----------------

    [DllImport(User32, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumDisplaySettingsW(
        [MarshalAs(UnmanagedType.LPWStr)] string? lpszDeviceName, uint iModeNum, ref DEVMODE lpDevMode);

    /// <summary>当前显示模式（iModeNum 传 -1）。</summary>
    internal const uint ENUM_CURRENT_SETTINGS = 0xFFFFFFFF;

    /// <summary>枚举全部显示模式（iModeNum 从 0 递增直到返回 false）。</summary>
    internal const uint ENUM_REGISTRY_SETTINGS = 0xFFFFFFFE;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    /// <summary>
    /// 枚举当前显示设备的全部模式，取最大 <c>dmDisplayFrequency</c> 作为"设备最大帧率"。
    /// 失败或未取到时回退 60，绝不抛异常。
    /// </summary>
    internal static int GetMaxRefreshRateHz()
    {
        try
        {
            int maxHz = 0;
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            uint mode = 0;
            while (EnumDisplaySettingsW(null, mode, ref dm))
            {
                if (dm.dmDisplayFrequency > maxHz)
                {
                    maxHz = (int)dm.dmDisplayFrequency;
                }

                mode++;
            }

            return maxHz > 0 ? maxHz : 60;
        }
        catch (Exception)
        {
            return 60;
        }
    }

    // ---------------- 提权检测 ----------------

    [LibraryImport(Kernel32, SetLastError = true)]
    internal static partial nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport(Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint hObject);

    [LibraryImport(Advapi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport(Advapi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetTokenInformation(
        nint tokenHandle,
        int tokenInformationClass,
        nint tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [LibraryImport(Kernel32)]
    internal static partial nint GetCurrentProcess();

    // ---------------- GDI 截图（降级路径） ----------------

    [LibraryImport(User32)]
    internal static partial nint GetDC(nint hWnd);

    [LibraryImport(User32)]
    internal static partial int ReleaseDC(nint hWnd, nint hDC);

    [LibraryImport(Gdi32)]
    internal static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport(Gdi32)]
    internal static partial nint CreateCompatibleBitmap(nint hdc, int width, int height);

    [LibraryImport(Gdi32)]
    internal static partial nint SelectObject(nint hdc, nint hgdiobj);

    [LibraryImport(Gdi32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteObject(nint hObject);

    [LibraryImport(Gdi32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteDC(nint hdc);

    [LibraryImport(Gdi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool BitBlt(
        nint hdcDest, int xDest, int yDest, int wDest, int hDest,
        nint hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport(Gdi32)]
    internal static extern int GetDIBits(
        nint hdc, nint hbm, uint start, uint cLines,
        [Out] byte[]? lpvBits, ref BITMAPINFO lpbmi, uint usage);

    // ---------------- WinRT 激活 + D3D11（WGC 路径） ----------------

    private const string D3D11 = "d3d11.dll";
    private const string WinRtString = "api-ms-win-core-winrt-string-l1-1-0.dll";
    private const string WinRtCore = "api-ms-win-core-winrt-l1-1-0.dll";

    [DllImport(WinRtString, CharSet = CharSet.Unicode)]
    internal static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out nint hstring);

    [DllImport(WinRtString)]
    internal static extern int WindowsDeleteString(nint hstring);

    [DllImport(WinRtCore)]
    internal static extern int RoGetActivationFactory(nint activatableClassId, ref Guid iid, out nint factory);

    [DllImport(D3D11)]
    internal static extern int D3D11CreateDevice(
        nint pAdapter,
        int driverType,
        nint software,
        uint flags,
        nint pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out nint ppDevice,
        out int pFeatureLevel,
        out nint ppImmediateContext);

    [DllImport(D3D11)]
    internal static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    /// <summary>
    /// 取一个 WinRT 运行时类的激活工厂，并以经典 COM 接口形式返回（用于 *Interop 接口）。
    /// 失败返回 <see cref="nint.Zero"/>；调用方负责 Marshal.Release。
    /// </summary>
    internal static nint TryGetActivationFactory(string runtimeClassName, Guid iid)
    {
        nint hstring = nint.Zero;
        try
        {
            int hr = WindowsCreateString(runtimeClassName, runtimeClassName.Length, out hstring);
            if (hr < 0)
            {
                return nint.Zero;
            }

            hr = RoGetActivationFactory(hstring, ref iid, out nint factory);
            return hr < 0 ? nint.Zero : factory;
        }
        catch (DllNotFoundException)
        {
            return nint.Zero;
        }
        catch (EntryPointNotFoundException)
        {
            return nint.Zero;
        }
        finally
        {
            if (hstring != nint.Zero)
            {
                WindowsDeleteString(hstring);
            }
        }
    }

    // ---------------- 辅助封装 ----------------

    internal static string GetWindowTitle(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return string.Empty;
        }

        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }

        var buffer = new char[len + 1];
        int copied = GetWindowTextW(hwnd, buffer, buffer.Length);
        return copied <= 0 ? string.Empty : new string(buffer, 0, copied);
    }

    internal static string GetWindowClassName(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return string.Empty;
        }

        var buffer = new char[256];
        int copied = GetClassNameW(hwnd, buffer, buffer.Length);
        return copied <= 0 ? string.Empty : new string(buffer, 0, copied);
    }

    internal static uint GetProcessIdFromWindow(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return 0;
        }

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }
}
