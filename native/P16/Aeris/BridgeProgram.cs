using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace ColorfulLite
{
    // 固定命令辅助进程，无网络监听；非法请求在加载厂商 DLL 前退出。
    internal static class BridgeProgram
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate int ReadPackage(int command, byte[] data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr module);

        static void ValidateModel()
        {
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS", false)) {
                string maker = key == null ? "" : Convert.ToString(key.GetValue("SystemManufacturer"));
                string model = key == null ? "" : Convert.ToString(key.GetValue("SystemProductName")).Trim();
                if (!maker.Equals("COLORFUL", StringComparison.OrdinalIgnoreCase) || !model.Equals("P16 Pro IXA1", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("原厂接口仅支持已核验的 COLORFUL P16 Pro IXA1。");
            }
        }

        // 复用原 telemetry.h 的命令 12 和字节布局；不初始化任何写入通道。
        static byte[] ReadTelemetry()
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"ControlCenter\InsydeDCHU.dll");
            if (!File.Exists(path)) throw new InvalidOperationException("未安装原厂驱动，温度和转速暂不可用。");
            using (var sha = SHA256.Create()) using (var file = File.OpenRead(path)) {
                string hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
                if (hash != VendorDevice.ExpectedDllHash) throw new InvalidOperationException("原厂 DLL 版本未核验，温度和转速暂不可用。");
            }
            // 与原厂遥测通道一致：只搜索 DLL 所在目录与系统目录。
            IntPtr module = LoadLibraryEx(path, IntPtr.Zero, 0x100 | 0x800);
            if (module == IntPtr.Zero) throw new InvalidOperationException("原厂读取接口加载失败。");
            try {
                IntPtr address = GetProcAddress(module, "GetDCHU_Data_Buffer");
                if (address == IntPtr.Zero) throw new InvalidOperationException("原厂读取入口不存在。");
                var read = (ReadPackage)Marshal.GetDelegateForFunctionPointer(address, typeof(ReadPackage));
                byte[] data = new byte[256];
                if (read(12, data) != 12 || data[18] == 0 || data[18] >= 130)
                    throw new InvalidOperationException("原厂温度包无效，未使用零值代替。");
                return data;
            } finally { FreeLibrary(module); }
        }

        static void Output(object value) { Console.WriteLine(new JavaScriptSerializer().Serialize(value)); }

        public static int Main(string[] args)
        {
            try {
                bool reading = args.Length == 1 && args[0] == "--read";
                bool applying = args.Length == 2 && args[0] == "--apply";
                if (!reading && !applying) throw new ArgumentException("仅接受 --read 或 --apply 固定组合。");
                Selection selection = applying ? Wire.Decode(args[1]) : null;
                ValidateModel();
                if (reading) {
                    Snapshot snapshot = VendorDevice.ReadCache();
                    byte[] telemetry = null; string warning = null;
                    try { telemetry = ReadTelemetry(); }
                    catch (Exception ex) { warning = ex.Message; }
                    Output(new { ok = true, settings = Convert.ToBase64String(snapshot.Bytes), telemetry = telemetry == null ? null : Convert.ToBase64String(telemetry), warning = warning });
                    return 0;
                }
                bool owned = false;
                // 与原 Aeris 保持同一写锁，避免兼容工具同时操作模式。
                using (var mutex = new Mutex(false, @"Local\ColorfulLite.DeviceWrite")) {
                    try {
                        try { owned = mutex.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
                        if (!owned) throw new InvalidOperationException("另一项模式操作正在进行，请等待完成。");
                        using (var device = new VendorDevice()) {
                            Snapshot result = Executor.Apply(device, selection);
                            Output(new { ok = true, settings = Convert.ToBase64String(result.Bytes) });
                            return 0;
                        }
                    } finally { if (owned) mutex.ReleaseMutex(); }
                }
            } catch (Exception ex) {
                Output(new { ok = false, error = ex.Message });
                return 1;
            }
        }
    }
}
