/**
 * Program-side object facade over the raw `cua` tool, shaped like the dsh-cua
 * 0.2.3 CuaApi: app and window objects carry appHandle and windowId, the app
 * keeps one current accessibility snapshot, and element methods send its
 * snapshotId. Each call resolves the current tool binding, so retained objects
 * never hold a finished execution's binding. Earlier argument forms (point
 * objects, element indexes, pressKey(key, { modifiers })) keep working.
 *
 * @module deepseek-computer-use/cua-bridge
 */

const compact = value => Object.fromEntries(Object.entries(value).filter(([, item]) => item !== undefined));
const isRecord = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const isPoint = target => Array.isArray(target) && target.length === 2 && target.every(item => typeof item === 'number');
/** Official targets are element id strings and [x, y] pairs; numbers and point objects are the earlier forms. */
const isOfficialTarget = target => typeof target === 'string' || isPoint(target);
const elementId = target => typeof target === 'number' && Number.isSafeInteger(target) ? String(target) : target;
const relative = options => options?.relative === undefined ? {} : { relative: options.relative };
const list = value => Array.isArray(value) ? [...value] : value;
const APP_TREE = 'Application-level accessibility is not supported on current platform; observe a window instead.';
const APP_KEYBOARD = 'App-scoped keyboard input is not supported on current platform.';
const readonly = (target, values) => {
  for (const [key, value] of Object.entries(values)) Object.defineProperty(target, key, { value, enumerable: true });
};

/** A program Image of the PTC runtime: attachmentId, path, width and height, without the stored reference. */
const isProgramImage = value => isRecord(value) && value.attachment === undefined && typeof value.attachmentId === 'string';

/** A screenshot as a program Image: the runtime's own Image passes through unchanged so inspect() recognizes it. */
function asImage(value) {
  if (isProgramImage(value)) return value;
  // A tool name other than `cua` gets its Image through the { type: 'image' } entry of the value.
  if (isProgramImage(value?.image)) return value.image;
  const attachment = value?.attachment;
  if (typeof attachment?.attachmentId !== 'string') throw new Error('The CUA program binding must return an Image for screenshots');
  return Object.freeze(compact({
    attachmentId: attachment.attachmentId, width: value.pixelWidth ?? attachment.width, height: value.pixelHeight ?? attachment.height,
    mediaType: attachment.mediaType, screenshotId: value.screenshotId, windowId: value.windowId, bounds: value.bounds,
    originX: value.originX, originY: value.originY,
  }));
}

/**
 * Create the facade over a dispatcher of raw `{ method, params }` requests.
 * @param {(request: { method: string, params: object }) => Promise<unknown>} dispatch - current tool authority; rejections propagate without retries.
 */
export function createCuaApi(dispatch) {
  const call = (method, params = {}) => dispatch({ method, params: compact(params) });
  // One current snapshot per appHandle, shared by the app object and its windows.
  const snapshots = new Map();
  const api = {
    getCapabilities: () => call('getCapabilities'),
    listApps: () => call('listApps'),
    findApps: query => call('findApps', { query: query === undefined ? null : query }),
    async getState() { return { apps: await api.listApps(), browsers: [] }; },
    async getApp(selector) {
      if (typeof selector !== 'string' || selector.length === 0) throw new Error('getApp selector: expected a non-empty string');
      const capabilities = await api.getCapabilities();
      return new CuaApp(call, await call('getApp', { selector }), capabilities, snapshots);
    },
  };
  return Object.freeze(api);
}

/**
 * Connect the object API to the calling program's tool binding.
 * @param {() => (request: { method: string, params: object }) => Promise<unknown>} getTool - resolves the current
 *   execution's tools.cua binding on every operation; do not capture a finished execution's binding.
 */
export function connectCua(getTool) {
  return createCuaApi(request => getTool()(request));
}

/** An application selected with getApp. Trees, element actions and keyboard input are window level on this provider. */
export class CuaApp {
  #call;
  #raw;
  #capabilities;
  #snapshots;
  constructor(call, selected, capabilities = {}, snapshots = new Map()) {
    readonly(this, { appHandle: selected.appHandle });
    this.id = selected.id;
    this.displayName = selected.displayName ?? selected.name;
    this.name = selected.name ?? selected.displayName;
    this.#raw = call;
    this.#call = (method, params = {}) => call(method, { ...params, appHandle: selected.appHandle });
    this.#capabilities = capabilities;
    this.#snapshots = snapshots;
  }
  async launch() { return this.#call('launchApp'); }
  async activate() { return this.#call('activate'); }
  async show() { return this.#call('show'); }
  async getWindows() { return this.#call('listWindows'); }
  /** No native call: the window is checked against the application when it is used. */
  async getWindow(windowId) {
    const id = elementId(windowId);
    if (typeof id !== 'string' || id.length === 0) throw new Error('getWindow windowId: expected a non-empty string from getWindows');
    return new CuaWindow(this.#raw, this.appHandle, id, this.#capabilities, this.#snapshots);
  }
  async getActionSchema(action) { return this.#raw('getActionSchema', { action }); }
  async getAccessibilityTree() { throw new Error(APP_TREE); }
  async listActions() { throw new Error(APP_TREE); }
  async performAction() { throw new Error(APP_TREE); }
  async invoke() { throw new Error(APP_TREE); }
  async setValue() { throw new Error(APP_TREE); }
  async selectText() { throw new Error(APP_TREE); }
  async typeText() { throw new Error(APP_KEYBOARD); }
  async paste() { throw new Error(APP_KEYBOARD); }
  async pressKey() { throw new Error(APP_KEYBOARD); }
  async sendKeyEvent() { throw new Error(APP_KEYBOARD); }
}

/** One window of a selected application: accessibility tree, element actions, screenshots and input. */
export class CuaWindow {
  #call;
  #raw;
  #appHandle;
  #capabilities;
  #snapshots;
  constructor(call, appHandle, windowId, capabilities = {}, snapshots = new Map()) {
    const id = String(windowId);
    // id is the numeric window id of earlier facades.
    readonly(this, { windowId: id, id: /^\d+$/.test(id) && Number.isSafeInteger(Number(id)) ? Number(id) : id });
    this.#raw = call;
    this.#call = (method, params = {}) => call(method, { ...params, appHandle, windowId: id });
    this.#appHandle = appHandle;
    this.#capabilities = capabilities;
    this.#snapshots = snapshots;
  }
  /** Element calls use the application's current snapshot. */
  #snapshot() {
    const current = this.#snapshots.get(this.#appHandle);
    if (current === undefined) throw new Error('Read getAccessibilityTree before using this surface');
    return current.snapshotId;
  }
  /** Coordinate calls name the snapshot when it observed this window. */
  #observation() {
    const current = this.#snapshots.get(this.#appHandle);
    return current?.windowId === this.windowId ? { snapshotId: current.snapshotId } : {};
  }
  #systemInput(method, useSystemInput) {
    if (useSystemInput !== undefined && this.#capabilities.systemInput === false) {
      throw new Error(method + ' useSystemInput: not accepted for these arguments');
    }
    return useSystemInput === undefined ? {} : { useSystemInput };
  }
  async show() { return this.#call('show'); }
  async getAccessibilityTree(options = {}) {
    this.#snapshots.delete(this.#appHandle);
    const state = await this.#call('getState', compact({
      maxElements: options?.maxElements, maxDepth: options?.maxDepth, includeMenus: options?.includeMenus,
      details: options?.details, showDiff: options?.showDiff,
    }));
    if (state?.appHandle !== this.#appHandle || state?.windowId !== this.windowId) {
      throw new Error('Native observation belongs to another application or window');
    }
    this.#snapshots.set(this.#appHandle, { snapshotId: state.snapshotId, windowId: this.windowId });
    return state.tree;
  }
  async listActions(element) { return this.#call('listActions', { snapshotId: this.#snapshot(), elementId: elementId(element) }); }
  async getActionSchema(action) { return this.#raw('getActionSchema', { action }); }
  async performAction(element, action, argument) {
    return this.#call('performAction', { snapshotId: this.#snapshot(), elementId: elementId(element), action, argument });
  }
  async invoke(element) { return this.#call('invoke', { snapshotId: this.#snapshot(), elementId: elementId(element) }); }
  async setValue(element, value) { return this.#call('setValue', { snapshotId: this.#snapshot(), elementId: elementId(element), value }); }
  /** getScreenshot({ region }) is the earlier cropped capture. */
  async getScreenshot(options) {
    return asImage(options?.region === undefined ? await this.#call('screenshot')
      : await this.#call('getScreenshot', { options: { region: options.region } }));
  }
  async mouseMove(target, options = {}) {
    if (!isOfficialTarget(target)) return this.#call('mouseMove', { target, options });
    const input = this.#systemInput('mouseMove', options?.useSystemInput);
    if (typeof target === 'string') return this.#call('mouseMove', { snapshotId: this.#snapshot(), elementId: target, ...input });
    return this.#call('mouseMove', { ...this.#observation(), x: target[0], y: target[1], ...relative(options), ...input });
  }
  async click(target, options = {}) {
    if (!isOfficialTarget(target)) return this.#call('click', { target, options });
    const mouseButton = options?.mouseButton ?? 'left';
    const clickCount = options?.clickCount ?? 1;
    if (mouseButton !== 'left' && clickCount !== 1) throw new Error('Only left double-click is supported');
    const shared = { modifiers: list(options?.modifiers), holdMs: options?.holdMs, ...this.#systemInput('click', options?.useSystemInput) };
    if (typeof target === 'string') {
      return this.#call('click', { snapshotId: this.#snapshot(), elementId: target, ...shared,
        mouseButton: mouseButton === 'left' ? undefined : mouseButton, clickCount: clickCount === 1 ? undefined : clickCount });
    }
    return this.#call('click', { ...this.#observation(), x: target[0], y: target[1], mouseButton, clickCount, ...shared, ...relative(options) });
  }
  /** scroll({ x, y, deltaLinesX, deltaLinesY }); scroll(point, delta, options) is the earlier form. */
  async scroll(options, ...rest) {
    if (rest.length > 0 || !isRecord(options) || (options.deltaLinesX === undefined && options.deltaLinesY === undefined)) {
      return this.#call('scroll', { point: options, delta: rest[0], options: rest[1] ?? {} });
    }
    const deltaLinesX = options.deltaLinesX ?? 0, deltaLinesY = options.deltaLinesY ?? 0;
    if (deltaLinesX === 0 && deltaLinesY === 0) throw new Error('At least one scroll delta must be nonzero');
    return this.#call('scroll', { ...this.#observation(), x: options.x, y: options.y, deltaLinesX, deltaLinesY, ...relative(options) });
  }
  async drag(from, to, options = {}) {
    if (!isPoint(from) || !isPoint(to)) return this.#call('drag', { from, to, options });
    return this.#call('drag', { ...this.#observation(), fromX: from[0], fromY: from[1], toX: to[0], toY: to[1], ...relative(options),
      mouseButton: options?.mouseButton, modifiers: list(options?.modifiers), ...this.#systemInput('drag', options?.useSystemInput) });
  }
  async typeText(text) { return this.#call('typeText', { text }); }
  /** The earlier name of typeText. */
  async type(text) { return this.typeText(text); }
  /** pressKey(key, modifiers?, options?); pressKey(key, { modifiers }) and packed chords such as 'ctrl+s' are the earlier forms. */
  async pressKey(key, modifiers = [], options = {}) {
    if (isRecord(modifiers)) return this.#call('pressKey', { key, options: modifiers });
    if (typeof key === 'string' && key.length > 1 && key.includes('+')) return this.#call('pressKey', { key, options: { modifiers: list(modifiers) } });
    return this.#call('pressKey', { key, modifiers: list(modifiers), ...this.#systemInput('pressKey', options?.useSystemInput) });
  }
  // Held inputs, text ranges and the clipboard route are not available here; the Host reports UNSUPPORTED.
  async toggleMouse() { return this.#call('toggleMouse'); }
  async sendKeyEvent() { return this.#call('sendKeyEvent'); }
  async selectText() { return this.#call('selectText'); }
  async paste() { return this.#call('paste'); }
}
