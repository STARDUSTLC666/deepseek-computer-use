/**
 * The DSH CUA surface (lib/cua-*.js) against mocked flat tools: official
 * request names and shapes, snapshot rules, error codes, the object facade,
 * cua_run_code state loss and the per-Agent registration rule.
 */
import assert from 'node:assert/strict';
import { test } from 'node:test';
import vm from 'node:vm';
import { resolveConfig } from '../lib/config.js';
import { connectCua, installCua } from '../lib/api.js';
import { installCuaScopes, scopedToAgent } from '../lib/cua-scopes.js';
import { METHODS } from '../lib/cua-schema.js';
import { toOfficialError } from '../lib/cua-errors.js';
import { PolicyError } from '../lib/safety.js';

const EXE = 'C:\\Fixture\\fixture.exe';
const APP = { id: EXE, name: 'fixture', displayName: 'Fixture', executablePath: EXE, windowCount: 1 };
const WINDOW = {
  id: 4242, title: 'Fixture', className: 'WindowsForms10', zIndex: 0,
  app: { id: EXE, name: 'fixture', displayName: 'Fixture' }, bounds: { x: 10, y: 20, width: 800, height: 600 },
};
const TREE = '[0] Window "Fixture"\n  [1] Button "OK" (Invoke)';
const SHOT = {
  id: 'shot-1', width: 800, height: 600, originX: 10, originY: 20,
  attachment: { attachmentId: 'sha256:shot', mediaType: 'image/png', width: 800, height: 600 },
};
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

/** installCua over recorded flat tools. The stamp mimics lib/tools.js: a tree read renews it, a failed input clears it. */
function host({ config = {}, fail = {}, apps = [APP], windows = [WINDOW], ptcRuntime, ctx = {} } = {}) {
  const calls = [];
  const stamps = new Map();
  const resolved = resolveConfig({ appConsent: 'never', ...config });
  const access = {
    ensure: async app => ({ id: app.id, displayName: app.displayName ?? app.name, generation: 0 }),
    refresh: async () => {},
    assertGeneration: () => {},
  };
  const execute = async (tool, args, exec) => {
    calls.push({ tool, args, exec });
    if (fail[tool]) throw fail[tool]();
    switch (tool) {
      case 'system_status': return { sessionLocked: false, captureAvailable: true };
      case 'list_apps': return { apps };
      case 'list_windows': return { windows };
      case 'get_window_state':
        if (args.include_screenshot) return { window: WINDOW, screenshots: [SHOT] };
        stamps.set(args.window.id, (stamps.get(args.window.id) ?? 0) + 1);
        return { window: WINDOW, accessibility: { tree: TREE, elementCount: 2, truncated: false } };
      case 'list_actions': return { actions: ['Invoke.Invoke', 'Toggle.Toggle'] };
      default: return { dispatched: true, foregroundChanged: true };
    }
  };
  const cua = installCua(ctx, {
    config: resolved, access, execute, releaseSession: async () => {}, draining: () => false,
    scopeApi: () => ({ snapshotStamp: (_exec, id) => stamps.get(Number(id)) }),
    ptcRuntime: () => ptcRuntime, preparePtc: async () => ptcRuntime,
  });
  const raw = (method, params = {}, exec = {}) => cua.raw.execute({ method, params }, exec);
  const last = tool => calls.filter(call => call.tool === tool).at(-1);
  return { cua, raw, calls, stamps, last };
}

async function selected(raw) {
  const { appHandle } = await raw('getApp', { selector: EXE });
  return { appHandle, windowId: '4242' };
}

test('getCapabilities reports the DSH CUA fields and follows blockSystemInput', async () => {
  const { cua, raw } = host();
  const capabilities = await raw('getCapabilities');
  assert.deepEqual(
    [capabilities.platform, capabilities.systemInput, capabilities.sessionLocked, capabilities.appLevelAccessibility,
      capabilities.coordinateSpace, capabilities.browser],
    ['windows', true, false, false, 'screenshot-pixels', false]);
  assert.deepEqual(capabilities.keyboard, ['window']);
  assert.deepEqual(capabilities.methods, METHODS);
  assert.deepEqual(cua.raw.parameters.anyOf.map(form => form.properties.method.const), METHODS);

  const blocked = host({ config: { blockSystemInput: true } });
  const limited = await blocked.raw('getCapabilities');
  assert.equal(limited.systemInput, false);
  assert.ok(limited.methods.includes('invoke') && !limited.methods.includes('click') && !limited.methods.includes('typeText'));
  assert.ok(!blocked.cua.raw.parameters.anyOf.some(form => form.properties.method.const === 'click'));
  for (const method of ['click', 'type', 'pressKey']) {
    await assert.rejects(blocked.raw(method, { appHandle: 'a', windowId: '1', x: 1, y: 1 }), { code: 'UNSUPPORTED', message: /blockSystemInput/ });
  }
  assert.equal(blocked.calls.length, 1, 'only getCapabilities reached the flat tools');

  // An unreadable lock state is unknown, not an error.
  const failing = host({ fail: { system_status: () => new Error('helper down') } });
  assert.equal((await failing.raw('getCapabilities')).sessionLocked, null);
});

test('requests are admitted by the schema the model sees, before any native call', async () => {
  const { cua, raw, calls } = host();
  await assert.rejects(raw('getState', { appHandle: 'a' }), { code: 'INVALID_ARGS', message: /params\.windowId: required/ });
  await assert.rejects(raw('click', { appHandle: 'a', windowId: '1', x: 1, y: 2, bogus: true }),
    { code: 'INVALID_ARGS', message: /^INVALID_ARGS: params\.bogus: not accepted for these arguments$/ });
  await assert.rejects(raw('click', { appHandle: 'a', windowId: '1', x: 1000, y: 5, relative: true }), { code: 'INVALID_ARGS', message: /at most 999/ });
  await assert.rejects(raw('scroll', { appHandle: 'a', windowId: '1', x: 1, y: 1, deltaLinesX: 0, deltaLinesY: 11 }), { code: 'INVALID_ARGS' });
  await assert.rejects(raw('teleport'), { code: 'INVALID_ARGS', message: /unknown method "teleport"/ });
  await assert.rejects(cua.raw.execute({ method: 'listApps', params: {}, extra: 1 }), { code: 'INVALID_ARGS' });
  for (const method of ['paste', 'selectText', 'toggleMouse', 'sendKeyEvent']) await assert.rejects(raw(method), { code: 'UNSUPPORTED' });
  assert.equal(calls.length, 0);
});

test('applications are listed, searched and selected by the official rules', async () => {
  const other = { ...APP, id: 'C:\\Other\\other.exe', executablePath: 'C:\\Other\\other.exe', name: 'other', displayName: 'Other' };
  const { raw } = host({ apps: [APP, other] });
  const [row] = await raw('listApps');
  assert.deepEqual([row.id, row.displayName, row.identity, row.isRunning, row.executablePath], [EXE, 'Fixture', null, true, EXE]);
  const app = await raw('getApp', { selector: 'Fixture' });
  assert.match(app.appHandle, UUID);
  assert.deepEqual([app.id, app.running], [EXE, true]);
  await assert.rejects(raw('getApp', { selector: 'Missing' }), { code: 'APP_NOT_FOUND' });
  await assert.rejects(raw('listWindows', { appHandle: 'not-a-handle' }), { code: 'APP_ACCESS_REQUIRED' });
  const [window] = await raw('listWindows', { appHandle: app.appHandle });
  assert.deepEqual(
    [window.windowId, window.appName, window.title, window.isOnScreen, window.onCurrentSpace, window.id],
    ['4242', 'Fixture', 'Fixture', true, null, 4242]);
  assert.deepEqual(window.bounds, WINDOW.bounds);

  const many = Array.from({ length: 21 }, (_, index) => ({ ...APP, id: 'C:\\A\\app' + index + '.exe',
    executablePath: 'C:\\A\\app' + index + '.exe', name: 'app' + index, displayName: 'App ' + index }));
  const search = host({ apps: many });
  assert.equal((await search.raw('findApps', { query: 'App 1' })).length, 11);
  assert.equal((await search.raw('findApps', { query: null })).length, 21);
  await assert.rejects(search.raw('findApps', { query: 'app' }), { code: 'AMBIGUOUS_APP' });
  await assert.rejects(search.raw('findApps', { query: '   ' }), { code: 'INVALID_ARGUMENT' });
  const twins = host({ apps: [APP, { ...other, displayName: 'Fixture' }] });
  await assert.rejects(twins.raw('getApp', { selector: 'Fixture' }), { code: 'AMBIGUOUS_APP' });
});

test('element actions present the snapshotId of the latest getState', async () => {
  const { raw, stamps, last } = host();
  const target = await selected(raw);
  const state = await raw('getState', { ...target, maxElements: 5000, maxDepth: 99 });
  assert.deepEqual([state.tree, state.windowId, state.truncated], [TREE, '4242', false]);
  assert.match(state.snapshotId, UUID);
  assert.deepEqual([last('get_window_state').args.maxElements, last('get_window_state').args.max_depth], [2000, 64]);
  const element = { ...target, snapshotId: state.snapshotId, elementId: '1' };

  assert.deepEqual(await raw('listActions', element), ['Invoke.Invoke', 'Toggle.Toggle']);
  assert.equal((await raw('invoke', element)).dispatched, true);
  const invoke = last('perform_secondary_action');
  assert.deepEqual([invoke.args.element_index, invoke.args.action, invoke.exec.cua.invoke], [1, 'Invoke', true]);
  await raw('performAction', { ...element, action: 'ExpandCollapse.Expand', argument: null });
  assert.deepEqual([last('perform_secondary_action').args.action, 'argument' in last('perform_secondary_action').args], ['ExpandCollapse.Expand', false]);
  await raw('setValue', { ...element, value: 42 });
  assert.equal(last('set_value').args.value, '42');
  await raw('click', { ...element, mouseButton: 'right' });
  assert.deepEqual([last('click').args.element_index, last('click').args.mouseButton], [1, 'right']);
  assert.deepEqual(await raw('getActionSchema', { action: 'Value.SetValue' }),
    { type: 'object', properties: { argument: { type: 'string', description: 'Text to set as the element value.' } }, required: ['argument'], additionalProperties: false });
  await assert.rejects(raw('getActionSchema', { action: 'Invoke' }), { code: 'UNSUPPORTED' });

  await assert.rejects(raw('invoke', { ...element, snapshotId: 'other' }), { code: 'STALE_SNAPSHOT' });
  await assert.rejects(raw('invoke', { ...element, elementId: 'OK' }), { code: 'INVALID_ELEMENT' });
  // A read through the flat tools, a failed input or a new turn replaces the helper snapshot.
  stamps.set(4242, 99);
  await assert.rejects(raw('invoke', element), { code: 'STALE_SNAPSHOT' });
  const next = await raw('getState', target);
  assert.notEqual(next.snapshotId, state.snapshotId);
  await assert.rejects(raw('invoke', element), { code: 'STALE_SNAPSHOT' });
  await raw('invoke', { ...element, snapshotId: next.snapshotId });
  await assert.rejects(raw('getState', { ...target, showDiff: true }), { code: 'UNSUPPORTED' });
});

test('coordinates are screenshot pixels, or thousandths of the window frame', async () => {
  const { raw, last } = host();
  const target = await selected(raw);
  await raw('click', { ...target, x: 100, y: 50 });
  assert.deepEqual([last('click').args.x, last('click').args.y, last('click').args.window.id], [100, 50, 4242]);
  assert.deepEqual(last('click').exec.cua, { coordinates: 'screenshot', relativeTo: 'frame' });
  await raw('click', { ...target, x: 500, y: 999, relative: true, clickCount: 2 });
  assert.deepEqual([last('click').args.relative, last('click').args.clickCount], [true, 2]);
  await raw('mouseMove', { ...target, x: 3, y: 4, useSystemInput: true });
  assert.equal(last('mouse_move').args.useSystemInput, true);
  await raw('scroll', { ...target, x: 10, y: 10, deltaLinesX: 0, deltaLinesY: -3 });
  assert.deepEqual(last('scroll').exec.cua.lines, { x: 0, y: -3 });
  await assert.rejects(raw('scroll', { ...target, x: 10, y: 10, deltaLinesX: 0, deltaLinesY: 0 }), { code: 'INVALID_ARGUMENT' });
  await raw('drag', { ...target, fromX: 1, fromY: 2, toX: 30, toY: 40, modifiers: ['shift'] });
  assert.deepEqual([last('drag').args.from_x, last('drag').args.from_y, last('drag').args.to_x, last('drag').args.to_y], [1, 2, 30, 40]);
  await assert.rejects(raw('drag', { ...target, fromX: 1, fromY: 2, toX: 3, toY: 4, mouseButton: 'right' }), { code: 'INVALID_ARGUMENT' });
  // A coordinate call that names a snapshot is checked like an element call.
  const state = await raw('getState', target);
  await raw('click', { ...target, snapshotId: state.snapshotId, x: 1, y: 1 });
  await assert.rejects(raw('click', { ...target, snapshotId: 'old', x: 1, y: 1 }), { code: 'STALE_SNAPSHOT' });
});

test('keyboard input takes one key with separate modifiers', async () => {
  const { raw, last } = host();
  const target = await selected(raw);
  await raw('pressKey', { ...target, key: 's', modifiers: ['ctrl', 'shift'] });
  assert.equal(last('press_key').args.key, 'ctrl+shift+s');
  await raw('pressKey', { ...target, key: '+' });
  assert.equal(last('press_key').args.key, 'plus');
  await assert.rejects(raw('pressKey', { ...target, key: 'ctrl+s' }), { code: 'INVALID_ARGUMENT', message: /separately/ });
  await assert.rejects(raw('pressKey', { ...target, key: 's', modifiers: ['win'] }), { code: 'INVALID_ARGS' });
  await raw('typeText', { ...target, text: 'line\n' });
  assert.equal(last('type_text').args.text, 'line\n');
});

test('flat-tool failures carry the DSH CUA code and keep the plugin code', async () => {
  const covered = () => new PolicyError('pointer_intercepted_by_foreign_window',
    'Another window covers the point. Re-observe with get_window_state before retrying; the previous input outcome may be unknown.');
  const { raw } = host({ fail: { click: covered } });
  const target = await selected(raw);
  await assert.rejects(raw('click', { ...target, x: 1, y: 1 }), error => {
    assert.deepEqual([error.code, error.legacyCode], ['WINDOW_OBSCURED', 'pointer_intercepted_by_foreign_window']);
    assert.match(error.message, /^WINDOW_OBSCURED: Another window covers the point\. Observe the window again \(getState or screenshot\) before retrying;/);
    assert.match(error.message, /Do not repeat the same input/);
    return true;
  });
  // Consent failures are APP_* codes; the same code from an action approval keeps the plugin code.
  const consent = Object.assign(new PolicyError('approval_denied', 'Application access was refused'), { gate: 'App Consent' });
  assert.deepEqual([toOfficialError(consent).code, consent.message],
    ['APP_ACCESS_DENIED', 'APP_ACCESS_DENIED: Application access was refused. Do not retry or use another tool to bypass this decision.']);
  assert.equal(toOfficialError(new PolicyError('approval_denied', 'The action was declined')).code, 'approval_denied');
  assert.equal(toOfficialError(new PolicyError('SOMETHING_NEW', 'x')).code, 'SOMETHING_NEW');
  const stale = toOfficialError(new PolicyError('stale_element', 'gone'));
  assert.deepEqual([stale.code, stale.legacyCode, toOfficialError(stale).code], ['STALE_SNAPSHOT', 'stale_element', 'STALE_SNAPSHOT']);
});

test('the helper refusing an address-bar commit reaches cua callers as hard_denied', async () => {
  const refused = () => Object.assign(new PolicyError('hard_denied', 'Pressing Return was refused: this address bar (File Explorer or an'
    + ' Open/Save dialog) runs what it commits as a command, so it may only commit an absolute path to an existing local folder'), { gate: 'Hard Deny' });
  const { raw } = host({ fail: { press_key: refused, type_text: refused, click: refused } });
  const target = await selected(raw);
  await assert.rejects(raw('pressKey', { ...target, key: 'Return' }), { code: 'hard_denied', message: /address bar/ });
  await assert.rejects(raw('typeText', { ...target, text: 'cmd /c exit\n' }), { code: 'hard_denied' });
  await assert.rejects(raw('click', { ...target, x: 1, y: 1 }), error => error.code === 'hard_denied' && error.legacyCode === undefined);
});

test('screenshot returns Image fields and renders the metadata and one image block', async () => {
  const { cua, raw } = host();
  const target = await selected(raw);
  const shot = await raw('screenshot', target);
  assert.deepEqual([shot.pixelWidth, shot.pixelHeight, shot.screenshotId, shot.attachmentId, shot.windowId, shot.coordinateSpace],
    [800, 600, 'shot-1', 'sha256:shot', '4242', 'screenshot-pixels']);
  // DSH 0.2.3-alpha.4 hands a run_code program an Image for the { type: 'image' } entry.
  assert.deepEqual(shot.image, { type: 'image', attachment: SHOT.attachment });
  const blocks = cua.raw.output.render({ method: 'screenshot' }, shot);
  assert.deepEqual(blocks.map(block => block.type), ['text', 'image']);
  assert.equal(blocks[1].attachment.attachmentId, 'sha256:shot');
  assert.ok(!blocks[0].text.includes('"attachment"') && !blocks[0].text.includes('"image"'));
  assert.deepEqual(cua.raw.output.render({ method: 'listApps' }, []).map(block => block.type), ['text']);
});

test('earlier request shapes keep working without being advertised', async () => {
  const { raw, last } = host();
  const { appHandle } = await raw('getApp', { id: EXE });
  assert.equal((await raw('getWindows', { appHandle }))[0].id, 4242);
  assert.deepEqual(await raw('getWindow', { appHandle, windowId: 4242 }), { windowId: '4242', id: 4242 });
  const tree = await raw('getAccessibilityTree', { appHandle, windowId: 4242, options: { maxDepth: 3 } });
  assert.equal(tree.tree, TREE);
  assert.match(tree.snapshotId, UUID);
  await raw('click', { appHandle, windowId: 4242, target: 1, options: {} });
  assert.deepEqual([last('click').args.element_index, last('click').exec.cua], [1, undefined]);
  await raw('mouseMove', { appHandle, windowId: 4242, target: { x: 5, y: 6 }, options: { useSystemPointer: true } });
  assert.deepEqual([last('mouse_move').args.x, last('mouse_move').args.useSystemInput], [5, true]);
  await raw('type', { appHandle, windowId: '4242', text: 'x' });
  assert.equal(last('type_text').args.text, 'x');
  await raw('pressKey', { appHandle, windowId: 4242, key: 'ctrl+s', options: {} });
  assert.equal(last('press_key').args.key, 'ctrl+s');
  await raw('scroll', { appHandle, windowId: 4242, point: { x: 5, y: 6 }, delta: { y: 3 } });
  assert.equal(last('scroll').args.scrollY, 3);
  await raw('activate', { appHandle, windowId: 4242 });
  assert.equal(last('activate_window').args.window.id, 4242);
  assert.deepEqual((await raw('getState', {})).browsers, []);
});

test('the object facade follows the CuaApi shape over the raw tool', async () => {
  const { cua, calls, last } = host();
  const requests = [];
  const api = connectCua(() => request => { requests.push(request); return cua.raw.execute(request, {}); });
  await assert.rejects(api.getApp(''), /selector/);
  const app = await api.getApp('Fixture');
  assert.deepEqual(requests.slice(0, 2).map(request => request.method), ['getCapabilities', 'getApp']);
  assert.match(app.appHandle, UUID);
  assert.throws(() => { app.appHandle = 'other'; }, TypeError);
  await assert.rejects(app.getAccessibilityTree(), /Application-level accessibility is not supported on current platform/);
  await assert.rejects(app.pressKey('a'), /App-scoped keyboard input is not supported on current platform/);
  const [row] = await app.getWindows();
  const before = calls.length;
  const win = await app.getWindow(row.windowId);
  assert.equal(calls.length, before, 'getWindow makes no native call');
  assert.deepEqual([win.windowId, win.id], ['4242', 4242]);
  assert.equal((await app.getWindow(4242)).windowId, '4242');

  await assert.rejects(win.invoke('1'), /Read getAccessibilityTree before using this surface/);
  // Without an observation, a point carries no snapshotId.
  await win.click([5, 6]);
  assert.equal(requests.at(-1).params.snapshotId, undefined);
  assert.equal(await win.getAccessibilityTree({ maxElements: 10, unknown: true }), TREE);
  assert.deepEqual(Object.keys(requests.at(-1).params).sort(), ['appHandle', 'maxElements', 'windowId']);
  await win.invoke('1');
  const snapshotId = requests.at(-1).params.snapshotId;
  assert.match(snapshotId, UUID);
  assert.equal(last('perform_secondary_action').args.element_index, 1);
  await win.click([5, 6]);
  assert.deepEqual(requests.at(-1), { method: 'click',
    params: { snapshotId, x: 5, y: 6, mouseButton: 'left', clickCount: 1, appHandle: app.appHandle, windowId: '4242' } });
  await win.click('1', { mouseButton: 'right' });
  assert.deepEqual(requests.at(-1).params, { snapshotId, elementId: '1', mouseButton: 'right', appHandle: app.appHandle, windowId: '4242' });
  await assert.rejects(win.click([1, 1], { mouseButton: 'right', clickCount: 2 }), /Only left double-click is supported/);
  assert.deepEqual(await win.listActions('1'), ['Invoke.Invoke', 'Toggle.Toggle']);
  await win.performAction('1', 'Toggle.Toggle');
  await win.setValue('1', 'text');
  assert.equal(last('set_value').args.value, 'text');

  await win.pressKey('s', ['ctrl']);
  assert.equal(last('press_key').args.key, 'ctrl+s');
  // Earlier forms: pressKey(key, { modifiers }) and packed chords.
  await win.pressKey('s', { modifiers: ['alt'] });
  assert.equal(last('press_key').args.key, 'alt+s');
  await win.pressKey('ctrl+shift+t');
  assert.equal(last('press_key').args.key, 'ctrl+shift+t');
  await win.scroll({ x: 1, y: 2, deltaLinesY: 2 });
  assert.deepEqual([requests.at(-1).params.deltaLinesX, requests.at(-1).params.deltaLinesY], [0, 2]);
  await assert.rejects(win.scroll({ x: 1, y: 2, deltaLinesX: 0, deltaLinesY: 0 }), /nonzero/);
  await win.scroll({ x: 1, y: 2 }, { y: 3 });
  assert.equal(last('scroll').args.scrollY, 3);
  await win.drag([1, 2], [3, 4], { relative: false });
  assert.deepEqual([last('drag').args.from_x, last('drag').args.to_y], [1, 4]);
  await win.typeText('hello');
  await win.type('again');
  assert.equal(last('type_text').args.text, 'again');
  await assert.rejects(win.paste('x'), { code: 'UNSUPPORTED' });

  const image = await win.getScreenshot();
  assert.deepEqual([image.attachmentId, image.width, image.height, image.screenshotId, image.windowId], ['sha256:shot', 800, 600, 'shot-1', '4242']);
  assert.ok(Object.isFrozen(image));
  assert.deepEqual((await api.getState()).browsers, []);
});

test('facade screenshots pass a runtime Image through unchanged', async () => {
  const programImage = Object.freeze({ attachmentId: 'sha256:x', path: 'C:/images/x.png', width: 4, height: 3 });
  let screenshot = programImage;
  const api = connectCua(() => async ({ method }) => {
    if (method === 'getCapabilities') return { systemInput: false, keyboard: ['window'] };
    if (method === 'getApp') return { appHandle: 'handle', id: 'app', displayName: 'App' };
    if (method === 'screenshot') return screenshot;
    throw new Error('unexpected ' + method);
  });
  const win = await (await api.getApp('app')).getWindow('7');
  assert.equal(await win.getScreenshot(), programImage);
  // A tool not named exactly `cua` receives the Image in the { type: 'image' } entry.
  screenshot = { pixelWidth: 4, attachment: { attachmentId: 'sha256:x' }, image: programImage };
  assert.equal(await win.getScreenshot(), programImage);
  screenshot = { pixelWidth: 4 };
  await assert.rejects(win.getScreenshot(), /must return an Image/);
  // useSystemInput is refused before dispatch when capabilities say systemInput is false.
  await assert.rejects(win.mouseMove([1, 1], { useSystemInput: true }), /mouseMove useSystemInput: not accepted for these arguments/);
  await assert.rejects(win.drag([1, 1], [2, 2], { useSystemInput: false }), /drag useSystemInput: not accepted/);
});

test('cua_run_code tells the model once that its environment was reset', async () => {
  let owner;
  const runtime = {
    language: 'typescript', retainsState: true, programFormat: 'scoped-repl',
    resolve: spec => spec,
    async run(spec) {
      owner = spec.stateOwner;
      assert.match(spec.program, /connectCua\(\(\) => tools\.cua\)/);
      const capabilities = await spec.bindings[0].functions.cua({ method: 'getCapabilities', params: {} });
      await spec.bindings[1].functions.inspect(['text']);
      return { value: capabilities.platform, logs: ['log'] };
    },
    release: async () => {},
  };
  const { cua } = host({ ptcRuntime: runtime });
  assert.equal(cua.runtimeAvailable(), true);
  const first = await cua.program.execute({ code: 'await cua.getCapabilities()' }, {});
  assert.deepEqual([first.result, first.notice, first.logs, first.display], ['windows', undefined, ['log'], ['text']]);
  cua.onStateLost({ another: 'owner' });
  assert.equal((await cua.program.execute({ code: '1' }, {})).notice, undefined);
  cua.onStateLost(owner);
  assert.match((await cua.program.execute({ code: '1' }, {})).notice, /environment was reset since the previous program/);
  assert.equal((await cua.program.execute({ code: '1' }, {})).notice, undefined);
  await assert.rejects(cua.program.execute({}, {}), { code: 'invalid_arguments' });
});

test('the cua_run_code prelude replaces the read-only inspect of a DSH 0.2.3-alpha runtime', async () => {
  let program;
  const runtime = {
    language: 'typescript', retainsState: true, programFormat: 'scoped-repl', resolve: spec => spec,
    async run(spec) { program = spec.program; return { value: null, logs: [] }; },
    release: async () => {},
  };
  const { cua } = host({ ptcRuntime: runtime });
  await cua.program.execute({ code: 'USER_CODE' }, {});
  const prelude = program.slice(0, program.indexOf('USER_CODE')).split('\n').filter(line => line && !line.includes('import('));
  // Its scoped REPL runs strict programs over a contextified sandbox whose inspect is read-only but configurable.
  const seen = [];
  const sandbox = Object.create(null);
  const context = vm.createContext(sandbox);
  Object.defineProperty(sandbox, 'inspect', { configurable: true, enumerable: true, value: () => assert.fail('the runtime inspect must be replaced') });
  // Array.from copies the context's array into this realm for the strict comparison.
  sandbox.cuOutput = { inspect: values => { seen.push(Array.from(values)); return null; } };
  new vm.Script('"use strict";\n' + prelude.join('\n') + "\ninspect('shown', 1);").runInContext(context);
  assert.deepEqual(seen, [['shown', 1]]);
});

test('guidance follows the runtime, the program format and the input policy', () => {
  const persistent = { language: 'typescript', retainsState: true, programFormat: 'scoped-repl' };
  const program = host({ ptcRuntime: persistent }).cua.guidance('program');
  assert.match(program, /^cua_run_code runs a TypeScript program/);
  assert.match(program, /REPL cell/);
  assert.match(program, /maxElements=260, maxDepth=25/);
  const plain = host().cua.guidance('raw');
  assert.match(plain, /Raw cua calls use \{ method, params \}/);
  assert.doesNotMatch(plain, /connectCua/);
  const bridged = host({ ctx: { ptcRuntime: { language: 'typescript', retainsState: false, programFormat: 'function-body' } } }).cua.guidance('raw');
  assert.match(bridged, /Per-call PTC initialization/);
  assert.match(bridged, /var cua = connectCua\(\(\) => tools\.cua\);/);
  assert.match(bridged, /use return to produce a result/);
  const blocked = host({ config: { blockSystemInput: true } }).cua.guidance('raw');
  assert.match(blocked, /blocked by the plugin configuration/);
  assert.doesNotMatch(blocked, /window\.click\(/);
  const asking = host({ config: { requireSystemInputApproval: false } }).cua.guidance('raw');
  assert.match(asking, /useSystemInput requests run without asking the user/);
});

const TAG = Symbol('dsh.scope');
/**
 * A Cordis-shaped host: contexts inherit through prototypes, registrations belong to
 * the nearest dsh.scope tag and to the fiber they were made in, and ctx.inject
 * applies its callback while the named services exist.
 */
function cordis({ alpha = false, agentsLater = false } = {}) {
  const registrations = [];
  const listeners = new Map();
  const agents = new Map();
  const presets = new Map();
  const services = new Map([['agentPresets', { composedPreset: ctx => presets.get(ctx[TAG]) }]]);
  const injects = [];
  const fiber = () => ({ disposers: [], disposed: false });
  async function disposeFiber(state) {
    if (state.disposed) return;
    state.disposed = true;
    for (const dispose of state.disposers.splice(0).reverse()) await dispose();
  }
  const own = (ctx, dispose) => { ctx.fiberState.disposers.push(dispose); return dispose; };
  const record = (ctx, kind, value) => {
    const entry = { owner: ctx[TAG]?.id ?? 'global', kind, name: value.name, value, active: true };
    registrations.push(entry);
    return own(ctx, () => { entry.active = false; });
  };
  const root = { fiberState: fiber() };
  Object.defineProperty(root, 'tools', { get() { return { register: definition => record(this, 'tool', definition) }; } });
  root.agents = { list: () => [...agents.values()], get: id => agents.get(id) };
  // agentsLater: the agents service starts after the plugin, as on DSH.
  if (!agentsLater) services.set('agents', root.agents);
  root.get = function (name) {
    if (name === 'systemPrompt') return { getSectionOrder: () => 3000, section: section => record(this, 'section', section) };
    if (name === 'tools') return alpha ? { include() {} } : {};
    return services.get(name);
  };
  root.plugin = function () {
    const ctx = Object.create(this);
    ctx.fiberState = fiber();
    const child = { ctx, dispose: () => disposeFiber(ctx.fiberState), inertia: undefined };
    own(this, child.dispose);
    return child;
  };
  root.effect = function (execute) {
    const dispose = execute();
    if (typeof dispose === 'function') own(this, dispose);
  };
  root.on = function (event, handler) {
    const list = listeners.get(event) ?? [];
    list.push(handler);
    listeners.set(event, list);
    return own(this, () => { list.splice(list.indexOf(handler), 1); });
  };
  const apply = request => {
    if (request.applied || request.holder.ctx.fiberState.disposed) return;
    if (!request.keys.every(key => services.has(key))) return;
    request.applied = request.holder.ctx.plugin();
    request.callback(request.applied.ctx);
  };
  root.inject = function (keys, callback) {
    const holder = this.plugin();
    const request = { keys, callback, holder, applied: null };
    injects.push(request);
    apply(request);
    return holder;
  };
  return {
    ctx: root, registrations, presets, services,
    emit: (event, ...args) => { for (const handler of [...(listeners.get(event) ?? [])]) handler(...args); },
    mount(name, value) { services.set(name, value); for (const request of injects) apply(request); },
    async unmount(name) {
      services.delete(name);
      for (const request of injects) {
        if (!request.applied || !request.keys.includes(name)) continue;
        const applied = request.applied;
        request.applied = null;
        await applied.dispose();
      }
    },
    createAgent(id, preset, { tagged = true } = {}) {
      const ctx = Object.create(root);
      ctx.fiberState = fiber();
      const agent = { id, ctx };
      if (tagged) Object.defineProperty(ctx, TAG, { value: agent });
      presets.set(agent, preset);
      agents.set(id, agent);
      return agent;
    },
    disposeAgent(agent) { agents.delete(agent.id); return disposeFiber(agent.ctx.fiberState); },
    active: owner => registrations.filter(entry => entry.active && entry.owner === owner).map(entry => entry.kind + ':' + entry.name).sort(),
  };
}

function surface(host) {
  let prepared = 0;
  const cua = {
    raw: { name: 'cua' }, program: { name: 'cua_run_code' },
    runtimeAvailable: () => host.services.get('ptcRuntime')?.language === 'typescript',
    guidance: mode => mode + ' guidance',
  };
  return { cua, preparePtc: async () => { prepared++; }, prepared: () => prepared };
}
const SECTION = 'section:computer-use:deepseek-computer-use';

test('Agents on the agentPreset preset get raw cua and every other Agent gets cua_run_code', async () => {
  const host = cordis();
  const { cua, preparePtc, prepared } = surface(host);
  const warnings = [];
  const ptc = host.createAgent('ptc', 'ptc');
  const plain = host.createAgent('plain', 'default');
  assert.ok(scopedToAgent(ptc) && !scopedToAgent({ ctx: Object.create(ptc.ctx) }));
  const dispose = installCuaScopes(host.ctx, { config: resolveConfig({}), cua, preparePtc, warn: message => warnings.push(message), draining: () => false });
  // Without a TypeScript runtime cua_run_code cannot run, so every Agent calls raw cua.
  assert.deepEqual(host.active('ptc'), [SECTION, 'tool:cua']);
  assert.deepEqual(host.active('plain'), [SECTION, 'tool:cua']);
  host.mount('ptcRuntime', { language: 'typescript' });
  assert.deepEqual(host.active('plain'), [SECTION, 'tool:cua_run_code']);
  assert.deepEqual(host.active('ptc'), [SECTION, 'tool:cua']);
  assert.ok(prepared() > 0);
  const section = host.registrations.find(entry => entry.active && entry.owner === 'plain' && entry.kind === 'section').value;
  assert.deepEqual([section.text(), section.order, section.retirement], ['program guidance', 3000, undefined]);
  host.presets.set(plain, 'ptc');
  host.emit('agent-preset/selected', 'plain');
  assert.deepEqual(host.active('plain'), [SECTION, 'tool:cua']);
  const late = host.createAgent('late', 'default');
  host.emit('agent/created', { agent: late });
  assert.deepEqual(host.active('late'), [SECTION, 'tool:cua_run_code']);
  await host.disposeAgent(late);
  assert.deepEqual(host.active('late'), []);
  await host.unmount('ptcRuntime');
  assert.deepEqual(host.active('ptc'), [SECTION, 'tool:cua']);
  assert.deepEqual(host.active('global'), []);
  await dispose();
  assert.deepEqual(host.registrations.filter(entry => entry.active), []);
  assert.deepEqual(warnings, []);
});

test('an agents service that starts after the plugin still gets per-Agent registration', async () => {
  const host = cordis({ agentsLater: true });
  host.mount('ptcRuntime', { language: 'typescript' });
  const { cua, preparePtc } = surface(host);
  const warnings = [];
  host.createAgent('ptc', 'ptc');
  host.createAgent('plain', 'default');
  const dispose = installCuaScopes(host.ctx, { config: resolveConfig({}), cua, preparePtc, warn: message => warnings.push(message), draining: () => false });
  // Nothing is registered for every Agent while the service is missing.
  assert.deepEqual(host.active('global'), []);
  host.mount('agents', host.ctx.agents);
  assert.deepEqual(host.active('ptc'), [SECTION, 'tool:cua']);
  assert.deepEqual(host.active('plain'), [SECTION, 'tool:cua_run_code']);
  assert.deepEqual(host.active('global'), []);
  await dispose();
  assert.deepEqual(host.registrations.filter(entry => entry.active), []);
  assert.deepEqual(warnings, []);
});

test('agentPreset false, or Agents without a scope tag, register both tools for every Agent', async () => {
  for (const [config, tagged] of [[{ agentPreset: false }, true], [{}, false]]) {
    const host = cordis({ alpha: true });
    host.mount('ptcRuntime', { language: 'typescript' });
    const { cua, preparePtc } = surface(host);
    const warnings = [];
    host.createAgent('agent', 'ptc', { tagged });
    const dispose = installCuaScopes(host.ctx, { config: resolveConfig(config), cua, preparePtc, warn: message => warnings.push(message), draining: () => false });
    assert.deepEqual(host.active('global'), [SECTION, 'tool:cua', 'tool:cua_run_code']);
    assert.deepEqual(host.active('agent'), []);
    assert.equal(warnings.length, tagged ? 0 : 1);
    // DSH 0.2.3-alpha retires the section text when the provider goes away.
    assert.match(host.registrations.find(entry => entry.kind === 'section').value.retirement, /no longer apply/);
    await dispose();
    assert.deepEqual(host.registrations.filter(entry => entry.active), []);
  }
});