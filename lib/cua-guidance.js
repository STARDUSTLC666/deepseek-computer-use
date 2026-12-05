/**
 * System-prompt guidance of the `cua` surface, in this plugin's own words.
 *
 * The official text assumes background window-message input. This provider
 * brings the window to the front and sends real input, so reusing that text
 * would mislead the model. The structure and the signatures follow the
 * official catalog, so a model trained on either reads both.
 *
 * @module deepseek-computer-use/cua-guidance
 */

export const CUA_SECTION = 'computer-use:deepseek-computer-use';

/** How a program produces its value, from the PTC runtime that runs it. */
function programFormat(runtime) {
  if (runtime?.programFormat === 'scoped-repl') {
    return 'Programs run as a REPL cell: the value of the last expression statement is the result, and a top-level return is rejected.';
  }
  if (runtime?.programFormat === 'function-body') return 'Programs run as the body of an async function: use return to produce a result.';
  return '';
}

function inputRules(config) {
  if (config.blockSystemInput) {
    return 'System keyboard and mouse input is blocked by the plugin configuration (blockSystemInput), so mouseMove, click, drag, typeText, pressKey and scroll are not listed in methods. '
      + 'invoke, performAction and setValue still work: they act through UI Automation without the pointer or the keyboard. If a task needs real input, tell the user that it is blocked.';
  }
  const ask = config.requireSystemInputApproval
    ? 'The first useSystemInput request in a session asks the user, and the answer (approval or refusal) lasts until the session closes. '
      + 'After SYSTEM_INPUT_DENIED or SYSTEM_INPUT_APPROVAL_CANCELLED, ask again only if the user requests it. Subagents cannot request system input.'
    : 'useSystemInput requests run without asking the user.';
  return [
    'How input works on this provider:',
    '- invoke, performAction and setValue act through UI Automation and never move the pointer or type. Prefer them whenever the element offers the action; they usually work while the window is in the background or covered.',
    '- Point clicks, drag, scroll, typeText and pressKey bring the target window to the foreground and send real mouse and keyboard input. A plain left click on an element uses its Invoke action when it has one, and otherwise clicks the element center with the real pointer. Real input can interrupt the user, so explain a focus change first. The user can press Esc to stop Computer Use.',
    '- mouseMove only resolves the point unless useSystemInput is true, which moves the real pointer. On drag, useSystemInput: true asks for the system input approval first; a drag always uses the real pointer. On click and pressKey it changes nothing, because they always use the real mouse and keyboard here. ' + ask,
  ].join('\n');
}

const FAILURES = 'Input fails and is not retried when Windows refuses the foreground change (FOREGROUND_DENIED), when the window loses the foreground during input (FOREGROUND_REQUIRED), when another window covers the target point (WINDOW_OBSCURED: do not repeat the same input), or when the user moves the mouse (INPUT_BUSY). '
  + 'After a failed input the outcome is unknown, so observe again first (OBSERVATION_REQUIRED). STALE_SNAPSHOT and INVALID_ELEMENT need a new getAccessibilityTree, SCREENSHOT_REQUIRED needs a screenshot of that window or relative coordinates, and WINDOW_NOT_FOUND needs a fresh getWindows.';

const TYPES = 'Signatures show resolved values after await. ActionResult = { dispatched: boolean, foregroundChanged?: boolean | null }; foregroundChanged is omitted when not sampled. '
  + 'JsonValue = string | number | boolean | null | JsonValue[] | { [key: string]: JsonValue }; numbers must be finite. Modifier = \'ctrl\' | \'control\' | \'alt\' | \'shift\'. '
  + 'App has readonly app.appHandle: string and Window has readonly window.windowId: string; ids are opaque, so pass them unchanged. '
  + 'CuaAppInfo = { id: string, displayName: string, identity: null, isRunning: boolean }; pass id unchanged to cua.getApp.';

function catalog(config) {
  const system = config.blockSystemInput ? '' : ', useSystemInput?: boolean';
  const setup = [
    'Setup and discovery:',
    "- cua.getCapabilities() -> { platform: 'windows', permissions: { accessibility: boolean, screenRecording: boolean }, appLevelAccessibility: false, systemInput: boolean, keyboard: ['window'], sessionLocked: boolean | null, methods: string[], coordinateSpace: 'screenshot-pixels', browser: false }",
    '- cua.listApps() -> CuaAppInfo[] — applications that own a visible top-level window.',
    '- cua.findApps(query: string | null) -> CuaAppInfo[] — case-insensitive partial match on the name, id or executable path of running applications; null or an empty string lists all. More than ' + config.maxAppMatches + ' matches for a nonempty query rejects with AMBIGUOUS_APP instead of truncating, and a whitespace-only query rejects. An absolute .exe path returns that program even when it is not running.',
    '- cua.getState() -> { apps: CuaAppInfo[], browsers: [] }',
    '- cua.getApp(selector: string) -> App — select by an id from listApps or findApps, an exact name, or an absolute .exe path. It asks for consent; a program that is not running is then launched, which asks for launch approval. Windows can take a few seconds to appear after a launch and may belong to another application id: wait, then refresh getWindows or find the owning application.',
    '- app.getWindows() -> { windowId: string, appName: string, title: string, bounds: { x: number, y: number, width: number, height: number }, isOnScreen: boolean, onCurrentSpace: null }[] — visible windows with the screen bounds of the window frame; minimized windows are not listed.',
    '- app.getWindow(windowId: string) -> Window — no native call; use an id from getWindows of the same application.',
    '- app.launch() -> ActionResult — start another instance (asks for launch approval).',
    '- app.activate() -> ActionResult — bring the application\'s top window to the front; dispatched is false when it already was.',
    '- app.show() and window.show() -> { dispatched: boolean, windowId: string | null, foregroundChanged: false } — restore a minimized window without activating it.',
  ];
  const tree = [
    'Accessibility tree (window level):',
    '- window.getAccessibilityTree(options?: { includeMenus?: boolean, details?: boolean, maxElements?: number, maxDepth?: number }) -> string — the numbered tree. Element ids are the numbers in brackets, valid until the next read of that window or the end of the turn; read again after acting. maxElements is at most 2000 and maxDepth at most 64. A truncated tree says so: read a narrower window or raise the limit. details adds automation ids and supported patterns.',
    '- window.listActions(elementId: string) -> string[] — the Pattern.Action names the element supports now, such as Invoke.Invoke, Toggle.Toggle and ExpandCollapse.Expand.',
    '- window.getActionSchema(action: string) -> JSON Schema of the performAction argument.',
    '- window.invoke(elementId: string) -> ActionResult — the default action: Invoke, else SelectionItem.Select, else Toggle. dispatched is false when the element has none; it never falls back to the pointer.',
    "- window.performAction(elementId: string, action: string, argument?: JsonValue) -> ActionResult — use the exact case-sensitive Pattern.Action name. Examples: performAction(id, 'ExpandCollapse.Expand'), performAction(id, 'Value.SetValue', 'hello'), performAction(id, 'Window.SetWindowVisualState', 'Normal'), performAction(id, 'Transform.Resize', { width: 800, height: 600 }).",
    '- window.setValue(elementId: string, value: string | number) -> ActionResult — write a text value, or a number on a range control.',
  ];
  const media = [
    'Screenshots:',
    '- window.getScreenshot() -> Image with readonly attachmentId, width and height — captures the window even when it is covered. Pass it to inspect(...) to see it.',
  ];
  const pointer = config.blockSystemInput ? [] : [
    'Pointer (window level):',
    "- window.mouseMove(target: string | [number, number], options?: { relative?: boolean" + system + " }) -> { dispatched: boolean, foregroundChanged?: boolean | null, hoverRoute: 'accessibility' | 'system-pointer', systemPointerMoved: boolean }",
    "- window.click(target: string | [number, number], options?: { mouseButton?: 'left' | 'right' | 'middle', clickCount?: 1 | 2, modifiers?: Modifier[], holdMs?: number, relative?: boolean }) -> ActionResult — holdMs (at most " + config.maxClickHoldMs + ' ms) is the duration of each press; right and middle clicks take one press.',
    '- window.scroll(options: { x: number, y: number, deltaLinesX: number, deltaLinesY: number, relative?: boolean }) -> ActionResult — integers from -10 to 10 with at least one nonzero; positive values reveal content above or to the left.',
    '- window.drag(from: [number, number], to: [number, number], options?: { modifiers?: Modifier[], relative?: boolean' + system + ' }) -> ActionResult — left button, within one window.',
    'A string target is an element id. [x, y] are pixels of the latest screenshot of that window, so take a screenshot first (SCREENSHOT_REQUIRED otherwise). With relative: true they are integer thousandths, 0 to 999, of the window frame width and height (the bounds getWindows reports), after any observation of the window.',
    'Keyboard (window level):',
    '- window.typeText(text: string) -> ActionResult — literal text at the focused control; line breaks send Return and tabs send Tab.',
    "- window.pressKey(key: string, modifiers?: Modifier[]) -> ActionResult — one keystroke, for example pressKey('Tab', ['shift']), pressKey('s', ['ctrl']), pressKey('Return') or pressKey('+'). Pass key and modifiers separately; the Windows key is refused.",
  ];
  return [setup, tree, media, pointer].filter(lines => lines.length).map(lines => lines.join('\n')).join('\n\n');
}

const toolRef = name => /^[A-Za-z_$][\w$]*$/.test(name) ? 'tools.' + name : 'tools[' + JSON.stringify(name) + ']';

/**
 * Compose the prompt section text.
 * @param {object} options
 * @param {object} options.config - resolved plugin config.
 * @param {'raw' | 'program'} options.mode - raw `cua` (driven from run_code) or `cua_run_code`.
 * @param {object} [options.runtime] - the PTC runtime that runs the programs, when one is mounted.
 * @param {string} options.bridgeUrl - file URL of lib/cua-bridge.js.
 * @param {string} options.toolName - registered name of the raw tool.
 */
export function cuaGuidance({ config, mode, runtime, bridgeUrl, toolName }) {
  const intro = 'Windows: Computer Use runs through deepseek-computer-use. Accessibility trees, screenshots and input are available at window level; app-level calls select applications and their windows.\n\n'
    + 'Use cua to observe and operate native applications. Call cua.getCapabilities() first: its methods list and flags take precedence over these instructions. All methods are async. '
    + 'Actions report dispatch evidence, not verified completion: read fresh state after acting, and never replay uncertain input without a fresh observation. '
    + 'If sessionLocked is true or an operation reports SESSION_LOCKED, stop UI actions and ask the user to unlock the desktop session; null means confirm an unlocked session first. '
    + 'cua.getApp asks the user for consent per application. If access is denied (APP_ACCESS_DENIED) or revoked (APP_ACCESS_REVOKED), stop using that application until the user explicitly permits another request, and never bypass a refusal or switch tools to avoid it.';
  const limits = 'toggleMouse, sendKeyEvent, selectText and paste are not available on this provider (UNSUPPORTED).\n\n'
    + 'Accessibility tree defaults: maxElements=' + config.maxElements + ', maxDepth=25.\n\nMaximum click holdMs: ' + config.maxClickHoldMs + ' ms.';
  const body = [intro, inputRules(config), FAILURES, TYPES, catalog(config), limits];
  const format = programFormat(runtime);
  if (mode === 'program') {
    body.unshift('cua_run_code runs a TypeScript program with a ready global cua object. Variables and objects persist between calls, so keep application and window objects. '
      + 'Call other tools directly, outside cua_run_code. Use inspect(...values) to show selected text and screenshots.' + (format ? ' ' + format : ''));
    return body.join('\n\n');
  }
  body.push('Raw cua calls use { method, params }: include appHandle for app calls, windowId for window calls, and snapshotId with elementId for element calls. '
    + 'window.getAccessibilityTree maps to getState (which returns the snapshotId), app.getWindows to listWindows, window.getScreenshot to screenshot and cua.getState to listApps; every other method keeps its name.');
  if (runtime?.language === 'typescript') {
    const persistent = runtime.retainsState === true;
    body.push((persistent
      ? 'In persistent PTC, run the bridge initialization once and retain the returned objects; cua comes from the bridge and is not a preinstalled global.'
      : 'If using per-call PTC, include the bridge initialization at the start of every program before using cua; variables and objects do not persist between calls.')
      + '\n\n' + (persistent ? 'Persistent' : 'Per-call') + ' PTC initialization:\n\n```ts\nvar { connectCua } = await import(' + JSON.stringify(bridgeUrl) + ');\nvar cua = connectCua(() => ' + toolRef(toolName) + ');\n```'
      + '\n\nCall inspect(...values) to display selected observation results.' + (format ? ' ' + format : ''));
  }
  return body.join('\n\n');
}
