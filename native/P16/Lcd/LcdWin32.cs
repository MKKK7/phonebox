using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace ColorfulLite.Lcd
{
    /// <summary>内屏工作进程用到的 Win32 入口；只做受控的系统调用，不接受外部路径或命令。</summary>
    internal static class LcdWin32
    {
        public const int PIPE_ACCESS_DUPLEX = 0x00000003;
        public const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
        public const uint PIPE_TYPE_MESSAGE = 0x00000004;
        public const uint PIPE_READMODE_MESSAGE = 0x00000002;
        public const uint PIPE_REJECT_REMOTE_CLIENTS = 0x00000008;
        public const uint PIPE_WAIT = 0x00000000;
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint OPEN_EXISTING = 3;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint PROCESS_TERMINATE = 0x0001;
        public const uint TOKEN_QUERY = 0x0008;
        public const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        public const int TokenUser = 1;
        public const int TokenElevation = 20;
        public const uint SE_PRIVILEGE_ENABLED = 0x00000002;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
        public static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")]
        public static extern bool FreeLibrary(IntPtr module);
        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentProcessId();
        [DllImport("kernel32.dll")]
        public static extern ulong GetTickCount64();
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(IntPtr handle, byte[] buffer, int count, out int read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(IntPtr handle, byte[] buffer, int count, out int written, IntPtr overlapped);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateNamedPipe(string name, uint openMode, uint pipeMode, uint instances, uint outputBuffer, uint inputBuffer, uint timeout, IntPtr security);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ConnectNamedPipe(IntPtr pipe, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DisconnectNamedPipe(IntPtr pipe);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern bool WaitNamedPipe(string name, int timeout);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientId);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint serverId);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder buffer, ref int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr token, int infoClass, byte[] buffer, int length, out int returned);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges newState, int bufferLength, IntPtr previous, IntPtr returned);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool LookupPrivilegeValue(string system, string name, out Luid luid);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr text);
        [DllImport("kernel32.dll")]
        public static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out IntPtr group);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool OpenSCManager(string machine, string database, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenService(IntPtr manager, string name, uint access);
        [DllImport("advapi32.dll, SetLastError = true)]
        public static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool CloseServiceHandle(IntPtr handle);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int infoClass, out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")]
        public static extern void WTSFreeMemory(IntPtr buffer);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSUnRegisterSessionNotification(IntPtr window);
        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr EvtSubscribe(IntPtr session, string channel, string path, uint flags, uint minId, uint maxId, EvtCallback callback, IntPtr context, out IntPtr subscription);
        [DllImport("wevtapi.dll", SetLastError = true)]
        public static extern bool EvtRender(IntPtr session, IntPtr handle, uint flags, int size, StringBuilder buffer, out int used, out int properties);
        [DllImport("wevtapi.dll")]
        public static extern bool EvtClose(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        public struct Luid { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        public struct LuidAndAttributes { public Luid Luid; public uint Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        public struct TokenPrivileges { public uint PrivilegeCount; public LuidAndAttributes Privileges; }

        [StructLayout(LayoutKind.Sequential)]
        public struct TokenElevation { public int TokenIsElevated; }

        [StructLayout(LayoutKind.Sequential)]
        public struct ServiceStatus { public uint ServiceType; public uint CurrentState; public uint ControlsAccepted; public uint Win32ExitCode; public uint ServiceSpecificExitCode; public uint CheckPoint; public uint WaitHint; }

        [StructLayout(LayoutKind.Sequential)]
        public struct WtsInfoEx
        {
            public uint Level;
            public uint SessionId;
            public IntPtr UserName;
            public IntPtr DomainName;
            public IntPtr ConnectState;
            public uint SessionFlags;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate bool EvtCallback(IntPtr subscription, int action, IntPtr context, IntPtr handle);

        /// <summary>厂商内屏命令的调用形状：命令号、四个参数字节、长度。</summary>
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate int SetData(int command, byte[] data, int length);

        public static Win32Exception LastError() { return new Win32Exception(Marshal.GetLastWin32Error()); }

        /// <summary>文件摘要；用于核对原厂 DLL 与厂商唤醒程序。</summary>
        public static string Sha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
        }

        /// <summary>读取 BIOS 登记的机型信息；只用于白名单核对。</summary>
        public static string RegistryText(string name)
        {
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS", false))
            {
                return key == null ? "" : Convert.ToString(key.GetValue(name)).Trim();
            }
        }

        /// <summary>原厂驱动服务是否正在运行。</summary>
        public static bool ServiceRunning(string name)
        {
            IntPtr manager = OpenSCManager(null, null, 0x0001);
            if (manager == IntPtr.Zero) return false;
            try
            {
                IntPtr service = OpenService(manager, name, 0x0004);
                if (service == IntPtr.Zero) return false;
                try
                {
                    ServiceStatus status;
                    return QueryServiceStatus(service, out status) && status.CurrentState == 4;
                }
                finally { CloseServiceHandle(service); }
            }
            finally { CloseServiceHandle(manager); }
        }

        /// <summary>当前进程是否以管理员身份运行。</summary>
        public static bool IsElevated()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out token)) return false;
            try
            {
                TokenElevation elevation;
                int returned;
                byte[] buffer = new byte[Marshal.SizeOf(typeof(TokenElevation))];
                IntPtr raw = Marshal.AllocHGlobal(buffer.Length);
                try
                {
                    if (!GetTokenInformation(token, TokenElevation, raw, buffer.Length, out returned)) return false;
                    elevation = (TokenElevation)Marshal.PtrToStructure(raw, typeof(TokenElevation));
                }
                finally { Marshal.FreeHGlobal(raw); }
                return elevation.TokenIsElevated != 0;
            }
            finally { CloseHandle(token); }
        }

        /// <summary>当前用户的 SID；用于管道权限与客户端身份核对。</summary>
        public static string CurrentUserSid()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out token)) throw new InvalidOperationException("读取当前用户失败。");
            try
            {
                int size;
                GetTokenInformation(token, TokenUser, null, 0, out size);
                byte[] buffer = new byte[size];
                IntPtr raw = Marshal.AllocHGlobal(buffer.Length);
                IntPtr text = IntPtr.Zero;
                try
                {
                    if (!GetTokenInformation(token, TokenUser, raw, buffer.Length, out size)) throw new InvalidOperationException("读取当前用户失败。");
                    IntPtr sid = Marshal.ReadIntPtr(raw);
                    if (!ConvertSidToStringSid(sid, out text)) throw new InvalidOperationException("读取当前用户失败。");
                    return Marshal.PtrToStringUni(text);
                }
                finally { if (text != IntPtr.Zero) LocalFree(text); Marshal.FreeHGlobal(raw); }
            }
            finally { CloseHandle(token); }
        }

        /// <summary>取某个进程的登录用户 SID；用于核对管道客户端身份。</summary>
        public static string ProcessUserSid(uint processId)
        {
            IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process == IntPtr.Zero) return null;
            try
            {
                IntPtr token;
                if (!OpenProcessToken(process, TOKEN_QUERY, out token)) return null;
                try
                {
                    int size;
                    GetTokenInformation(token, TokenUser, null, 0, out size);
                    byte[] buffer = new byte[size];
                    IntPtr raw = Marshal.AllocHGlobal(buffer.Length);
                    IntPtr text = IntPtr.Zero;
                    try
                    {
                        if (!GetTokenInformation(token, TokenUser, raw, buffer.Length, out size)) return null;
                        IntPtr sid = Marshal.ReadIntPtr(raw);
                        if (!ConvertSidToStringSid(sid, out text)) return null;
                        return Marshal.PtrToStringUni(text);
                    }
                    finally { if (text != IntPtr.Zero) LocalFree(text); Marshal.FreeHGlobal(raw); }
                }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(process); }
        }

        /// <summary>某个进程是否以管理员身份运行；只有管理员才能真正关闭内屏。</summary>
        public static bool IsElevatedServer(uint processId)
        {
            IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process == IntPtr.Zero) return false;
            try
            {
                IntPtr token;
                if (!OpenProcessToken(process, TOKEN_QUERY, out token)) return false;
                try
                {
                    int size;
                    byte[] buffer = new byte[Marshal.SizeOf(typeof(TokenElevation))];
                    IntPtr raw = Marshal.AllocHGlobal(buffer.Length);
                    try
                    {
                        if (!GetTokenInformation(token, TokenElevation, raw, buffer.Length, out size)) return false;
                        TokenElevation elevation = (TokenElevation)Marshal.PtrToStructure(raw, typeof(TokenElevation));
                        return elevation.TokenIsElevated != 0;
                    }
                    finally { Marshal.FreeHGlobal(raw); }
                }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(process); }
        }

        /// <summary>启用调试权限；厂商唤醒程序需要被结束时用它打开目标进程。</summary>
        public static void EnableDebugPrivilege()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token)) return;
            try
            {
                Luid luid;
                if (!LookupPrivilegeValue(null, "SeDebugPrivilege", out luid)) return;
                TokenPrivileges privileges = new TokenPrivileges();
                privileges.PrivilegeCount = 1;
                privileges.Privileges.Luid = luid;
                privileges.Privileges.Attributes = SE_PRIVILEGE_ENABLED;
                AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(token); }
        }

        /// <summary>查询指定会话是否已锁定；状态未知时返回 null，不按未锁定处理。</summary>
        public static bool? SessionLocked(uint session)
        {
            IntPtr buffer;
            int bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, session, 25, out buffer, out bytes)) return null;
            try
            {
                if (bytes < Marshal.SizeOf(typeof(WtsInfoEx))) return null;
                WtsInfoEx info = (WtsInfoEx)Marshal.PtrToStructure(buffer, typeof(WtsInfoEx));
                if (info.Level != 1) return null;
                if (info.SessionFlags == 0) return true;
                if (info.SessionFlags == 1) return false;
                return null;
            }
            finally { WTSFreeMemory(buffer); }
        }

        /// <summary>进程完整路径；用于核对管道另一端的身份。</summary>
        public static string ProcessPath(uint processId)
        {
            IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process == IntPtr.Zero) return null;
            try
            {
                int size = 32768;
                StringBuilder buffer = new StringBuilder(size);
                if (!QueryFullProcessImageName(process, 0, buffer, ref size)) return null;
                return buffer.ToString();
            }
            finally { CloseHandle(process); }
        }

        /// <summary>系统启动以来的毫秒数换算成开机时刻；用于同一次启动内的所有权判断。</summary>
        public static DateTime BootTime()
        {
            return DateTime.UtcNow - TimeSpan.FromMilliseconds(GetTickCount64());
        }
    }
}
