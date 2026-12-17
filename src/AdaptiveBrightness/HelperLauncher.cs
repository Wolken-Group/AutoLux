using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AdaptiveBrightness;

/// <summary>
/// Starts the optional sensor helper (this exe with --helper) in the active console session (HelperMode "System"/"User").
/// "System": the helper gets a copy of the service's SYSTEM token placed into the user session, no process runs as the user.
/// "User":   the helper gets the token of the logged-on user (needs SeTcbPrivilege for WTSQueryUserToken).
/// </summary>
internal sealed class HelperLauncher
{
    private Process? _proc;
    private uint _session = uint.MaxValue;
    private bool _asUser;

    public int Pid => _proc is { HasExited: false } ? _proc.Id : 0;

    /// <summary>Makes sure exactly one helper runs in the active console session. Returns the PID or 0.</summary>
    public int Ensure(bool asUser)
    {
        if (_proc != null && _asUser != asUser) Stop();
        _asUser = asUser;

        uint active = WTSGetActiveConsoleSessionId();
        if (active == uint.MaxValue)
        {
            Stop();
            return 0;
        }

        if (_proc is { HasExited: false })
        {
            if (_session == active) return _proc.Id;
            FileLog.Info($"Aktive Sitzung gewechselt ({_session} -> {active}), starte Helfer neu.");
            Stop();
        }
        else if (_proc != null)
        {
            FileLog.Warn("Sensor-Helfer wurde beendet.");
            _proc.Dispose();
            _proc = null;
        }

        return Start(active);
    }

    private int Start(uint session)
    {
        IntPtr userToken = IntPtr.Zero, primary = IntPtr.Zero, env = IntPtr.Zero;
        try
        {
            if (_asUser)
            {
                if (!WTSQueryUserToken(session, out userToken))
                    return 0; // nobody logged on in this session (e.g. logon screen)
            }
            else
            {
                EnablePrivilege("SeAssignPrimaryTokenPrivilege");
                EnablePrivilege("SeIncreaseQuotaPrivilege");
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_QUERY, out userToken))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken");
            }

            if (!DuplicateTokenEx(userToken, TOKEN_ALL_ACCESS, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primary))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx");

            if (!_asUser)
            {
                // place the copy of the SYSTEM token into the target session
                uint sid = session;
                if (!SetTokenInformation(primary, TokenSessionId, ref sid, sizeof(uint)))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTokenInformation(SessionId)");
            }

            if (!CreateEnvironmentBlock(out env, primary, false))
                env = IntPtr.Zero;

            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Prozesspfad unbekannt.");
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            var cmd = $"\"{exe}\" --helper";

            uint flags = CREATE_NO_WINDOW | (env != IntPtr.Zero ? CREATE_UNICODE_ENVIRONMENT : 0);
            if (!CreateProcessAsUserW(primary, null, cmd, IntPtr.Zero, IntPtr.Zero, false, flags, env,
                    Path.GetDirectoryName(exe), ref si, out var pi))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUser");

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);

            _proc = Process.GetProcessById((int)pi.dwProcessId);
            _session = session;
            FileLog.Info($"Sensor-Helfer gestartet (PID {pi.dwProcessId}, Sitzung {session}, Konto: {(_asUser ? "Benutzer" : "SYSTEM")}).");
            return (int)pi.dwProcessId;
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Sensor-Helfer konnte nicht gestartet werden: {ex.Message}");
            return 0;
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            if (primary != IntPtr.Zero) CloseHandle(primary);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }

    public void Stop()
    {
        try
        {
            if (_proc is { HasExited: false })
            {
                _proc.Kill();
                _proc.WaitForExit(3000);
            }
        }
        catch { /* already gone */ }
        _proc?.Dispose();
        _proc = null;
        _session = uint.MaxValue;
    }

    // ---- Win32 -------------------------------------------------------------------------------

    private const int SecurityImpersonation = 2;
    private const int TokenSessionId = 12;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_ALL_ACCESS = 0xF01FF;
    private const uint SE_PRIVILEGE_ENABLED = 0x2;
    private const int TokenPrimary = 1;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attrs, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr env);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? app, string cmd, IntPtr procAttrs, IntPtr threadAttrs,
        bool inheritHandles, uint flags, IntPtr env, string? currentDir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr token, int infoClass, ref uint info, int length);

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES { public uint Count; public LUID Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, int bufLen, IntPtr prev, IntPtr retLen);

    /// <summary>Enables a privilege that the service token already holds (LocalSystem has both used here).</summary>
    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var tok)) return;
        try
        {
            if (!LookupPrivilegeValueW(null, name, out var luid)) return;
            var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { CloseHandle(tok); }
    }
}
