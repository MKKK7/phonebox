using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ColorfulLite
{
    internal enum Mode { Performance = 2, Entertainment = 3, Quiet = 4 }
    internal enum Fan { Auto = 0, Maximum = 1, Iqst = 9, Turbo = 64 }

    internal sealed class Selection
    {
        public Mode Mode = Mode.Entertainment;
        public Fan Fan = Fan.Auto;
        public bool Silent = true;
        public bool LowRefresh = true;
        public Selection Copy() { return (Selection)MemberwiseClone(); }
        public bool SilentActive { get { return Mode == Mode.Entertainment && Fan == Fan.Auto && Silent; } }
        public string Summary
        {
            get {
                string s = Names.Mode(Mode) + " / " + Names.Fan(Fan);
                if (Mode == Mode.Entertainment && Fan == Fan.Auto) s += Silent ? " / 寂静开启" : " / 寂静关闭";
                if (Mode == Mode.Quiet && LowRefresh) s += " / 低刷新率";
                return s;
            }
        }
        public void Validate()
        {
            if (Mode != Mode.Performance && Mode != Mode.Entertainment && Mode != Mode.Quiet) throw new ArgumentException("不支持的主模式。");
            if (Array.IndexOf(Names.Fans(Mode), Fan) < 0) throw new ArgumentException("该运行模式不支持此风扇策略。");
        }
    }
    internal static class Names
    {
        public static string Mode(Mode m) { return m == ColorfulLite.Mode.Performance ? "性能" : m == ColorfulLite.Mode.Quiet ? "安静" : "娱乐"; }
        public static string Fan(Fan f) { return f == ColorfulLite.Fan.Maximum ? "最大" : f == ColorfulLite.Fan.Turbo ? "Turbo" : f == ColorfulLite.Fan.Iqst ? "IQST" : "自动"; }
        public static Fan[] Fans(Mode m) {
            if (m == ColorfulLite.Mode.Performance) return new[] { ColorfulLite.Fan.Auto, ColorfulLite.Fan.Maximum, ColorfulLite.Fan.Turbo };
            if (m == ColorfulLite.Mode.Entertainment) return new[] { ColorfulLite.Fan.Auto, ColorfulLite.Fan.Maximum, ColorfulLite.Fan.Iqst };
            return new[] { ColorfulLite.Fan.Auto, ColorfulLite.Fan.Maximum };
        }
    }

    internal sealed class Snapshot
    {
        public readonly byte[] Bytes;
        public readonly bool Live;
        public Snapshot(byte[] bytes, bool live) {
            if (bytes == null || bytes.Length != 4096) throw new ArgumentException("原厂状态长度无效。");
            Bytes = (byte[])bytes.Clone(); Live = live;
        }
        public int At(int offset) { return Bytes[offset]; }
        public void ValidateDevice()
        {
            if (At(0) != 0x65 || At(1) != 0x86 || At(2) != 0x65 || At(3) != 0x86) throw new InvalidOperationException("原厂状态标识不匹配，已停止操作。");
            if (At(0x700) != 1 || At(0x701) != 0) throw new InvalidOperationException("暂不支持此 BIOS 能力表版本。");
            if ((At(0x711) & 0x8c) != 0x8c) throw new InvalidOperationException("此设备的模式能力与已分析机型不同。");
            // This build deliberately supports only the measured RPM/remembered-mode profile.
            if ((At(0x714) & 0x10) == 0) throw new InvalidOperationException("此版本仅支持已分析的 RPM 风扇配置。");
        }
        public void ValidateSelection(Selection s)
        {
            ValidateDevice(); s.Validate();
            if (s.Fan == Fan.Turbo && (At(0x710) & 0x10) == 0) throw new InvalidOperationException("设备未报告 Turbo 风扇支持。");
            if (s.Fan == Fan.Iqst && (At(0x715) & 2) == 0) throw new InvalidOperationException("设备未报告娱乐 IQST 支持。");
            if (s.SilentActive && (At(0x714) & 1) == 0) throw new InvalidOperationException("设备未报告寂静风扇支持。");
            if (s.Mode == Mode.Quiet && s.LowRefresh && At(0x11b) != 1) throw new InvalidOperationException("设备未报告低刷新率支持。");
            if ((At(0x713) & 0x40) != 0) throw new InvalidOperationException("此设备涉及未验证的独显断电流程，已停止操作。");
        }
        public Selection SelectionFor(Mode mode)
        {
            int offset = mode == Mode.Performance ? 0x448 : mode == Mode.Quiet ? 0x446 : 0x449;
            int f = At(offset);
            if (At(0x101) == (int)mode) f = At(0x405);
            Fan fan = f == 1 ? Fan.Maximum : f == 9 && mode == Mode.Entertainment ? Fan.Iqst : Fan.Auto;
            if (mode == Mode.Performance && At(0x408) == 1 && f == 0) fan = Fan.Turbo;
            return new Selection { Mode = mode, Fan = fan, Silent = At(0x409) == 1, LowRefresh = At(0x11c) == 1 };
        }
        public Selection Current()
        {
            int m = At(0x101);
            if (m < 2 || m > 4) throw new InvalidOperationException("当前原厂模式暂不支持：" + m);
            return SelectionFor((Mode)m);
        }
        public string CurrentSummary()
        {
            int m = At(0x101), f = At(0x405);
            if (m < 2 || m > 4) return "原厂模式 " + m + " / 风扇 " + f;
            if (f == 6) return Names.Mode((Mode)m) + " / 原厂自定义（此处不编辑）";
            if (f != 0 && f != 1 && f != 9) return Names.Mode((Mode)m) + " / 原厂风扇策略 " + f;
            return Current().Summary;
        }
        public bool Matches(Selection s)
        {
            int expectedFan = s.Fan == Fan.Maximum ? 1 : s.Fan == Fan.Iqst ? 9 : 0;
            return At(0x101) == (int)s.Mode && At(0x405) == expectedFan
                && (s.Mode != Mode.Performance || At(0x408) == (s.Fan == Fan.Turbo ? 1 : 0))
                && (s.Mode != Mode.Entertainment || s.Fan != Fan.Auto || At(0x409) == (s.Silent ? 1 : 0))
                && (s.Mode != Mode.Quiet || At(0x11c) == (s.LowRefresh ? 1 : 0));
        }
    }

    internal enum OperationKind { WriteSetting, ModeEvent, Completion, FirmwareFan }
    internal sealed class Operation
    {
        public OperationKind Kind;
        public int Index, Value;
        public Operation(OperationKind kind, int index, int value) { Kind = kind; Index = index; Value = value; }
        public override string ToString() { return Kind + " " + Index.ToString("X", CultureInfo.InvariantCulture) + " " + Value; }
    }
    internal static class Planner
    {
        public static List<Operation> Build(Selection s)
        {
            s.Validate();
            var result = new List<Operation>();
            int remembered = s.Mode == Mode.Performance ? 0x448 : s.Mode == Mode.Quiet ? 0x446 : 0x449;
            result.Add(new Operation(OperationKind.WriteSetting, remembered, s.Fan == Fan.Iqst ? 9 : 0));
            if (s.Mode == Mode.Performance) result.Add(new Operation(OperationKind.WriteSetting, 0x408, s.Fan == Fan.Turbo ? 1 : 0));
            if (s.Mode == Mode.Entertainment) result.Add(new Operation(OperationKind.WriteSetting, 0x409, s.Silent ? 1 : 0));
            if (s.Mode == Mode.Quiet) result.Add(new Operation(OperationKind.WriteSetting, 0x11c, s.LowRefresh ? 1 : 0));
            result.Add(new Operation(OperationKind.ModeEvent, 101, (int)s.Mode));
            result.Add(new Operation(OperationKind.Completion, 202, 0));
            // OEM mode switching restores its fan profile. Maximum must follow the completion event.
            if (s.Fan == Fan.Maximum) {
                result.Add(new Operation(OperationKind.FirmwareFan, 1, 1));
                result.Add(new Operation(OperationKind.WriteSetting, 0x405, 1));
            }
            return result;
        }
    }
    internal interface IDevice
    {
        void Preflight();
        Snapshot Read();
        void WriteSetting(int index, byte value);
        void SendMode(byte mode);
        void WaitCompletion(int mode);
        void SetFirmwareFan(byte mode);
    }
    internal static class Executor
    {
        public static Snapshot Apply(IDevice device, Selection selection)
        {
            // Validate the complete request before any write.
            selection.Validate(); device.Preflight(); device.Read().ValidateSelection(selection);
            var plan = Planner.Build(selection);
            foreach (Operation op in plan) {
                switch (op.Kind) {
                    case OperationKind.WriteSetting: device.WriteSetting(op.Index, (byte)op.Value); break;
                    case OperationKind.ModeEvent: device.SendMode((byte)op.Value); break;
                    case OperationKind.Completion: device.WaitCompletion((int)selection.Mode); break;
                    case OperationKind.FirmwareFan: device.SetFirmwareFan((byte)op.Value); break;
                }
            }
            Snapshot final = device.Read();
            if (!final.Matches(selection)) throw new InvalidOperationException("原厂状态未与所选组合一致。操作可能已部分生效；请查看原厂程序。未自动重试或回滚。");
            return final;
        }
    }
    internal static class Wire
    {
        public static string Encode(Selection s) { s.Validate(); return ((int)s.Mode) + "," + ((int)s.Fan) + "," + (s.Silent ? "1" : "0") + "," + (s.LowRefresh ? "1" : "0"); }
        public static Selection Decode(string value) {
            string[] p = value.Split(',');
            if (p.Length != 4 || (p[2] != "0" && p[2] != "1") || (p[3] != "0" && p[3] != "1")) throw new ArgumentException("无效的组合参数。");
            var s = new Selection { Mode = (Mode)int.Parse(p[0], CultureInfo.InvariantCulture), Fan = (Fan)int.Parse(p[1], CultureInfo.InvariantCulture), Silent = p[2] == "1", LowRefresh = p[3] == "1" }; s.Validate(); return s;
        }
    }
}
