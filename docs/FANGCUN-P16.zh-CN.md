# P16 原厂控制模块

PhoneBox 的 `P16Backend` 直接调用随包的本地辅助程序，不启动或连接旧方寸 HTTP 服务。当前支持已核验的 COLORFUL P16 Pro IXA1：模式、风扇、寂静、低刷新率、原厂温度与转速，以及指定显示器组合的切换、自动验证保存和恢复。LCD 电源及锁屏自动关闭策略尚未移植，界面保留禁用说明，调用返回失败。

## 支持范围

| 操作 | 取值 | 约束 |
| --- | --- | --- |
| `mode` | `performance`、`entertainment`、`quiet` | 使用目标模式记忆的合法风扇策略 |
| `fan` | `auto`、`maximum`、`iqst`、`turbo` | 性能：自动、最大、Turbo；娱乐：自动、最大、IQST；安静：自动、最大 |
| `silent` | `on`、`off` | 仅娱乐＋自动，设备必须报告寂静能力 |
| `low-refresh` | `on`、`off` | 仅安静模式，设备必须报告低刷新率能力 |
| `display` | `23`、`3`、`all` | 固定型号显示器，目标均已连接且可路由 |
| `display-refresh` | `refresh` | 重新采集实际显示状态及 Windows 开机记录 |
| `display-restore` | `restore` | 按上次快照恢复显示意图，并绑定当前 Windows 路由 |
| `lcd` | `on`、`off` | 当前不可用，不执行硬件调用 |

显示器 1 为 `BOE0D55` 内屏，2 为 `SKY0012`，3 为 `EXK1948`。遇到重复型号、未识别的活动显示器、缺失目标显示器或无法路由时拒绝切换，不将部分点亮报告为成功。尚未点亮过且没有模式缓存的屏幕可能没有可用的显示参数，此时需先在 Windows 显示设置中正常启用。

CPU 温度和两个风扇转速来自原厂 `GetDCHU_Data_Buffer(12)`；原厂包里另一个温度字节的含义未经核实，不写入 GPU 温度，GPU 温度、功耗和显存由 PhoneBox 通用遥测提供。本模块不会增加第二套 GPU 采集进程。无效数据保留为空，不用零替代。

后台每两秒刷新一次状态，因此只读路径有 2 秒缓存，避免反复启动辅助进程并加载原厂 DLL；切换组合前一定重新读取当前状态，切换成功后立即更新缓存。

## 原厂依赖与权限

原厂 DLL、驱动、服务和 FnKey 后台由电脑上已有的正规 Control Center 安装提供，仓库和构建产物均不包含它们。模式写入复用 `Aeris` 的预检查、规划和执行逻辑：核对机型、4096 字节状态及能力表、运行中的 `CCDCHUService`、当前会话 FnKey、已有事件通道和原厂 DLL 内容摘要；等待对应模式的完成事件后再设置最大风扇档，最后回读完整组合。

仅接受 `Program Files (x86)/ControlCenter/InsydeDCHU.dll` 的已核验版本，SHA-256 为 `430d522c811a5df1037d07714c47316967c015391985e3f9a0915eefc46d328f`。版本不匹配会停止该通道，不能通过关闭版本检查或复制另一台机器的 DLL 继续运行。接口失败或超时可能已部分生效，模块返回错误，不重试模式写入。

所有辅助进程经 `ToolProcess` 使用固定 `ArgumentList` 启动；手机不能传入命令、脚本路径或地址。显示脚本遵守本机既有 PowerShell 执行策略，不设置绕过参数；组织要求签名时，应由正式发布流程签名脚本。

## 屏幕切换与恢复

显示脚本保留 `StrictTopology` 的实时路由重绑定、参数验证和 `Persistence.ps1` 的独立开机数据库/实时布局回滚。点击后自动完成以下流程：

1. PhoneBox 启动同级恢复看门狗，取得与原工具相同的屏幕互斥锁。
2. 切换脚本保存实时布局和 Windows 开机记录两份快照；看门狗确认快照可读取后才允许切换。
3. 应用布局并回读屏幕集合、分辨率、位置、旋转、缩放及刷新参数。
4. 看门狗自动保存开机配置，再分别核对实时状态和持久化记录；写入完成记录后返回成功。

相同屏幕组合仍执行第 4 步，以补存开机配置。不再要求用户在 20 秒内手动确认。时间限制只用于发现切换进程失联、验证未完成等故障；验证保存成功后不会因用户未确认而回退。

取消手机请求会终止切换进程，但不会连带终止同级恢复进程。切换或验证失败时恢复实时布局；保存发生部分写入时先恢复原 Windows 开机记录，再恢复原实时布局。两者允许不同。恢复失败会明确报告，用户仍可使用恢复入口或 Windows 显示设置。

数据只写入 `%LOCALAPPDATA%/PhoneBox/Fangcun/P16/screens`，不迁移旧方寸私人缓存。`previous.xml` 保存上一次操作前的布局，`modes` 保存已观察到的显示参数，事务文件供独立看门狗读取。PhoneBox 退出后仍在处理的恢复进程可继续完成当前事务。操作系统终止会话或强制结束恢复进程不在此保障范围内。

## 构建与随包布局

Windows 发布时，主项目会自动执行下面的脚本，无需手工先跑一遍：

```powershell
./native/P16/Build.ps1
```

构建脚本使用本机 .NET Framework 4.x 的 x64 C# 编译器，只编译和复制开源模块，不访问硬件。默认输出到已忽略的 `native/P16/build/Fangcun/P16`；可用 `-OutputDirectory` 指定其他输出目录。需要 Windows .NET Framework 4.7.2 或更新版本。

发布包应保留以下结构：

```text
PhoneBoxAgent.exe
Fangcun/P16/
  PhoneBox.P16.exe
  PhoneBox.P16.exe.config
  Aeris-LICENSE
  DisplayConfig-LICENSE
  screens/
    Common.ps1
    Persistence.ps1
    ScreenCommand.ps1
    Watchdog.ps1
    StrictTopology.dll
    vendor/
      DisplayConfig.dll
      DisplayConfigType.ps1xml
      LICENSE
```

主项目注册 `new P16Backend()` 即可，无额外构造依赖。模块级操作串行、权限检查、请求幂等和通用遥测由 PhoneBox 方寸服务统一负责；原厂辅助进程另保留跨进程模式写锁，屏幕看门狗在保存和恢复完成前持续持有屏幕锁。

`PhoneBox.P16.exe` 是 .NET Framework 程序，运行时要求 Windows 上已安装 .NET Framework 4.7.2 或更新版本；缺少时显示辅助程序无法启动，模式与风扇操作随之不可用。

Windows 发布使用单文件宿主。载荷必须以独立文件留在发布目录里：单文件打包会把 `.exe`、`.dll` 收进宿主内部，`PhoneBox.P16.exe` 将无法作为独立进程启动，`StrictTopology.dll` 与 `DisplayConfig.dll` 也不会被脚本加载。主项目因此不走发布项列表，而是在单文件打包之后把整个目录复制到发布包的 `Fangcun/P16`，保留 `screens`、`screens\vendor` 子目录。

## 操作流程

手机的一次请求最多等二十秒，而切屏自身要一分钟以上。因此后台收到请求后先核对权限、设备能力与选项，再确认操作已经开始并立即回 202；操作在后台继续，`/api/state` 的 `fangcun.busy` 标出正在执行的控制项，`fangcun.lastResult` 带出结果。面板据此显示"应用中…"和最终结果，不必等一个跨过手机代理时限的回复。

同一时间只做一项操作：操作期间后台的锁不释放，别的操作收到 409。同一 `requestId` 重复提交返回既有结果，不会让操作跑第二遍。

## 代码来源与离线验证

迁移基线为原方寸 `6616e4ec7d1fd6c339fcbf5d3b85ef644a6e2c92`。组合规划在 `agent/PhoneBox.Agent/Fangcun/P16Core.cs`；原厂接口在 `native/P16/Aeris`；显示布局、持久化逻辑和 DisplayConfig 依赖在 `native/P16/screens`。MIT 许可分别保留在对应目录。

`agent/PhoneBox.Agent.Tests/FangcunP16Tests.cs` 使用内存设备和 `IP16Tools` 替身，覆盖合法组合、完成事件顺序、非法请求零调用、能力拒绝、部分失败无重试、未知风扇策略、取消、显示保存失败和原厂温度包解析，不调用硬件。执行命令：

```powershell
dotnet test agent/PhoneBox.Agent.Tests/PhoneBox.Agent.Tests.csproj --filter FullyQualifiedName~FangcunP16
```

`native/P16/tests/ScreenPersistenceTests.ps1` 是原持久化模块的内存测试，覆盖部分保存、回读失败、持久化确认失败、取消与独立数据库/实时布局回滚。运行它需要当前会话允许执行该迁移来源脚本。禁止以构建或单元测试名义运行 `PhoneBox.P16.exe --read`、`--apply` 或实际屏幕脚本；实机验收应单独安排。

LCD 后续移植必须同时包含：管理员 worker 的可信安装目录、已核验 BIOS 与 DLL、当前用户及会话命名管道校验、原厂唤醒进程精确验证、租约失效恢复，以及锁屏/解锁/休眠策略。单独移植 LCD 命令不能替代这些边界。
