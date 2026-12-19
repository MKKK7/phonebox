using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Threading;
using Microsoft.Win32;

namespace ColorfulLite
{
    // Created only inside the bridge process after an explicit apply request.
    // No static initializer loads the OEM DLL or touches hardware.
    internal sealed class VendorDevice : IDevice, IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate int ReadDelegate(int page, int offset, int length, ref byte buffer);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate int WriteDelegate(int page, int offset, int length, ref byte buffer);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate int SetDelegate(int command, byte[] buffer, int length);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)] static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr module);
        IntPtr module;
        ReadDelegate read; WriteDelegate write; SetDelegate set;
        EventLog log;
        int completionFloor;
        public static Snapshot ReadCache()
        {
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\AcpiBridge\Parameters", false)) {
                byte[] data = key == null ? null : key.GetValue("AppSettings") as byte[];
                var s = new Snapshot(data, false); s.ValidateDevice(); return s;
            }
        }
        public void Preflight()
        {
            string manufacturer = "", model = "";
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS", false)) {
                if (key != null) { manufacturer = Convert.ToString(key.GetValue("SystemManufacturer")); model = Convert.ToString(key.GetValue("SystemProductName")).Trim(); }
            }
            if (!manufacturer.Equals("COLORFUL", StringComparison.OrdinalIgnoreCase) || !model.Equals("P16 Pro IXA1", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("此版本仅针对已分析的 COLORFUL P16 Pro IXA1，已停止操作。");
            ReadCache();
            using (var service = new ServiceController("CCDCHUService")) {
                if (service.Status != ServiceControllerStatus.Running) throw new InvalidOperationException("原厂 Control Center Hotkey Service 未运行；程序不会替你启动服务。");
            }
            Process[] processes = Process.GetProcessesByName("FnKey");
            bool exists = false; int session = Process.GetCurrentProcess().SessionId;
            foreach (var p in processes) { using (p) { if (p.SessionId == session) exists = true; } }
            if (!exists) throw new InvalidOperationException("当前会话未运行原厂 FnKey 后台。请先正常启动原厂后台。");
            if (!EventLog.Exists("OutLog") || !EventLog.SourceExists("PowerBIOSServer_Out")) throw new InvalidOperationException("原厂事件接口不存在；没有创建或修改系统日志配置。");
            log = new EventLog("OutLog"); log.Source = "PowerBIOSServer_Out";
            // Only the exact DLL bytes inspected for this machine are accepted.
            string dll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"ControlCenter\InsydeDCHU.dll");
            if (!File.Exists(dll)) throw new FileNotFoundException("没有找到原厂 InsydeDCHU.dll，请保留原厂驱动安装。", dll);
            string digest;
            using (var sha = SHA256.Create()) using (var file = File.OpenRead(dll)) digest = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
            if (digest != ExpectedDllHash) throw new InvalidOperationException("原厂 DLL 版本与此构建的静态分析记录不一致，已停止操作。需要重新核对兼容性。");
            module = LoadLibraryEx(dll, IntPtr.Zero, 0x100 | 0x800);
            if (module == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "加载原厂接口失败");
            read = (ReadDelegate)GetDelegate("ReadAppSettings", typeof(ReadDelegate));
            write = (WriteDelegate)GetDelegate("WriteAppSettings", typeof(WriteDelegate));
            set = (SetDelegate)GetDelegate("SetDCHU_Data", typeof(SetDelegate));
        }
        // SHA-256 measured by file hashing only; this DLL has not been executed during development.
        public const string ExpectedDllHash = "430d522c811a5df1037d07714c47316967c015391985e3f9a0915eefc46d328f";
        Delegate GetDelegate(string name, Type type) {
            IntPtr address = GetProcAddress(module, name);
            if (address == IntPtr.Zero) throw new InvalidOperationException("缺少原厂接口：" + name);
            return Marshal.GetDelegateForFunctionPointer(address, type);
        }
        public Snapshot Read()
        {
            if (read == null) throw new InvalidOperationException("接口尚未初始化。");
            byte[] data = new byte[4096];
            foreach (int page in new[] { 0, 1, 4, 7 }) {
                byte[] block = new byte[256];
                int result = read(page, 0, block.Length, ref block[0]);
                if (result <= 0) throw new InvalidOperationException("原厂状态读取失败，返回 " + result + "；未将空缓冲区当作真实状态。");
                Array.Copy(block, 0, data, page * 256, 256);
            }
            var snapshot = new Snapshot(data, true); snapshot.ValidateDevice(); return snapshot;
        }
        public void WriteSetting(int index, byte value)
        {
            // Closed allowlist: no curves, offsets, voltages, DTT flags, or unrelated settings.
            if (index != 0x446 && index != 0x448 && index != 0x449 && index != 0x408 && index != 0x409 && index != 0x11c && index != 0x405) throw new ArgumentException("不允许的设置索引。");
            if (value != 0 && value != 1 && value != 9) throw new ArgumentException("不允许的设置值。");
            byte b = value;
            int result = write(index / 256, index % 256, 1, ref b);
            if (result <= 0) throw new InvalidOperationException("写入原厂设置失败，返回 " + result);
            byte check = 255;
            if (read(index / 256, index % 256, 1, ref check) <= 0 || check != value) throw new InvalidOperationException("原厂设置回读不一致。可能部分生效，未自动重试。");
        }
        public void SendMode(byte mode)
        {
            if (mode < 2 || mode > 4) throw new ArgumentException("不允许的主模式。");
            int count = log.Entries.Count;
            completionFloor = count == 0 ? 0 : log.Entries[count - 1].Index;
            log.WriteEntry("clevocc30^101^" + mode, EventLogEntryType.Information);
        }
        public void WaitCompletion(int mode)
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 12000) {
                int count = log.Entries.Count;
                int requestedModeEntry = 0, completionEntry = 0;
                string expectedModeMessage = "Set PowerMode: " + (mode == 2 ? "performance" : mode == 4 ? "quiet_plus" : "entertainment");
                for (int i = count - 1; i >= Math.Max(0, count - 300); i--) {
                    EventLogEntry entry = log.Entries[i];
                    if (entry.Index <= completionFloor) break;
                    if (!entry.Source.Equals("PowerBIOSServer_Out", StringComparison.OrdinalIgnoreCase)) continue;
                    string message = entry.Message.Trim();
                    if (message == "clevofnkey^202") completionEntry = Math.Max(completionEntry, entry.Index);
                    if (message == expectedModeMessage) requestedModeEntry = Math.Max(requestedModeEntry, entry.Index);
                }
                // An unrelated completion notification by itself is not sufficient.
                if (requestedModeEntry > 0 && completionEntry > requestedModeEntry) {
                    if (Read().At(0x101) != mode) throw new InvalidOperationException("原厂模式被其他程序或快捷键改变，已停止后续操作。");
                    return;
                }
                Thread.Sleep(150);
            }
            throw new System.TimeoutException("未收到原厂完成通知。操作可能已经部分生效，请查看原厂程序；未自动重试或回滚。");
        }
        public void SetFirmwareFan(byte mode)
        {
            if (mode != 1) throw new ArgumentException("直接风扇调用仅允许最大档。");
            int result = set(121, new byte[] { mode, 0, 0, 1 }, 4);
            if (result != 121) throw new InvalidOperationException("原厂风扇请求返回异常：" + result);
        }
        public void Dispose() { if (log != null) log.Dispose(); if (module != IntPtr.Zero) { FreeLibrary(module); module = IntPtr.Zero; } }
    }
}
