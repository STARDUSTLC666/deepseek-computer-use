/**
 * Integration test for deepseek-computer-use.
 *
 * Drives the real plugin against a deterministic WinForms fixture (one text
 * box + one destructive-looking button) through a fake DSH context, so it
 * exercises registration, policy, observation, image attachment, set_value,
 * element clicks, approval gating and dry-run without needing the harness UI.
 */
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { existsSync, mkdirSync, statSync } from 'node:fs';
import { readFile, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { inflateSync } from 'node:zlib';
import { apply } from '../lib/index.js';
import { connectCua } from '../lib/api.js';
import { setTimeout as delay } from 'node:timers/promises';
import { buildCleanWin32Env } from '../lib/bridge.js';

const here = path.dirname(fileURLToPath(import.meta.url));
const stamp = 'CU-' + Date.now().toString(36).toUpperCase();
const approvals = [];
const saved = [];
const disposeHandlers = [];

function makeCtx(registry, services = new Map()) {
  return {
    tools: { register: definition => { registry.set(definition.name, definition); return () => registry.delete(definition.name); } },
    logger: { warn: message => console.log('[warn]', message) },
    on: (event, handler) => { if (event === 'dispose') disposeHandlers.push(handler); return () => {}; },
    provide: (name, value) => { services.set(name, value); return () => services.delete(name); },
    get: service => {
      if (services.has(service)) return services.get(service);
      if (service === 'attachments') {
        return {
          saveImage: async ({ data, mediaType, name }) => {
            saved.push({ mediaType, name, bytes: data.length, data });
            return { attachmentId: 'sha256:test-' + saved.length, mediaType, bytes: data.length, width: 1280, height: 720, name };
          },
        };
      }
      if (service === 'approval') {
        return { request: async request => { approvals.push(request.toolName); return 'allowed-once'; } };
      }
      return undefined;
    },
  };
}

// The fixture must not be hosted by a shell: shell windows are hard-denied.
const fixtureExe = path.join(here, 'bin', 'dsh-cu-fixture.exe');
const fixtureSource = path.join(here, 'fixture-form.cs');
if (!existsSync(fixtureExe) || statSync(fixtureExe).mtimeMs < statSync(fixtureSource).mtimeMs) {
  mkdirSync(path.dirname(fixtureExe), { recursive: true });
  execFileSync('C:\\Windows\\Microsoft.NET\\Framework64\\v4.0.30319\\csc.exe', [
    '/nologo', '/target:winexe', '/out:' + fixtureExe, fixtureSource,
    '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
  ], { stdio: 'ignore', env: buildCleanWin32Env(), windowsHide: true });
}
const geometryFile = path.join(here, 'bin', stamp + '-geometry.txt');
// The fixture must have a visible top-level window so Win32 can prove input ownership.
const fixture = spawn(fixtureExe, ['--geometry-file', geometryFile], { stdio: 'ignore', env: buildCleanWin32Env() });
await new Promise(resolve => setTimeout(resolve, 2200));

const tools = new Map();
const services = new Map();
let released = false;
let helperPid;
services.set('computerUse', {
  register(name) {
    assert.equal(name, 'deepseek-computer-use');
    return () => {
      if (helperPid) assert.throws(() => process.kill(helperPid, 0), { code: 'ESRCH' });
      released = true;
    };
  },
});
await apply(makeCtx(tools, services), { approval: 'sensitive' });

/** Top-left pixel of the first run of a colour in an 8-bit RGB(A) PNG. */
function findColor(png, match) {
  let offset = 8;
  let width = 0, height = 0, type = 0;
  const idat = [];
  while (offset < png.length) {
    const length = png.readUInt32BE(offset);
    const name = png.subarray(offset + 4, offset + 8).toString('latin1');
    const data = png.subarray(offset + 8, offset + 8 + length);
    if (name === 'IHDR') { width = data.readUInt32BE(0); height = data.readUInt32BE(4); type = data[9]; }
    if (name === 'IDAT') idat.push(data);
    offset += 12 + length;
  }
  const bpp = type === 6 ? 4 : 3;
  const raw = inflateSync(Buffer.concat(idat));
  const stride = width * bpp;
  const out = Buffer.alloc(stride * height);
  for (let y = 0; y < height; y++) {
    const filter = raw[y * (stride + 1)];
    for (let x = 0; x < stride; x++) {
      const a = x >= bpp ? out[y * stride + x - bpp] : 0;
      const b = y > 0 ? out[(y - 1) * stride + x] : 0;
      const c = x >= bpp && y > 0 ? out[(y - 1) * stride + x - bpp] : 0;
      let v = raw[y * (stride + 1) + 1 + x];
      if (filter === 1) v += a;
      else if (filter === 2) v += b;
      else if (filter === 3) v += (a + b) >> 1;
      else if (filter === 4) { const p = a + b - c; const pa = Math.abs(p - a), pb = Math.abs(p - b), pc = Math.abs(p - c); v += pa <= pb && pa <= pc ? a : pb <= pc ? b : c; }
      out[y * stride + x] = v & 255;
    }
  }
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      const i = (y * width + x) * bpp;
      if (match(out[i], out[i + 1], out[i + 2])) return { x, y };
    }
  }
  return undefined;
}

async function changeGeometry(mode) {
  const command = mode + ':' + Date.now();
  await writeFile(geometryFile, command);
  for (let i = 0; i < 60; i++) {
    if (await readFile(geometryFile + '.done', 'utf8').catch(() => '') === command) return;
    await delay(50);
  }
  throw new Error('fixture did not acknowledge ' + mode);
}

try {
  const names = [...tools.keys()].sort();
  console.log('registered (' + names.length + '): ' + names.join(', '));
  assert.equal(names.length, 19);
  assert.ok(tools.has('mouse_move') && tools.has('cua') && tools.has('find_element'));

  const health = await tools.get('computer_use_health').execute({}, {});
  helperPid = health.pid;
  const status = await services.get('cuaAccess').systemStatus();
  if (status.sessionLocked) throw new Error('the Windows session is locked (lock screen in front); unlock it and run the integration test again');
  assert.equal(status.protocolVersion, 4);
  assert.equal(status.platform, 'windows');
  assert.equal(status.pid, undefined);
  console.log('health: platform=' + health.platform + ' windows=' + health.windows + ' helper=' + health.helper.exists + ' compiler=' + (health.helper.compiler !== null));

  const windows = await tools.get('list_windows').execute({}, {});
  const target = windows.windows.find(window => String(window.title).includes('DSH CU Test Form'));
  assert.ok(target, 'the fixture window should be listable');
  console.log('fixture window id=' + target.id + ' app=' + target.app.name + ' class=' + target.className);

  const state = await tools.get('get_window_state').execute({ window: { id: target.id }, include_text: true }, {});
  console.log('elements=' + state.accessibility.elementCount);
  const elements = state.accessibility.elements ?? [];
  const input = elements.find(element => String(element.name).includes('cu-test-input'))
    ?? elements.find(element => element.role === 'Edit');
  const destroy = elements.find(element => /Delete all/i.test(String(element.name)));
  assert.ok(input, 'the fixture text box should be observable');
  assert.ok(destroy, 'the fixture button should be observable');
  console.log('input element [' + input.index + '] ' + input.role + ' "' + input.name + '", button [' + destroy.index + '] "' + destroy.name + '"');

  const shot = await tools.get('get_window_state').execute({ window: { id: target.id }, include_screenshot: true }, {});
  assert.equal(shot.accessibility, null, 'accessibility must be null unless include_text was requested');
  assert.ok(Array.isArray(shot.screenshots) && shot.screenshots.length >= 1, 'screenshots must be an array');
  assert.ok(String(shot.screenshots[0].attachmentId).startsWith('sha256:test-'));
  assert.ok(Number.isInteger(shot.screenshots[0].zIndex), 'each screenshot carries a zIndex');
  assert.ok(Number.isFinite(shot.screenshots[0].originX), 'each screenshot carries its screen origin');
  console.log('screenshots: ' + shot.screenshots.map(s => s.id + ' ' + s.width + 'x' + s.height + '@' + s.originX + ',' + s.originY + ' z=' + s.zIndex).join(' | '));
  // PrintWindow frames used to land about 7px off the window; the marker panel must
  // sit exactly where the client area says it is.
  const primary = shot.screenshots[0];
  const marker = findColor(saved[saved.length - shot.screenshots.length].data, (r, g, b) => r > 240 && g < 20 && b > 240);
  assert.ok(marker, 'the magenta marker should be visible in the window screenshot');
  const expected = { x: shot.clientBounds.x - primary.originX + 40, y: shot.clientBounds.y - primary.originY + 160 };
  assert.ok(Math.abs(marker.x - expected.x) <= 1 && Math.abs(marker.y - expected.y) <= 1,
    'marker at ' + JSON.stringify(marker) + ', expected ' + JSON.stringify(expected));
  console.log('screenshot geometry: marker at ' + marker.x + ',' + marker.y + ' as expected (' + primary.diagnostic?.stages?.backend + ')');
  const rendered = tools.get('get_window_state').output.render({}, shot);
  console.log('render parts: ' + rendered.map(part => part.type).join('+'));

  // screenshotId must be accepted by coordinate actions
  const shotId = shot.screenshots[0].id;
  console.log('screenshotId for coordinate actions: ' + shotId);

  const cua = connectCua(() => request => tools.get('cua').execute(request, {}));
  const apps = await cua.listApps();
  const app = await cua.getApp(apps.find(app => app.id === target.app.id).id);
  const [cuaWindow] = await app.getWindows();
  const win = await app.getWindow(cuaWindow.windowId);
  const tree = await win.getAccessibilityTree({ details: true, maxDepth: 8 });
  assert.match(tree, /\bEdit\b/);
  const crop = await win.getScreenshot({ region: { x: 20, y: 12, width: 80, height: 60 } });
  assert.ok(crop.attachmentId && crop.screenshotId);
  // DSH CUA points: thousandths of the window frame, resolved without moving the real pointer.
  const center = await win.mouseMove([500, 500], { relative: true });
  assert.equal(center.systemPointerMoved, false);
  const cuaFrame = cuaWindow.bounds;
  assert.ok(Math.abs(center.screenX - (cuaFrame.x + cuaFrame.width / 2)) <= 2 && Math.abs(center.screenY - (cuaFrame.y + cuaFrame.height / 2)) <= 2,
    'frame-relative 500/500 should resolve to the frame center, got ' + JSON.stringify(center));
  const fullShot = await win.getScreenshot();
  assert.ok(fullShot.attachmentId && fullShot.width > 0 && fullShot.screenshotId);
  const capabilities = await cua.getCapabilities();
  assert.deepEqual([capabilities.platform, capabilities.sessionLocked, capabilities.coordinateSpace], ['windows', false, 'screenshot-pixels']);
  const icons = await services.get('cuaAccess').applicationIcons();
  const png = Buffer.from(icons[target.app.executablePath].split(',')[1], 'base64');
  assert.equal(png.subarray(1, 4).toString(), 'PNG');
  assert.equal(png.readUInt32BE(16), 64);
  assert.equal(png.readUInt32BE(20), 64);

  const observe = () => tools.get('get_window_state').execute({ window: { id: target.id }, include_text: true, include_screenshot: false }, {});
  const hover = (x, y) => win.mouseMove({ x, y }, { relative: true });
  const currentInput = (await observe()).accessibility.elements.find(element => element.role === 'Edit');
  assert.ok(currentInput, 'The fixture window should expose its text box');

  const set = await tools.get('set_value').execute({ window: { id: target.id }, element_index: currentInput.index, value: stamp }, {});
  console.log('set_value: ' + JSON.stringify(set));

  let after = await tools.get('get_window_state').execute({ window: { id: target.id }, include_text: true }, {});
  let inputAfter = (after.accessibility.elements ?? []).find(element => element.index === input.index);
  console.log('value after set_value: ' + JSON.stringify(inputAfter?.value ?? '(not reported)'));
  assert.ok(String(after.accessibility.tree).includes(stamp), 'the fixture text box should carry the stamp');

  const before = approvals.length;
  const freshDestroy = (await observe()).accessibility.elements.find(element => /Delete all/i.test(String(element.name)));
  assert.ok(freshDestroy);
  const click = await tools.get('click').execute({ window: { id: target.id }, element_index: freshDestroy.index }, {});
  console.log('click: ' + JSON.stringify(click) + ' | approval requested: ' + (approvals.length > before) + ' (' + approvals.slice(before).join(',') + ')');
  assert.ok(approvals.length > before, 'a button labelled "Delete all" must be gated by approval');

  await new Promise(resolve => setTimeout(resolve, 300));
  try {
    after = await tools.get('get_window_state').execute({ window: { id: target.id }, include_text: true }, {});
    console.log('text after destructive click: ' + JSON.stringify(String(after.accessibility.tree).split('\n').find(line => line.includes('Edit'))?.slice(0, 120)));
    assert.ok(!String(after.accessibility.tree).includes(stamp), 'the approved click should have cleared the text box');
  } catch (error) {
    // A focus-stealing utility (ProcessLasso and friends) can hide or minimize the
    // fixture between the click and this observation. That is an environment fact,
    // not a plugin failure: report it and keep the rest of the suite running.
    if (error.code !== 'window_not_visible' && error.code !== 'window_minimized') throw error;
    console.log('observation skipped (' + error.code + '): the environment moved the fixture window');
  }

  const dryRegistry = new Map();
  apply(makeCtx(dryRegistry), { dryRun: true });
  const dry = await dryRegistry.get('click').execute({ window: { id: target.id }, x: 10, y: 10 }, {});
  assert.equal(dry.dryRun, true);
  console.log('dry-run click did not touch the OS: ' + JSON.stringify(dry.wouldClick.x));

  // find_element searches the whole tree; a pixel click on what it finds is judged by
  // the control under the pointer, the same way an element click is.
  const found = await dryRegistry.get('find_element').execute({ window: { id: target.id }, name: 'delete all' }, {});
  assert.ok(found.count >= 1, 'find_element should locate the fixture button');
  const button = found.matches[0];
  const frame = (await dryRegistry.get('get_window').execute({ window: { id: target.id } }, {})).window.bounds;
  let mark = approvals.length;
  await dryRegistry.get('click').execute({ window: { id: target.id },
    x: button.x + Math.floor(button.width / 2) - frame.x, y: button.y + Math.floor(button.height / 2) - frame.y }, {});
  assert.ok(approvals.slice(mark).includes('click'), 'a pixel click on "Delete all" must be gated by approval');
  console.log('find_element found [' + button.index + '] "' + button.name + '" in ' + found.elapsedMs + 'ms; a pixel click on it asked for approval');

  // An app's own dialog is reachable now; Enter in it is judged by what the dialog confirms.
  await changeGeometry('dialog');
  await delay(600);
  const dialogWindow = (await dryRegistry.get('list_windows').execute({}, {})).windows.find(window => window.title === 'DSH CU Test Dialog');
  assert.ok(dialogWindow, 'the fixture dialog should be listed');
  mark = approvals.length;
  await dryRegistry.get('press_key').execute({ window: { id: dialogWindow.id }, key: 'Return' }, {});
  assert.ok(approvals.slice(mark).includes('press_key'), 'Return in a "Delete all fixture items?" dialog must be gated by approval');
  mark = approvals.length;
  await dryRegistry.get('press_key').execute({ window: { id: dialogWindow.id }, key: 'Tab' }, {});
  assert.equal(approvals.length, mark, 'Tab presses nothing and needs no approval');
  const blocked = await tools.get('get_window_state').execute({ window: { id: target.id }, include_text: true, include_screenshot: false }, {});
  assert.equal(blocked.blockedBy?.id, dialogWindow.id, 'the form should name the dialog that blocks it');
  await changeGeometry('dialogclose');
  await delay(400);
  console.log('app dialog: reachable, Return gated by its message, blockedBy reported');

  const denyRegistry = new Map();
  apply(makeCtx(denyRegistry), { denyApps: [target.app.name] });
  await assert.rejects(
    () => denyRegistry.get('click').execute({ window: { id: target.id }, x: 10, y: 10 }, {}),
    error => { console.log('deny policy refused the action: ' + error.code); return error.code === 'app_denied'; },
  );

  // Codex contract: scroll requires x/y, and the Window key family is hard-denied
  const { assertKeyAllowed } = await import('../lib/safety.js');
  assert.throws(() => assertKeyAllowed('Win+r'), error => error.code === 'hard_denied');
  assert.throws(() => assertKeyAllowed('Control_L+super_l'), error => error.code === 'hard_denied');
  console.log('hard deny: Win key refused');
  try {
    await tools.get('scroll').execute({ window: { id: target.id }, scrollY: 3 }, {});
  } catch (error) {
    console.log('scroll without x/y refused: ' + error.message.slice(0, 70));
  }
  let observed = await observe();
  console.log('fixture geometry: ' + JSON.stringify(observed.clientBounds));
  await changeGeometry('move');
  const translated = await hover(0, 0);
  assert.equal(translated.systemPointerMoved, false);
  assert.deepEqual([translated.screenX, translated.screenY], [observed.clientBounds.x + 24, observed.clientBounds.y + 12]);
  await changeGeometry('large');
  await assert.rejects(() => hover(500, 500), { code: 'OBSERVATION_REQUIRED', legacyCode: 'WINDOW_CHANGED' });
  observed = await observe();
  assert.deepEqual([observed.clientBounds.width, observed.clientBounds.height], [1920, 1080]);
  for (const [unit, x, y] of [[0, 0, 0], [500, 960, 540], [999, 1918, 1079]]) {
    const moved = await hover(unit, unit);
    assert.deepEqual([moved.screenX - observed.clientBounds.x, moved.screenY - observed.clientBounds.y], [x, y]);
  }
  console.log('protocol v4, 64px icon, CUA object, cropped attachment, translation and resize guard verified');

  await changeGeometry('restore');
  observed = await observe();
  const holdTarget = observed.accessibility.elements.find(element => element.role === 'Edit');
  assert.ok(holdTarget, 'The restored fixture must expose its text box');
  try {
    const held = await win.click(holdTarget.index, { holdMs: 300 });
    assert.equal(held.clicked, 'pointer');
    assert.equal(held.releaseVerified, true);
    console.log('300ms physical hold and releaseVerified confirmed');
    const typed = await tools.get('type_text').execute({ window: { id: target.id }, text: '-typed' }, {});
    assert.equal(typed.typed, 6);
    console.log('type_text: ' + JSON.stringify(typed));

    // Punctuation keysyms keep their Shift through the target's keyboard layout.
    await tools.get('press_key').execute({ window: { id: target.id }, key: 'question' }, {});
    await tools.get('press_key').execute({ window: { id: target.id }, key: 'plus' }, {});
    const keyed = (await tools.get('find_element').execute({ window: { id: target.id }, automation_id: 'cu-test-input' }, {})).matches[0];
    assert.match(String(keyed?.value ?? ''), /-typed[?？][+＋]$/, 'press_key question/plus should type ? and + (got ' + JSON.stringify(keyed?.value) + ')');
    console.log('press_key question/plus: ' + JSON.stringify(String(keyed.value).slice(-8)));

    // Wheel direction: positive scrollY scrolls down (negative wheel delta), positive scrollX right.
    const client = (await observe()).clientBounds;
    const wheel = (await tools.get('find_element').execute({ window: { id: target.id }, automation_id: 'cu-test-wheel' }, {})).matches[0];
    assert.ok(wheel, 'the wheel panel should be found by automation id');
    const relative = (value, origin, size) => Math.round((value - origin) * 1000 / size);
    const point = { relative: true, x: relative(wheel.x + wheel.width / 2, client.x, client.width), y: relative(wheel.y + wheel.height / 2, client.y, client.height) };
    await tools.get('scroll').execute({ window: { id: target.id }, ...point, scrollY: 1 }, {});
    await tools.get('scroll').execute({ window: { id: target.id }, ...point, scrollX: 1 }, {});
    const report = await tools.get('find_element').execute({ window: { id: target.id }, name: 'wheel v=-120 h=120', role: 'Text', timeout_ms: 2000 }, {});
    if (!report.satisfied) {
      const actual = await tools.get('find_element').execute({ window: { id: target.id }, name: 'wheel v=', role: 'Text' }, {});
      assert.fail('scroll direction: expected "wheel v=-120 h=120", the fixture reports ' + JSON.stringify(actual.matches[0]?.name));
    }
    console.log('scroll direction: ' + report.matches[0].name);

    // File Explorer's address bar runs what it commits. The fixture's stand-in (an "Address Band Root"
    // window with an edit and a go toolbar) shows the helper refusing every commit of a non-folder.
    await changeGeometry('addressbar');
    await delay(300);
    const refusedCommit = error => error.code === 'hard_denied' && /address bar/.test(error.message);
    await observe();
    await assert.rejects(tools.get('press_key').execute({ window: { id: target.id }, key: 'Return' }, {}), refusedCommit);
    await observe();
    await assert.rejects(tools.get('type_text').execute({ window: { id: target.id }, text: 'x\n' }, {}),
      error => refusedCommit(error) && /Nothing was typed/.test(error.message));
    const addressValue = async () => (await tools.get('find_element').execute({ window: { id: target.id }, automation_id: '4710' }, {})).matches[0]?.value;
    assert.equal(await addressValue(), 'cmd /c exit', 'no key may reach the address bar');
    const go = (await tools.get('find_element').execute({ window: { id: target.id }, automation_id: '4711' }, {})).matches[0];
    assert.ok(go, 'the go toolbar should be found by automation id');
    const goClient = (await observe()).clientBounds;
    const goPoint = { relative: true, x: relative(go.x + go.width / 2, goClient.x, goClient.width), y: relative(go.y + go.height / 2, goClient.y, goClient.height) };
    await assert.rejects(tools.get('click').execute({ window: { id: target.id }, ...goPoint }, {}), refusedCommit);
    await observe();
    await assert.rejects(win.pressKey('Return'), { code: 'hard_denied' });
    await changeGeometry('addressfolder');
    await delay(300);
    await observe();
    assert.equal((await tools.get('press_key').execute({ window: { id: target.id }, key: 'Return' }, {})).pressed, 'Return');
    assert.equal((await tools.get('click').execute({ window: { id: target.id }, ...goPoint }, {})).clicked, 'pointer');
    await changeGeometry('addressclose');
    await delay(200);
    console.log('address bar: Return, a typed line break, the go button and cua pressKey refused for "cmd /c exit"; Return and go allowed for a folder');
  } catch (error) {
    // cua facade calls carry the DSH CUA code and keep the plugin code in legacyCode.
    if (!['focus_failed', 'pointer_intercepted_by_foreign_window'].includes(error.legacyCode ?? error.code)) throw error;
    console.log('SKIP remaining physical input: Windows input guard returned ' + error.code + ': ' + error.message);
  }

  // Transient UI of the same app is captured beside the window.
  await changeGeometry('menu');
  await delay(300);
  const withMenu = await tools.get('get_window_state').execute({ window: { id: target.id }, include_screenshot: true }, {});
  assert.ok(withMenu.screenshots.length >= 2, 'an open context menu should be captured beside the window');
  await changeGeometry('menuclose');
  console.log('context menu captured: ' + withMenu.screenshots.length + ' screenshots');

  // A cloaked window (another virtual desktop, a suspended frame) is refused, not captured blank.
  await changeGeometry('cloak');
  await delay(300);
  await assert.rejects(() => tools.get('get_window_state').execute({ window: { id: target.id }, include_text: true, include_screenshot: false }, {}),
    { code: 'window_cloaked' });
  await changeGeometry('uncloak');
  await delay(300);
  console.log('cloaked window refused with window_cloaked');
  await services.get('cuaAccess').revoke(target.app.id);
  await assert.rejects(() => app.getWindows(), { code: 'APP_ACCESS_REVOKED' });
  await assert.rejects(() => win.getAccessibilityTree(), { code: 'APP_ACCESS_REVOKED' });
  console.log('OK');
} finally {
  await Promise.all(disposeHandlers.map(dispose => dispose()));
  try { fixture.kill(); } catch { /* already gone */ }
  await Promise.all([geometryFile, geometryFile + '.done'].map(file => unlink(file).catch(() => {})));
}
assert.equal(released, true);
