using System;
using System.Collections.Generic;

namespace ColorfulLite.Lcd
{
    /// <summary>代理与内屏工作进程之间的固定命令编号；不承载任何路径或硬件指令。</summary>
    internal static class LcdCommand
    {
        public const byte Status = 0;
        /// <summary>取得自动保持租约：锁屏期间每两秒续租一次。</summary>
        public const byte Lease = 1;
        public const byte Release = 2;
        /// <summary>强制保持内屏关闭，优先级高于自动策略。</summary>
        public const byte ForceOff = 3;
        /// <summary>取消强制；自动策略仍要求关闭时继续保持。</summary>
        public const byte Restore = 4;

        public static bool IsKnown(byte command) { return command <= Restore; }

        public static string Name(byte command)
        {
            switch (command)
            {
                case Status: return "status";
                case Lease: return "lease";
                case Release: return "release";
                case ForceOff: return "force-off";
                case Restore: return "restore";
                default: return "unknown";
            }
        }
    }

    /// <summary>内屏接口的固定核对项；任何一项不符都不发送厂商命令。</summary>
    internal static class LcdVendor
    {
        public const string Manufacturer = "COLORFUL";
        public const string Product = "P16 Pro IXA1";
        public const string BiosVersion = "1.07.11COLO";
        /// <summary>原厂 FnKey 内屏 DLL 的摘要；只接受这一份，不接受其他版本。</summary>
        public const string DllSha256 = "75a47020d3a9d052e94dcb4e3ad61fb69f20177dd46e20c9a20883d92b83981b";
        /// <summary>厂商唤醒程序的摘要；只取消摘要一致的完整路径。</summary>
        public const string WakeHelperSha256 = "5561d41e4ae54460f0045e1678b2bed87fdcbe45e94236867ee8b3255ff2b9c4";
        /// <summary>厂商内屏命令编号。</summary>
        public const int PanelCommand = 94;
        /// <summary>厂商命令的预期返回值；返回 0 不算成功。</summary>
        public const int ExpectedReturn = 94;

        /// <summary>允许取消的厂商唤醒程序完整路径；其他同名进程不动。</summary>
        public static readonly string[] WakeHelperPaths = new string[]
        {
            @"C:\Windows\System32\DriverStore\FileRepository\acpibridge1.inf_amd64_6172acb3e289f51f\WakePanelUp_Hook.exe",
            @"C:\Program Files (x86)\ControlCenter\WakePanelUp_Hook.exe"
        };

        /// <summary>内屏 DLL 的可信来源：安装目录副本，或原厂 FnKey 的固定版本路径。</summary>
        public static readonly string[] DllPaths = new string[]
        {
            @"C:\Program Files\WindowsApps\CLEVOCO.FnhotkeysandOSD_7.53.9.0_x64__6h6z29zh29qx0\FnKey\InsydeDCHU.dll"
        };
    }

    /// <summary>机型、BIOS、驱动状态与 DLL 摘要的核对结论。</summary>
    internal sealed class LcdVendorGate
    {
        public bool Allowed { get; private set; }
        public string? Reason { get; private set; }

        public LcdVendorGate(string manufacturer, string product, string biosVersion, string dllHash, bool driverRunning)
        {
            if (!Same(manufacturer, LcdVendor.Manufacturer))
            { Reason = "内屏电源接口尚未核验此机型，已禁用。"; return; }
            if (!Same(product, LcdVendor.Product))
            { Reason = "内屏电源接口尚未核验此机型，已禁用。"; return; }
            if (!Same(biosVersion, LcdVendor.BiosVersion))
            { Reason = "内屏电源接口尚未核验此 BIOS 版本，已禁用。"; return; }
            if (!driverRunning)
            { Reason = "原厂 AcpiBridge 驱动未运行，未发送内屏命令。"; return; }
            if (!Same(dllHash, LcdVendor.DllSha256))
            { Reason = "原厂内屏 DLL 版本未核验。"; return; }
            Allowed = true;
        }

        private static bool Same(string value, string expected)
        {
            return !string.IsNullOrEmpty(value) && string.Equals(value.Trim(), expected, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>客户端身份核对：只有同一用户 SID 且同一会话的本地进程可以驱动内屏。</summary>
    internal static class LcdIdentity
    {
        public static bool IsAllowed(string ownerSid, int ownerSession, string clientSid, int clientSession)
        {
            if (string.IsNullOrEmpty(ownerSid) || string.IsNullOrEmpty(clientSid)) return false;
            if (ownerSession <= 0 || clientSession != ownerSession) return false;
            return string.Equals(ownerSid, clientSid, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>强制开关与自动保持租约；两者任一成立就应保持内屏关闭。</summary>
    internal sealed class LcdHoldState
    {
        private readonly long leaseMilliseconds;
        private long leaseUntil;

        public LcdHoldState(long leaseMilliseconds) { this.leaseMilliseconds = leaseMilliseconds; }

        public bool Force { get; private set; }
        public bool Automatic { get; private set; }
        /// <summary>强制关闭与自动策略任一成立，内屏就应保持关闭。</summary>
        public bool Desired { get { return Force || Automatic; } }

        /// <summary>处理管道命令；未知命令不改变状态。</summary>
        public void Apply(byte command, long now)
        {
            switch (command)
            {
                case LcdCommand.Lease:
                    Automatic = true;
                    leaseUntil = now + leaseMilliseconds;
                    break;
                case LcdCommand.Release:
                    Automatic = false;
                    break;
                case LcdCommand.ForceOff:
                    Force = true;
                    break;
                case LcdCommand.Restore:
                    Force = false;
                    break;
            }
        }

        /// <summary>租约到期后自动保持失效；代理异常退出时内屏会恢复。</summary>
        public bool Expire(long now)
        {
            if (Automatic && now > leaseUntil)
            {
                Automatic = false;
                return true;
            }
            return false;
        }

        /// <summary>解锁时释放自动保持，强制关闭不受影响。</summary>
        public void ReleaseAutomatic() { Automatic = false; }
    }

    /// <summary>工作进程一侧的状态机：把命令与事件翻译成厂商调用，并限制失败重试。</summary>
    internal sealed class LcdWorkerController
    {
        private readonly ILcdPanel panel;
        private readonly LcdHoldState hold;
        private readonly Queue<long> repairs = new Queue<long>();

        public LcdWorkerController(ILcdPanel panel, long leaseMilliseconds)
        {
            this.panel = panel;
            hold = new LcdHoldState(leaseMilliseconds);
        }

        /// <summary>本进程当前是否把内屏保持在关闭状态。</summary>
        public bool Owned { get; private set; }
        /// <summary>厂商命令最近一次返回值；不是 94 表示未生效。</summary>
        public int LastReturn { get; private set; }
        /// <summary>最近一次失败原因；成功即清空。</summary>
        public string? Failure { get; private set; }
        /// <summary>计划再次确认关闭的时刻；0 表示没有待办。</summary>
        public long NextOff { get; private set; }
        /// <summary>连续失败次数；达到上限后不再自动重试。</summary>
        public int Failures { get; private set; }
        /// <summary>下一次允许重试的时刻。</summary>
        public long RetryAt { get; private set; }
        /// <summary>窗口内厂商恢复内屏的次数；达到上限即停止补偿。</summary>
        public int Repairs { get { return repairs.Count; } }

        public bool Force { get { return hold.Force; } }
        public bool Automatic { get { return hold.Automatic; } }
        public bool Available { get { return panel.Available; } }

        /// <summary>处理一条管道命令，返回当前状态快照。</summary>
        public LcdStatus Execute(byte command, long now)
        {
            if (!LcdCommand.IsKnown(command))
            {
                Failure = "请求被拒绝";
                return Status();
            }
            bool newlyAutomatic = command == LcdCommand.Lease && !hold.Automatic;
            hold.Apply(command, now);
            if (command >= LcdCommand.ForceOff || newlyAutomatic)
            {
                Failures = 0;
                RetryAt = 0;
            }
            if (command != LcdCommand.Status && Failures < LcdWorkerOptions.MaxFailures && now >= RetryAt)
            {
                try
                {
                    Reconcile(now, LcdCommand.Name(command));
                    Failure = null;
                }
                catch (Exception ex)
                {
                    Failure = ex.Message;
                    Failures++;
                    RetryAt = now + LcdWorkerOptions.RetryDelayMilliseconds;
                }
            }
            return Status();
        }

        /// <summary>维护循环：租约到期、厂商恢复内屏的补偿与失败重试。</summary>
        public LcdStatus Tick(long now)
        {
            try
            {
                hold.Expire(now);
                if (hold.Desired) panel.SuppressVendorWake();
                if (Failures < LcdWorkerOptions.MaxFailures && now >= RetryAt)
                {
                    Reconcile(now, "hold-maintenance");
                    Failure = null;
                }
            }
            catch (Exception ex)
            {
                Failure = ex.Message;
                Failures++;
                RetryAt = now + LcdWorkerOptions.RetryDelayMilliseconds;
            }
            return Status();
        }

        /// <summary>厂商唤醒程序恢复了内屏：在限额内重新关闭。</summary>
        public bool OnVendorWake(long now)
        {
            if (!hold.Desired) return false;
            while (repairs.Count > 0 && now - repairs.Peek() > LcdWorkerOptions.RepairWindowMilliseconds) repairs.Dequeue();
            if (repairs.Count >= LcdWorkerOptions.MaxRepairs)
            {
                Failures = LcdWorkerOptions.MaxFailures;
                Failure = "厂商反复恢复内屏，保持关闭未能确认";
                return false;
            }
            repairs.Enqueue(now);
            NextOff = now;
            return true;
        }

        /// <summary>解锁：释放自动保持；若没有强制关闭则恢复内屏。</summary>
        public void OnSessionUnlocked(long now)
        {
            hold.ReleaseAutomatic();
            try { Reconcile(now, "session-unlock"); }
            catch (Exception ex) { Failure = ex.Message; Failures++; RetryAt = now + LcdWorkerOptions.RetryDelayMilliseconds; }
        }

        /// <summary>睡眠恢复或显示拓扑变化后短暂延后重新确认，避免与系统唤醒动作抢跑。</summary>
        public void OnResume(long now) { if (hold.Desired) { NextOff = now + LcdWorkerOptions.ResumeDelayMilliseconds; Failures = 0; } }
        public void OnDisplayChange(long now) { if (hold.Desired) { NextOff = now + LcdWorkerOptions.DisplayChangeDelayMilliseconds; Failures = 0; } }

        /// <summary>退出前恢复内屏：只有没有强制关闭时才恢复。</summary>
        public void RestoreOnExit(long now)
        {
            try { if (!hold.Force && Owned) SetPanel(false, now, "worker-exit-restore"); }
            catch (Exception ex) { Failure = ex.Message; }
        }

        private void Reconcile(long now, string reason)
        {
            if (hold.Desired)
            {
                panel.SuppressVendorWake();
                if (!Owned || NextOff != 0)
                {
                    if (NextOff != 0 && now < NextOff) return;
                    SetPanel(false, now, reason);
                    NextOff = 0;
                    panel.SuppressVendorWake();
                }
            }
            else if (Owned)
            {
                SetPanel(true, now, reason);
            }
        }

        private void SetPanel(bool on, long now, string reason)
        {
            LastReturn = panel.SetPanelPower(on);
            if (LastReturn != LcdVendor.ExpectedReturn)
                throw new InvalidOperationException("厂商内屏命令返回异常：" + LastReturn.ToString());
            Owned = !on;
        }

        public LcdStatus Status()
        {
            return new LcdStatus
            {
                Available = panel.Available,
                ForceEnabled = hold.Force,
                Owned = Owned,
                AutomaticHold = hold.Automatic,
                Error = Failure,
                LastReturn = LastReturn
            };
        }
    }

    /// <summary>代理一侧的锁屏自动策略：延迟关闭、所有权记录与有限恢复重试。</summary>
    internal sealed class LcdAutoPolicy
    {
        /// <summary>策略是否启用；由电脑端设置决定，默认关闭。</summary>
        public bool Enabled { get; private set; }
        /// <summary>会话是否已锁定；未知时不关闭内屏。</summary>
        public bool Known { get; private set; }
        public bool Locked { get; private set; }
        public bool Suspended { get; private set; }
        /// <summary>本软件是否把内屏关掉了；只恢复自己关闭的内屏。</summary>
        public bool Owned { get; private set; }
        public bool Attempted { get; private set; }
        /// <summary>计划关闭的时刻。</summary>
        public long Due { get; private set; }
        /// <summary>计划恢复的时刻。</summary>
        public long RestoreDue { get; private set; }
        /// <summary>已连续恢复失败次数；达到上限后不再自动恢复。</summary>
        public int RestoreAttempts { get; private set; }
        /// <summary>计划自动保持下次重试的时刻。</summary>
        public long RetryDue { get; private set; }
        /// <summary>连续关闭失败次数。</summary>
        public int OffAttempts { get; private set; }

        public void Setting(bool enabled, long now)
        {
            if (Enabled == enabled) return;
            Enabled = enabled;
            Due = 0;
            Attempted = false;
            OffAttempts = 0;
            RetryDue = 0;
            if (!Enabled)
            {
                RestoreAttempts = 0;
                RestoreDue = now;
            }
            else if (Known && Locked && !Suspended && !Owned)
            {
                Due = now + LcdAutoOptions.LockDelayMilliseconds;
            }
        }

        public void Session(bool locked, long now)
        {
            if (Known && Locked == locked) return;
            Known = true;
            Locked = locked;
            Due = 0;
            Attempted = false;
            OffAttempts = 0;
            RetryDue = 0;
            if (!Locked)
            {
                RestoreAttempts = 0;
                RestoreDue = now;
            }
            else if (Enabled && !Suspended && !Owned)
            {
                Due = now + LcdAutoOptions.LockDelayMilliseconds;
            }
        }

        public void SuspendNow(long now)
        {
            Suspended = true;
            Due = 0;
            RestoreAttempts = 0;
            RestoreDue = now;
        }

        public void ResumeNow(long now)
        {
            if (!Suspended) return;
            Suspended = false;
            Attempted = false;
            if (Known && Locked && Enabled && !Owned) Due = now + LcdAutoOptions.LockDelayMilliseconds;
        }

        public bool ShouldOff(long now)
        {
            return Enabled && Known && Locked && !Suspended && !Owned && !Attempted && Due != 0 && now >= Due;
        }

        public bool ShouldRestore(long now)
        {
            return Owned && (!Enabled || !Locked || Suspended) && RestoreAttempts < LcdAutoOptions.MaxRestoreAttempts && now >= RestoreDue;
        }

        public void BeforeOff()
        {
            Owned = true;
            Attempted = true;
            Due = 0;
        }

        /// <summary>关闭命令失败后只安排有限重试，不伪报内屏已关闭。</summary>
        public void OffFailed(long now)
        {
            Attempted = false;
            OffAttempts++;
            if (OffAttempts >= LcdAutoOptions.MaxOffAttempts)
            {
                Due = 0;
                RetryDue = 0;
            }
            else
            {
                RetryDue = now + LcdAutoOptions.RestoreRetryDelayMilliseconds;
                Due = RetryDue;
            }
        }

        public void RestoreResult(bool success, long now)
        {
            if (success)
            {
                Owned = false;
                RestoreAttempts = 0;
            }
            else
            {
                RestoreAttempts++;
                RestoreDue = now + LcdAutoOptions.RestoreRetryDelayMilliseconds;
            }
        }
    }

    /// <summary>工作进程一侧的固定时限与上限。</summary>
    internal static class LcdWorkerOptions
    {
        /// <summary>高权限工作进程的固定安装位置；客户端只接受这个路径上的工作进程。</summary>
        public const string InstalledPath = @"C:\Program Files\PhoneBox\P16\PhoneBox.P16.Lcd.exe";
        /// <summary>自动保持租约时长；代理每两秒续租。</summary>
        public const long LeaseMilliseconds = 10000;
        /// <summary>失败后重试的等待时间。</summary>
        public const long RetryDelayMilliseconds = 2000;
        /// <summary>连续失败上限；达到后不再自动重试，交由用户处理。</summary>
        public const int MaxFailures = 3;
        /// <summary>厂商恢复内屏的补偿窗口。</summary>
        public const long RepairWindowMilliseconds = 10000;
        /// <summary>窗口内允许的补偿次数。</summary>
        public const int MaxRepairs = 3;
        /// <summary>睡眠恢复后的重新确认延迟。</summary>
        public const long ResumeDelayMilliseconds = 300;
        /// <summary>显示拓扑变化后的重新确认延迟。</summary>
        public const long DisplayChangeDelayMilliseconds = 500;
    }

    /// <summary>代理一侧的固定时限与上限。</summary>
    internal static class LcdAutoOptions
    {
        /// <summary>锁屏后延迟多久关闭内屏；给锁屏动画和显示切换留出时间。</summary>
        public const long LockDelayMilliseconds = 1500;
        /// <summary>恢复失败后的重试间隔。</summary>
        public const long RestoreRetryDelayMilliseconds = 2000;
        /// <summary>恢复重试上限；达到后保留所有权记录并报告错误。</summary>
        public const int MaxRestoreAttempts = 3;
        /// <summary>关闭重试上限；达到后报告错误并停止自动请求。</summary>
        public const int MaxOffAttempts = 3;
        /// <summary>锁屏状态的轮询间隔。</summary>
        public const long PollMilliseconds = 2000;
    }

    /// <summary>内屏工作进程与代理之间的状态快照。</summary>
    internal sealed class LcdStatus
    {
        public bool Available { get; set; }
        public bool ForceEnabled { get; set; }
        public bool Owned { get; set; }
        public bool AutomaticHold { get; set; }
        public string? Error { get; set; }
        public int LastReturn { get; set; }
        /// <summary>工作进程是否以管理员身份运行；只有管理员才能真正关闭内屏。</summary>
        public bool WorkerElevated { get; set; }
    }

    /// <summary>工作进程一侧的厂商接口；测试用替身实现同一形状。</summary>
    internal interface ILcdPanel
    {
        /// <summary>厂商接口是否可用（机型、BIOS、驱动与 DLL 都已核对）。</summary>
        bool Available { get; }
        /// <summary>发送内屏电源命令，返回厂商返回码。</summary>
        int SetPanelPower(bool on);
        /// <summary>取消厂商唤醒程序；返回是否确实取消了一个。</summary>
        bool SuppressVendorWake();
    }
}
