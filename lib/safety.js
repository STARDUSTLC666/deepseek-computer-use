/**
 * Safety layers for deepseek-computer-use.
 *
 * Three independent gates, in the order the action hits them:
 *   1. hard deny   - never automatable, not even with user approval
 *                    (terminals, Run dialog, password managers, security
 *                     software, auth dialogs, the agent's own app, Win key)
 *   2. reachability - is this app inside allowApps and outside denyApps?
 *   3. confirmation - should the user approve this specific action?
 *
 * Ported from Codex's computer-use guidance.md ("Non-negotiable Windows
 * Automation Safety") and confirmations.md.
 *
 * @module deepseek-computer-use/safety
 */

export class PolicyError extends Error {
  constructor(code, message) {
    super(/^[A-Z][A-Z0-9_]+$/.test(code) ? code + ': ' + message : message);
    this.name = 'PolicyError';
    this.code = code;
  }
}

/**
 * Programs that must never be driven by UI automation, by file name without ".exe".
 * Also checked against the tokens of a packaged app id, so
 * "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App" hits "windowsterminal".
 */
export const HARD_DENY_EXECUTABLES = new Set([
  // terminals and shells
  'windowsterminal', 'wt', 'openconsole', 'cmd', 'conhost', 'powershell', 'pwsh', 'powershell_ise', 'mintty', 'git-bash',
  'git-cmd', 'bash', 'wsl', 'wslg', 'ubuntu', 'alacritty', 'wezterm', 'wezterm-gui', 'conemu', 'conemu64', 'cmder', 'putty',
  'kitty', 'mobaxterm', 'xshell', 'tabby', 'hyper', 'termius', 'securecrt',
  // launch surfaces and system tools that run arbitrary commands
  'shellexperiencehost', 'startmenuexperiencehost', 'searchhost', 'searchapp', 'searchui', 'taskmgr', 'regedit', 'regedt32',
  'mmc', 'rundll32', 'msconfig',
  // credential stores
  '1password', 'keepass', 'keepassxc', 'bitwarden', 'lastpass', 'dashlane', 'keeper', 'enpass', 'nordpass', 'roboform',
  // security and anti-malware
  'securityhealthsystray', 'securityhealthhost', 'sechealthui', 'msmpeng', 'mpcmdrun', 'msascuil', 'mbam', 'mbamtray',
  'avastui', 'avgui', 'avp', 'avpui', 'bdagent', 'seccenter', 'egui', 'ekrn', 'nortonsecurity', 'mcuicnt', 'sentinelui',
  // authentication and elevation surfaces
  'consent', 'credentialuibroker', 'logonui',
  // the agent's own host
  'deepseek harness',
]);

/**
 * Product names matched as whole words against the app identity only (id, install
 * path, process and display name). Window titles are left out: a browser tab about
 * PowerShell is not a terminal.
 */
const HARD_DENY_IDENTITY_NAMES = [
  'windows terminal', 'windows powershell', 'powershell', 'command prompt', '命令提示符', 'git bash',
  'avg', 'keeper', 'norton', 'windows defender', 'microsoft defender',
];

/** Names matched as whole words against the app identity and the window title. */
const HARD_DENY_NAMES = [
  // credential stores
  '1password', 'keepass', 'keepassxc', 'bitwarden', 'lastpass', 'dashlane', 'keeper password manager', 'enpass', 'nordpass', 'roboform',
  // security software
  'windows security', 'windows 安全中心', 'malwarebytes', 'avast', 'kaspersky', 'bitdefender', 'eset', 'mcafee', 'sophos',
  'crowdstrike', 'sentinelone', 'norton 360', 'norton antivirus', 'norton security', 'avg antivirus',
  // the agent's own host and other assistants: automating them invites prompt loops
  'deepseek harness', 'chatgpt', 'codex',
];

/** Credential and elevation prompts, matched as the exact window title. */
const HARD_DENY_EXACT_TITLES = new Set([
  'windows security', 'windows 安全', 'windows 安全中心', 'user account control', '用户帐户控制', '用户账户控制',
  'windows-sicherheit', 'sécurité windows', 'seguridad de windows', 'windows セキュリティ', 'windows 보안', 'безопасность windows',
]);

/** Localized titles of the Explorer Run dialog (class #32770), matched exactly. */
const RUN_DIALOG_TITLES = new Set([
  'run', '运行', '執行', 'ausführen', 'exécuter', 'ejecutar', '実行', '실행', 'выполнить', 'executar', 'esegui', 'uitvoeren',
  'uruchamianie', 'spustit', 'futtatás', 'çalıştır',
]);

/** Window classes that are terminal-like regardless of the owning exe name. */
const HARD_DENY_CLASSES = [
  'consolewindowclass', 'cascadia_hosting_window_class', 'mintty', 'putty', 'virtualconsoleclass',
];

/**
 * Launch policy. native/Driver.cs (LaunchDeniedExe, LaunchDeniedAppTokens,
 * LaunchSchemes) enforces the same lists again in the helper;
 * test/contracts.test.mjs keeps the two copies equal.
 */
export const LAUNCH_DENIED_EXECUTABLES = new Set([
  // shells and terminals
  'cmd', 'powershell', 'pwsh', 'powershell_ise', 'conhost', 'openconsole', 'windowsterminal', 'wt', 'wsl', 'wslg', 'bash',
  'mintty', 'git-bash', 'git-cmd', 'alacritty', 'wezterm', 'wezterm-gui', 'conemu', 'conemu64', 'cmder', 'putty', 'kitty',
  'mobaxterm', 'xshell', 'tabby', 'hyper', 'termius', 'securecrt',
  // hosts that run the script or file passed to them
  'mshta', 'wscript', 'cscript', 'python', 'pythonw', 'pyw', 'javaw', 'rubyw', 'wish', 'electron',
  // loaders for DLLs, installers, control panel items and help scripts
  'rundll32', 'regsvr32', 'msiexec', 'control', 'mmc', 'hh', 'msdt', 'cmstp', 'presentationhost', 'infdefaultinstall', 'dfsvc',
  // administration tools and launchers of other programs
  'regedit', 'regedt32', 'taskmgr', 'msconfig', 'eventvwr', 'compmgmtlauncher', 'fodhelper', 'computerdefaults', 'sdclt', 'slui', 'runas',
]);
export const LAUNCH_DENIED_PREFIXES = ['autohotkey', 'autoit3'];
export const LAUNCH_DENIED_APP_TOKENS = new Set([
  'windowsterminal', 'powershell', 'windowspowershell', 'pwsh', 'cmd', 'conhost', 'openconsole', 'wsl', 'ubuntu', 'debian',
  'kali', 'kali-linux', 'opensuse', 'suse', 'fedora', 'alpine', 'archlinux', 'oraclelinux', 'python', 'pythonw', 'rundialog',
  'controlpanel', 'administrativetools', 'regedit', 'taskmgr', 'taskmanager', 'mmc', 'msconfig', 'mshta', 'wscript', 'cscript',
  'autohotkey', 'autoit3', 'git-bash', 'mintty', 'putty', 'mobaxterm', 'xshell', 'tabby', 'alacritty', 'wezterm', 'conemu',
  'cmder', 'autogenerated',
]);
export const LAUNCH_SCHEMES = new Set(['http', 'https', 'mailto', 'ms-settings']);
/** Script, installer and shortcut types: refused here before the helper sees them. */
const LAUNCH_DENIED_EXTENSIONS = new Set([
  'bat', 'cmd', 'com', 'ps1', 'psm1', 'vbs', 'vbe', 'js', 'jse', 'wsf', 'wsh', 'hta', 'msi', 'msp', 'reg', 'scr', 'cpl', 'msc',
  'lnk', 'url', 'pif', 'jar', 'py', 'pyw', 'sh', 'application', 'appref-ms', 'settingcontent-ms', 'library-ms',
  'searchconnector-ms', 'diagcab', 'inf', 'chm',
]);

/** Key tokens that are banned outright (Windows key family). */
const DENY_KEY_TOKENS = new Set([
  'win', 'win_l', 'win_r', 'lwin', 'rwin', 'super', 'super_l', 'super_r', 'meta', 'meta_l', 'meta_r',
  'cmd', 'command', 'os', 'os_l', 'os_r', 'windows', 'windows_l', 'windows_r', 'lwindows', 'rwindows',
]);

function lower(value) {
  return String(value ?? '').toLowerCase();
}

function matchesAny(haystack, needles) {
  const value = lower(haystack);
  return needles.some(needle => value.includes(needle.toLowerCase()));
}

/**
 * Whole-word matcher: a needle that starts or ends with a letter or digit needs a
 * non-alphanumeric neighbour there, so "eset" does not hit "reset" and "keeper"
 * does not hit "bookkeeper". CJK needles have no word boundaries and match as is.
 */
function wordMatcher(needles) {
  const edge = /[a-z0-9]/i;
  const pattern = new RegExp(needles.map(needle => {
    const escaped = needle.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    return (edge.test(needle[0]) ? '(?<![a-z0-9])' : '') + escaped + (edge.test(needle.at(-1)) ? '(?![a-z0-9])' : '');
  }).join('|'), 'i');
  return value => pattern.exec(String(value ?? ''))?.[0];
}

const identityName = wordMatcher([...HARD_DENY_IDENTITY_NAMES, ...HARD_DENY_NAMES]);
const titleName = wordMatcher(HARD_DENY_NAMES);
const hasPath = value => /[\\/]/.test(String(value ?? ''));
// A user called "Norton" must not hard-deny every app installed under C:\Users\Norton.
const withoutProfile = value => String(value ?? '').replace(/^[a-z]:[\\/]users[\\/][^\\/]+[\\/]/i, '');
const stemOf = value => lower(String(value ?? '').split(/[\\/]/).pop()).replace(/\.exe$/, '').trim();
const appTokens = value => lower(value).split(/[^a-z0-9-]+/).filter(token => token.length > 0);
const isDeniedProgram = stem => HARD_DENY_EXECUTABLES.has(stem) || stem.includes('terminal');

/** Why a window is hard-denied, or undefined. Exported for tests and diagnostics. */
export function hardDenyReason(window) {
  const app = window?.app ?? {};
  const id = String(app.id ?? '');
  const title = String(window?.title ?? '').trim();
  const className = lower(window?.className);
  const stems = [stemOf(app.executablePath), stemOf(app.name), hasPath(id) ? stemOf(id) : ''].filter(stem => stem.length > 0);
  const stem = stems.find(isDeniedProgram);
  if (stem !== undefined) return 'program ' + stem;
  const token = [id, app.aumid].filter(value => value && !hasPath(value)).flatMap(appTokens).find(isDeniedProgram);
  if (token !== undefined) return 'app id ' + token;
  for (const field of [withoutProfile(id), withoutProfile(app.executablePath), app.name, app.displayName, app.aumid]) {
    const name = identityName(field);
    if (name !== undefined) return 'app ' + name;
  }
  const named = titleName(title);
  if (named !== undefined) return 'title ' + named;
  if (HARD_DENY_EXACT_TITLES.has(lower(title))) return 'credential or elevation prompt';
  // App dialogs (#32770) are fine; the Explorer Run dialog is a command line.
  if (className === '#32770' && stems.includes('explorer') && RUN_DIALOG_TITLES.has(lower(title))) return 'Run dialog';
  const deniedClass = HARD_DENY_CLASSES.find(name => className.startsWith(name));
  if (deniedClass !== undefined) return 'window class ' + window.className;
  return undefined;
}

/**
 * Gate 1: refuse windows that must never be automated.
 * Runs before allowApps/denyApps so a user cannot opt into it by accident.
 */
export function assertNotHardDenied(window) {
  const reason = hardDenyReason(window);
  if (reason !== undefined) {
    const app = window?.app ?? {};
    throw new PolicyError(
      'hard_denied',
      'Computer Use refuses to automate "' + (window?.title || app.displayName || app.name || window?.className || app.id) + '" (' + reason +
        '): terminals, the Run dialog, credential stores, security software, authentication prompts and the agent host are hard-denied and cannot be approved.',
    );
  }
}

/**
 * Gate 1 for keyboard: the Windows key family is banned, alone or in a chord.
 * Windows+anything can open Run, Settings, lock the desktop or trigger shell jumps.
 */
export function assertKeyAllowed(key) {
  const parts = String(key ?? '').split('+').map(part => lower(part).trim()).filter(part => part.length > 0);
  const banned = parts.find(part => DENY_KEY_TOKENS.has(part));
  if (banned !== undefined) {
    throw new PolicyError(
      'hard_denied',
      'the Windows/Meta/Super key ("' + banned + '") is hard-denied: it opens Run, Settings and shell surfaces that Computer Use must never drive.',
    );
  }
}

/**
 * Gate 1 for launch targets: windowed programs, app ids and web, mail or Settings
 * links only. The helper repeats this with the facts only it has (does the file
 * exist, is it a console program, where does a bare name resolve).
 */
export function assertLaunchAllowed(app) {
  const raw = String(app ?? '').trim();
  const deny = why => {
    throw new PolicyError('launch_denied', 'Computer Use will not launch "' + raw.slice(0, 160) + '": ' + why);
  };
  if (raw.length === 0) throw new PolicyError('invalid_arguments', 'launch_app requires an app');
  if (/["\u0000-\u001f\u007f]/.test(raw)) throw new PolicyError('invalid_arguments', 'launch_app "app" contains a quote or control character');
  const scheme = /^([a-z][a-z0-9+.-]+):/i.exec(raw);
  if (scheme) {
    if (!LAUNCH_SCHEMES.has(scheme[1].toLowerCase())) {
      deny('only http, https, mailto and ms-settings links can be opened. Launch apps by .exe path, program name or an app id from list_apps.');
    }
    return;
  }
  const leaf = raw.split(/[\\/]/).pop();
  const extension = /\.([^.\\/]+)$/.exec(leaf)?.[1]?.toLowerCase();
  if (extension !== undefined && LAUNCH_DENIED_EXTENSIONS.has(extension)) {
    deny('only .exe programs can be launched. To open a document, launch its program with the document path in args.');
  }
  const stem = stemOf(leaf);
  if (isDeniedProgram(stem) || LAUNCH_DENIED_EXECUTABLES.has(stem) || LAUNCH_DENIED_PREFIXES.some(prefix => stem.startsWith(prefix))) {
    deny(stem + '.exe runs commands, scripts or system tools, or is hard-denied');
  }
  if (!hasPath(raw)) {
    const token = appTokens(raw).find(token => LAUNCH_DENIED_APP_TOKENS.has(token) || isDeniedProgram(token));
    if (token !== undefined) deny('"' + token + '" names a shell, terminal, script host or system tool (launch an app by its .exe path instead)');
  }
  const name = identityName(withoutProfile(raw));
  if (name !== undefined) deny('"' + name + '" is hard-denied');
}

/** Gate 2: allowApps / denyApps. */
export function assertAppAllowed(config, app, window) {
  const id = String(app?.id ?? '');
  const executable = String(app?.executablePath ?? '');
  const name = String(app?.name ?? app?.displayName ?? '');
  const title = String(window?.title ?? '');
  if ([id, executable, name, title].some(field => matchesAny(field, config.denyApps))) {
    throw new PolicyError('app_denied', 'the Computer Use policy denies app "' + (name || id) + '" (denyApps)');
  }
  if (config.allowApps.length > 0 && ![id, executable, name].some(field => matchesAny(field, config.allowApps))) {
    throw new PolicyError('app_not_allowed', 'app "' + (name || id) + '" is outside allowApps; add it to the plugin config to permit this action');
  }
}

/** The accessible label an action would hit, from the cached observation. */
export function labelOfElement(state, elementIndex) {
  if (state === undefined || elementIndex === undefined || elementIndex === null) return '';
  const elements = state.elements;
  if (!Array.isArray(elements)) return '';
  const hit = elements.find(element => Number(element.index) === Number(elementIndex));
  if (hit === undefined) return '';
  const name = String(hit.name ?? '');
  return String(hit.role ?? 'Element') + (name.length > 0 ? ' "' + name.slice(0, 120) + '"' : '');
}

/**
 * The title and message of a classic dialog from the cached observation, so a
 * generic "OK" or "Yes" is judged by what it confirms.
 */
export function dialogTextOf(window, state) {
  if (lower(window?.className) !== '#32770') return '';
  const texts = Array.isArray(state?.elements)
    ? state.elements.filter(element => element.role === 'Text' && element.name).map(element => String(element.name))
    : [];
  return [String(window?.title ?? ''), ...texts].filter(text => text.length > 0).join(' | ').slice(0, 400);
}

/**
 * Gate 3: decide whether an action needs a human answer.
 * 'sensitive' asks when the target label looks irreversible; launch_app always asks;
 * 'always' asks for everything.
 */
export function needsApproval(config, { toolName, label = '' }) {
  if (config.approval === 'never') return false;
  if (config.approval === 'always') return true;
  if (toolName === 'launch_app') return true;
  if (label.length === 0) return false;
  try {
    return new RegExp(config.riskyPattern, 'i').test(label);
  } catch {
    return false;
  }
}

/** The confirmation asked through User Questions where the approval seam would refuse without asking. */
export const CONFIRM_QUESTION = 'cua-action-approval';
const ALLOW_ONCE = 'Allow once';
const DENY_ONCE = 'Deny';

/**
 * Ask the DSH approval seam and fail closed.
 * A missing answerer rejects the action; it never silently proceeds.
 * DSH's 'never' policy (the Full access preset) rejects asks without asking anyone,
 * so there the action is asked through User Questions, as DSH CUA asks its consent
 * questions under every policy. Each answer covers this one request, as the seam's do.
 */
export async function requestApproval(ctx, exec, { toolName, reason }) {
  const approval = service(ctx, 'approval');
  const session = exec?.agent?.session;
  if (session && approval?.effectivePolicy?.(session) === 'never') {
    const allowed = await confirmOnce(ctx, exec, { toolName, reason });
    if (allowed === true) return;
    if (allowed === false) throw new PolicyError('approval_denied', 'the user did not approve this action (denied)');
  }
  // 'never' without a question answerer is not an implicit grant: the seam rejects it.
  // Let the public seam enforce policy and persist the asked/decided audit pair.
  if (approval === undefined || approval === null || typeof approval.request !== 'function') {
    throw new PolicyError(
      'approval_unavailable',
      'this action needs user confirmation but no approval service is mounted; switch the session approval policy or change approval mode in the plugin config',
    );
  }
  const outcome = await approval.request({
    agent: exec?.agent,
    toolName,
    callId: exec?.callId,
    reason,
    signal: exec?.signal,
  });
  if (outcome !== 'allowed-once') {
    throw new PolicyError('approval_denied', 'the user did not approve this action (' + outcome + ')');
  }
}

/**
 * Ask one action confirmation through User Questions.
 * @returns true or false for the user's answer, undefined when no answerer accepted the question.
 */
async function confirmOnce(ctx, exec, { toolName, reason }) {
  const questions = service(ctx, 'userQuestions');
  if (typeof questions?.ask !== 'function') return undefined;
  let answer;
  try {
    answer = await questions.ask({
      agent: exec.agent, signal: exec.signal,
      questions: [{
        id: CONFIRM_QUESTION,
        question: 'Allow this Computer Use action?',
        detail: reason + '\nTool: ' + toolName,
        options: [{ label: ALLOW_ONCE }, { label: DENY_ONCE }],
        intent: { kind: 'approval', approve: ALLOW_ONCE, reject: DENY_ONCE },
      }],
    });
  } catch (error) {
    if (error?.code === 'NO_PROVIDER') return undefined;
    // A dismissed question allows nothing and is not remembered as a refusal.
    if (error?.code === 'ASK_CANCELLED') {
      throw new PolicyError('approval_denied', 'the confirmation was dismissed, so nothing was done. Ask again only if the user requests it.');
    }
    if (error?.code === 'DELEGATED_CALLER') {
      throw new PolicyError('approval_unavailable', 'this action needs user confirmation, which delegated tasks cannot ask for; report it to the main task');
    }
    throw error;
  }
  exec.signal?.throwIfAborted();
  const item = answer?.answers?.find(entry => entry.id === CONFIRM_QUESTION);
  return item !== undefined && !item.custom?.trim() && item.selected?.length === 1 && item.selected[0] === ALLOW_ONCE;
}

/**
 * Codex stops issuing input once a turn ends. The DSH session log is the only
 * place that knows, so read it defensively: an unknown session shape never
 * blocks an action, but a provably closed turn does.
 */
export function assertTurnOpen(exec) {
  const session = exec?.agent?.session;
  if (session === undefined || session === null) return;
  if (typeof session.seq !== 'number' || typeof session.eventAt !== 'function') return;
  const floor = Math.max(0, session.seq - 400);
  for (let index = session.seq - 1; index >= floor; index -= 1) {
    let type;
    try { type = session.eventAt(index)?.type; } catch { return; }
    if (type === 'turn/start') return;
    if (type === 'turn/end') {
      throw new PolicyError('turn_ended', 'the turn that requested this action has ended, so Computer Use stops issuing input. Ask the user to continue in a new turn.');
    }
  }
}

/**
 * A token that identifies the current turn. Codex blocks further Computer Use
 * calls for the rest of a turn once the user hits Esc; the helper cannot know
 * about turns, so the plugin sends this token with every call.
 */
export function turnTokenOf(exec) {
  const session = exec?.agent?.session;
  if (session === undefined || session === null) return 'none';
  if (typeof session.seq !== 'number' || typeof session.eventAt !== 'function') return 'none';
  const floor = Math.max(0, session.seq - 400);
  for (let index = session.seq - 1; index >= floor; index -= 1) {
    let type;
    try { type = session.eventAt(index)?.type; } catch { return 'none'; }
    if (type === 'turn/start') {
      // Include the session so a persisted Esc marker can never block a later session
      // that happens to reuse the same turn index (Codex scopes markers the same way).
      const id = session.id ?? session.sessionId ?? session.key;
      const scope = typeof id === 'string' && id.length > 0 ? id : 'session';
      return scope + ':' + 'turn-' + index;
    }
  }
  return 'none';
}

/**
 * Windows whose pixels must never leave the machine ("appshot" guard). Codex mounts a
 * prepared overlay around the capture; here the same intent is enforced by refusing the
 * screenshot for the listed apps and reporting it.
 */
export function isRedacted(config, app) {
  const list = Array.isArray(config?.redactApps) ? config.redactApps : [];
  if (list.length === 0) return false;
  const haystack = [app?.id, app?.executablePath, app?.name, app?.displayName].join(' ').toLowerCase();
  return list.some(needle => haystack.includes(String(needle).toLowerCase()));
}

export function service(ctx, name) {
  return typeof ctx?.get === 'function' ? ctx.get(name) : ctx?.[name];
}
