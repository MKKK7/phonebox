using System;
using System.IO;
using System.Web.Script.Serialization;

namespace ColorfulLite.Lcd
{
    /// <summary>
    /// 内屏辅助程序入口：--worker 运行高权限工作进程，--client 发送一条固定命令。
    /// 不接受路径、脚本或任意硬件命令；参数只有固定几种。
    /// </summary>
    internal static class LcdProgram
    {
        public static int Main(string[] args)
        {
            try
            {
                if (args.Length == 1 && args[0] == "--worker") return LcdWorker.Run();
                if (args.Length == 2 && args[0] == "--client") return RunClient(args[1]);
                Console.Error.WriteLine("用法：--worker 或 --client <status|lease|release|off|on>");
                return 64;
            }
            catch (Exception ex)
            {
                Output(new { ok = false, error = ex.Message });
                return 1;
            }
        }

        /// <summary>客户端模式：连接本机工作进程并转发一条固定命令。</summary>
        private static int RunClient(string name)
        {
            byte command;
            switch (name)
            {
                case "status": command = LcdCommand.Status; break;
                case "lease": command = LcdCommand.Lease; break;
                case "release": command = LcdCommand.Release; break;
                case "off": command = LcdCommand.ForceOff; break;
                case "on": command = LcdCommand.Restore; break;
                default:
                    Output(new { ok = false, error = "不支持的内屏命令。" });
                    return 64;
            }
            string sid = LcdWin32.CurrentUserSid();
            uint sessionId;
            if (!LcdWin32.ProcessIdToSessionId(LcdWin32.GetCurrentProcessId(), out sessionId) || sessionId == 0)
            {
                Output(new { ok = false, error = "内屏控制需要在交互会话中运行。" });
                return 1;
            }
            string response = LcdPipeClient.Request(LcdPipe.Name(sid, (int)sessionId), LcdWorkerOptions.InstalledPath, command, 1000);
            Console.WriteLine(response);
            return 0;
        }

        private static void Output(object value)
        {
            Console.WriteLine(new JavaScriptSerializer().Serialize(value));
        }
    }
}
