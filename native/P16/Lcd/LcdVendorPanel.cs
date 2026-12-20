using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace ColorfulLite.Lcd
{
    /// <summary>
    /// 原厂内屏电源接口：只接受已核验的机型、BIOS、驱动状态和 DLL 摘要，
    /// 厂商命令固定为 SetDCHU_Data(94, …)，返回值必须是 94 才算生效。
    /// </summary>
    internal sealed class LcdVendorPanel : ILcdPanel, IDisposable
    {
        private readonly int session;
        private readonly Action<string, string> log;
        private readonly List<string> trustedWakePaths = new List<string>();
        private readonly List<IntPtr> trustedWakeFiles = new List<IntPtr>();
        private IntPtr module = IntPtr.Zero;
        private LcdWin32.SetData setData = null;
        private string dllPath = "";

        public LcdVendorPanel(int session, Action<string, string> log)
        {
            this.session = session;
            this.log = log;
        }

        public bool Available { get; private set; }
        /// <summary>核对结论的原因；不可用时说明具体哪一项不符。</summary>
        public string Reason { get; private set; }
        /// <summary>厂商唤醒事件是否已订阅；未订阅时不做补偿，需在状态里说明。</summary>
        public bool WakeEventSubscribed { get; private set; }

        /// <summary>核对机型、驱动与 DLL，并加载厂商接口；任何一项不符都不加载。</summary>
        public void Prepare()
        {
            string manufacturer = LcdWin32.RegistryText("SystemManufacturer");
            string product = LcdWin32.RegistryText("SystemProductName");
            string bios = LcdWin32.RegistryText("BIOSVersion");
            bool driverRunning = LcdWin32.ServiceRunning("AcpiBridge");

            string path = FindVerifiedDll();
            string hash = path == null ? "" : LcdWin32.Sha256(path);
            LcdVendorGate gate = new LcdVendorGate(manufacturer, product, bios, hash, driverRunning);
            if (!gate.Allowed)
            {
                Reason = gate.Reason;
                return;
            }
            dllPath = path;
            module = LcdWin32.LoadLibraryEx(path, IntPtr.Zero, 0x100 | 0x800);
            if (module == IntPtr.Zero)
            {
                Reason = "原厂内屏 DLL 加载失败。";
                return;
            }
            IntPtr address = LcdWin32.GetProcAddress(module, "SetDCHU_Data");
            if (address == IntPtr.Zero)
            {
                Reason = "原厂内屏 DLL 缺少厂商接口。";
                LcdWin32.FreeLibrary(module);
                module = IntPtr.Zero;
                return;
            }
            setData = (LcdWin32.SetData)Marshal.GetDelegateForFunctionPointer(address, typeof(LcdWin32.SetData));
            if (!FindTrustedWakeHelper())
            {
                Reason = "未找到经过核验的厂商唤醒程序。";
                LcdWin32.FreeLibrary(module);
                module = IntPtr.Zero;
                return;
            }
            Available = true;
            Reason = "";
        }

        /// <summary>在可信位置查找摘要一致的原厂 DLL；不复制、不下载。</summary>
        private static string FindVerifiedDll()
        {
            List<string> candidates = new List<string>();
            candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "InsydeDCHU.dll"));
            foreach (string path in LcdVendor.DllPaths) candidates.Add(path);
            foreach (string candidate in candidates)
            {
                if (!File.Exists(candidate)) continue;
                try
                {
                    if (string.Equals(LcdWin32.Sha256(candidate), LcdVendor.DllSha256, StringComparison.OrdinalIgnoreCase)) return candidate;
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
            }
            return null;
        }

        /// <summary>核验厂商唤醒程序的完整路径与摘要；只认这两个路径。</summary>
        private bool FindTrustedWakeHelper()
        {
            foreach (string path in LcdVendor.WakeHelperPaths)
            {
                if (!File.Exists(path)) continue;
                string hash;
                try { hash = LcdWin32.Sha256(path); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if (!string.Equals(hash, LcdVendor.WakeHelperSha256, StringComparison.OrdinalIgnoreCase)) continue;
                // 保持句柄打开：文件被替换后摘要不再可信。
                IntPtr handle = LcdWin32.CreateFile(path, LcdWin32.GENERIC_READ, 1, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (handle == new IntPtr(LcdPipe.InvalidHandle) || handle == IntPtr.Zero) continue;
                trustedWakeFiles.Add(handle);
                trustedWakePaths.Add(path);
            }
            return trustedWakePaths.Count > 0;
        }

        /// <summary>发送内屏电源命令：关闭为 00 00 00 00，恢复为 01 00 00 00。</summary>
        public int SetPanelPower(bool on)
        {
            if (setData == null) throw new InvalidOperationException("原厂内屏接口不可用。");
            byte[] data = new byte[4];
            data[0] = on ? (byte)1 : (byte)0;
            return setData(LcdVendor.PanelCommand, data, data.Length);
        }

        /// <summary>
        /// 检查同会话里是否运行着厂商唤醒程序。只认路径与摘要都核对过的那一个；
        /// 是否终止它由单独授权决定，未获授权前不结束任何进程。
        /// </summary>
        public bool SuppressVendorWake()
        {
            bool running = false;
            Process[] processes;
            try { processes = Process.GetProcessesByName("WakePanelUp_Hook"); }
            catch (InvalidOperationException) { return false; }
            foreach (Process process in processes)
            {
                try
                {
                    uint processId = (uint)process.Id;
                    uint processSession;
                    if (!LcdWin32.ProcessIdToSessionId(processId, out processSession)) continue;
                    if ((int)processSession != session) continue;
                    string path = LcdWin32.ProcessPath(processId);
                    if (path == null) continue;
                    bool trusted = false;
                    foreach (string candidate in trustedWakePaths)
                        if (string.Equals(path, candidate, StringComparison.OrdinalIgnoreCase)) { trusted = true; break; }
                    if (!trusted) continue;
                    running = true;
                    log("vendor-wake-helper-running", "{\"pid\":" + processId.ToString() + "}");
                }
                finally { process.Dispose(); }
            }
            return running;
        }

        /// <summary>写一行工作日志；只记录事件与结果，不记录用户数据。</summary>
        public void Dispose()
        {
            foreach (IntPtr handle in trustedWakeFiles) LcdWin32.CloseHandle(handle);
            trustedWakeFiles.Clear();
            if (module != IntPtr.Zero)
            {
                LcdWin32.FreeLibrary(module);
                module = IntPtr.Zero;
            }
        }
    }
}
