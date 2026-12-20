using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace ColorfulLite.Lcd
{
    /// <summary>
    /// 内屏工作进程与本机代理之间的固定协议：本机命名管道，单字节命令、JSON 回应、单字节确认。
    /// 协议里没有路径、脚本或硬件命令；连接方还必须通过 SID 与会话核对。
    /// </summary>
    internal static class LcdPipe
    {
        public const int InvalidHandle = -1;

        /// <summary>管道名带用户 SID 与会话号：别的用户或别的会话连不上。</summary>
        public static string Name(string sid, int session)
        {
            return @"\\.\pipe\PhoneBox.P16.Lcd.v1." + sid + "." + session.ToString();
        }

        /// <summary>管道只允许本机的系统、管理员和管道属主访问。</summary>
        public static string SecurityDescriptor(string sid)
        {
            return "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;" + sid + ")";
        }
    }

    /// <summary>管道服务端：核对连接方身份后，把命令交给状态机。</summary>
    internal sealed class LcdPipeServer
    {
        private readonly string pipeName;
        private readonly string ownerSid;
        private readonly int ownerSession;
        private IntPtr securityDescriptor = IntPtr.Zero;

        public LcdPipeServer(string pipeName, string ownerSid, int ownerSession)
        {
            this.pipeName = pipeName;
            this.ownerSid = ownerSid;
            this.ownerSession = ownerSession;
        }

        /// <summary>连接方的会话与 SID 必须与工作进程一致，否则拒绝。</summary>
        public bool Allowed(IntPtr pipe)
        {
            uint clientId;
            if (!LcdWin32.GetNamedPipeClientProcessId(pipe, out clientId)) return false;
            uint clientSession;
            if (!LcdWin32.ProcessIdToSessionId(clientId, out clientSession)) return false;
            string clientSid = LcdWin32.ProcessUserSid(clientId);
            return LcdIdentity.IsAllowed(ownerSid, ownerSession, clientSid, (int)clientSession);
        }

        /// <summary>处理一条连接：读取命令、返回状态、等待确认后断开。</summary>
        public void ServeOnce(LcdWorkerController controller, long now)
        {
            IntPtr pipe = LcdWin32.CreateNamedPipe(pipeName,
                LcdWin32.PIPE_ACCESS_DUPLEX | LcdWin32.FILE_FLAG_FIRST_PIPE_INSTANCE,
                LcdWin32.PIPE_TYPE_MESSAGE | LcdWin32.PIPE_READMODE_MESSAGE | LcdWin32.PIPE_WAIT | LcdWin32.PIPE_REJECT_REMOTE_CLIENTS,
                1, 8192, 16, 0, securityDescriptor);
            if (pipe == new IntPtr(LcdPipe.InvalidHandle) || pipe == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法创建内屏控制管道：" + LcdWin32.LastError().Message);
            }
            try
            {
                bool connected = LcdWin32.ConnectNamedPipe(pipe, IntPtr.Zero);
                if (!connected)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 535) throw new InvalidOperationException("内屏控制管道连接失败：" + new System.ComponentModel.Win32Exception(error).Message);
                }
                byte[] command = new byte[1];
                int read;
                string payload;
                if (LcdWin32.ReadFile(pipe, command, 1, out read, IntPtr.Zero) && read == 1 && Allowed(pipe))
                {
                    LcdStatus status = controller.Execute(command[0], now);
                    payload = Serialize(status);
                }
                else
                {
                    payload = Serialize(null);
                }
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                int written;
                LcdWin32.WriteFile(pipe, bytes, bytes.Length, out written, IntPtr.Zero);
                // 客户端读走回应后回一个确认字节，双方据此结束这次会话。
                LcdWin32.ReadFile(pipe, command, 1, out read, IntPtr.Zero);
            }
            finally
            {
                LcdWin32.DisconnectNamedPipe(pipe);
                LcdWin32.CloseHandle(pipe);
            }
        }

        /// <summary>准备管道权限描述符；由调用方在使用完毕后释放。</summary>
        public void Prepare()
        {
            IntPtr group;
            if (!LcdWin32.ConvertStringSecurityDescriptorToSecurityDescriptor(LcdPipe.SecurityDescriptor(ownerSid), 1, out securityDescriptor, out group))
                throw new InvalidOperationException("无法设置内屏控制管道权限。");
        }

        public void Dispose()
        {
            if (securityDescriptor != IntPtr.Zero)
            {
                LcdWin32.LocalFree(securityDescriptor);
                securityDescriptor = IntPtr.Zero;
            }
        }

        /// <summary>状态快照的 JSON 文本；被拒绝时只给出错误，不泄露内部状态。</summary>
        public static string Serialize(LcdStatus status)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            if (status == null)
                return serializer.Serialize(new { ok = false, error = "请求被拒绝" });
            return serializer.Serialize(new
            {
                ok = true,
                available = status.Available,
                forceEnabled = status.ForceEnabled,
                owned = status.Owned,
                automaticHold = status.AutomaticHold,
                error = status.Error,
                lastReturn = status.LastReturn,
                workerElevated = status.WorkerElevated
            });
        }
    }

    /// <summary>管道客户端：先核对服务端身份，再发送固定命令。</summary>
    internal static class LcdPipeClient
    {
        /// <summary>向工作进程发送一条命令并取回 JSON 回应。</summary>
        public static string Request(string pipeName, string expectedServerPath, byte command, int timeoutMilliseconds)
        {
            if (!LcdWin32.WaitNamedPipe(pipeName, timeoutMilliseconds))
                throw new InvalidOperationException("内屏工作进程未运行，请先安装并启动内屏电源组件。");
            IntPtr pipe = LcdWin32.CreateFile(pipeName, LcdWin32.GENERIC_READ | LcdWin32.GENERIC_WRITE, 0, IntPtr.Zero, LcdWin32.OPEN_EXISTING, 0, IntPtr.Zero);
            if (pipe == new IntPtr(LcdPipe.InvalidHandle) || pipe == IntPtr.Zero)
                throw new InvalidOperationException("无法连接内屏工作进程。");
            try
            {
                uint serverId;
                if (!LcdWin32.GetNamedPipeServerProcessId(pipe, out serverId))
                    throw new InvalidOperationException("无法核对内屏工作进程身份。");
                string path = LcdWin32.ProcessPath(serverId);
                if (path == null || !string.Equals(path, expectedServerPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("内屏工作进程身份不匹配。");
                if (!LcdWin32.IsElevatedServer(serverId))
                    throw new InvalidOperationException("内屏工作进程没有管理员权限，内屏不会被关闭。");

                byte[] one = new byte[1];
                one[0] = command;
                int written;
                if (!LcdWin32.WriteFile(pipe, one, 1, out written, IntPtr.Zero) || written != 1)
                    throw new InvalidOperationException("内屏工作进程没有响应。");
                byte[] buffer = new byte[8192];
                int read;
                if (!LcdWin32.ReadFile(pipe, buffer, buffer.Length, out read, IntPtr.Zero) || read <= 0)
                    throw new InvalidOperationException("内屏工作进程没有响应。");
                LcdWin32.WriteFile(pipe, one, 1, out written, IntPtr.Zero);
                return Encoding.UTF8.GetString(buffer, 0, read);
            }
            finally { LcdWin32.CloseHandle(pipe); }
        }
    }
}
