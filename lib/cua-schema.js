/**
 * Request shapes of the raw `cua` tool, following the DSH CUA contract
 * (@deepseek-ai/dsh-cua 0.2.3). The same objects are the model-visible JSON
 * Schema and the admission check, so the two cannot drift apart.
 *
 * @module deepseek-computer-use/cua-schema
 */
import { PolicyError } from './safety.js';

/** The official model methods this provider implements, in the official order. */
export const METHODS = [
  'getCapabilities', 'listApps', 'findApps', 'getApp', 'launchApp', 'activate', 'show', 'listWindows', 'getState',
  'listActions', 'getActionSchema', 'performAction', 'invoke', 'mouseMove', 'click', 'setValue', 'typeText', 'pressKey',
  'scroll', 'drag', 'screenshot',
];
/** Methods that send real mouse or keyboard input on this provider; blockSystemInput hides them. */
export const SYSTEM_INPUT_METHODS = new Set(['mouseMove', 'click', 'drag', 'typeText', 'pressKey', 'scroll']);
/** Official methods that need held inputs, text ranges or a clipboard route this provider lacks. */
export const UNSUPPORTED_METHODS = new Set(['toggleMouse', 'sendKeyEvent', 'selectText', 'paste']);

const text = (description, extra = {}) => ({ type: 'string', minLength: 1, ...extra, ...(description ? { description } : {}) });
const APP_HANDLE = text('Opaque handle returned by getApp.');
const WINDOW_ID = text('Window id from listWindows; pass it unchanged.');
const SNAPSHOT_ID = text('snapshotId returned by the latest getState of this window.');
const ELEMENT_ID = text('Element id from that getState tree (the number in brackets), passed unchanged.');
const POINT = { type: 'number', minimum: 0 };
const RELATIVE_POINT = { type: 'integer', minimum: 0, maximum: 999 };
const BUTTON = { type: 'string', enum: ['left', 'right', 'middle'] };
const MODIFIERS = { type: 'array', items: { type: 'string', enum: ['ctrl', 'control', 'alt', 'shift'] } };
const LINES = { type: 'integer', minimum: -10, maximum: 10 };
const ABSOLUTE = { type: 'boolean', const: false, description: 'Omitted or false: pixels of the latest screenshot of this window.' };
const RELATIVE = { type: 'boolean', const: true, description: 'Integer thousandths (0..999) of the window frame width and height.' };
const SYSTEM_INPUT = {
  type: 'boolean',
  description: 'mouseMove: true moves the real system pointer (asked once per session). Other methods always use the real mouse and keyboard on this provider.',
};

const object = (properties, required = []) => ({ type: 'object', properties, required, additionalProperties: false });
const union = (...forms) => ({ type: 'object', anyOf: forms });

const snapshot = { appHandle: APP_HANDLE, windowId: WINDOW_ID, snapshotId: SNAPSHOT_ID, elementId: ELEMENT_ID };
const SNAPSHOT_KEYS = ['appHandle', 'snapshotId', 'elementId'];
const coordinate = { appHandle: APP_HANDLE, windowId: WINDOW_ID, snapshotId: text('Optional snapshotId of the observation the point comes from.') };
const POINT_KEYS = ['appHandle', 'windowId', 'x', 'y'];
const absolute = { ...coordinate, x: POINT, y: POINT, relative: ABSOLUTE };
const relative = { ...coordinate, x: RELATIVE_POINT, y: RELATIVE_POINT, relative: RELATIVE };
const clickOptions = {
  mouseButton: BUTTON, modifiers: MODIFIERS, clickCount: { type: 'integer', enum: [1, 2] },
  holdMs: { type: 'integer', minimum: 0, description: 'Milliseconds between each mouse press and release; omitted for an ordinary click.' },
};
const dragEnds = (point, mode) => ({ ...coordinate, relative: mode, fromX: point, fromY: point, toX: point, toY: point, mouseButton: BUTTON, modifiers: MODIFIERS });
const DRAG_KEYS = ['appHandle', 'windowId', 'fromX', 'fromY', 'toX', 'toY'];

/**
 * Parameter schema of every implemented method.
 * @param {{ systemInput: boolean }} options - whether explicit system input is offered (blockSystemInput is false).
 */
export function requestShapes({ systemInput }) {
  const input = systemInput ? { useSystemInput: SYSTEM_INPUT } : {};
  return {
    getCapabilities: object({}),
    listApps: object({}),
    findApps: object({ query: { type: ['string', 'null'], description: 'Partial name, id or executable path of a running application, or an absolute .exe path; null or "" lists all.' } }, ['query']),
    getApp: object({ selector: text('An id from listApps or findApps, an exact application name, or an absolute .exe path.') }, ['selector']),
    launchApp: object({ appHandle: APP_HANDLE }, ['appHandle']),
    activate: object({ appHandle: APP_HANDLE }, ['appHandle']),
    show: object({ appHandle: APP_HANDLE, windowId: WINDOW_ID }, ['appHandle']),
    listWindows: object({ appHandle: APP_HANDLE }, ['appHandle']),
    getState: object({
      appHandle: APP_HANDLE, windowId: WINDOW_ID,
      includeMenus: { type: 'boolean', description: 'Expand open menu contents.' },
      details: { type: 'boolean', description: 'Include automation ids and supported UI Automation patterns.' },
      showDiff: { type: 'boolean', description: 'Not supported on this provider; omit it or pass false.' },
      maxElements: { type: 'integer', minimum: 1, description: 'Maximum numbered elements on this read (at most 2000).' },
      maxDepth: { type: 'integer', minimum: 1, description: 'Maximum tree depth on this read (at most 64).' },
    }, ['appHandle', 'windowId']),
    listActions: object(snapshot, SNAPSHOT_KEYS),
    getActionSchema: object({ action: text('Exact Pattern.Action name.') }, ['action']),
    performAction: object({
      ...snapshot, action: text('Exact Pattern.Action name, e.g. ExpandCollapse.Expand.'),
      argument: { description: 'Direct JSON argument; omit it or pass null for a parameter-free action.' },
    }, [...SNAPSHOT_KEYS, 'action']),
    invoke: object(snapshot, SNAPSHOT_KEYS),
    mouseMove: union(object({ ...snapshot, ...input }, SNAPSHOT_KEYS), object({ ...absolute, ...input }, POINT_KEYS),
      object({ ...relative, ...input }, [...POINT_KEYS, 'relative'])),
    click: union(object({ ...snapshot, ...clickOptions, ...input }, SNAPSHOT_KEYS), object({ ...absolute, ...clickOptions, ...input }, POINT_KEYS),
      object({ ...relative, ...clickOptions, ...input }, [...POINT_KEYS, 'relative'])),
    setValue: object({ ...snapshot, value: { description: 'A string, or a finite number for a range control.' } }, [...SNAPSHOT_KEYS, 'value']),
    typeText: object({ appHandle: APP_HANDLE, windowId: WINDOW_ID, text: { type: 'string' } }, ['appHandle', 'windowId', 'text']),
    pressKey: object({
      appHandle: APP_HANDLE, windowId: WINDOW_ID, ...input,
      key: text('One key name, e.g. Return, Tab, Escape, BackSpace, a, F5, or + for the plus key.'), modifiers: MODIFIERS,
    }, ['appHandle', 'windowId', 'key']),
    scroll: union(object({ ...absolute, deltaLinesX: LINES, deltaLinesY: LINES }, [...POINT_KEYS, 'deltaLinesX', 'deltaLinesY']),
      object({ ...relative, deltaLinesX: LINES, deltaLinesY: LINES }, [...POINT_KEYS, 'relative', 'deltaLinesX', 'deltaLinesY'])),
    drag: union(object({ ...dragEnds(POINT, ABSOLUTE), ...input }, DRAG_KEYS),
      object({ ...dragEnds(RELATIVE_POINT, RELATIVE), ...input }, [...DRAG_KEYS, 'relative'])),
    screenshot: object({ appHandle: APP_HANDLE, windowId: WINDOW_ID }, ['appHandle', 'windowId']),
  };
}

/** The `{ method, params }` envelope over the listed methods: the tool's model-visible parameters. */
export function toolParameters(shapes, methods) {
  return {
    type: 'object',
    anyOf: methods.map(method => object({ method: { type: 'string', const: method }, params: shapes[method] }, ['method', 'params'])),
  };
}

const kind = value => value === null ? 'null' : Array.isArray(value) ? 'array' : typeof value;
const isRecord = value => kind(value) === 'object';
function typeMatches(type, value) {
  if (type === 'integer') return Number.isInteger(value);
  if (type === 'number') return typeof value === 'number' && Number.isFinite(value);
  return kind(value) === type;
}

/** JsonValue of the contract: strings, finite numbers, booleans, null, arrays and plain objects. */
export function isJsonValue(value, depth = 0) {
  if (depth > 64) return false;
  if (value === null || typeof value === 'string' || typeof value === 'boolean') return true;
  if (typeof value === 'number') return Number.isFinite(value);
  if (Array.isArray(value)) return value.every(item => isJsonValue(item, depth + 1));
  return isRecord(value) && Object.values(value).every(item => item === undefined || isJsonValue(item, depth + 1));
}

/**
 * List the violations of a value against one of the shapes above, one line per field.
 * A union lists the issues of its closest forms, so the model learns which field to change.
 */
export function violations(schema, value, at = 'params', out = []) {
  if (schema.anyOf) {
    const forms = schema.anyOf.map(form => violations(form, value, at, []));
    if (forms.some(list => list.length === 0)) return out;
    const fewest = Math.min(...forms.map(list => list.length));
    const closest = [...new Set(forms.filter(list => list.length === fewest).map(list => list.join('; ')))];
    out.push(closest.length === 1 ? closest[0] : at + ': matches none of the accepted forms: ' + closest.map(form => '(' + form + ')').join(' or '));
    return out;
  }
  // Callers collect nested issues in one list, so failures are pushed, never returned as a copy.
  const fail = message => { out.push(at + ': ' + message); return out; };
  const types = schema.type === undefined ? null : [].concat(schema.type);
  if (types && !types.some(type => typeMatches(type, value))) return fail('expected ' + types.join(' or '));
  if (!types && !isJsonValue(value)) return fail('expected a JSON value with finite numbers');
  if (Object.hasOwn(schema, 'const') && value !== schema.const) return fail('expected ' + JSON.stringify(schema.const));
  if (schema.enum && !schema.enum.includes(value)) return fail('expected one of ' + schema.enum.map(item => JSON.stringify(item)).join(', '));
  if (typeof value === 'string' && value.length < (schema.minLength ?? 0)) out.push(at + ': must not be empty');
  if (typeof value === 'number' && value < schema.minimum) out.push(at + ': must be at least ' + schema.minimum);
  if (typeof value === 'number' && value > schema.maximum) out.push(at + ': must be at most ' + schema.maximum);
  if (Array.isArray(value) && schema.items) value.forEach((item, index) => violations(schema.items, item, at + '[' + index + ']', out));
  if (isRecord(value) && schema.properties) {
    for (const key of schema.required ?? []) if (value[key] === undefined) out.push(at + '.' + key + ': required');
    for (const [key, item] of Object.entries(value)) {
      if (item === undefined) continue;
      if (Object.hasOwn(schema.properties, key)) violations(schema.properties[key], item, at + '.' + key, out);
      else if (schema.additionalProperties === false) out.push(at + '.' + key + ': not accepted for these arguments');
    }
  }
  return out;
}

const described = (type, description) => ({ type, description });
const enumText = names => described('string', 'Accepted values: ' + names.join(', ') + ' (case-sensitive).');
const pair = (first, second, item) => ({
  type: 'object', properties: { [first]: item, [second]: item }, required: [first, second], additionalProperties: false,
});
const SCROLL_AMOUNT = enumText(['LargeDecrement', 'SmallDecrement', 'NoAmount', 'LargeIncrement', 'SmallIncrement']);
const PERCENT = described('number', 'Scroll percentage from 0 to 100, or -1 (NoScroll) to leave the axis unchanged.');
/** Arguments of the Pattern.Action operations the helper performs; null marks a parameter-free one. */
const ACTION_ARGUMENTS = {
  'Invoke.Invoke': null, 'Toggle.Toggle': null,
  'SelectionItem.Select': null, 'SelectionItem.AddToSelection': null, 'SelectionItem.RemoveFromSelection': null,
  'ExpandCollapse.Expand': null, 'ExpandCollapse.Collapse': null, 'ScrollItem.ScrollIntoView': null,
  'Value.SetValue': described('string', 'Text to set as the element value.'),
  'RangeValue.SetValue': described('number', "Value within the element's current Minimum and Maximum; must be finite."),
  'Scroll.Scroll': pair('horizontalAmount', 'verticalAmount', SCROLL_AMOUNT),
  'Scroll.ScrollHorizontal': SCROLL_AMOUNT, 'Scroll.ScrollVertical': SCROLL_AMOUNT,
  'Scroll.SetScrollPercent': pair('horizontalPercent', 'verticalPercent', PERCENT),
  'Transform.Move': pair('x', 'y', described('number', 'Screen coordinate in pixels; must be finite.')),
  'Transform.Resize': pair('width', 'height', described('number', 'Pixel dimension; must be positive.')),
  'Window.SetWindowVisualState': enumText(['Normal', 'Maximized', 'Minimized']),
};

/** getActionSchema: the official parameter schema shape, `{ argument }` with argument required when it exists. */
export function actionSchema(action) {
  if (!Object.hasOwn(ACTION_ARGUMENTS, action)) {
    throw new PolicyError('UNSUPPORTED', 'Use an exact Pattern.Action name from listActions; this provider performs '
      + Object.keys(ACTION_ARGUMENTS).join(', '));
  }
  const argument = ACTION_ARGUMENTS[action];
  return {
    type: 'object', properties: { argument: argument ?? { type: 'null' } },
    required: argument ? ['argument'] : [], additionalProperties: false,
  };
}
