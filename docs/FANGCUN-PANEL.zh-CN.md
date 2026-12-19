# 方寸设备控制面板（手机端）

PhoneBox 手机端新增 `device-control` 组件和 `p16`、`g15` 两个模板，用于在手机上查看并调整方寸小主机的运行模式、风扇策略和屏幕组合。界面、主题和编辑器沿用 PhoneBox 现有样式，没有引入新的视觉设计，也没有第二套连接方式：面板仍然只连接已配对的电脑，方寸设备就是其中一台电脑。

电脑端实现见 [FANGCUN-P16.zh-CN.md](FANGCUN-P16.zh-CN.md)、[FANGCUN-G15.zh-CN.md](FANGCUN-G15.zh-CN.md)，整体方案见 [FANGCUN-INTEGRATION-PLAN.zh-CN.md](FANGCUN-INTEGRATION-PLAN.zh-CN.md)。

## 组件

`device-control` 只有一个组件类型，P16 和 G15 用同一套界面，由电脑端上报的控件和选项决定内容。

| 选项 | 取值 | 作用 |
| --- | --- | --- |
| `control` | 布尔，默认关 | 允许手机向这台电脑下发设备设置。关闭时组件只读 |
| `group` | `all`（默认）、`thermal`、`display` | 只显示散热类、只显示屏幕类，或全部 |
| `title` | 文本，默认空 | 组件标题。留空时显示电脑端上报的设备名称 |

界面按电脑端上报的顺序分组显示：组标题是控件名，下面是该控件的选项按钮。当前生效的选项按钮带按下状态。控件或选项不可用时按钮变灰，并在按钮下方写明原因——原因由电脑端给出，因此显示的是电脑端的原文。

组件顶部一行说明当前状态：未连接电脑、未打开控制权限、设备不可用、状态过期或正在应用。底部一行是最近一次操作的结果（电脑端的回执）。

## 遥测

CPU 与 GPU 风扇转速是新的两个通用指标，`cpufan` 和 `gpufan`，可以直接用在数值、仪表和趋势组件里：

```json
{ "type": "stat", "options": { "metric": "cpufan" } }
{ "type": "gauge", "options": { "metric": "gpufan" } }
{ "type": "chart", "options": { "metrics": ["cpufan", "gpufan"] } }
```

数值来自状态里的 `pc.cpuFanRpm` 和 `pc.gpuFanRpm`，单位 RPM。传感器缺失时显示为空，不显示 0；风扇停转的 0 是真实读数，照常显示。方寸设备上报的转速会补进这两个通用字段，通用来源有值时以通用来源为准。

## 数据契约

状态的 `fangcun` 段由电脑端给出：

```json
{
  "device": "p16",
  "label": "七彩虹 P16 Pro IXA1",
  "available": true,
  "problem": null,
  "controls": [
    { "id": "mode", "label": "运行模式", "value": "entertainment",
      "choices": [{ "id": "performance", "label": "性能", "enabled": true, "reason": null }],
      "writable": true, "reason": null }
  ],
  "readings": { "cpuTemp": 58, "gpuTemp": 61, "cpuFanRpm": 2100, "gpuFanRpm": 2400,
                "gpuPower": 88, "vramUsedGb": 3.2, "vramTotalGb": 16 },
  "sampledAtMs": 1760000000000,
  "lastResult": "已应用并回读确认：性能",
  "instanceId": "…"
}
```

- `device` 是 `p16`、`g15` 或 `unsupported`；`label` 是设备名称。
- `available` 为假时，`problem` 说明原因，`controls` 为空。
- `controls[].value` 是当前生效的选项 id，`choices[].enabled` 为假时 `choices[].reason` 说明原因。
- `readings` 里没有的数值是 `null`，面板显示为空。
- `sampledAtMs` 是电脑端采样时间。超过 30 秒没有新状态时，面板认为状态过期，不再下发操作，避免按已经过时的情况去改电脑。
- `instanceId` 是本次电脑端进程的标识，切电脑或电脑端重启后变化，用来判断回执是不是过期。

## 下发操作

面板用现有的桥接接口（`POST /agent/api/fangcun/action`，参数放在查询串里，手机不发送请求体）：

```text
POST /api/fangcun/action?widget=<页面id>/<组件id>&action=<控件id>&value=<选项id>&requestId=<本次请求的id>&host=<当前电脑>&target=<电脑端instanceId>
```

`widget` 用页面 id 与组件 id，格式与电脑端布局一致。`requestId` 每次操作生成一次，用来识别重发和过期请求。

电脑端收到有效请求后立即返回 HTTP 202（已开始执行），不等待硬件操作完成。权限未开启时返回 403；`target` 与当前电脑代理实例不匹配时返回 409。响应正文为 `{ "ok": true, "message": "已开始执行，结果会在状态更新后显示。" }`。最终结果由后续状态中的 `busy` 和 `lastResult` 提供。

面板的规则：

- **一次一个操作。** 操作进行中所有按钮禁用，再点一次不会发出第二个请求。
- **不排队、不重试。** 请求只发一次，断线或超时不补发。写操作重发可能重复生效。
- **切电脑后丢弃迟到回执。** 操作期间换了电脑，或电脑端重启（`instanceId` 变化），回来的回执属于旧电脑，面板直接丢弃，不显示、不作用到新电脑。
- **只发已开放的选项。** 面板只发送电脑端标为 `writable` 且 `enabled` 的选项；电脑端收到请求后会重新校验一遍布局权限、设备能力和选项是否仍然有效，两边都通过才执行。

## 模板

- `p16`：七彩虹 P16 笔记本电脑。左边是设备控制组件，右上是 CPU 温度和 CPU 风扇转速，右下是 GPU 温度和 GPU 风扇转速，底部是两条风扇转速的趋势图。
- `g15`：戴尔 G15 笔记本。布局相同，风扇一项换成 G15 的两路风扇增压（0–100%）。

模板里的组件默认打开了 `control`。其他电脑或不需要时可以在编辑器里关掉。

## 屏幕切换

屏幕组合切换由电脑端异步执行：切换、核对实际状态和保存开机配置都在后台完成，手机请求只等待操作受理。电脑端返回 HTTP 202 后，响应表示“已开始执行”，并不代表操作已完成。执行期间 `fangcun.busy` 标明正在处理的控制项，面板显示“正在应用…”并禁用按钮；操作完成后 `busy` 清空，面板显示状态中的 `lastResult`。整个流程没有 20 秒确认弹窗，也不会因切屏超过手机桥接等待时间而报超时。

屏幕操作执行时，面板依据 `busy` 禁用控件；完成后按 `lastResult` 显示回读结果。

## 演示与测试

- `tools/pages/demo.js` 里有模拟的 P16（Windows）和 G15（Linux）设备，状态里带上 `fangcun` 段，`POST /api/fangcun/action` 也按电脑端的规则回应（校验布局权限、设备与选项、目标电脑）。
- `tools/ui-tests/fangcun-device-control.spec.js` 覆盖：只读时按钮禁用且电脑端拒绝、不可用选项及其原因、连续点击只发一个请求、切电脑后迟到回执被丢弃、设备没有控件、电脑离线、演示动作生效、风扇转速数值。
