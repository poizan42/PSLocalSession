using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace PSLocalSession
{
    /// <summary>
    /// Launches the target PowerShell process under a Windows virtual account.
    /// Runs inside the temporary SYSTEM worker (created through Task Scheduler), because
    /// LogonUserExW with LOGON32_PROVIDER_VIRTUAL needs SeTcbPrivilege, which SYSTEM holds.
    /// </summary>
    public static class VirtualLaunch
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct QUOTA_LIMITS
        {
            public UIntPtr PagedPoolLimit;
            public UIntPtr NonPagedPoolLimit;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public UIntPtr PagefileLimit;
            public long TimeLimit;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID_AND_ATTRIBUTES
        {
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID_AND_ATTRIBUTES Privileges;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROFILEINFO
        {
            public int dwSize;
            public int dwFlags;
            public string lpUserName;
            public string lpProfilePath;
            public string lpDefaultPath;
            public string lpServerName;
            public string lpPolicyPath;
            public IntPtr hProfile;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        private const uint LOGON32_LOGON_BATCH = 4;
        private const uint LOGON32_LOGON_SERVICE = 5;
        private const uint LOGON32_PROVIDER_VIRTUAL = 4;

        private const int ERROR_ACCESS_DENIED = 5;
        private const int ERROR_NONE_MAPPED = 1332;
        private const int ERROR_PRIVILEGE_NOT_HELD = 1314;
        private const int ERROR_LOGON_TYPE_NOT_GRANTED = 1385;

        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

        private const uint CREATE_SUSPENDED = 0x00000004;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const uint CREATE_NO_WINDOW = 0x08000000;

        private const uint WAIT_FAILED = 0xFFFFFFFF;
        private const uint INFINITE = 0xFFFFFFFF;

        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        private const int JobObjectExtendedLimitInformation = 9;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob, int infoClass,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(
            IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValueW(
            string lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState,
            uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LogonUserExW(
            string lpszUsername, string lpszDomain, string lpszPassword,
            uint dwLogonType, uint dwLogonProvider,
            out IntPtr phToken, out IntPtr ppLogonSid,
            out IntPtr ppProfileBuffer, out uint pdwProfileLength,
            out QUOTA_LIMITS pQuotaLimits);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessAsUserW(
            IntPtr hToken,
            string lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LoadUserProfileW(
            IntPtr hToken, ref PROFILEINFO lpProfileInfo);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnloadUserProfile(IntPtr hToken, IntPtr hProfile);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateEnvironmentBlock(
            out IntPtr lpEnvironment, IntPtr hToken,
            [MarshalAs(UnmanagedType.Bool)] bool bInherit);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

        private static void EnablePrivilege(string name)
        {
            IntPtr hToken = IntPtr.Zero;
            if (!OpenProcessToken(GetCurrentProcess(),
                    TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out hToken))
            {
                return;
            }

            try
            {
                LUID luid;
                if (!LookupPrivilegeValueW(null, name, out luid)) return;

                TOKEN_PRIVILEGES state = new TOKEN_PRIVILEGES();
                state.PrivilegeCount = 1;
                state.Privileges.Luid = luid;
                state.Privileges.Attributes = SE_PRIVILEGE_ENABLED;
                AdjustTokenPrivileges(hToken, false, ref state,
                    (uint)Marshal.SizeOf(typeof(TOKEN_PRIVILEGES)), IntPtr.Zero, IntPtr.Zero);
            }
            finally
            {
                CloseHandle(hToken);
            }
        }

        private static IntPtr TryLogon(
            string user, string domain, uint logonType, out int error)
        {
            IntPtr token = IntPtr.Zero;
            IntPtr sid = IntPtr.Zero;
            IntPtr profile = IntPtr.Zero;
            uint profileLength;
            QUOTA_LIMITS quota;

            bool ok = LogonUserExW(user, domain, null, logonType, LOGON32_PROVIDER_VIRTUAL,
                out token, out sid, out profile, out profileLength, out quota);
            error = ok ? 0 : Marshal.GetLastWin32Error();

            if (sid != IntPtr.Zero) LocalFree(sid);
            if (profile != IntPtr.Zero) LocalFree(profile);
            return ok ? token : IntPtr.Zero;
        }

        private static IntPtr LogonVirtual(string user, string domain)
        {
            int error;
            IntPtr token = TryLogon(user, domain, LOGON32_LOGON_SERVICE, out error);
            if (token != IntPtr.Zero) return token;

            int serviceError = error;
            if (serviceError == ERROR_LOGON_TYPE_NOT_GRANTED)
            {
                token = TryLogon(user, domain, LOGON32_LOGON_BATCH, out error);
                if (token != IntPtr.Zero) return token;
            }

            string reason;
            if (serviceError == ERROR_LOGON_TYPE_NOT_GRANTED)
            {
                reason = "the account holds neither 'Log on as a service' nor " +
                         "'Log on as a batch job'. Grant one in Local Security Policy " +
                         "(secpol.msc) > User Rights Assignment.";
            }
            else if (serviceError == ERROR_PRIVILEGE_NOT_HELD || serviceError == ERROR_ACCESS_DENIED)
            {
                reason = "SeTcbPrivilege was not available -- the worker must run as SYSTEM.";
            }
            else if (serviceError == ERROR_NONE_MAPPED)
            {
                reason = "the VIRTUAL provider does not recognise the account in the split " +
                         "DOMAIN\\name form.";
            }
            else
            {
                reason = "SeTcbPrivilege is required (the worker runs as SYSTEM); check the " +
                         "account's logon rights.";
            }

            throw new Win32Exception(serviceError,
                "LogonUserExW through the VIRTUAL provider failed for " + domain + "\\" + user +
                " (error " + serviceError + "): " + reason);
        }

        /// <summary>
        /// Logs the virtual account on, loads and keeps its profile while the child process
        /// runs, starts the process with the virtual token, and waits for it to exit.
        /// The account name must be in DOMAIN\name form (for example IIS APPPOOL\DefaultAppPool).
        /// Returns the child process exit code.
        /// </summary>
        public static int Run(string accountName, string commandLine, string workingDirectory)
        {
            if (string.IsNullOrEmpty(accountName))
            {
                throw new ArgumentException("A virtual account name is required.", "accountName");
            }

            int slash = accountName.LastIndexOf('\\');
            if (slash <= 0 || slash == accountName.Length - 1)
            {
                throw new ArgumentException(
                    "The virtual account '" + accountName + "' is not in DOMAIN\\name form.");
            }

            string domain = accountName.Substring(0, slash);
            string user = accountName.Substring(slash + 1);

            EnablePrivilege("SeTcbPrivilege");
            EnablePrivilege("SeBackupPrivilege");
            EnablePrivilege("SeRestorePrivilege");
            EnablePrivilege("SeAssignPrimaryTokenPrivilege");
            EnablePrivilege("SeIncreaseQuotaPrivilege");

            IntPtr token = IntPtr.Zero;
            IntPtr hProfile = IntPtr.Zero;
            IntPtr hEnvironment = IntPtr.Zero;
            IntPtr hProcess = IntPtr.Zero;
            IntPtr hThread = IntPtr.Zero;
            IntPtr hJob = IntPtr.Zero;
            bool targetExited = false;

            try
            {
                token = LogonVirtual(user, domain);

                PROFILEINFO profileInfo = new PROFILEINFO();
                profileInfo.dwSize = Marshal.SizeOf(typeof(PROFILEINFO));
                profileInfo.dwFlags = 1; // PI_NOUI
                profileInfo.lpUserName = user;
                if (!LoadUserProfileW(token, ref profileInfo))
                {
                    int loadError = Marshal.GetLastWin32Error();
                    throw new Win32Exception(loadError,
                        "LoadUserProfile failed for '" + accountName + "'.");
                }
                hProfile = profileInfo.hProfile;

                if (!CreateEnvironmentBlock(out hEnvironment, token, false))
                {
                    int envError = Marshal.GetLastWin32Error();
                    throw new Win32Exception(envError,
                        "CreateEnvironmentBlock failed for '" + accountName + "'.");
                }

                STARTUPINFO startupInfo = new STARTUPINFO();
                startupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                PROCESS_INFORMATION processInfo;
                StringBuilder mutableCommandLine =
                    new StringBuilder(commandLine, commandLine.Length + 1);

                bool created = CreateProcessAsUserW(
                    token,
                    null,
                    mutableCommandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_SUSPENDED,
                    hEnvironment,
                    workingDirectory,
                    ref startupInfo,
                    out processInfo);
                if (!created)
                {
                    int createError = Marshal.GetLastWin32Error();
                    throw new Win32Exception(createError,
                        "CreateProcessAsUser failed for '" + accountName + "'.");
                }

                hProcess = processInfo.hProcess;
                hThread = processInfo.hThread;

                // The launcher stays alive as long as the target session runs. If it is
                // stopped (for example a failed startup), close-on-job kills the target too.
                IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
                if (job != IntPtr.Zero)
                {
                    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits =
                        new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                    if (SetInformationJobObject(job, JobObjectExtendedLimitInformation,
                            ref limits,
                            (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))) &&
                        AssignProcessToJobObject(job, hProcess))
                    {
                        hJob = job;
                    }
                    else
                    {
                        CloseHandle(job);
                    }
                }

                if (ResumeThread(hThread) == 0xFFFFFFFF)
                {
                    int resumeError = Marshal.GetLastWin32Error();
                    throw new Win32Exception(resumeError, "ResumeThread failed.");
                }

                uint waitResult = WaitForSingleObject(hProcess, INFINITE);
                if (waitResult == WAIT_FAILED)
                {
                    int waitError = Marshal.GetLastWin32Error();
                    throw new Win32Exception(waitError,
                        "Waiting for the target process failed.");
                }
                targetExited = true;

                uint exitCode;
                if (!GetExitCodeProcess(hProcess, out exitCode))
                {
                    int exitError = Marshal.GetLastWin32Error();
                    throw new Win32Exception(exitError,
                        "GetExitCodeProcess failed for the target process.");
                }
                return unchecked((int)exitCode);
            }
            finally
            {
                if (!targetExited && hProcess != IntPtr.Zero)
                {
                    TerminateProcess(hProcess, 1);
                    WaitForSingleObject(hProcess, 5000);
                }
                if (hJob != IntPtr.Zero) CloseHandle(hJob);
                if (hThread != IntPtr.Zero) CloseHandle(hThread);
                if (hProcess != IntPtr.Zero) CloseHandle(hProcess);
                if (hEnvironment != IntPtr.Zero) DestroyEnvironmentBlock(hEnvironment);
                if (hProfile != IntPtr.Zero) UnloadUserProfile(token, hProfile);
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }
    }
}
