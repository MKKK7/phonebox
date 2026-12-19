# G15 Linux 原厂控制部署说明

PhoneBox 直接读取 Dell `alienware_wmi`、调用 `powerprofilesctl`，并通过随包 Python helper 调用 GNOME Mutter 和 logind。手机沿用 PhoneBox 配对连接；G15 不需要 ThermoDesk HTTP 服务，helper 不监听端口。

## 运行条件

- Linux Dell G15，内核已提供 `/sys/class/hwmon/hwmon*/name = alienware_wmi`。温度、风扇转速、两路增压分别读取；缺字段保持为空。
- 电源模式需要 `power-profiles-daemon` 和 `powerprofilesctl`。只提供系统实际列出的省电、平衡、性能选项；切换授权由系统策略决定。
- 屏幕控制需要运行中的 GNOME Mutter 会话、Python 3 和 PyGObject 的 `Gio` / `GLib`。Debian/Ubuntu 对应依赖通常为 `python3`、`python3-gi`、`gir1.2-glib-2.0`。由部署人员按发行版安装，程序不自动安装或提权。
- PhoneBox 必须以登录图形桌面的普通用户运行，继承该会话的 `DBUS_SESSION_BUS_ADDRESS` 和 `XDG_RUNTIME_DIR`；用户服务需具有相同会话环境。不要以 root 运行整个 PhoneBox，也不要通过另一个用户的 DBus 连接控制桌面。
- 通过 logind 的 `SetBrightness` 修改内屏背光，需要当前会话权限。没有可读背光设备时，关闭内屏改为从 GNOME 布局移除内屏输出。

缺少 GNOME 会话只禁用屏幕和内屏控制；风扇、温度和电源模式继续独立工作。

## 双风扇与电源模式

风扇 action 为 `fan`，值为十进制整数 `0` 到 `100`。面板提供每 10% 一档，后端支持范围内每个整数。该值是原厂 `fanN_boost` 的增压百分比，不是目标转速；`0` 仅表示增压值为零，不承诺风扇停止，也不等同于已验证的自动模式。

两路 `fan1_boost`、`fan2_boost` 必须都可读写才允许设置。程序按当前用户实际权限检查，逐路写入并回读；任一路失败会尝试恢复两路原值，恢复不完整时明确报错。文件权限由部署人员针对当前 `alienware_wmi` 设备配置，避免对整个 sysfs 放宽权限；设备重新枚举后需重新应用授权。程序不执行 `sudo`、不改权限、不安装规则。

`mode` 接受 `power-saver`、`balanced`、`performance`。程序先核对当前可用模式，设置后回读；写入或回读失败时恢复原模式。手机不会提交命令、路径或 shell 参数。

## 屏幕与恢复

`display` 接受 `internal`（仅内屏）、`clone`（复制）、`extend`（扩展）、`external`（仅外屏）、`restore`（恢复上次布局）。布局选择使用第一个内屏和第一个外屏；不将更多外屏组合宣称为已支持。复制要求两个屏幕存在共同分辨率及缩放比例。

程序先调用 Mutter 的校验方法，再应用当前会话布局，并回读连接器、模式、位置、缩放、旋转和主屏。采用 temporary 方法，不弹出 20 秒手动确认，也不修改 GNOME 的登录后持久显示配置。

每次修改前，把原布局、屏幕身份、显示模式和背光写入 `$XDG_STATE_HOME/phonebox/g15/display-state.json`；未设置 `XDG_STATE_HOME` 时使用 `~/.local/state/phonebox/g15/`。目录限当前用户访问，同目录文件锁阻止并发 helper 修改，恢复记录经原子替换和磁盘同步后才允许切屏。

- 应用或回读失败：立即恢复原布局和背光，并回读确认；恢复失败保留记录和明确提示。
- helper 或 PhoneBox 在操作中被终止：下一次状态读取发现 `pending` 记录后，禁用普通切换，保留“恢复上次布局”。读取状态本身不会改屏幕。
- 已成功切屏：保留上一个布局供 `restore` 使用；不把恢复记录删除等同于显示设置持久化。
- 恢复时原外屏已拔出、换屏或原模式不存在：使用当前连接的屏幕生成可用布局并恢复可见背光，结果明确提示降级，原布局仍保留供重新连接后恢复。
- GNOME 会话完全不可用时：无法通过此接口恢复，需先恢复图形会话或在电脑端使用系统显示设置。

`lcd` 接受 `on`、`off`。只有存在活动外屏时才允许关闭内屏；背光写零前再次确认活动外屏。开启内屏优先恢复保存布局和亮度，记录跨 helper / PhoneBox 进程重启保留。没有旧记录且背光为零时采用最大亮度的 30% 作为可见恢复值。该能力是 Linux 背光或显示拓扑控制，不代表 P16 原厂 LCD 断电，也不提供锁屏自动关 LCD。

自动回滚依赖进程仍能运行及 GNOME 会话响应。进程被强制终止后使用持久恢复入口，不宣称有独立看门狗自动回滚。外屏热拔出的最终硬件行为由 GNOME/驱动处理，需目标 G15 验证。

## 随包文件

源码位于 [G15Backend.cs](../agent/PhoneBox.Agent/Fangcun/G15Backend.cs) 和 [g15_display.py](../helpers/g15/g15_display.py)。后端查找 `AppContext.BaseDirectory/helpers/g15/g15_display.py`，通过固定参数 `python3 -I <随包路径>` 启动，每次只交换一份标准输入/输出 JSON。第三方错误堆栈和原始命令输出不返回手机。

构建和发布都必须携带以下文件，并保持相对路径：

```text
helpers/g15/g15_display.py
helpers/g15/LICENSE
helpers/g15/SOURCES.txt
```

`PhoneBox.Agent.csproj` 当前的链接条目：

```xml
<None Include="../../helpers/g15/**/*" Exclude="../../helpers/g15/__pycache__/**/*"
      Link="helpers/g15/%(RecursiveDir)%(Filename)%(Extension)"
      CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
```

该条目只对非 Windows 目标生效：G15 是 Linux 机器，Windows 包里不带这个 helper。`__pycache__` 不进包。

安装包必须保留 Python 源文件；不要只分发缓存字节码。helper 根据方寸 GNOME 接口改写，适用 GPLv3，来源与修改声明见 [SOURCES.txt](../helpers/g15/SOURCES.txt)，完整许可见 [LICENSE](../helpers/g15/LICENSE)。它不因仓库主体使用 MIT 而变成 MIT。

## 离线验证与实机验收

离线测试只用临时 sysfs 文件、模拟命令和模拟 DBus，不接触真实风扇或屏幕：

```text
dotnet test agent/PhoneBox.Agent.Tests/PhoneBox.Agent.Tests.csproj --filter FullyQualifiedName~FangcunG15
python -I agent/PhoneBox.Agent.Tests/FangcunG15DisplayTests.py -v
```

Python 测试不依赖 Gio。文件锁和真实磁盘恢复目录的用例仅在 Linux 执行，Windows 显式跳过。目标 G15 的驱动字段对应关系、双风扇真实增压、电源策略授权、GNOME 版本兼容、logind 权限、外屏热插拔及进程终止后的恢复须在获得实机控制授权后逐项验收。
