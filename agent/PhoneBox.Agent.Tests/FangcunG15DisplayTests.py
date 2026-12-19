"""离线测试：导入 helper 不连接 DBus，所有显示和背光操作由替身执行。"""
import copy
import importlib.util
from pathlib import Path
import tempfile
import unittest

source = Path(__file__).resolve().parents[2] / 'helpers/g15/g15_display.py'
spec = importlib.util.spec_from_file_location('g15_display', source)
g15 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(g15)


def monitor(name, internal, scales=(1.0,), size=(1920, 1080)):
    mode = (name + '-mode', size[0], size[1], 60.0, scales[0], list(scales), {'is-current': True, 'is-preferred': True})
    return ((name, 'vendor', 'model', name + '-serial'), [mode], {'is-builtin': internal})


class Store:
    def __init__(self):
        self.value = {'version': 1}

    def load(self):
        return copy.deepcopy(self.value)

    def save(self, value):
        self.value = copy.deepcopy(value)


class Desktop:
    def __init__(self, backlights):
        self.monitors = [monitor('eDP-1', True), monitor('HDMI-1', False)]
        self.logical = [(0, 0, 1.0, 0, True, [self.monitors[0][0]], {}),
                        (1920, 0, 1.0, 0, False, [self.monitors[1][0]], {})]
        self.calls = []
        self.backlights = backlights
        self.fail_after_apply = False
        self.always_fail = False

    def state(self):
        return (1, self.monitors, self.logical, {})

    def apply(self, serial, configs, verify=False):
        self.calls.append((copy.deepcopy(configs), verify))
        if self.always_fail:
            raise g15.HardwareError('模拟恢复失败')
        if verify:
            return
        lookup = {m[0][0]: m for m in self.monitors}
        self.logical = [(c[0], c[1], c[2], c[3], c[4], [lookup[s[0]][0] for s in c[5]], {}) for c in configs]
        if self.fail_after_apply:
            self.fail_after_apply = False
            raise g15.HardwareError('模拟写入后失败')

    def set_brightness(self, name, value):
        (self.backlights / name / 'brightness').write_text(str(value))


class FangcunG15DisplayTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.backlights = Path(self.temp.name) / 'backlight'
        light = self.backlights / 'intel_backlight'
        light.mkdir(parents=True)
        (light / 'brightness').write_text('400')
        (light / 'max_brightness').write_text('1000')
        self.store = Store()
        self.desktop = Desktop(self.backlights)
        self.controller = self.new_controller()

    def tearDown(self):
        self.temp.cleanup()

    def new_controller(self):
        return g15.DisplayController(self.desktop, self.store, self.backlights, wait=lambda _: None)

    def test_clone_requires_common_scale_and_resolution(self):
        self.desktop.monitors = [monitor('eDP-1', True, (1.25,)), monitor('HDMI-1', False, (1.5,))]
        with self.assertRaises(g15.HardwareError):
            g15.plan_layout('clone', self.desktop.monitors)
        self.desktop.monitors[1] = monitor('HDMI-1', False, (1.25,))
        self.assertEqual(1.25, g15.plan_layout('clone', self.desktop.monitors)[0][2])

    def test_extend_places_scaled_width_without_overlap(self):
        self.desktop.monitors[0] = monitor('eDP-1', True, (2.0,))
        plan = g15.plan_layout('extend', self.desktop.monitors)
        self.assertEqual(960, plan[1][0])

    def test_display_success_preserves_recovery_after_controller_restart(self):
        original = copy.deepcopy(self.desktop.logical)
        result = self.controller.execute('display', 'external')
        self.assertTrue(result['ok'])
        self.assertEqual('external', self.controller.status()['controls'][0]['value'])
        self.assertIn('lastDisplay', self.store.value)
        result = self.new_controller().execute('display', 'restore')
        self.assertTrue(result['ok'])
        self.assertEqual(original, self.desktop.logical)
        self.assertEqual({'version': 1}, self.store.value)

    def test_write_then_failure_rolls_back_actual_layout(self):
        original = copy.deepcopy(self.desktop.logical)
        self.desktop.fail_after_apply = True
        result = self.controller.execute('display', 'external')
        self.assertFalse(result['ok'])
        self.assertIn('已恢复', result['message'])
        self.assertEqual(original, self.desktop.logical)
        self.assertNotIn('pending', self.store.value)

    def test_failed_rollback_keeps_pending_and_disables_ordinary_actions(self):
        self.desktop.always_fail = True
        result = self.controller.execute('display', 'external')
        self.assertFalse(result['ok'])
        self.assertIn('恢复失败', result['message'])
        self.assertIn('pending', self.store.value)
        choices = self.new_controller().status()['controls'][0]['choices']
        self.assertTrue(next(c for c in choices if c['id'] == 'restore')['enabled'])
        self.assertTrue(all(not c['enabled'] for c in choices if c['id'] != 'restore'))
        with self.assertRaises(g15.HardwareError):
            self.controller.execute('display', 'internal')
        self.desktop.always_fail = False
        self.assertTrue(self.new_controller().execute('display', 'restore')['ok'])

    def test_pending_record_from_terminated_process_can_be_restored(self):
        self.store.value['pending'] = g15.capture(self.desktop.monitors, self.desktop.logical, self.backlights)
        self.desktop.apply(1, g15.plan_layout('external', self.desktop.monitors))
        self.assertTrue(self.new_controller().execute('display', 'restore')['ok'])
        self.assertEqual('extend', self.controller.status()['controls'][0]['value'])

    def test_lcd_off_and_on_restore_brightness_across_controller_restart(self):
        self.assertTrue(self.controller.execute('lcd', 'off')['ok'])
        self.assertEqual(0, g15.read_backlight(self.backlights)['value'])
        self.assertIn('lcd', self.store.value)
        self.assertEqual('off', self.new_controller().status()['controls'][1]['value'])
        with self.assertRaises(g15.HardwareError):
            self.new_controller().execute('display', 'internal')
        self.assertTrue(self.new_controller().execute('lcd', 'on')['ok'])
        self.assertEqual(400, g15.read_backlight(self.backlights)['value'])
        self.assertNotIn('lcd', self.store.value)

    def test_lcd_off_without_backlight_disables_only_internal_output_and_restores(self):
        controller = g15.DisplayController(self.desktop, self.store, Path(self.temp.name) / 'missing', wait=lambda _: None)
        original = copy.deepcopy(self.desktop.logical)
        self.assertTrue(controller.execute('lcd', 'off')['ok'])
        self.assertEqual({'HDMI-1'}, g15.active_connectors(self.desktop.logical))
        controller = g15.DisplayController(self.desktop, self.store, Path(self.temp.name) / 'missing', wait=lambda _: None)
        self.assertTrue(controller.execute('lcd', 'on')['ok'])
        self.assertEqual(original, self.desktop.logical)

    def test_refuses_to_turn_off_only_active_screen(self):
        self.desktop.logical = self.desktop.logical[:1]
        with self.assertRaises(g15.HardwareError):
            self.controller.execute('lcd', 'off')
        choices = self.controller.status()['controls'][1]['choices']
        self.assertFalse(next(c for c in choices if c['id'] == 'off')['enabled'])
        self.assertEqual(400, g15.read_backlight(self.backlights)['value'])

    def test_rechecks_external_screen_before_setting_zero_brightness(self):
        self.desktop.logical = self.desktop.logical[:1]
        with self.assertRaises(g15.HardwareError):
            self.controller.set_light('intel_backlight', 0)
        self.assertEqual(400, g15.read_backlight(self.backlights)['value'])

    def test_refuses_internal_only_when_backlight_is_zero(self):
        (self.backlights / 'intel_backlight/brightness').write_text('0')
        with self.assertRaises(g15.HardwareError):
            self.controller.execute('display', 'internal')
        self.assertFalse(self.desktop.calls)

    def test_restore_does_not_replay_old_identity_on_replaced_monitor(self):
        self.assertTrue(self.controller.execute('display', 'external')['ok'])
        old = self.desktop.monitors[0]
        self.desktop.monitors[0] = (('eDP-1', 'other', 'model', 'different'), old[1], old[2])
        result = self.controller.execute('display', 'restore')
        self.assertTrue(result['ok'])
        self.assertIn('原屏幕或模式已变化', result['message'])
        self.assertIn('lastDisplay', self.store.value)

    def test_lcd_on_after_external_disconnect_recovers_visible_internal_screen(self):
        self.assertTrue(self.controller.execute('lcd', 'off')['ok'])
        self.desktop.monitors = self.desktop.monitors[:1]
        self.desktop.logical = self.desktop.logical[:1]
        result = self.new_controller().execute('lcd', 'on')
        self.assertTrue(result['ok'])
        self.assertIn('原屏幕或模式已变化', result['message'])
        self.assertEqual(400, g15.read_backlight(self.backlights)['value'])
        self.assertEqual({'eDP-1'}, g15.active_connectors(self.desktop.logical))
        self.assertIn('lastDisplay', self.store.value)
        self.assertNotIn('lcd', self.store.value)

    def test_recovery_from_pending_dark_layout_provides_visible_internal_screen(self):
        self.desktop.monitors = self.desktop.monitors[:1]
        self.desktop.logical = self.desktop.logical[:1]
        (self.backlights / 'intel_backlight/brightness').write_text('0')
        self.store.value['pending'] = g15.capture(self.desktop.monitors, self.desktop.logical, self.backlights)
        result = self.new_controller().execute('display', 'restore')
        self.assertTrue(result['ok'])
        self.assertGreater(g15.read_backlight(self.backlights)['value'], 0)
        self.assertNotIn('pending', self.store.value)

    def test_mode_ids_can_change_but_restoration_matches_geometry(self):
        snapshot = g15.capture(self.desktop.monitors, self.desktop.logical, self.backlights)
        old = self.desktop.monitors[0]
        mode = ('changed-id', *old[1][0][1:])
        self.desktop.monitors[0] = (old[0], [mode], old[2])
        plan = g15.restore_plan(snapshot, self.desktop.monitors)
        self.assertEqual('changed-id', plan[0][5][0][1])

    def test_readback_mismatch_causes_rollback(self):
        actual_apply = self.desktop.apply
        def ignore_first_apply(serial, configs, verify=False):
            if not verify and len(configs) == 1:
                return
            actual_apply(serial, configs, verify)
        self.desktop.apply = ignore_first_apply
        result = self.controller.execute('display', 'external')
        self.assertFalse(result['ok'])
        self.assertIn('已恢复', result['message'])

    def test_linux_state_store_survives_reconstruction(self):
        import os
        if os.name != 'posix':
            self.skipTest('文件锁需要 Linux fcntl；跨平台事务覆盖使用注入 store')
        root = Path(self.temp.name) / 'state'
        value = {'version': 1, 'pending': g15.capture(self.desktop.monitors, self.desktop.logical, self.backlights)}
        with g15.StateStore(root) as store:
            store.save(value)
        with g15.StateStore(root) as store:
            self.assertEqual(value, store.load())
            with self.assertRaises(g15.HardwareError):
                with g15.StateStore(root):
                    pass


if __name__ == '__main__':
    unittest.main()
