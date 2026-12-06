import assert from 'node:assert/strict';
import { test } from 'node:test';
import { readFile } from 'node:fs/promises';
import { buildTools, resolveConfig } from '../lib/index.js';
import {
  assertLaunchAllowed, hardDenyReason, LAUNCH_DENIED_APP_TOKENS, LAUNCH_DENIED_EXECUTABLES, LAUNCH_SCHEMES,
} from '../lib/safety.js';

const app = (executablePath, extra = {}) => ({ id: executablePath.toLowerCase(), executablePath, name: executablePath.split('\\').pop(), ...extra });
const win = (title, className, owner) => ({ id: 1, title, className, app: owner });
const notepad = app('C:\\Windows\\System32\\notepad.exe', { displayName: 'Notepad' });
const explorer = app('C:\\Windows\\explorer.exe', { displayName: 'Windows Explorer' });
const chrome = app('C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe', { displayName: 'Google Chrome' });

test('hard deny catches terminals, shells, credential stores, security software and the Run dialog', () => {
  const denied = [
    win('Windows PowerShell', 'CASCADIA_HOSTING_WINDOW_CLASS', app('C:\\Program Files\\WindowsApps\\Microsoft.WindowsTerminal_1.21.0_x64__8wekyb3d8bbwe\\WindowsTerminal.exe')),
    win('C:\\WINDOWS\\system32\\cmd.exe', 'ConsoleWindowClass', app('C:\\Windows\\System32\\conhost.exe')),
    win('Terminal', 'Window', { id: 'Microsoft.WindowsTerminal_8wekyb3d8bbwe!App', aumid: 'Microsoft.WindowsTerminal_8wekyb3d8bbwe!App' }),
    win('Windows 安全中心', 'ApplicationFrameWindow', { id: 'Microsoft.SecHealthUI_8wekyb3d8bbwe!SecHealthUI', executablePath: 'C:\\Windows\\System32\\ApplicationFrameHost.exe', name: 'ApplicationFrameHost.exe' }),
    win('Database.kdbx - KeePass', 'WindowsForms10.Window.8.app.0.1', app('C:\\Program Files\\KeePass Password Safe 2\\KeePass.exe')),
    win('Bitwarden Web vault - Google Chrome', 'Chrome_WidgetWin_1', chrome),
    win('Kaspersky', 'Window', app('C:\\Program Files (x86)\\Kaspersky Lab\\Kaspersky 21.3\\avpui.exe')),
    win('运行', '#32770', explorer),
    win('Run', '#32770', explorer),
    win('Windows 安全', '#32770', app('C:\\Windows\\System32\\mstsc.exe')),
    win('DeepSeek Harness', 'Chrome_WidgetWin_1', app('C:\\Users\\me\\AppData\\Local\\Programs\\DeepSeek Harness\\DeepSeek Harness.exe')),
    win('Task Manager', 'TaskManagerWindow', app('C:\\Windows\\System32\\Taskmgr.exe')),
    win('Search', 'Windows.UI.Core.CoreWindow', app('C:\\Windows\\SystemApps\\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\\SearchHost.exe')),
    win('MINGW64:/c/Users/me', 'mintty', app('C:\\Program Files\\Git\\usr\\bin\\mintty.exe')),
  ];
  for (const window of denied) assert.ok(hardDenyReason(window), 'expected a hard deny for ' + window.title);
});

test('hard deny no longer trips over ordinary words, documents and app dialogs', () => {
  const allowed = [
    win('reset-preset.txt - Notepad', 'Notepad', notepad),
    win('运行报告.docx - Word', 'OpusApp', app('C:\\Program Files\\Microsoft Office\\root\\Office16\\WINWORD.EXE')),
    win('Bookkeeper.xlsx - Excel', 'XLMAIN', app('C:\\Program Files\\Microsoft Office\\root\\Office16\\EXCEL.EXE')),
    win('AVG(amount) per month - Excel', 'XLMAIN', app('C:\\Program Files\\Microsoft Office\\root\\Office16\\EXCEL.EXE')),
    win('PowerShell tutorial - Google Chrome', 'Chrome_WidgetWin_1', chrome),
    win('另存为', '#32770', notepad),
    win('删除文件', '#32770', explorer),
    win('Notes', 'Window', app('C:\\Users\\Norton\\AppData\\Local\\Programs\\Notes\\Notes.exe')),
    win('Preset manager', 'Window', app('C:\\Program Files\\Presets\\presets.exe')),
  ];
  for (const window of allowed) assert.equal(hardDenyReason(window), undefined, window.title);
});

test('launch policy allows windowed apps, app ids and web links only', () => {
  for (const target of ['notepad', 'notepad.exe', 'C:\\Program Files\\App\\app.exe', 'Microsoft.WindowsCalculator_8wekyb3d8bbwe!App',
    'https://example.com/', 'mailto:someone@example.com', 'ms-settings:display', 'C:\\Users\\Norton\\Documents']) {
    assert.doesNotThrow(() => assertLaunchAllowed(target), target);
  }
  for (const target of ['cmd', 'cmd.exe', 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe', 'C:\\tmp\\run.bat',
    'C:\\tmp\\x.vbs', 'mshta', 'rundll32.exe', 'regsvr32', 'AutoHotkey64.exe', 'file:///C:/Windows/', 'ms-msdt:/id', 'search-ms:query=x',
    'Microsoft.WindowsTerminal_8wekyb3d8bbwe!App', 'Microsoft.Windows.Shell.RunDialog', '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\cmd.exe',
    'keepass', 'C:\\Program Files\\Git\\git-bash.exe']) {
    assert.throws(() => assertLaunchAllowed(target), { code: 'launch_denied' }, target);
  }
  assert.throws(() => assertLaunchAllowed('notepad "x"'), { code: 'invalid_arguments' });
});

test('the helper enforces the same launch lists as the plugin', async () => {
  const source = await readFile(new URL('../native/Driver.cs', import.meta.url), 'utf8');
  const listOf = name => {
    const match = new RegExp(name + '\\s*=\\s*new HashSet<string>\\([^)]*\\)\\s*\\{([\\s\\S]*?)\\};').exec(source);
    assert.ok(match, name + ' not found in Driver.cs');
    return new Set([...match[1].replace(/\/\/[^\n]*/g, '').matchAll(/"([^"]+)"/g)].map(item => item[1]));
  };
  assert.deepEqual(listOf('LaunchDeniedExe'), LAUNCH_DENIED_EXECUTABLES);
  assert.deepEqual(listOf('LaunchDeniedAppTokens'), LAUNCH_DENIED_APP_TOKENS);
  assert.deepEqual(listOf('LaunchSchemes'), LAUNCH_SCHEMES);
});

test('the helper guards every commit point of an address bar, in every approval mode', async () => {
  // probeTarget skips the helper when approval is "never", so this rule lives in native code only.
  const source = await readFile(new URL('../native/Driver.cs', import.meta.url), 'utf8');
  const body = name => {
    const start = source.indexOf('public Dictionary<string, object> ' + name + '(');
    assert.ok(start >= 0, name + ' not found in Driver.cs');
    let depth = 0;
    for (let i = source.indexOf('{', start); i < source.length; i++) {
      if (source[i] === '{') depth++;
      else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
    }
    return assert.fail(name + ' has no end');
  };
  assert.match(body('PressKey'), /IsCommitChord\(h, key\)\) AssertLocationCommit\(h, /);
  const typing = body('TypeText');
  assert.match(typing, /SettledLocationField\(h\) != null\) throw TypedBreakDenied\(0\);\s+EnsureOverlay/, 'refused before any key is sent');
  assert.match(typing, /if \(c == '\\n'\)\s*\{[^}]*TypedBreakDenied\(i\)[^}]*SendVk\(0x0D/, 'every line break is checked before Return is sent');
  for (const name of ['Click', 'Drag']) assert.match(body(name), /AssertLocationClick\(h, /, name);
  for (const name of ['Click', 'PerformSecondaryAction', 'PerformAction', 'InvokeElement']) assert.match(body(name), /AssertLocationTarget\(h, /, name);
  const click = body('Click');
  assert.ok(click.indexOf('AssertLocationTarget(') < click.indexOf('.Invoke()'), 'Click judges the element before its Invoke fast path');
  const rule = /static bool IsFolderLocation\(string text\)[\s\S]*?\r?\n {4}\}\r?\n/.exec(source)?.[0] ?? '';
  for (const piece of ['ExpandEnvironmentVariables', '!IsAbsoluteLocal(path)', 'part.EndsWith(".")', 'Directory.Exists(path)']) {
    assert.ok(rule.includes(piece), 'IsFolderLocation should contain ' + piece);
  }
});

const target = { id: 123, title: 'Fixture', className: 'WindowsForms10.Window', app: app('C:\\tools\\fixture.exe') };

function setup(replies = {}, config = {}) {
  const calls = [];
  const approvals = [];
  const tools = buildTools(resolveConfig({ appConsent: 'never', ...config }), {
    states: new Map(),
    ctx: { get: name => (name === 'approval' ? { request: async req => { approvals.push(req); return 'allowed-once'; } } : undefined) },
    request: async (method, params) => {
      calls.push({ method, params });
      if (method === 'get_window') return { window: replies.window ?? target };
      const reply = replies[method];
      if (reply instanceof Error) throw reply;
      return (typeof reply === 'function' ? reply(params) : reply) ?? { ok: true };
    },
  });
  return { tools: new Map(tools.map(tool => [tool.name, tool])), calls, approvals };
}

test('a pixel click is judged by the control under it', async () => {
  const risky = setup({ hit_test: { labels: ['Button "Delete all"'], route: 'point' } });
  await risky.tools.get('click').execute({ window: target, x: 10, y: 20 }, {});
  assert.equal(risky.approvals.length, 1);
  assert.match(risky.approvals[0].reason, /Button "Delete all"/);
  assert.deepEqual(risky.calls.map(call => call.method), ['get_window', 'hit_test', 'click']);

  const plain = setup({ hit_test: { labels: ['Edit "Search"'], route: 'point' } });
  await plain.tools.get('click').execute({ window: target, x: 10, y: 20 }, {});
  assert.equal(plain.approvals.length, 0);

  const never = setup({ hit_test: () => assert.fail('approval "never" needs no hit test') }, { approval: 'never' });
  await never.tools.get('click').execute({ window: target, x: 10, y: 20 }, {});
  assert.equal(never.approvals.length, 0);

  const old = setup({ hit_test: Object.assign(new Error('old helper'), { code: 'protocol_mismatch' }) });
  await old.tools.get('click').execute({ window: target, x: 10, y: 20 }, {});
  assert.equal(old.calls.at(-1).method, 'click');
});

test('Enter, Space and a typed newline are judged by the focused control and the dialog', async () => {
  const focusedDelete = setup({ focused_element: { labels: ['Button "Delete all"'], source: 'uia' } });
  await focusedDelete.tools.get('press_key').execute({ window: target, key: 'Return' }, {});
  assert.equal(focusedDelete.approvals.length, 1);
  assert.match(focusedDelete.approvals[0].reason, /key Return on Button "Delete all"/);

  const confirm = setup({ focused_element: { labels: ['Button "Yes"'], dialog: 'Confirm | Delete 3 files?' } });
  await confirm.tools.get('type_text').execute({ window: target, text: 'y\n' }, {});
  assert.equal(confirm.approvals.length, 1);
  assert.match(confirm.approvals[0].reason, /dialog: Confirm \| Delete 3 files\?/);

  const cancel = setup({ focused_element: { labels: ['Button "Cancel"'], dialog: 'Confirm | Delete 3 files?' } });
  await cancel.tools.get('press_key').execute({ window: target, key: 'space' }, {});
  assert.equal(cancel.approvals.length, 0);

  const letters = setup({ focused_element: () => assert.fail('a plain key needs no focus probe') });
  await letters.tools.get('press_key').execute({ window: target, key: 'Control_L+a' }, {});
  await letters.tools.get('type_text').execute({ window: target, text: 'hello' }, {});
  assert.equal(letters.approvals.length, 0);
});

test('find_element matches feed element actions and their approval labels', async () => {
  const match = { index: 7, role: 'Button', name: 'Delete all', depth: 0, actions: ['Invoke'], x: 1, y: 2, width: 3, height: 4 };
  const { tools, approvals, calls } = setup({
    find_element: { matches: [match], count: 1, scanned: 40, truncated: false, until: 'appear', satisfied: true, elapsedMs: 12, snapshotCreated: true },
  });
  await assert.rejects(() => tools.get('find_element').execute({ window: target }, {}), { code: 'invalid_arguments' });
  const found = await tools.get('find_element').execute({ window: target, name: 'delete', timeout_ms: 500 }, {});
  assert.equal(found.matches[0].index, 7);
  assert.equal(calls.find(call => call.method === 'find_element').params.timeout_ms, 500);
  const rendered = tools.get('find_element').output.render({}, found)[0].text;
  assert.match(rendered, /\[7\] Button "Delete all" @1,2 3x4 \[Invoke\]/);
  await tools.get('click').execute({ window: target, element_index: 7 }, {});
  assert.equal(approvals.length, 1);
  assert.match(approvals[0].reason, /Button "Delete all"/);
});

test('launch_app checks the target in the helper before asking, and names the program', async () => {
  const resolved = setup({ launch_app: params => (params.check_only
    ? { route: 'exe', target: 'C:\\Windows\\System32\\notepad.exe', launched: false }
    : { launched: true, pid: 42 }) });
  const launched = await resolved.tools.get('launch_app').execute({ app: 'notepad' }, {});
  assert.equal(launched.launched, true);
  assert.deepEqual(resolved.calls.map(call => [call.method, call.params.check_only ?? false]), [['launch_app', true], ['launch_app', false]]);
  assert.equal(resolved.approvals.length, 1);
  assert.match(resolved.approvals[0].reason, /notepad\.exe/);

  const refused = setup({ launch_app: Object.assign(new Error('console program'), { code: 'launch_denied' }) });
  await assert.rejects(() => refused.tools.get('launch_app').execute({ app: 'C:\\tools\\cli.exe' }, {}), { code: 'launch_denied' });
  assert.equal(refused.approvals.length, 0);
  assert.equal(refused.calls.length, 1);

  const early = setup({ launch_app: () => assert.fail('a denied target never reaches the helper') });
  await assert.rejects(() => early.tools.get('launch_app').execute({ app: 'C:\\tmp\\run.bat' }, {}), { code: 'launch_denied' });
});
