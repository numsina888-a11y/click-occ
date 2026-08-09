using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using ClickDoc.Capture.Interop;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Session;

/// <summary>
/// 提权检测。
///
/// 为什么需要：Windows 的完整性级别隔离决定了——**非管理员进程无法用 UIA 读取管理员进程的界面**。
/// 用户录到「设备管理器」「注册表编辑器」或以管理员启动的 IDE 时，UIA 会静默返回空，
/// 表现为"这几步识别不出来"。与其让用户困惑，不如明确告诉他："这个窗口以管理员身份运行，
/// 请以管理员身份重启点录后再录制。"
/// </summary>
public sealed class ElevationService
{
    private readonly ILogger<ElevationService> _logger;
    private readonly Lazy<bool> _selfElevated;

    public ElevationService(ILogger<ElevationService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _selfElevated = new Lazy<bool>(DetectSelfElevation, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>点录自身是否以管理员身份运行。</summary>
    public bool IsCurrentProcessElevated => _selfElevated.Value;

    /// <summary>目标窗口所属进程是否提权。查询失败时返回 false（不猜测）。</summary>
    public bool IsWindowElevated(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return false;
        }

        uint pid = NativeMethods.GetProcessIdFromWindow(hwnd);
        return pid != 0 && IsProcessElevated(pid);
    }

    /// <summary>指定进程是否提权。</summary>
    public bool IsProcessElevated(uint processId)
    {
        nint process = nint.Zero;
        nint token = nint.Zero;
        nint buffer = nint.Zero;

        try
        {
            process = NativeMethods.OpenProcess(
                NativeConstants.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process == nint.Zero)
            {
                // 打不开句柄本身就是"对方权限更高"的强信号，但不足以断言，保持 false
                return false;
            }

            if (!NativeMethods.OpenProcessToken(process, NativeConstants.TOKEN_QUERY, out token))
            {
                return false;
            }

            int size = Marshal.SizeOf<TOKEN_ELEVATION>();
            buffer = Marshal.AllocHGlobal(size);
            if (!NativeMethods.GetTokenInformation(token, NativeConstants.TokenElevation, buffer, size, out _))
            {
                return false;
            }

            var elevation = Marshal.PtrToStructure<TOKEN_ELEVATION>(buffer);
            return elevation.TokenIsElevated != 0;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "查询进程 {Pid} 提权状态失败", processId);
            return false;
        }
        finally
        {
            if (buffer != nint.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (token != nint.Zero)
            {
                NativeMethods.CloseHandle(token);
            }

            if (process != nint.Zero)
            {
                NativeMethods.CloseHandle(process);
            }
        }
    }

    /// <summary>
    /// 以管理员身份重启点录。返回是否成功发起（用户在 UAC 弹窗点"否"会返回 false）。
    /// 调用方负责在成功后关闭当前实例。
    /// </summary>
    public bool RestartAsAdmin(string? arguments = null)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            _logger.LogWarning("无法定位自身可执行文件，放弃以管理员身份重启");
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
        };

        if (!string.IsNullOrWhiteSpace(arguments))
        {
            psi.Arguments = arguments;
        }

        try
        {
            Process? started = Process.Start(psi);
            return started is not null;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // 1223 = 用户取消了 UAC
            _logger.LogInformation("以管理员身份重启被取消或失败：{Message}", ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "以管理员身份重启失败");
            return false;
        }
    }

    private bool DetectSelfElevation()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "检测自身提权状态失败");
            return false;
        }
    }
}
