/**
 * Error codes of the `cua` surface. The flat tools keep the plugin's own codes;
 * a `cua` call (raw or from a program) reports the DSH CUA code in `code` and
 * keeps the plugin code in `legacyCode`. Codes without an official name pass
 * through unchanged, because CUA consumers must tolerate unknown codes.
 *
 * @module deepseek-computer-use/cua-errors
 */
import { PolicyError } from './safety.js';

const OFFICIAL_CODES = {
  invalid_arguments: 'INVALID_ARGUMENT', bad_request: 'INVALID_ARGUMENT', bad_key: 'INVALID_ARGUMENT',
  point_outside_window: 'INVALID_ARGUMENT', point_outside_screenshot: 'INVALID_ARGUMENT',
  stale_snapshot: 'STALE_SNAPSHOT', stale_element: 'STALE_SNAPSHOT', bad_index: 'INVALID_ELEMENT',
  stale_screenshot: 'SCREENSHOT_REQUIRED', screenshot_mismatch: 'SCREENSHOT_REQUIRED',
  fresh_observation_required: 'OBSERVATION_REQUIRED', no_geometry: 'OBSERVATION_REQUIRED',
  pointer_intercepted_by_foreign_window: 'WINDOW_OBSCURED', drag_intercepted_by_foreign_window: 'WINDOW_OBSCURED',
  focus_failed: 'FOREGROUND_DENIED', focus_lost: 'FOREGROUND_REQUIRED',
  window_gone: 'WINDOW_NOT_FOUND', window_minimized: 'WINDOW_MINIMIZED', screen_locked: 'SESSION_LOCKED',
  // A resize, DPI change, move during capture or new owner: observe again.
  WINDOW_CHANGED: 'OBSERVATION_REQUIRED',
  input_rejected: 'INPUT_BLOCKED', pointer_failed: 'INPUT_BLOCKED', input_busy: 'INPUT_BUSY',
  timeout: 'NATIVE_TIMEOUT', cancelled: 'NATIVE_CANCELLED',
  helper_exited: 'NATIVE_EXITED', helper_start_failed: 'NATIVE_STARTUP', protocol_error: 'NATIVE_PROTOCOL', write_failed: 'NATIVE_IO',
  app_not_approved: 'APP_ACCESS_REQUIRED', app_identity_unavailable: 'APP_IDENTITY_UNAVAILABLE',
  launch_failed: 'LAUNCH_FAILED', launch_target_not_found: 'APP_NOT_FOUND',
  uia_unavailable: 'UNSUPPORTED', pattern_unavailable: 'UNSUPPORTED', action_unavailable: 'UNSUPPORTED', bad_action: 'UNSUPPORTED',
  action_failed: 'NATIVE_OPERATION', system_input_blocked: 'UNSUPPORTED', unknown_method: 'UNSUPPORTED',
  protocol_mismatch: 'UNSUPPORTED', ACCESSIBILITY_DRAG_UNAVAILABLE: 'UNSUPPORTED',
};
/** Consent failures have official codes; an action approval (risky label, launch) keeps the plugin code. */
const CONSENT_CODES = { approval_denied: 'APP_ACCESS_DENIED', approval_unavailable: 'APP_APPROVAL_UNAVAILABLE' };
const ADVICE = {
  APP_ACCESS_DENIED: ' Do not retry or use another tool to bypass this decision.',
  WINDOW_OBSCURED: ' Do not repeat the same input; bring the window to the front or use an element action.',
};

/** Flat-tool advice in shared messages, reworded for the cua surface. */
const PHRASES = [
  [' Re-observe with get_window_state before retrying;', ' Observe the window again (getState or screenshot) before retrying;'],
  ['call get_window_state again', 'call getState or screenshot again'],
  ['Call get_window_state to capture a fresh state', 'Observe the window again (getState or screenshot)'],
];
const mapped = new WeakSet();

/** Rewrite an error in place to the DSH CUA code; the plugin code stays in legacyCode. */
export function toOfficialError(error) {
  if (error === null || typeof error !== 'object' || typeof error.code !== 'string' || mapped.has(error)) return error;
  const legacy = error.code;
  const code = (error.gate === 'App Consent' ? CONSENT_CODES[legacy] : undefined) ?? OFFICIAL_CODES[legacy];
  try {
    let message = String(error.message ?? '');
    for (const [flat, cua] of PHRASES) message = message.replace(flat, cua);
    if (code !== undefined && code !== legacy) {
      const detail = message.startsWith(legacy + ': ') ? message.slice(legacy.length + 2) : message;
      error.legacyCode = legacy;
      error.code = code;
      const advice = ADVICE[code] && !detail.includes(ADVICE[code].trim()) ? ADVICE[code] : '';
      message = code + ': ' + detail + (advice && !/[.!?]\s*$/.test(detail) ? '.' : '') + advice;
    }
    error.message = message;
    mapped.add(error);
  } catch { /* a frozen error keeps its own fields */ }
  return error;
}

export const unsupported = message => new PolicyError('UNSUPPORTED', message);

/** Request admission failures, one line per violated field. */
export function invalidArgs(issues) {
  const error = new PolicyError('INVALID_ARGS', issues.join('; '));
  error.violations = issues;
  return error;
}
