import { agentClock, api, D, h, haptic, online, pcSwitching, pcTargetEpoch, tp } from '../main.js';
import { W } from '../registry.js';

// The agent owns the controls, the choices and the reason one of them is unavailable. The panel names the ids it
// knows, so the buttons read in the panel language; an id it does not know keeps the label the agent sent.
const CONTROL_NAMES = {
  mode: 'Mode',
  fan: 'Fan',
  silent: 'Silent fan',
  'low-refresh': 'Low refresh rate',
  display: 'Screens',
  'display-refresh': 'Refresh screens',
  'display-restore': 'Restore screens',
  lcd: 'Internal screen',
};

const CHOICE_NAMES = {
  performance: 'Performance',
  entertainment: 'Entertainment',
  quiet: 'Quiet',
  'power-saver': 'Power saver',
  balanced: 'Balanced',
  auto: 'Auto',
  maximum: 'Maximum',
  iqst: 'IQST',
  turbo: 'Turbo',
  on: 'On',
  off: 'Off',
  refresh: 'Refresh',
  restore: 'Restore',
  23: 'Screens 2 and 3',
  3: 'Screen 3 only',
  all: 'All screens',
  internal: 'Internal only',
  clone: 'Clone',
  extend: 'Extend',
  external: 'External only',
};

// The display controls sit apart from the thermal ones, so a layout can show only the group it cares about.
const DISPLAY_CONTROLS = new Set(['low-refresh', 'display', 'lcd', 'display-refresh', 'display-restore']);
// The phone's proxy cuts a panel request off at 20 s. The agent answers at once (it confirms that the operation
// started), so this is the wait for that confirmation; the outcome arrives with the state updates.
const REQUEST_TIMEOUT = 20000;
// A status older than this is not a reading any more: the actions would act on a state the computer left behind.
const STALE_MS = 30000;

const named = (map, id) => (map[id] ? tp(map[id]) : '');
const text = value => (typeof value === 'string' ? tp(value) : '');
const requestId = () => {
  const bytes = new Uint8Array(16);
  if (window.crypto?.getRandomValues) crypto.getRandomValues(bytes);
  else for (let i = 0; i < bytes.length; i++) bytes[i] = Math.floor(Math.random() * 256);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
};

W['device-control'] = {
  needs: ['state', 'tick'],
  create(box, { o, page, w }) {
    box.classList.add('control-deck', 'device-control');
    const title = h('div', 'w-title');
    const status = h('div', 'deck-caption device-status');
    const list = h('div', 'deck-list');
    const result = h('div', 'deck-caption device-result');
    result.setAttribute('role', 'status');
    result.setAttribute('aria-live', 'polite');
    box.append(title, status, list, result);
    let gone = false, pending = null, message = '', target = null, generation = 0, rendered = '';
    const current = () => D.state?.fangcun;
    // Why no action can run right now: the panel says it instead of leaving buttons that do nothing.
    const blocked = () => {
      if (pcSwitching) return tp('Switching computer…');
      if (!online || !D.state?.host) return tp('Connect to the computer first');
      if (o.control !== true) return tp('Read only — turn on control in the widget options');
      const device = current();
      if (!device || device.available !== true) return text(device?.problem) || tp('Device controls are unavailable');
      // The agent is running one operation (a screen switch takes a minute): wait for it, do not start a second.
      if (device.busy) return tp('Applying…');
      if (!Number.isFinite(device.sampledAtMs) || agentClock() - device.sampledAtMs > STALE_MS) return tp('Device status is stale');
      if (pending) return tp('Applying…');
      return '';
    };
    // One request at a time, sent once: a write is never queued, retried or repeated after a lost connection.
    async function act(id, value) {
      if (gone || blocked()) return;
      const device = current();
      const control = (device?.controls || []).find((c) => c.id === id);
      const choice = (control?.choices || []).find((c) => String(c.id) === String(value));
      if (!control || control.writable !== true || !choice || choice.enabled !== true) return;
      const host = D.state?.host || '';
      const instance = device.instanceId || '';
      const epoch = pcTargetEpoch, stamp = generation;
      const token = { id: requestId() };
      const q = new URLSearchParams({ widget: `${page.id}/${w.id}`, action: id, value: String(value),
        requestId: token.id, host, target: instance });
      pending = token;
      message = tp('Applying…');
      draw();
      haptic();
      try {
        const reply = await api('/fangcun/action?' + q.toString(), 'POST', REQUEST_TIMEOUT);
        // The computer changed while the request was running: the answer belongs to another one and is dropped.
        if (gone || epoch !== pcTargetEpoch || stamp !== generation) return;
        // The agent only confirms that the operation started; its outcome comes with the next state update.
        message = reply?.ok === true ? '' : (text(reply?.message) || tp('The action failed'));
      } catch (e) {
        if (gone || epoch !== pcTargetEpoch || stamp !== generation) return;
        message = text(e?.body?.message) || tp('No answer from the computer');
      } finally {
        if (pending === token) pending = null;
        if (!gone) draw();
      }
    }
    function draw() {
      if (gone) return;
      const device = current();
      const next = device?.instanceId || D.state?.host || '';
      if (target !== next) {
        // Another computer (or another agent run): the pending request belongs to the old one, so it is forgotten.
        target = next;
        generation++;
        pending = null;
        message = '';
      }
      const reason = blocked();
      title.textContent = text(o.title) || text(device?.label) || tp('Device controls');
      status.textContent = reason || text(device?.problem) || tp('Pick a setting to apply');
      const last = device?.lastResult;
      result.textContent = device?.busy ? tp('Applying…')
        : (message || text(typeof last === 'string' ? last : last?.message));
      const controls = (Array.isArray(device?.controls) ? device.controls : []).filter((c) => c &&
        (o.group === 'display' ? DISPLAY_CONTROLS.has(c.id) : o.group === 'thermal' ? !DISPLAY_CONTROLS.has(c.id) : true));
      const key = JSON.stringify([controls, reason, o.group]);
      if (key === rendered) return;
      rendered = key;
      list.replaceChildren();
      if (!controls.length) {
        list.append(h('div', 'deck-empty', text(device?.problem) || tp('No device controls available')));
        return;
      }
      for (const c of controls) {
        const section = h('div', 'deck-channel');
        section.append(h('div', 'deck-channel-name', named(CONTROL_NAMES, c.id) || text(c.label) || c.id));
        const choices = h('div', 'device-choices');
        for (const choice of Array.isArray(c.choices) ? c.choices : []) {
          const why = reason || (c.writable !== true ? text(c.reason) || tp('Read only') : '') ||
            (choice.enabled !== true ? text(choice.reason) || tp('Unavailable') : '');
          const label = named(CHOICE_NAMES, choice.id) || text(choice.label) || String(choice.id);
          const button = h('button', 'deck-button', h('span', null, label));
          button.type = 'button';
          button.dataset.control = c.id;
          button.dataset.value = String(choice.id);
          button.setAttribute('aria-pressed', String(c.value != null && String(c.value) === String(choice.id)));
          button.disabled = !!why;
          if (why) {
            button.title = why;
            // A title alone cannot explain a disabled choice on a touch screen.
            button.append(h('small', 'deck-caption', why));
          }
          button.onclick = () => act(c.id, String(choice.id));
          choices.append(button);
        }
        section.append(choices);
        list.append(section);
      }
    }
    draw();
    return { update: draw, destroy() { gone = true; generation++; } };
  },
};
