// The Fangcun device control widget: the phone may only change the computer's hardware with the widget's "control"
// option ticked, one change at a time, and an answer that arrives after the computer changed belongs to the old one.
const { test, expect } = require('@playwright/test');

// A page with the device control widget on it, the demo's made-up device (the P16 on Windows, the G15 on Linux).
async function show(page, { control = true, os = 'windows', language = 'en', group = 'all', widgetId = 'device-control' } = {}) {
  await page.addInitScript((os) => { window.__demoOs = os; }, os);
  await page.goto('/panel/style.css');
  await page.evaluate(([control, language, group, widgetId]) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { language },
      pages: [{ id: 'p16', title: 'P16', widgets: [{ id: widgetId, type: 'device-control', x: 0, y: 0, w: 12, h: 6,
        options: { control, group } }] }] }));
  }, [control, language, group, widgetId]);
  await page.goto('/panel/');
}

const choice = (page, control, value) => page.locator(`.device-choices button[data-control="${control}"][data-value="${value}"]`);
const result = (page) => page.locator('.device-result');
const status = (page) => page.locator('.device-status');

test('the widget shows the controls the computer reports, in the panel language', async ({ page }) => {
  await show(page);
  await expect(page.getByText('Mode', { exact: true })).toBeVisible();
  await expect(page.getByText('Screens', { exact: true })).toBeVisible();
  await expect(choice(page, 'mode', 'performance')).toHaveText(/Performance/);
  await expect(choice(page, 'mode', 'entertainment')).toHaveText(/Entertainment/);
  // the mode the computer reports is the one that is pressed
  await expect(choice(page, 'mode', 'entertainment')).toHaveAttribute('aria-pressed', 'true');
});

test('a choice the computer cannot use says why, and cannot be pressed', async ({ page }) => {
  await show(page);
  await expect(choice(page, 'fan', 'turbo')).toBeDisabled();
  await expect(choice(page, 'fan', 'turbo')).toContainText('当前模式或设备能力不支持此风扇策略。');
  // a control the computer reports as read only is disabled too
  await expect(choice(page, 'lcd', 'off')).toBeDisabled();
  await expect(choice(page, 'lcd', 'off')).toContainText('LCD 高权限 worker 尚未迁移');
});

test('without the control option the phone cannot change anything, and the computer refuses too', async ({ page }) => {
  await show(page, { control: false });
  await expect(status(page)).toHaveText('Read only — turn on control in the widget options');
  await expect(choice(page, 'mode', 'performance')).toBeDisabled();
  const answer = await page.evaluate(async () => {
    const r = await fetch('/agent/api/fangcun/action?widget=p16/device-control&action=mode&value=quiet&requestId=t1&host=DESK-PC&target=demo-fangcun', { method: 'POST' });
    return { status: r.status, body: await r.json() };
  });
  expect(answer.status).toBe(403);
  expect(answer.body.ok).toBe(false);
});

test('the group option shows only the thermal or only the screen controls', async ({ page }) => {
  await show(page, { group: 'thermal' });
  await expect(page.getByText('Mode', { exact: true })).toBeVisible();
  await expect(page.getByText('Screens', { exact: true })).toHaveCount(0);
  await show(page, { group: 'display' });
  await expect(page.getByText('Screens', { exact: true })).toBeVisible();
  await expect(page.getByText('Mode', { exact: true })).toHaveCount(0);
});

test('one change at a time: a second tap does not send a second request', async ({ page }) => {
  await show(page);
  await page.evaluate(() => {
    window.__fangcunCalls = 0;
    const inner = window.fetch;
    window.fetch = async (input, init) => {
      const url = String(typeof input === 'string' ? input : input.url);
      if (url.includes('fangcun/action')) {
        window.__fangcunCalls++;
        await new Promise((resolve) => setTimeout(resolve, 1200));
      }
      return inner(input, init);
    };
  });
  // two clicks in the same moment: the second one finds a change already running
  await page.evaluate(() => {
    const button = document.querySelector('.device-choices button[data-control="mode"][data-value="performance"]');
    button.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    button.dispatchEvent(new MouseEvent('click', { bubbles: true }));
  });
  await expect(status(page)).toHaveText('Applying…');
  await page.waitForTimeout(400);
  expect(await page.evaluate(() => window.__fangcunCalls)).toBe(1);
  await expect(status(page)).not.toHaveText('Applying…');
});

test('an answer that arrives after the computer changed is ignored', async ({ page }) => {
  await show(page);
  await page.evaluate(() => {
    window.__fangcunCalls = 0;
    const inner = window.fetch;
    window.fetch = async (input, init) => {
      const url = String(typeof input === 'string' ? input : input.url);
      if (url.includes('fangcun/action')) {
        window.__fangcunCalls++;
        await new Promise((resolve) => setTimeout(resolve, 1500));
        // the answer of the computer that was asked
        return new Response(JSON.stringify({ ok: true, message: 'LATE REPLY' }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      const r = await inner(input, init);
      // the panel is pointed at another computer while the change is running
      if (url.includes('/api/state') && window.__fangcunCalls > 0) {
        const j = await r.clone().json();
        j.host = 'OTHER-PC';
        j.fangcun = { ...j.fangcun, instanceId: 'other-instance' };
        return new Response(JSON.stringify(j), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      return r;
    };
  });
  await choice(page, 'mode', 'performance').click();
  await expect(status(page)).toHaveText('Applying…');
  await page.waitForTimeout(2500);
  await expect(result(page)).not.toContainText('LATE REPLY');
});

test('a computer that reports no device controls says so', async ({ page }) => {
  await show(page);
  await page.evaluate(() => {
    const inner = window.fetch;
    window.fetch = async (input, init) => {
      const url = String(typeof input === 'string' ? input : input.url);
      const r = await inner(input, init);
      if (url.includes('/api/state')) {
        const j = await r.clone().json();
        delete j.fangcun;
        return new Response(JSON.stringify(j), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      return r;
    };
  });
  // the next poll answers without a device
  await expect(status(page)).toHaveText('Device controls are unavailable');
});

test('a computer that cannot be reached says to connect first', async ({ page }) => {
  await show(page);
  await page.evaluate(() => {
    const inner = window.fetch;
    window.fetch = async (input, init) => {
      const url = String(typeof input === 'string' ? input : input.url);
      if (url.includes('/api/state')) throw new Error('offline');
      return inner(input, init);
    };
  });
  // the next poll fails: the computer is out of reach
  await expect(status(page)).toHaveText('Connect to the computer first');
});

test('the demo applies the change and the new value is the current one', async ({ page }) => {
  await show(page);
  await choice(page, 'mode', 'performance').click();
  await expect(result(page)).toContainText('已应用并回读确认');
  await expect(choice(page, 'mode', 'performance')).toHaveAttribute('aria-pressed', 'true');
  const state = await page.evaluate(async () => (await (await fetch('/agent/api/state')).json()).fangcun);
  expect(state.controls.find((c) => c.id === 'mode').value).toBe('performance');
});

test('the G15 reports its own controls and the fan speed in percent', async ({ page }) => {
  await show(page, { os: 'linux' });
  await expect(choice(page, 'mode', 'power-saver')).toBeVisible();
  await expect(choice(page, 'fan', '40')).toBeVisible();
  await expect(choice(page, 'fan', '40')).toHaveText(/40%/);
});

test('the fan speed tiles show the RPM the computer reports', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { language: 'en' },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 'cpu-fan', type: 'stat', x: 0, y: 0, w: 6, h: 2, options: { metric: 'cpufan' } },
        { id: 'gpu-fan', type: 'stat', x: 6, y: 0, w: 6, h: 2, options: { metric: 'gpufan' } }] }] }));
  });
  await page.goto('/panel/');
  await expect(page.getByText('CPU fan', { exact: true })).toBeVisible();
  await expect(page.getByText('GPU fan', { exact: true })).toBeVisible();
  await expect(page.getByText('2100', { exact: true })).toBeVisible();
  await expect(page.getByText('2400', { exact: true })).toBeVisible();
});
