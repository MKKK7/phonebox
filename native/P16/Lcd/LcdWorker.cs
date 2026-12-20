using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ColorfulLite.Lcd
{
    /// <summary>
    /// 高权限内屏工作进程：持有厂商接口，接收本机代理的固定命令，
    /// 并在锁屏策略要求时保持内屏关闭。进程本身不监听网络。
    /// </summary>
    internal sealed class LcdWorker
    {
        private const int WM_DESTROY = 0x0002;
        private const int WM_POWERBROADCAST = 0x0218;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_QUERYENDSESSION = 0x0011;
        private const int WM_ENDSESSION = 0x0016;
        private const int WM_WTSSESSION_CHANGE = 0x02B1;
        private const int WTS_SESSION_LOCK = 0x7;
        private const int WTS_SESSION_UNLOCK = 0x8;
        private const int PBT_APMSUSPEND = 0x0004;
        private const int PBT_APMRESUMESUSPEND = 0x0007;
        private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
        private const uint NOTIFY_FOR_THIS_SESSION = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct WndClass
        {
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClass(ref WndClass windowClass);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool PostQuitMessage(int exitCode);
        [DllImport("user32.dll")]
        private static extern int GetMessage(out Message message, IntPtr window, uint filterMin, uint filterMax);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Message message);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref Message message);

        [StructLayout(LayoutKind.Sequential)]
        private struct Message { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x; public int y; }

        private static LcdWin32.EvtCallback wakeCallback;
        private static LcdWorker current;

        private readonly string stateDirectory;
        private readonly int session;
        private readonly string ownerSid;
        /// <summary>命令线程与维护线程共享状态机，用同一把锁串行化。</summary>
        private readonly object gate = new object();
        private LcdVendorPanel panel;
        private LcdWorkerController controller;
        private IntPtr window = IntPtr.Zero;
        private IntPtr subscription = IntPtr.Zero;
        private volatile bool wakeSeen;
        private volatile bool ending;
        private bool ownedPersisted;
        private bool forcePersisted;

        private LcdWorker(string stateDirectory, int session, string ownerSid)
        {
            this.stateDirectory = stateDirectory;
            this.session = session;
            this.ownerSid = ownerSid;
        }

        private static long Now() { return (long)LcdWin32.GetTickCount64(); }

        /// <summary>运行工作进程；返回进程退出码。</summary>
        public static int Run()
        {
            string ownerSid;
            int session;
            try
            {
                ownerSid = LcdWin32.CurrentUserSid();
                uint current = LcdWin32.GetCurrentProcessId();
                uint sessionId;
                if (!LcdWin32.ProcessIdToSessionId(current, out sessionId) || sessionId == 0)
                {
                    Console.Error.WriteLine("内屏工作进程必须在交互会话中运行。");
                    return 4;
                }
                session = (int)sessionId;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }

            if (!LcdWin32.IsElevated())
            {
                Console.Error.WriteLine("内屏工作进程需要管理员权限。");
                return 2;
            }
            if (!InProtectedDirectory())
            {
                Console.Error.WriteLine("内屏工作进程必须安装到受保护目录（Program Files）后再以管理员身份运行。");
                return 3;
            }

            using (Mutex single = new Mutex(false, @"Local\PhoneBox.P16.Lcd." + ownerSid))
            {
                bool owned;
                try { owned = single.WaitOne(0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    Console.Error.WriteLine("内屏工作进程已在运行。");
                    return 0;
                }
                try
                {
                    LcdWorker worker = new LcdWorker(StateDirectory(ownerSid), session, ownerSid);
                    return worker.Execute();
                }
                finally { single.ReleaseMutex(); }
            }
        }

        /// <summary>工作进程必须位于只有管理员能写入的目录，避免被替换后提权。</summary>
        private static bool InProtectedDirectory()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            string[] roots = new string[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                if (directory.StartsWith(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>状态目录：按用户分开，只放强制状态、所有权记录和日志。</summary>
        private static string StateDirectory(string sid)
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PhoneBox", "P16Lcd", sid);
            Directory.CreateDirectory(root);
            return root;
        }

        private int Execute()
        {
            current = this;
            Log("worker-start", "{}");
            LcdWin32.EnableDebugPrivilege();
            panel = new LcdVendorPanel(session, Log);
            panel.Prepare();
            controller = new LcdWorkerController(panel, LcdWorkerOptions.LeaseMilliseconds);
            if (!panel.Available)
            {
                Log("vendor-unavailable", "{\"reason\":\"" + panel.Reason + "\"}");
            }
            RestorePersistedForce();
            RestorePersistedOwnership();

            IntPtr windowClass = RegisterWindow();
            if (windowClass != IntPtr.Zero)
            {
                window = CreateWindowEx(0, "PhoneBoxP16Lcd", "PhoneBox P16 LCD", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (window != IntPtr.Zero) LcdWin32.WTSRegisterSessionNotification(window, NOTIFY_FOR_THIS_SESSION);
            }
            SubscribeWakeEvent();

            LcdPipeServer server = new LcdPipeServer(LcdPipe.Name(ownerSid, session), ownerSid, session);
            try { server.Prepare(); }
            catch (Exception ex)
            {
                Log("pipe-prepare-error", "{\"error\":\"" + ex.Message + "\"}");
                return 1;
            }
            Thread serverThread = new Thread(delegate ()
            {
                try
                {
                    while (!ending)
                    {
                        lock (gate)
                        {
                            server.ServeOnce(controller, Now());
                            PersistForce();
                        }
                    }
                }
                catch (Exception ex) { Log("ipc-thread-error", "{\"error\":\"" + ex.Message + "\"}"); }
            });
            serverThread.IsBackground = true;
            serverThread.Start();

            while (!ending)
            {
                Pump();
                long now = Now();
                lock (gate)
                {
                    if (wakeSeen)
                    {
                        wakeSeen = false;
                        controller.OnVendorWake(now);
                    }
                    controller.Tick(now);
                }
                PersistOwnership();
                Thread.Sleep(100);
            }

            lock (gate) controller.RestoreOnExit(Now());
            PersistOwnership();
            if (window != IntPtr.Zero)
            {
                LcdWin32.WTSUnRegisterSessionNotification(window);
                DestroyWindow(window);
            }
            if (subscription != IntPtr.Zero) LcdWin32.EvtClose(subscription);
            server.Dispose();
            panel.Dispose();
            Log("worker-stop", "{}");
            return 0;
        }

        private IntPtr RegisterWindow()
        {
            WndClass windowClass = new WndClass();
            windowClass.lpfnWndProc = WindowProcedure;
            windowClass.hInstance = LcdWin32.GetCurrentProcess();
            windowClass.lpszClassName = "PhoneBoxP16Lcd";
            return new IntPtr(RegisterClass(ref windowClass));
        }

        /// <summary>窗口消息：会话锁定与解锁、电源状态、显示拓扑变化。</summary>
        private static IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (current != null) current.HandleMessage(message, wParam, lParam);
            return DefWindowProc(window, message, wParam, lParam);
        }

        private void HandleMessage(uint message, IntPtr wParam, IntPtr lParam)
        {
            if (message == WM_WTSSESSION_CHANGE)
            {
                uint reason = (uint)lParam.ToInt64();
                lock (gate)
                {
                    if (reason == WTS_SESSION_UNLOCK) controller.OnSessionUnlocked(Now());
                    else if (reason == WTS_SESSION_LOCK) controller.OnResume(Now());
                }
            }
            else if (message == WM_POWERBROADCAST)
            {
                uint eventId = (uint)wParam.ToInt64();
                if (eventId == PBT_APMRESUMEAUTOMATIC || eventId == PBT_APMRESUMESUSPEND || eventId == PBT_APMSUSPEND)
                {
                    lock (gate) controller.OnResume(Now());
                }
            }
            else if (message == WM_DISPLAYCHANGE)
            {
                lock (gate) controller.OnDisplayChange(Now());
            }
            else if (message == WM_ENDSESSION)
            {
                ending = true;
                PostQuitMessage(0);
            }
        }

        private void Pump()
        {
            Message message;
            while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.message == WM_QUERYENDSESSION) return;
                if (message.message == WM_DESTROY) PostQuitMessage(0);
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }

        /// <summary>订阅厂商唤醒事件；订阅不到时只记录，不影响其余功能。</summary>
        private void SubscribeWakeEvent()
        {
            try
            {
                wakeCallback = OnWakeEvent;
                IntPtr created;
                subscription = LcdWin32.EvtSubscribe(IntPtr.Zero, "OutLog", "*", 1, 0, 0, wakeCallback, IntPtr.Zero, out created);
                if (subscription == IntPtr.Zero) subscription = created;
                if (subscription == IntPtr.Zero) Log("wake-subscribe-failed", "{}");
            }
            catch (Exception ex) { Log("wake-subscribe-failed", "{\"error\":\"" + ex.Message + "\"}"); }
        }

        /// <summary>厂商恢复内屏的事件回调；只置标志，实际处理在主循环里做。</summary>
        private bool OnWakeEvent(IntPtr subscriptionHandle, int action, IntPtr context, IntPtr handle)
        {
            if (action != 1) return true;
            try
            {
                StringBuilder xml = new StringBuilder(8192);
                int used;
                int properties;
                if (LcdWin32.EvtRender(IntPtr.Zero, handle, 1, xml.Capacity, xml, out used, out properties))
                {
                    if (xml.ToString().Contains("HookAp, SetWMI(94, 1)")) wakeSeen = true;
                }
            }
            catch (Exception) { }
            return true;
        }

        /// <summary>强制状态跨进程保留：工作进程重启后仍然生效。</summary>
        private void RestorePersistedForce()
        {
            try
            {
                string path = Path.Combine(stateDirectory, "force.json");
                if (!File.Exists(path)) return;
                string text = File.ReadAllText(path);
                if (!text.Contains("\"force\":true")) return;
                lock (gate) controller.RestoreForce(true, Now());
                Log("force-restored", "{}");
            }
            catch (Exception ex) { Log("force-read-error", "{\"error\":\"" + ex.Message + "\"}"); }
        }

        /// <summary>所有权记录只在同一次系统启动、同一会话内用于恢复。</summary>
        private void RestorePersistedOwnership()
        {
            try
            {
                string path = Path.Combine(stateDirectory, "owned.json");
                if (!File.Exists(path)) return;
                string text = File.ReadAllText(path);
                if (!text.Contains("\"owned\":true")) return;
                long boot = ParseLong(Find(text, "\"boot\":"), 0);
                long currentBoot = (long)(DateTime.UtcNow - TimeSpan.FromMilliseconds(LcdWin32.GetTickCount64())).Ticks / TimeSpan.TicksPerMillisecond;
                if (boot == 0 || Math.Abs(currentBoot - boot) > 60000) return;
                ownedPersisted = true;
                lock (gate) controller.RestoreOwnership(true);
                Log("ownership-recovered", "{}");
            }
            catch (Exception ex) { Log("ownership-read-error", "{\"error\":\"" + ex.Message + "\"}"); }
        }

        /// <summary>强制关闭的状态跨进程保留：工作进程重启后仍然生效。</summary>
        private void PersistForce()
        {
            bool force = controller.Force;
            if (force == forcePersisted) return;
            forcePersisted = force;
            try
            {
                WriteAtomic("force.json", "{\"force\":" + (force ? "true" : "false") + "}");
            }
            catch (Exception ex) { Log("force-write-error", "{\"error\":\"" + ex.Message + "\"}"); }
        }

        private void PersistOwnership()        {
            bool owned = controller.Owned;
            if (owned == ownedPersisted) return;
            ownedPersisted = owned;
            try
            {
                long boot = (long)(DateTime.UtcNow - TimeSpan.FromMilliseconds(LcdWin32.GetTickCount64())).Ticks / TimeSpan.TicksPerMillisecond;
                WriteAtomic("owned.json", "{\"owned\":" + (owned ? "true" : "false") + ",\"boot\":" + boot.ToString(CultureInfo.InvariantCulture) + ",\"session\":" + session.ToString(CultureInfo.InvariantCulture) + "}");
            }
            catch (Exception ex) { Log("ownership-write-error", "{\"error\":\"" + ex.Message + "\"}"); }
        }

        /// <summary>写一行日志；超过 1 MiB 保留上一份。</summary>
        private void Log(string reason, string details)
        {
            try
            {
                string path = Path.Combine(stateDirectory, "worker.jsonl");
                if (File.Exists(path) && new FileInfo(path).Length > 1048576)
                {
                    string previous = Path.Combine(stateDirectory, "worker.previous.jsonl");
                    if (File.Exists(previous)) File.Delete(previous);
                    File.Move(path, previous);
                }
                string line = "{\"time\":" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture) +
                    ",\"reason\":\"" + reason + "\",\"session\":" + session.ToString(CultureInfo.InvariantCulture) +
                    ",\"details\":" + (details.Length == 0 ? "{}" : details) + "}";
                using (FileStream stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.WriteLine(line);
                }
            }
            catch (Exception) { }
        }

        private void WriteAtomic(string name, string content)
        {
            string path = Path.Combine(stateDirectory, name);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, content, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
        }

        private static long ParseLong(string text, long fallback)
        {
            if (string.IsNullOrEmpty(text)) return fallback;
            int index = 0;
            while (index < text.Length && (char.IsDigit(text[index]) || text[index] == '-')) index++;
            long value;
            if (long.TryParse(text.Substring(0, index), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
            return fallback;
        }

        private static string Find(string text, string key)
        {
            int index = text.IndexOf(key, StringComparison.Ordinal);
            if (index < 0) return "";
            int start = index + key.Length;
            int end = start;
            while (end < text.Length && text[end] != ',' && text[end] != '}') end++;
            return text.Substring(start, end - start);
        }
    }
}
