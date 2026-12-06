/**
 * The DSH CUA surface: the raw `cua` tool, the `cua_run_code` program tool and
 * their shared authorization path. Requests follow the dsh-cua 0.2.3 contract
 * (official method names, flat parameters, string window ids, snapshotId and
 * ActionResult) and run through the plugin's flat tools, so hard deny, app
 * consent, action approval, redaction and the foreground proof stay in one
 * place. The earlier request shapes keep working without being advertised.
 *
 * @module deepseek-computer-use/cua-host
 */
import { randomUUID } from 'node:crypto';
import fs from 'node:fs/promises';
import path from 'node:path';
import { appKey } from './access.js';
import { assertArguments } from './parameters.js';
import { actionSchema, METHODS, requestShapes, SYSTEM_INPUT_METHODS, toolParameters, UNSUPPORTED_METHODS, violations } from './cua-schema.js';
import { invalidArgs, toOfficialError, unsupported } from './cua-errors.js';
import { cuaGuidance } from './cua-guidance.js';
import { assertAppAllowed, assertNotHardDenied, assertTurnOpen, PolicyError, service } from './safety.js';

const objectSchema = { type: 'object', additionalProperties: true };
const bridgeUrl = new URL('./cua-bridge.js', import.meta.url).href;
const initializer = 'globalThis.cua ??= (await import(' + JSON.stringify(bridgeUrl) + ')).connectCua(() => tools.cua);';
// The PTC runtime of DSH 0.2.3-alpha defines its own read-only inspect global, and in its strict
// scoped REPL an assignment to it throws. The property stays configurable, so define ours over it.
const inspectInstaller = "Object.defineProperty(globalThis, 'inspect', { configurable: true, enumerable: true, writable: true, value: (...values) => cuOutput.inspect(values) });";
const text = value => ({ type: 'text', text: typeof value === 'string' ? value : JSON.stringify(value ?? null) });
/** Earlier names of official methods; they go through the official checks. */
const ALIASES = { getWindows: 'listWindows', type: 'typeText' };
/** Earlier methods without an official equivalent of the same shape. */
const LEGACY_METHODS = new Set(['getAccessibilityTree', 'getScreenshot', 'getWindow']);
/** Keys of the earlier nested request shapes. */
const LEGACY_KEYS = ['target', 'options', 'point', 'delta', 'from', 'to'];
/** Official coordinates: screenshot pixels by default, thousandths of the window frame when relative. */
const OFFICIAL_POINTS = { coordinates: 'screenshot', relativeTo: 'frame' };
const MAX_SNAPSHOTS = 64;
const MAX_IMAGES = 64;

const isRecord = value => value !== null && typeof value === 'object' && !Array.isArray(value);
function stripUndefined(value) {
  const out = {};
  for (const [key, item] of Object.entries(value)) if (item !== undefined) out[key] = item;
  return out;
}
function remember(map, key, value, limit) {
  map.delete(key);
  map.set(key, value);
  while (map.size > limit) map.delete(map.keys().next().value);
}
/** Window ids are decimal HWND strings; numbers and digit strings are both accepted. */
function windowNumber(value) {
  const id = typeof value === 'number' ? value : typeof value === 'string' && /^-?\d{1,20}$/.test(value) ? Number(value) : Number.NaN;
  if (!Number.isSafeInteger(id) || id === 0) throw new PolicyError('WINDOW_NOT_FOUND', 'Choose a window id from listWindows');
  return id;
}
/** Element ids are the decimal indexes of the helper's latest snapshot of the window. */
function elementIndex(value) {
  const index = typeof value === 'number' ? value : typeof value === 'string' && /^\d{1,9}$/.test(value) ? Number(value) : Number.NaN;
  if (!Number.isSafeInteger(index)) {
    throw new PolicyError('INVALID_ELEMENT', 'Element ids on this provider are the numbers in brackets of the latest getState tree');
  }
  return index;
}
const absoluteExe = value => typeof value === 'string' && /^[a-z]:\\[^\0<>"|?*]+\.exe$/i.test(value.replaceAll('/', '\\'));
const actionResult = value => ({ ...value, dispatched: typeof value?.dispatched === 'boolean' ? value.dispatched : value?.dryRun !== true });
/** listApps / findApps record: the official fields plus the plugin's own. */
const appInfo = app => stripUndefined({
  id: app.id, displayName: app.displayName ?? app.name ?? app.id, name: app.displayName ?? app.name ?? app.id, identity: null,
  isRunning: app.isRunning !== false, executablePath: app.executablePath ?? undefined, aumid: app.aumid ?? undefined,
  processName: app.name ?? undefined, windowCount: app.windowCount ?? app.windows?.length ?? (app.isRunning === false ? 0 : undefined),
});
/** listWindows record: the official fields plus the plugin's own (numeric id, owner, z-order, class). */
const windowRow = (window, app) => stripUndefined({
  windowId: String(window.id), appName: window.app?.displayName ?? window.app?.name ?? app.displayName ?? '', title: window.title ?? '',
  bounds: window.bounds, isOnScreen: window.cloaked !== true, onCurrentSpace: null,
  id: window.id, app: window.app, zIndex: window.zIndex, className: window.className, cloaked: window.cloaked,
});
const imageRef = (method, value) => (method === 'screenshot' || method === 'getScreenshot')
  && typeof value?.attachment?.attachmentId === 'string' ? value.attachment : undefined;

/** A program that is not running, addressed by its absolute .exe path. */
async function stoppedExecutable(selector) {
  const file = selector.replaceAll('/', '\\');
  if (!absoluteExe(file)) return undefined;
  const stat = await fs.stat(file).catch(() => null);
  if (!stat?.isFile()) return undefined;
  const name = path.win32.basename(file, path.win32.extname(file));
  return { id: file, executablePath: file, displayName: name, name, isRunning: false };
}

/** The running application for a selector: an exact id, executable path or AUMID, then an exact name. */
function pickApp(apps, selector) {
  const key = appKey(selector);
  const unique = list => [...new Map(list.map(app => [appKey(app.id), app])).values()];
  let matches = unique(apps.filter(app => appKey(app.id) === key || appKey(app.executablePath) === key || app.aumid === selector));
  if (!matches.length) {
    const name = selector.toLowerCase();
    matches = unique(apps.filter(app => [app.displayName, app.name].some(value => typeof value === 'string' && value.toLowerCase() === name)));
  }
  if (matches.length > 1) throw new PolicyError('AMBIGUOUS_APP', 'Several running applications match "' + selector.slice(0, 160) + '"; pass an id from listApps or findApps');
  return matches[0];
}
/** One keystroke. The official form passes modifiers separately; the helper reads a + separated chord. */
function chord(key, modifiers = [], { packed = false } = {}) {
  if (typeof key !== 'string' || key.length === 0) throw new PolicyError('INVALID_ARGUMENT', 'Specify a key name');
  if (!Array.isArray(modifiers) || !modifiers.every(item => typeof item === 'string')) {
    throw new PolicyError('INVALID_ARGUMENT', 'Key modifiers must be an array of names');
  }
  if (!packed && key !== '+' && key.includes('+')) {
    throw new PolicyError('INVALID_ARGUMENT', "Pass key and modifiers separately, e.g. pressKey('s', ['ctrl']); do not pack a chord into the key");
  }
  return [...modifiers, key === '+' ? 'plus' : key === ' ' ? 'space' : key].join('+');
}

/** Earlier target forms: an element index, { elementId }, or a point { x, y, screenshotId? }. */
function legacyTarget(target) {
  if (typeof target === 'number') return { element_index: target };
  if (Number.isInteger(target?.element_index ?? target?.elementIndex)) return { element_index: target.element_index ?? target.elementIndex };
  if (typeof target?.elementId === 'string' && /^\d+$/.test(target.elementId)) return { element_index: Number(target.elementId) };
  if (typeof target?.elementId === 'number') return { element_index: target.elementId };
  if (target && Number.isFinite(target.x) && Number.isFinite(target.y)) {
    return stripUndefined({ x: target.x, y: target.y, screenshotId: typeof target.screenshotId === 'string' ? target.screenshotId : undefined });
  }
  throw new PolicyError('invalid_arguments', 'Select an element index or a point with x and y');
}

function valueText(value) {
  if (typeof value === 'string') return value;
  if (typeof value === 'number' && Number.isFinite(value)) return String(value);
  throw new PolicyError('INVALID_ARGUMENT', 'setValue accepts a string, or a finite number for a range control');
}

/** Requests in the earlier nested shapes; they are served by the earlier semantics. */
const isLegacyRequest = (method, params) => LEGACY_KEYS.some(key => Object.hasOwn(params, key))
  || (method === 'getApp' && params.selector === undefined && (params.id !== undefined || params.appId !== undefined))
  || (method === 'getState' && Object.keys(params).length === 0)
  || (method === 'activate' && params.windowId !== undefined);

/** Install one authorization and native-dispatch path for raw CUA, run_code and cua_run_code. */
export function installCua(ctx, { config, access, execute, releaseSession, draining, scopeSignal, scopeApi = () => undefined,
  ptcRuntime = () => service(ctx, 'ptcRuntime'), preparePtc = ptcRuntime }) {
  const owners = new Map();
  const unscoped = {};
  const sessionOf = exec => exec?.agent?.session ?? unscoped;
  const toolName = config.toolPrefix + 'cua';
  const shapes = requestShapes({ systemInput: !config.blockSystemInput });
  // With system input blocked, the input methods are neither advertised nor listed; element clicks still reach Invoke.
  const visible = METHODS.filter(method => !(config.blockSystemInput && SYSTEM_INPUT_METHODS.has(method)));

  function ownerFor(exec) {
    const session = sessionOf(exec);
    let owner = owners.get(session);
    if (!owner) {
      owner = { apps: new Map(), snapshots: new Map(), images: new Map(), controller: new AbortController(), pending: new Set(), runtime: null, stateLost: false };
      owners.set(session, owner);
    }
    return owner;
  }
  function assertActive(exec) {
    if (draining()) throw new PolicyError('PROVIDER_SHUTTING_DOWN', 'Computer Use provider is shutting down');
    exec.signal?.throwIfAborted();
  }

  const runningApps = async exec => (await execute('list_apps', {}, exec))?.apps ?? [];
  const listApps = async exec => (await runningApps(exec)).map(appInfo);

  /** Running applications only, plus an absolute .exe path; the official provider also searches StartApps. */
  async function findApps(query, exec) {
    if (typeof query === 'string' && query.length > 0 && query.trim().length === 0) {
      throw new PolicyError('INVALID_ARGUMENT', 'Application query must contain non-whitespace characters');
    }
    const apps = await listApps(exec);
    if (!query) return apps;
    if (absoluteExe(query)) {
      const key = appKey(query);
      const running = apps.filter(app => appKey(app.id) === key || appKey(app.executablePath) === key);
      if (running.length) return running;
      const stopped = await stoppedExecutable(query);
      return stopped ? [appInfo(stopped)] : [];
    }
    const needle = query.toLowerCase();
    const matches = apps.filter(app => [app.displayName, app.processName, app.id, app.executablePath]
      .some(value => typeof value === 'string' && value.toLowerCase().includes(needle)));
    if (matches.length > config.maxAppMatches) {
      throw new PolicyError('AMBIGUOUS_APP', matches.length + ' applications match "' + query.slice(0, 160) + '"; use a more specific name or path');
    }
    return matches;
  }

  async function capabilities(exec) {
    let status = null;
    try { status = await execute('system_status', {}, exec); }
    catch (error) {
      // An unreadable lock state is reported as unknown (null), as the contract allows.
      if (draining() || exec.signal?.aborted) throw error;
    }
    const locked = typeof status?.sessionLocked === 'boolean' ? status.sessionLocked : null;
    const allowed = !config.blockSystemInput;
    return {
      platform: 'windows', permissions: { accessibility: locked === false, screenRecording: locked === false },
      appLevelAccessibility: false, systemInput: allowed, keyboard: ['window'], sessionLocked: locked,
      methods: [...visible], coordinateSpace: 'screenshot-pixels', browser: false,
      // Facts of this provider, next to the official fields.
      inputRoute: allowed ? 'system' : 'blocked', accessibilityScope: 'window', keyboardScope: 'window',
      supportsLaunchApp: true, supportsSystemInput: allowed, supportsSystemPointer: allowed, supportsAudioRecording: config.audio,
      supportsRelativeCoordinates: true, maxClickHoldMs: config.maxClickHoldMs, maxAppMatches: config.maxAppMatches,
      ...(status ? { captureBackend: status.captureAvailable ? 'WGC' : 'PrintWindow / BitBlt' } : {}),
    };
  }
  async function getApp(selector, exec, owner) {
    if (typeof selector !== 'string' || selector.trim().length === 0) {
      throw new PolicyError('INVALID_ARGUMENT', 'Select an application id from listApps or findApps');
    }
    let app = pickApp(await runningApps(exec), selector);
    const running = app !== undefined;
    app ??= await stoppedExecutable(selector);
    if (!app) {
      throw new PolicyError('APP_NOT_FOUND', 'No running application matches "' + selector.slice(0, 160)
        + '"; pass an id from listApps or findApps, or the absolute .exe path of a program to launch');
    }
    assertNotHardDenied({ app });
    assertAppAllowed(config, app);
    assertTurnOpen(exec);
    let identity;
    try { identity = await access.ensure(app, exec, { toolName }); }
    catch (error) {
      // Consent failures map to the APP_* codes; see lib/cua-errors.js.
      if (error && typeof error === 'object' && error.gate === undefined) {
        try { error.gate = 'App Consent'; } catch { /* frozen */ }
      }
      throw error;
    }
    assertActive(exec);
    access.assertGeneration(identity.id, identity.generation);
    if (owner.apps.size >= 256) throw new PolicyError('APP_HANDLE_LIMIT', 'Release retained CUA state before selecting another application');
    const appHandle = randomUUID();
    const selected = { ...identity, launchId: app.id };
    owner.apps.set(appHandle, selected);
    // Like the official provider, a selected program that is not running is started after consent.
    const launched = running ? undefined : await launch(appHandle, selected, { ...exec, appId: identity.id, appGeneration: identity.generation });
    return stripUndefined({ ...identity, appHandle, name: identity.displayName, running: running || launched.running, launched: launched?.dispatched });
  }

  /** launch_app keeps the launch policy and its approval; the id is the one list_apps reported. */
  async function launch(appHandle, app, exec) {
    const result = await execute('launch_app', { app: app.launchId ?? app.id }, exec);
    const dispatched = result?.launched === true;
    return { ...result, appHandle, name: app.displayName, running: dispatched, dispatched };
  }

  async function appWindows(app, exec) {
    const result = await execute('list_windows', {}, exec);
    access.assertGeneration(app.id, app.generation);
    return (result?.windows ?? []).filter(window => appKey(window.app?.id) === appKey(app.id));
  }

  /** Run one flat tool on a window of the selected application; `cua` selects the official coordinate rules. */
  const run = (tool, windowId, args, exec, cua) => execute(tool, stripUndefined({ ...args, window: { id: windowId } }), cua ? { ...exec, cua } : exec);
  /**
   * snapshotId names the latest tree read of one window. The helper keeps only that
   * snapshot, so an id is current while it is the newest one issued here and the flat
   * tools still hold the same observation (no later read, failed input or new turn).
   */
  function issueSnapshot(owner, appHandle, windowId, exec) {
    const snapshotId = randomUUID();
    remember(owner.snapshots, windowId, { snapshotId, appHandle, windowId, stamp: scopeApi()?.snapshotStamp?.(exec, windowId) }, MAX_SNAPSHOTS);
    return snapshotId;
  }

  function snapshotWindow(owner, params, exec) {
    const entry = params.windowId !== undefined ? owner.snapshots.get(windowNumber(params.windowId))
      : [...owner.snapshots.values()].find(item => item.snapshotId === params.snapshotId);
    if (!entry || entry.snapshotId !== params.snapshotId || entry.appHandle !== params.appHandle) {
      throw new PolicyError('STALE_SNAPSHOT', 'This snapshotId is not the latest getState of the window; read getState again and use its element ids');
    }
    if (scopeApi()?.snapshotStamp?.(exec, entry.windowId) !== entry.stamp) {
      throw new PolicyError('STALE_SNAPSHOT', 'The window was observed again, an input failed, or the turn ended after this snapshot; read getState again');
    }
    return entry.windowId;
  }

  async function observeTree(params, app, owner, exec) {
    const id = windowNumber(params.windowId);
    if (params.showDiff === true) throw unsupported('showDiff is not supported by this provider; omit it to read the full tree');
    owner.snapshots.delete(id);
    const state = await run('get_window_state', id, {
      include_text: true, include_screenshot: false, include_menus: params.includeMenus, details: params.details,
      max_depth: params.maxDepth === undefined ? undefined : Math.min(64, params.maxDepth),
      maxElements: params.maxElements === undefined ? undefined : Math.min(2000, params.maxElements),
    }, exec);
    const accessibility = state?.accessibility ?? {};
    const windows = (await appWindows(app, exec)).map(window => windowRow(window, app));
    const snapshotId = issueSnapshot(owner, params.appHandle, id, exec);
    return { accessibility, result: stripUndefined({
      appHandle: params.appHandle, windowId: String(id), snapshotId, tree: String(accessibility.tree ?? ''), windows,
      truncated: accessibility.truncated === true, hasUnreadableElements: accessibility.hasUnreadableElements === true,
      elementCount: accessibility.elementCount, notices: state?.notices,
    }) };
  }

  async function screenshot(id, exec, region) {
    const state = await run('get_window_state', id, { include_text: false, include_screenshot: true, region }, exec);
    const shot = state?.screenshots?.[0];
    if (!shot?.attachment) throw new PolicyError('SCREENSHOT_UNAVAILABLE', 'No screenshot attachment was delivered' + (shot?.note ? ': ' + shot.note : ''));
    return stripUndefined({
      pixelWidth: shot.width, pixelHeight: shot.height, windowId: String(id), bounds: state.window?.bounds,
      coordinateSpace: 'screenshot-pixels', screenshotId: shot.id, originX: shot.originX, originY: shot.originY,
      // Fields of the earlier getScreenshot result.
      attachmentId: shot.attachment.attachmentId, width: shot.width, height: shot.height,
      attachment: shot.attachment,
      // DSH 0.2.3-alpha.4 hands a run_code program an Image for this entry when the tool is not named exactly `cua`.
      image: { type: 'image', attachment: shot.attachment },
    });
  }
  const showResult = (shown, id) => ({ ...shown, dispatched: shown?.dispatched === true, windowId: String(id), foregroundChanged: false });

  async function officialCall(method, params, { app, owner, exec }) {
    if (method === 'launchApp') return launch(params.appHandle, app, exec);
    if (method === 'listWindows') return (await appWindows(app, exec)).map(window => windowRow(window, app));
    if (method === 'activate') {
      const [top] = await appWindows(app, exec);
      if (!top) {
        throw new PolicyError('WINDOW_NOT_FOUND', 'The application has no visible window to activate; restore a minimized one with show({ windowId }) or wait for a window to open');
      }
      return actionResult(await run('activate_window', top.id, {}, exec));
    }
    if (method === 'show') {
      const id = params.windowId === undefined ? (await appWindows(app, exec))[0]?.id : windowNumber(params.windowId);
      if (id === undefined) return { dispatched: false, windowId: null, foregroundChanged: false };
      return showResult(await run('show_window', id, {}, exec), id);
    }
    if (method === 'getState') return (await observeTree(params, app, owner, exec)).result;
    if (method === 'screenshot') return screenshot(windowNumber(params.windowId), exec);
    const element = params.elementId !== undefined;
    const id = element || params.snapshotId !== undefined ? snapshotWindow(owner, params, exec) : windowNumber(params.windowId);
    const target = element ? { element_index: elementIndex(params.elementId) }
      : { x: params.x, y: params.y, relative: params.relative === true || undefined };
    switch (method) {
      case 'listActions': return (await run('list_actions', id, target, exec))?.actions ?? [];
      case 'invoke': return actionResult(await run('perform_secondary_action', id, { ...target, action: 'Invoke' }, exec, { invoke: true }));
      case 'performAction': return actionResult(await run('perform_secondary_action', id,
        { ...target, action: params.action, argument: params.argument ?? undefined }, exec));
      case 'setValue': return actionResult(await run('set_value', id, { ...target, value: valueText(params.value) }, exec));
      case 'mouseMove': return actionResult(await run('mouse_move', id,
        { ...target, useSystemInput: params.useSystemInput === true || undefined }, exec, OFFICIAL_POINTS));
      case 'click': return actionResult(await run('click', id, { ...target, mouseButton: params.mouseButton, clickCount: params.clickCount,
        holdMs: params.holdMs, modifiers: params.modifiers }, exec, OFFICIAL_POINTS));
      case 'scroll':
        if (params.deltaLinesX === 0 && params.deltaLinesY === 0) throw new PolicyError('INVALID_ARGUMENT', 'At least one scroll delta must be nonzero');
        return actionResult(await run('scroll', id, target, exec, { ...OFFICIAL_POINTS, lines: { x: params.deltaLinesX, y: params.deltaLinesY } }));
      case 'drag':
        if ((params.mouseButton ?? 'left') !== 'left') throw new PolicyError('INVALID_ARGUMENT', 'Only left-button drag is supported on this provider');
        return actionResult(await run('drag', id, { from_x: params.fromX, from_y: params.fromY, to_x: params.toX, to_y: params.toY,
          relative: params.relative === true || undefined, modifiers: params.modifiers,
          useSystemInput: params.useSystemInput === true || undefined }, exec, OFFICIAL_POINTS));
      case 'typeText': return actionResult(await run('type_text', id, { text: params.text }, exec));
      case 'pressKey': return actionResult(await run('press_key', id, { key: chord(params.key, params.modifiers) }, exec));
      default: throw unsupported(method + ' is not supported by this provider');
    }
  }
  /** The earlier request shapes, with their earlier coordinate rules (physical pixels, client-relative thousandths). */
  async function legacyCall(method, params, { app, owner, exec }) {
    let windowId = params.windowId;
    if (windowId === undefined && (method === 'activate' || method === 'show')) {
      const [top] = await appWindows(app, exec);
      if (!top) throw new PolicyError('WINDOW_NOT_FOUND', 'The application has no visible window');
      windowId = top.id;
    }
    const id = windowNumber(windowId);
    const option = key => params.options?.[key];
    const physical = () => (option('useSystemInput') ?? option('useSystemPointer')) === true || undefined;
    switch (method) {
      case 'getWindow':
        // Revalidate membership without activating the window or replacing a snapshot.
        if (!(await appWindows(app, exec)).some(window => window.id === id)) {
          throw new PolicyError('WINDOW_NOT_FOUND', 'The selected window no longer belongs to the application');
        }
        return { windowId: String(id), id };
      case 'getAccessibilityTree': {
        const { accessibility, result } = await observeTree({ appHandle: params.appHandle, windowId: String(id),
          includeMenus: option('includeMenus'), details: option('details'), maxDepth: option('maxDepth'), maxElements: option('maxElements') }, app, owner, exec);
        return { ...accessibility, snapshotId: result.snapshotId, windowId: result.windowId };
      }
      case 'getScreenshot': return screenshot(id, exec, option('region'));
      case 'click': return actionResult(await run('click', id, { ...legacyTarget(params.target), mouseButton: option('mouseButton'),
        clickCount: option('clickCount'), holdMs: option('holdMs'), modifiers: option('modifiers'), relative: option('relative') }, exec));
      case 'mouseMove': return actionResult(await run('mouse_move', id,
        { ...legacyTarget(params.target), relative: option('relative'), useSystemInput: physical() }, exec));
      case 'drag': {
        const from = legacyTarget(params.from), to = legacyTarget(params.to);
        if ((from.screenshotId ?? to.screenshotId) !== (to.screenshotId ?? from.screenshotId)) {
          throw new PolicyError('invalid_arguments', 'Use one screenshot coordinate space for the complete drag');
        }
        return actionResult(await run('drag', id, { from_x: from.x, from_y: from.y, to_x: to.x, to_y: to.y,
          screenshotId: from.screenshotId ?? to.screenshotId, relative: option('relative'), modifiers: option('modifiers'), useSystemInput: physical() }, exec));
      }
      case 'scroll': {
        // Earlier deltas are wheel notches: delta.y > 0 scrolls down, deltaLinesY > 0 scrolls up.
        const point = legacyTarget(params.point ?? params);
        return actionResult(await run('scroll', id, { x: point.x, y: point.y, screenshotId: point.screenshotId,
          scrollX: params.delta?.x ?? -Number(params.deltaLinesX ?? 0),
          scrollY: typeof params.delta === 'number' ? params.delta : params.delta?.y ?? -Number(params.deltaLinesY ?? 0),
          relative: option('relative') }, exec));
      }
      case 'typeText': return actionResult(await run('type_text', id, { text: params.text }, exec));
      case 'pressKey': return actionResult(await run('press_key', id,
        { key: chord(params.key, option('modifiers') ?? params.modifiers ?? [], { packed: true }) }, exec));
      case 'activate': return actionResult(await run('activate_window', id, {}, exec));
      case 'show': return showResult(await run('show_window', id, {}, exec), id);
      default: throw unsupported(method + ' is not supported by this provider');
    }
  }
  async function dispatch(request, exec) {
    if (!isRecord(request) || typeof request.method !== 'string' || (request.params !== undefined && !isRecord(request.params))
      || Object.keys(request).some(key => key !== 'method' && key !== 'params')) {
      throw invalidArgs(['arguments: expected { method: string, params: object }']);
    }
    assertActive(exec);
    const params = stripUndefined(request.params ?? {});
    for (const key of ['windowId', 'elementId']) if (typeof params[key] === 'number') params[key] = String(params[key]);
    if (UNSUPPORTED_METHODS.has(request.method)) {
      throw unsupported(request.method + ' is not available on this provider; getCapabilities().methods lists what is');
    }
    const method = ALIASES[request.method] ?? request.method;
    if (config.blockSystemInput && SYSTEM_INPUT_METHODS.has(method)) {
      throw unsupported(method + ' sends real keyboard or mouse input, which blockSystemInput blocks on this provider; use invoke, performAction or setValue');
    }
    let legacy = LEGACY_METHODS.has(method);
    if (!legacy) {
      if (!Object.hasOwn(shapes, method)) {
        throw invalidArgs(['method: unknown method ' + JSON.stringify(request.method).slice(0, 80) + '; use one of ' + visible.join(', ')]);
      }
      const issues = violations(shapes[method], params);
      if (issues.length && !isLegacyRequest(method, params)) throw invalidArgs(issues);
      legacy = issues.length > 0;
    }
    if (method === 'getCapabilities') return capabilities(exec);
    if (method === 'getActionSchema') return actionSchema(params.action);
    const owner = ownerFor(exec);
    exec = { ...exec, signal: exec.signal ? AbortSignal.any([exec.signal, owner.controller.signal]) : owner.controller.signal };
    if (method === 'listApps') return listApps(exec);
    if (method === 'findApps') return findApps(params.query, exec);
    if (method === 'getState' && legacy) return { apps: await listApps(exec), browsers: [] };
    if (method === 'getApp') return getApp(legacy ? params.id ?? params.appId : params.selector, exec, owner);
    const app = owner.apps.get(params.appHandle);
    if (!app) throw new PolicyError('APP_ACCESS_REQUIRED', 'Select the application with getApp first');
    await access.refresh();
    access.assertGeneration(app.id, app.generation);
    const scoped = { app, owner, exec: { ...exec, appId: app.id, appGeneration: app.generation } };
    const result = await (legacy ? legacyCall : officialCall)(method, params, scoped);
    access.assertGeneration(app.id, app.generation);
    return result;
  }

  const raw = {
    name: toolName,
    description: 'Inspect desktop access, select an application and window, read accessibility state, capture screenshots or dispatch input. Use appHandle from getApp; verify actions by reading fresh state.',
    parameters: toolParameters(shapes, visible),
    output: { schema: {}, render: (args, value) => {
      const attachment = imageRef(args?.method, value);
      if (!attachment) return [text(value)];
      const { attachment: _attachment, image: _image, ...metadata } = value;
      return [text(metadata), { type: 'image', attachment }];
    } },
    isConcurrencySafe: () => false,
    async execute(args, exec = {}) {
      try { return await dispatch(args, { ...exec, signal: scopeSignal?.(exec) ?? exec.signal }); }
      catch (error) { throw toOfficialError(error); }
    },
  };
  const program = {
    name: config.toolPrefix + 'cua_run_code',
    description: 'Run a TypeScript program to observe and operate Windows desktop applications. The global cua object is ready to use; retain application and window objects across calls. Call other session tools directly outside cua_run_code. Use inspect(...values) to display selected text and screenshots.',
    parameters: { type: 'object', additionalProperties: false, required: ['code'], properties: { code: { type: 'string', description: 'TypeScript program source.' } } },
    output: { schema: objectSchema, render: (_args, value) => [
      text(stripUndefined({ notice: value.notice, logs: value.logs, result: value.result })),
      ...value.display.map(item => typeof item === 'string' ? text(item) : { type: 'image', attachment: item }),
    ] },
    isConcurrencySafe: () => false,
    async execute(args, exec = {}) {
      assertArguments(program.parameters, args);
      exec = { ...exec, signal: scopeSignal?.(exec) ?? exec.signal };
      assertActive(exec);
      const runtime = await preparePtc();
      assertActive(exec);
      if (runtime?.language !== 'typescript') throw new PolicyError('PTC_UNAVAILABLE', 'A TypeScript PTC runtime is required');
      if (args.code.length > 65536) throw new PolicyError('invalid_arguments', 'CUA program source exceeds 64 KiB');
      const owner = ownerFor(exec);
      // ptc-runtime/state-lost (DSH 0.2.3-alpha.4) reset this owner's environment since the last program.
      const notice = owner.stateLost
        ? 'The cua_run_code environment was reset since the previous program, so its variables are gone; select the application and window again.'
        : undefined;
      owner.stateLost = false;
      const controller = new AbortController();
      const signal = AbortSignal.any([owner.controller.signal, controller.signal, ...(exec.signal ? [exec.signal] : [])]);
      const pending = new Set();
      const display = [];
      let subcalls = 0;
      const call = request => {
        signal.throwIfAborted();
        if (++subcalls > 100) throw new PolicyError('PTC_LIMIT', 'Computer Use program exceeded its tool call budget');
        const operation = dispatch(request, { ...exec, signal }).then(value => {
          const ref = imageRef(request?.method, value);
          // inspect() shows screenshots from this program and earlier ones of the same owner.
          if (ref) remember(owner.images, ref.attachmentId, ref, MAX_IMAGES);
          return value;
        }, error => { throw toOfficialError(error); });
        pending.add(operation);
        const remove = () => pending.delete(operation);
        operation.then(remove, remove);
        return operation;
      };
      const inspect = async values => {
        signal.throwIfAborted();
        if (!Array.isArray(values)) throw new PolicyError('invalid_arguments', 'inspect expects a list of values');
        for (const item of values.slice(0, Math.max(0, 16 - display.length))) {
          const image = owner.images.get(item?.attachmentId);
          display.push(image ?? (typeof item === 'string' ? item : JSON.stringify(item) ?? String(item)).slice(0, 4096));
        }
        return null;
      };
      const execute = async () => {
        const cwd = exec.agent ? await service(ctx, 'workingDirectory')?.ensure(exec.agent, signal) : undefined;
        if (exec.agent && !cwd) throw new PolicyError('PTC_UNAVAILABLE', 'Harness workingDirectory is required for a session program');
        const resolver = service(ctx, 'sandboxPolicy');
        if (runtime.sandboxMode !== undefined && !resolver) throw new PolicyError('PTC_UNAVAILABLE', 'Harness sandboxPolicy is required for this runtime');
        const policy = runtime.sandboxMode === undefined ? undefined : resolver.resolve(exec.agent ? { session: exec.agent.session } : {});
        const spec = runtime.resolve({
          program: initializer + '\n' + inspectInstaller + '\n' + args.code,
          stateOwner: owner, cwd, sandboxPolicy: policy, signal,
          bindings: [{ global: 'tools', functions: { cua: call } }, { global: 'cuOutput', functions: { inspect } }],
        });
        owner.runtime = runtime;
        const result = await runtime.run(spec);
        if (result.error) throw new PolicyError('PTC_FAILED', result.error.message);
        signal.throwIfAborted();
        return stripUndefined({ notice, logs: (result.logs ?? []).slice(0, 100), result: result.value, display });
      };
      const operation = execute().finally(async () => {
        controller.abort();
        await Promise.allSettled([...pending]);
      });
      owner.pending.add(operation);
      const remove = () => owner.pending.delete(operation);
      operation.then(remove, remove);
      return operation;
    },
  };

  async function release(agent, { closeNative = true } = {}) {
    const session = agent?.session ?? unscoped;
    const owner = owners.get(session);
    if (owner) {
      owner.controller.abort(new PolicyError('APP_ACCESS_REVOKED', 'The CUA environment was released'));
      try { await Promise.all([owner.runtime?.release(owner), Promise.allSettled(owner.pending)]); }
      finally { if (owners.get(session) === owner) owners.delete(session); }
    }
    if (closeNative) await releaseSession(session === unscoped ? undefined : session);
  }

  /** ptc-runtime/state-lost carries the stateOwner the program passed: one of these owners. */
  function onStateLost(lost) {
    for (const owner of owners.values()) if (owner === lost) owner.stateLost = true;
  }

  // Raw mode: the Agent's own run_code runtime drives the bridge; program mode: the runtime cua_run_code uses.
  const guidance = mode => cuaGuidance({ config, mode, bridgeUrl, toolName,
    runtime: mode === 'program' ? ptcRuntime() : service(ctx, 'ptcRuntime') });

  return {
    raw, program, release, onStateLost, guidance,
    runtimeAvailable: () => ptcRuntime()?.language === 'typescript',
    dispose: () => Promise.allSettled([...owners.keys()].map(session => release(session === unscoped ? undefined : { session }, { closeNative: false }))),
  };
}
