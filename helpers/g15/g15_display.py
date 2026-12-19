# SPDX-License-Identifier: GPL-3.0-only
# 基于方寸 unified/hardware.py 的 GNOME Mutter / logind 接口改写。
# 来源与许可证见同目录 SOURCES.txt、LICENSE。此 helper 只处理一次 stdin/stdout JSON，不监听网络。
"""G15 本机会话显示控制。恢复记录先落盘，再改变屏幕；不依赖进程内存。"""
import json
import math
import os
from pathlib import Path
import sys
import time


class HardwareError(Exception):
    """可直接显示给手机的固定错误信息；不包含 DBus 堆栈和本机路径。"""


class GioDesktop:
    DEST = 'org.gnome.Mutter.DisplayConfig'
    PATH = '/org/gnome/Mutter/DisplayConfig'
    IFACE = 'org.gnome.Mutter.DisplayConfig'

    def __init__(self):
        try:
            from gi.repository import Gio, GLib
            self.Gio, self.GLib = Gio, GLib
            self.bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        except Exception as exc:
            raise HardwareError('无法连接 GNOME 会话，请检查 Python Gio 和登录会话。') from exc

    def call(self, method, args=None):
        try:
            return self.bus.call_sync(self.DEST, self.PATH, self.IFACE, method, args,
                                      None, self.Gio.DBusCallFlags.NONE, 3000, None).unpack()
        except Exception as exc:
            raise HardwareError('GNOME 显示调用失败，请检查当前桌面会话。') from exc

    def state(self):
        return self.call('GetCurrentState')

    def apply(self, serial, configs, verify=False):
        # 0 先校验，1 应用到本次会话；不请求带人工确认的持久化方法。
        args = self.GLib.Variant('(uua(iiduba(ssa{sv}))a{sv})',
                                (serial, 0 if verify else 1, configs, {}))
        self.call('ApplyMonitorsConfig', args)

    def set_brightness(self, name, value):
        try:
            system = self.Gio.bus_get_sync(self.Gio.BusType.SYSTEM, None)
            system.call_sync('org.freedesktop.login1', '/org/freedesktop/login1/session/auto',
                             'org.freedesktop.login1.Session', 'SetBrightness',
                             self.GLib.Variant('(ssu)', ('backlight', name, value)),
                             None, self.Gio.DBusCallFlags.NONE, 3000, None)
        except Exception as exc:
            raise HardwareError('logind 无法设置内屏背光，请在电脑端检查会话权限。') from exc


class StateStore:
    """同一用户使用文件锁，原子替换并同步磁盘；只允许当前用户访问恢复记录。"""
    def __init__(self, root=None):
        base = Path(os.environ.get('XDG_STATE_HOME') or Path.home() / '.local/state')
        self.root = Path(root) if root is not None else base / 'phonebox/g15'
        self.path = self.root / 'display-state.json'
        self.lock = None

    def __enter__(self):
        import fcntl
        self.root.mkdir(parents=True, exist_ok=True, mode=0o700)
        if self.root.is_symlink() or self.root.stat().st_uid != os.getuid():
            raise HardwareError('屏幕恢复目录不属于当前用户，请在电脑端检查配置。')
        os.chmod(self.root, 0o700)
        fd = os.open(self.root / 'display.lock', os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
        self.lock = os.fdopen(fd, 'a')
        try:
            fcntl.flock(self.lock.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as exc:
            self.lock.close()
            self.lock = None
            raise HardwareError('另一个屏幕操作正在进行，请稍后重试。') from exc
        return self

    def __exit__(self, *_):
        if self.lock:
            self.lock.close()

    def load(self):
        try:
            if self.path.is_symlink() or self.path.stat().st_size > 131072:
                raise HardwareError('屏幕恢复记录无效，请在电脑端检查。')
            with self.path.open(encoding='utf-8') as stream:
                value = json.load(stream)
            if not isinstance(value, dict) or value.get('version') != 1:
                raise HardwareError('屏幕恢复记录版本不受支持，请在电脑端检查。')
            return value
        except FileNotFoundError:
            return {'version': 1}
        except (ValueError, OSError) as exc:
            raise HardwareError('无法读取屏幕恢复记录，请在电脑端检查文件权限。') from exc

    def save(self, value):
        import tempfile
        fd, name = tempfile.mkstemp(prefix='.display-', dir=self.root)
        try:
            with os.fdopen(fd, 'w', encoding='utf-8') as stream:
                json.dump(value, stream, ensure_ascii=False, allow_nan=False)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(name, self.path)
            directory = os.open(self.root, os.O_DIRECTORY)
            try:
                os.fsync(directory)
            finally:
                os.close(directory)
        finally:
            if os.path.exists(name):
                os.unlink(name)


def connector(monitor):
    return monitor[0][0]


def builtin(monitor):
    return bool(monitor[2].get('is-builtin', False))


def active_connectors(logical):
    return {spec[0] for entry in logical for spec in entry[5]}


def mode_for(monitor):
    modes = monitor[1]
    if not modes:
        raise HardwareError('显示器没有可用模式，请重新连接屏幕。')
    return next((m for m in modes if m[6].get('is-current')),
                next((m for m in modes if m[6].get('is-preferred')), modes[0]))


def mode_scale(mode):
    scales = mode[5]
    if 1.0 in scales:
        return 1.0
    preferred = float(mode[4])
    if preferred in scales and preferred > 0:
        return preferred
    raise HardwareError('显示器没有可用的缩放比例。')


def layout_value(monitors, logical):
    active = active_connectors(logical)
    internal = {connector(m) for m in monitors if builtin(m)}
    if not active:
        return None
    if len(logical) == 1 and len(logical[0][5]) > 1:
        return 'clone'
    if len(logical) > 1:
        return 'extend'
    return 'internal' if active & internal else 'external'


def plan_layout(value, monitors):
    internal = [m for m in monitors if builtin(m)][:1]
    external = [m for m in monitors if not builtin(m)][:1]
    selected = internal if value == 'internal' else external if value == 'external' else internal + external
    if not selected or value in ('clone', 'extend') and (not internal or not external):
        raise HardwareError('所需内屏或外接屏幕未连接。')
    if value == 'clone':
        # 复制需要相同逻辑大小和双方都支持的缩放，不能只取交集分辨率后硬设 1 倍。
        pairs = []
        for first in selected[0][1]:
            for second in selected[1][1]:
                common = set(first[5]) & set(second[5])
                if first[1:3] == second[1:3] and common:
                    pairs.append((first, second, 1.0 if 1.0 in common else min(common)))
        if not pairs:
            raise HardwareError('两个屏幕没有共同的分辨率和缩放比例。')
        first, second, scale = max(pairs, key=lambda p: p[0][1] * p[0][2])
        return [(0, 0, scale, 0, True,
                 [(connector(m), mode[0], {}) for m, mode in zip(selected, (first, second))])]
    configs, x = [], 0
    for index, monitor in enumerate(selected):
        mode = mode_for(monitor)
        scale = mode_scale(mode)
        configs.append((x, 0, scale, 0, index == 0, [(connector(monitor), mode[0], {})]))
        x += math.ceil(mode[1] / scale)
    return configs


def capture(monitors, logical, backlights):
    """只保存重放所需的 JSON 标量；恢复时重新匹配在线连接器与模式。"""
    lookup = {connector(m): m for m in monitors}
    result = []
    for x, y, scale, transform, primary, specs, _ in logical:
        entries = []
        for spec in specs:
            monitor = lookup.get(spec[0])
            if monitor is None:
                raise HardwareError('屏幕连接状态已变化，请刷新后重试。')
            mode = mode_for(monitor)
            entries.append({'connector': spec[0], 'identity': list(monitor[0]), 'mode': mode[0],
                            'width': mode[1], 'height': mode[2], 'refresh': mode[3]})
        if entries:
            result.append({'x': x, 'y': y, 'scale': scale, 'transform': transform,
                           'primary': primary, 'monitors': entries})
    if not result:
        raise HardwareError('当前没有活动屏幕，不能保存恢复布局。')
    brightness = read_backlight(backlights)
    return {'layout': result, 'brightness': brightness}


def restore_plan(snapshot, monitors):
    lookup = {connector(m): m for m in monitors}
    configs = []
    for entry in snapshot['layout']:
        specs = []
        for saved in entry['monitors']:
            monitor = lookup.get(saved['connector'])
            # 连接器名称相同也可能已经换屏，不将旧布局套到另一台设备。
            if monitor is None or list(monitor[0]) != saved['identity']:
                raise HardwareError('原屏幕已断开或更换，请先重新连接后恢复布局。')
            mode = next((m for m in monitor[1] if m[0] == saved['mode']), None)
            if mode is None:
                mode = next((m for m in monitor[1] if m[1] == saved['width'] and m[2] == saved['height']
                             and abs(m[3] - saved['refresh']) < 0.1), None)
            if mode is None or entry['scale'] not in mode[5]:
                raise HardwareError('原显示模式已不可用，请在电脑端检查屏幕设置。')
            specs.append((connector(monitor), mode[0], {}))
        configs.append((entry['x'], entry['y'], entry['scale'], entry['transform'], entry['primary'], specs))
    if not configs or not any(c[5] for c in configs):
        raise HardwareError('恢复布局没有活动屏幕，已拒绝应用。')
    return configs


def read_backlight(root):
    try:
        for path in sorted(Path(root).iterdir()):
            try:
                current = int((path / 'brightness').read_text().strip())
                maximum = int((path / 'max_brightness').read_text().strip())
                if maximum > 0 and 0 <= current <= maximum:
                    return {'name': path.name, 'value': current, 'max': maximum}
            except (OSError, ValueError):
                continue
    except OSError:
        pass
    return None


class DisplayController:
    def __init__(self, desktop, store, backlights='/sys/class/backlight', wait=time.sleep):
        self.desktop, self.store, self.backlights, self.wait = desktop, store, backlights, wait

    def status(self):
        _, monitors, logical, _ = self.desktop.state()
        saved = self.store.load()
        active = active_connectors(logical)
        internal = {connector(m) for m in monitors if builtin(m)}
        external = {connector(m) for m in monitors if not builtin(m)}
        light = read_backlight(self.backlights)
        lcd_on = bool(active & internal) and (light is None or light['value'] != 0)
        choices = []
        pending = bool(saved.get('pending'))
        for value, label in [('internal', '仅内屏'), ('clone', '复制'), ('extend', '扩展'), ('external', '仅外屏')]:
            reason = None
            if pending:
                reason = '上次屏幕操作未完成，请先恢复上次布局。'
            elif saved.get('lcd'):
                reason = '内屏已关闭，请先开启内屏或恢复上次布局。'
            else:
                try:
                    plan_layout(value, monitors)
                except HardwareError as exc:
                    reason = str(exc)
            choices.append({'id': value, 'label': label, 'enabled': reason is None, 'reason': reason})
        recoverable = any(saved.get(k) for k in ('pending', 'lcd', 'lastDisplay'))
        choices.append({'id': 'restore', 'label': '恢复上次布局', 'enabled': recoverable,
                        'reason': None if recoverable else '没有保存的恢复布局。'})
        reason = '上次屏幕操作未完成，请恢复上次布局。' if pending else None
        display = {'id': 'display', 'label': '屏幕组合', 'value': layout_value(monitors, logical),
                   'choices': choices, 'writable': any(c['enabled'] for c in choices), 'reason': reason}
        off_reason = reason or ('没有检测到内置屏幕。' if not internal else
                               '没有活动外屏，不能关闭唯一屏幕。' if not active & external else None)
        lcd = {'id': 'lcd', 'label': '内屏', 'value': ('on' if lcd_on else 'off') if internal else None,
               'choices': [{'id': 'on', 'label': '开启', 'enabled': bool(internal) and not pending,
                            'reason': reason or (None if internal else '没有检测到内置屏幕。')},
                           {'id': 'off', 'label': '关闭', 'enabled': off_reason is None, 'reason': off_reason}],
               'writable': bool(internal) and not pending, 'reason': reason or (None if internal else '没有检测到内置屏幕。')}
        return {'ok': True, 'controls': [display, lcd]}

    def verify_config(self, configs):
        expected = {(c[0], c[1], round(c[2], 4), c[3], bool(c[4]), tuple(sorted((s[0], s[1]) for s in c[5]))) for c in configs}
        for attempt in range(5):
            _, monitors, logical, _ = self.desktop.state()
            lookup = {connector(m): m for m in monitors}
            actual = set()
            try:
                for c in logical:
                    specs = tuple(sorted((s[0], mode_for(lookup[s[0]])[0]) for s in c[5]))
                    actual.add((c[0], c[1], round(c[2], 4), c[3], bool(c[4]), specs))
            except (KeyError, HardwareError):
                actual = set()
            if actual == expected:
                return
            if attempt < 4:
                self.wait(0.15)
        raise HardwareError('屏幕布局回读与请求不一致。')

    def apply_checked(self, configs):
        serial, _, _, _ = self.desktop.state()
        self.desktop.apply(serial, configs, verify=True)
        # 校验后重新读取 serial，避免使用过期的 GNOME 配置序号。
        serial, _, _, _ = self.desktop.state()
        self.desktop.apply(serial, configs)
        self.verify_config(configs)

    def restore_snapshot(self, snapshot, allow_fallback=False):
        _, monitors, _, _ = self.desktop.state()
        exact = True
        try:
            configs = restore_plan(snapshot, monitors)
        except HardwareError:
            if not allow_fallback:
                raise
            # 用户主动恢复时外屏可能已拔出。先恢复可见内屏，仍保留原记录以便重新接屏后恢复。
            has_internal = any(builtin(m) for m in monitors)
            has_external = any(not builtin(m) for m in monitors)
            choice = 'extend' if has_internal and has_external else 'internal' if has_internal else 'external'
            configs = plan_layout(choice, monitors)
            exact = False
        self.apply_checked(configs)
        light = snapshot.get('brightness')
        current = read_backlight(self.backlights)
        if light is not None:
            matching = current is not None and current['name'] == light['name'] and current['max'] == light['max']
            if not matching and not allow_fallback:
                raise HardwareError('原背光设备已变化，请在电脑端恢复亮度。')
            if matching:
                # 明确的恢复入口必须保留可见屏幕；原记录为黑屏时采用可见亮度。
                value = light['value']
                internal = {connector(m) for m in monitors if builtin(m)}
                active = {spec[0] for config in configs for spec in config[5]}
                if allow_fallback and value == 0 and not active - internal:
                    value = max(1, current['max'] * 30 // 100)
                    exact = False
                self.set_light(light['name'], value)
            elif current is not None:
                if current['value'] == 0:
                    self.set_light(current['name'], max(1, current['max'] * 30 // 100))
                exact = False
        elif allow_fallback and current is not None and current['value'] == 0:
            self.set_light(current['name'], max(1, current['max'] * 30 // 100))
            exact = False
        return exact

    def set_light(self, name, value):
        if value == 0:
            _, monitors, logical, _ = self.desktop.state()
            internal = {connector(m) for m in monitors if builtin(m)}
            if not active_connectors(logical) - internal:
                raise HardwareError('没有活动外屏，不能关闭唯一屏幕。')
        self.desktop.set_brightness(name, value)
        for attempt in range(5):
            light = read_backlight(self.backlights)
            if light is not None and light['name'] == name and light['value'] == value:
                return
            if attempt < 4:
                self.wait(0.15)
        raise HardwareError('背光亮度回读与请求不一致。')

    def execute(self, action, value):
        saved = self.store.load()
        if action == 'display' and value == 'restore':
            target = saved.get('pending') or saved.get('lcd') or saved.get('lastDisplay')
            if not target:
                raise HardwareError('没有保存的恢复布局。')
            exact = self.restore_snapshot(target, allow_fallback=True)
            self.store.save({'version': 1} if exact else {'version': 1, 'lastDisplay': target})
            return {'ok': True, 'message': '已恢复保存的屏幕布局和背光，并已回读确认。' if exact else
                    '原屏幕或模式已变化，已恢复当前可用屏幕和可见背光；原布局仍保留在恢复入口。'}
        if saved.get('pending'):
            raise HardwareError('上次屏幕操作未完成，请先恢复上次布局。')
        serial, monitors, logical, _ = self.desktop.state()
        before = capture(monitors, logical, self.backlights)
        if action == 'display':
            if saved.get('lcd'):
                raise HardwareError('内屏已关闭，请先开启内屏或恢复上次布局。')
            configs = plan_layout(value, monitors)
            internal = {connector(m) for m in monitors if builtin(m)}
            selected = {spec[0] for config in configs for spec in config[5]}
            light = read_backlight(self.backlights)
            if light is not None and light['value'] == 0 and not selected - internal:
                raise HardwareError('内屏背光为零，请先开启内屏，再选择仅内屏布局。')
            return self.transaction(saved, before, lambda: self.apply_checked(configs), 'lastDisplay', before,
                                    '屏幕组合已应用并回读确认；可使用“恢复上次布局”恢复。')
        if action != 'lcd' or value not in ('on', 'off'):
            raise HardwareError('不支持此屏幕操作。')
        internal = {connector(m) for m in monitors if builtin(m)}
        active = active_connectors(logical)
        if not internal:
            raise HardwareError('没有检测到内置屏幕。')
        light = read_backlight(self.backlights)
        if value == 'off':
            if not active - internal:
                raise HardwareError('没有活动外屏，不能关闭唯一屏幕。')
            if not active & internal or light is not None and light['value'] == 0:
                return {'ok': True, 'message': '内屏当前已关闭。'}
            if light is not None:
                operation = lambda: self.set_light(light['name'], 0)
            else:
                configs = []
                for entry in before['layout']:
                    entry = dict(entry, monitors=[m for m in entry['monitors'] if m['connector'] not in internal])
                    if entry['monitors']:
                        configs.append(entry)
                x0, y0 = min(c['x'] for c in configs), min(c['y'] for c in configs)
                for i, entry in enumerate(configs):
                    entry.update(x=entry['x'] - x0, y=entry['y'] - y0, primary=i == 0)
                target = restore_plan({'layout': configs}, monitors)
                operation = lambda: self.apply_checked(target)
            return self.transaction(saved, before, operation, 'lcd', before,
                                    '内屏已关闭并回读确认；已保存布局和亮度，开启后恢复。')
        target = saved.get('lcd')
        if target:
            operation = lambda: self.restore_snapshot(target, allow_fallback=True)
        else:
            configs = None if active & internal else plan_layout('extend' if active - internal else 'internal', monitors)
            def operation():
                if configs:
                    self.apply_checked(configs)
                if light is not None and light['value'] == 0:
                    self.set_light(light['name'], max(1, light['max'] * 30 // 100))
        return self.transaction(saved, before, operation, 'lcd', None,
                                '内屏已开启并回读确认。')

    def transaction(self, saved, before, operation, key, target, message):
        pending = dict(saved, pending=before)
        self.store.save(pending)
        try:
            exact = operation()
            completed = dict(saved)
            if target is None:
                completed.pop(key, None)
            else:
                completed[key] = target
            if exact is False and key == 'lcd' and saved.get('lcd'):
                completed['lastDisplay'] = saved['lcd']
                message = '原屏幕或模式已变化，已开启当前内屏；原布局仍保留在恢复入口。'
            self.store.save(completed)
            return {'ok': True, 'message': message}
        except Exception:
            try:
                self.restore_snapshot(before)
                self.store.save(saved)
            except Exception:
                # 保留 pending，helper 重启后继续提供恢复入口，不能报已恢复。
                return {'ok': False, 'message': '屏幕操作未完成且自动恢复失败；请使用“恢复上次布局”，或在电脑端恢复。'}
            return {'ok': False, 'message': '屏幕操作未完成，已恢复原布局和背光。'}


def main():
    try:
        request = json.loads(sys.stdin.read(8193))
        if not isinstance(request, dict):
            raise HardwareError('屏幕请求格式无效。')
        action, value = request.get('action'), request.get('value')
        if action not in ('status', 'display', 'lcd') or action == 'display' and value not in (
                'internal', 'clone', 'extend', 'external', 'restore') or action == 'lcd' and value not in ('on', 'off'):
            raise HardwareError('不支持此屏幕操作或参数。')
        with StateStore() as store:
            controller = DisplayController(GioDesktop(), store)
            reply = controller.status() if action == 'status' else controller.execute(action, value)
    except HardwareError as exc:
        reply = {'ok': False, 'message': str(exc)}
    except Exception:
        reply = {'ok': False, 'message': '屏幕接口不可用，请在电脑端检查桌面会话、依赖和恢复目录权限。'}
    sys.stdout.write(json.dumps(reply, ensure_ascii=False, allow_nan=False))


if __name__ == '__main__':
    main()
