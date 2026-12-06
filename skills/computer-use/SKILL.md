---
name: computer-use-windows
description: Drive Windows desktop apps through DSH Computer Use tools (UIA observation, window capture, click/type/key/scroll/drag). Load when a task must operate a GUI application, not a shell.
---

# Computer Use (Windows)

The `deepseek-computer-use` plugin provides Windows desktop tools for DSH,
using window2-style action and observation semantics.
Prefer shell, files and web tools whenever they can do the job: GUI automation is
the slowest, most fragile option and it moves the user's real mouse and keyboard.

## The loop

```text
list_apps / list_windows      find the target, note its id
   |
get_window_state              screenshot by default; ask include_text for indexes
   |
one action                    click / type_text / press_key / scroll / drag / set_value
   |
get_window_state              observe again and VERIFY before continuing
```

# Observation

- `get_window_state({window})` captures a **screenshot by default** and returns
  `accessibility: null`. That is the right default for Electron, Canvas and games.
- Ask `include_text: true` when you need numbered elements. Element indexes belong
  to that one observation; any action that changes the layout invalidates them.
- A tree that ends with `[Tree truncated: ...]` hit `maxElements` or `max_depth`.
  Call `find_element({window, name | role | automation_id})` to search the whole
  window instead of reading a bigger tree; its matches get element indexes too.
- To wait for UI, call `find_element` with `timeout_ms` (up to 30000): it returns
  as soon as a match appears, or with `until: "disappear"` when none is left.
- `screenshots` is an **array**: the window plus related transient UI (open menus,
  tooltips) each with `id`, `zIndex`, `originX`/`originY`, size.
- Pass that `screenshotId` to `click`/`scroll`/`drag`/`mouse_move` when you are aiming at
  coordinates inside a specific screenshot (a menu popup, for example).
- The runtime waits ~1s after an action before the next capture, so you rarely need
  your own sleeps.
- Screenshot pixels are the coordinate space you click in. For DPI-virtualized apps
  (many older WinForms/Win32 programs) the returned image is already cropped to the
  painted area and the plugin converts screenshot pixels to physical screen pixels
  internally — never scale the coordinates yourself.
- Use `relative: true` with integer coordinates `0..999` for the observed client
  area. Observe with UIA or a screenshot first. A new observation is required
  after `WINDOW_CHANGED`. Use `region: {x, y, width, height}` to capture part
  of the window frame in physical pixels.

## CUA objects in PTC

When the Harness TypeScript runtime is mounted, `cua_run_code` runs a program
with a ready global `cua`. An Agent on the `ptc` preset drives the raw `cua` tool
from its own `run_code` instead, after the bridge initialization printed in the
system prompt. The objects follow the DSH CUA interface. Call
`cua.getCapabilities()` first: its `methods` list and flags win over this page.

```ts
const [info] = await cua.findApps('notepad');    // running apps matching a name, id or path
const app = await cua.getApp(info.id);           // asks for consent once per app
const [first] = await app.getWindows();
const win = await app.getWindow(first.windowId);
await inspect(await win.getAccessibilityTree()); // the numbered tree, as text
await win.invoke('12');                          // element ids are the bracketed numbers
await win.setValue('7', 'hello');
// For a model route with image input:
await inspect(await win.getScreenshot());
```

- Element ids belong to the latest `getAccessibilityTree` of that window. Read
  the tree again after acting.
- Prefer `invoke`, `performAction` and `setValue`. They act through UI
  Automation without moving the pointer or typing, and usually work while the
  window is covered. `listActions(id)` names what an element supports, such as
  `ExpandCollapse.Expand`.
- `[x, y]` targets are pixels of the latest screenshot of that window. With
  `relative: true` they are integer thousandths `0..999` of the window frame
  (the `bounds` from `getWindows`), not of the client area as in the flat tools.
- `click`, `drag`, `scroll`, `typeText` and `pressKey(key, modifiers)` bring the
  window to the front and send real input. `mouseMove` only resolves the point
  unless `useSystemInput: true`; the first such request in a session asks the user.
- `scroll({ x, y, deltaLinesX, deltaLinesY })` takes whole lines from -10 to 10;
  positive values reveal content above or to the left.
- A revoked application requires a new `getApp` and a fresh grant.

# Choosing an action

| Goal | Tool | Why |
|---|---|---|
| Press a named button | `click` with `element_index` | Uses the semantic Invoke when available; survives occlusion |
| Find a control in a big or truncated window | `find_element` | Searches the whole tree by name, role or automation id |
| Wait for a dialog, result or spinner | `find_element` + `timeout_ms` (`until: "disappear"`) | Returns when the condition holds; no sleep loop |
| Aim at a pixel | `click` with `x`/`y` (+ `screenshotId`) | Coordinates are in that screenshot's space |
| Fill a field | `set_value` | One call, no focus dance, no keystroke race |
| Expand, toggle, select or scroll an element | `perform_secondary_action` | No pointer input; also takes Pattern.Action names such as `ExpandCollapse.Expand` with `argument` |
| Type into the focus | `type_text` | Layout-independent Unicode; CJK safe |
| Shortcut | `press_key` `Control_L+s` | X keysym names, KP_0 / Numpad_0 aliases supported |
| Scroll a pane | `scroll` with `x`, `y` | x/y are required; click the pane first if it needs focus |

# While the agent is acting

While the agent works, a breathing accent border and a virtual cursor show what it is doing, with a "DSH 正在使用您的电脑 / Esc 取消" chip.
The user can press Esc at any moment:

- the first call after Esc fails with `cancelled_by_user`
- every further Computer Use call **in the same turn** fails fast with `turn_stopped`

Both mean the same thing: stop working, send a final message noting the user
stopped Computer Use, and do not retry — the block lifts only in a new turn.

# Safety: what is refused outright

These are hard denials. User approval cannot override them.

- Terminals and shells (Windows Terminal, cmd, PowerShell, WSL, mintty, PuTTY and
  other terminal apps) and console window classes.
- Launch surfaces: the Explorer Run dialog, Start menu, Windows Search, Task
  Manager, Registry Editor, MMC consoles and rundll32 windows.
- Password managers and credential UIs; Windows Security / anti-malware apps;
  UAC and authentication prompts.
- The agent's own host app (and other assistant apps).
- The Windows / Meta / Super key family, alone or in any chord.
- Commands typed into the address bar of File Explorer or an Open / Save
  dialog. That bar runs what it commits (`cmd /c ...` starts a shell), so it
  commits only an absolute path to an existing local folder, such as
  `C:\Users\me\Documents` or `%USERPROFILE%`. Return, a line break in
  `type_text`, the go button and picks from its suggestion or history list are
  refused for anything else: commands, `shell:` and `file:` locations, network
  paths and `..`. A line break in `type_text` is always refused there: type the
  path, then press Return with `press_key`. To start a program, use
  `launch_app`.

An app's own dialogs (Save As, Open, a confirmation box) are reachable like the
app itself.

An app needs a session or persistent grant before Computer Use drives it.
An action whose target looks irreversible (delete, uninstall, pay, submit,
publish, install, 删除, 卸载, 支付, 提交 …) asks for confirmation. The target is
the element for an element click, the control under the pointer for a pixel
click, and the focused control for Enter, Space or a typed newline. In a classic
dialog, OK / Yes is judged by the dialog's title and message too.
These consent and confirmation questions are asked in every permission mode,
including Full access, where DSH's own approval prompts are off.

`launch_app` starts windowed `.exe` programs (full path or a name such as
`notepad`), app ids from `list_apps`, and http, https, mailto or ms-settings
links. Scripts, shortcuts, installers, console programs and script hosts are
refused with `launch_denied`. To open a document, launch its program with the
document path in `args`.

# Failure playbook

In `cua`, `code` holds the DSH CUA name and `legacyCode` the name in this table,
for example `STALE_SNAPSHOT` / `stale_snapshot`, `OBSERVATION_REQUIRED` /
`fresh_observation_required`, `FOREGROUND_DENIED` / `focus_failed` and
`WINDOW_OBSCURED` / `pointer_intercepted_by_foreign_window`.

| Symptom | Meaning | Move |
|---|---|---|
| `stale_snapshot` | element indexes expired | `get_window_state include_text:true` again |
| `stale_screenshot` | coordinate screenshot expired | observe again and use the new id |
| `WINDOW_CHANGED` | window was resized, changed DPI or changed owner | observe again before using any coordinates |
| `MODEL_DOES_NOT_SUPPORT_IMAGES` | current route accepts text only | use `get_window_state({window, include_screenshot: false, include_text: true})` |
| `APP_ACCESS_REVOKED` | the retained application or window handle lost authorization | select the application again and obtain a fresh grant |
| `fresh_observation_required` | an earlier input or capture failed | observe again; discard every old index, screenshot id and coordinate before deciding the next action |
| `timeout` | the old helper was stopped and its snapshots discarded | take a fresh observation; never repeat an input whose outcome is unknown |
| `cancelled` / `turn_ended` | the active native request was stopped | stop issuing input and wait for a new turn |
| `window_gone` | app closed / handle changed | `list_windows` again |
| `window_minimized` | nothing to observe | `activate_window`, then observe |
| `window_cloaked` | the window is on another virtual desktop or suspended | ask the user to switch to it; `list_windows` again |
| `window_disabled` | a modal dialog blocks the window; the message names it | operate the named dialog instead |
| `target_elevated` | the app runs as administrator; Windows blocks input from the plugin | ask the user to do this step |
| `launch_denied` | the launch target is a script, console program or system tool | launch the app's `.exe` or app id, or ask the user |
| `focus_failed` | another window holds the foreground | stop, ask the user; do not retry in a loop |
| `focus_lost` | the window lost the foreground while input was being sent; the rest was not sent | observe again before deciding; never replay the whole input |
| `input_busy` | the user moved the mouse or holds a button | stop and let the user finish; observe again before the next action |
| `pointer_intercepted_by_foreign_window` | another window covers the target point | do not repeat the input; bring the window to the front or use an element action |
| `system_input_blocked` | the plugin configuration blocks real mouse and keyboard input | click an element that has Invoke, use `set_value` or `perform_secondary_action`, or tell the user |
| `SYSTEM_INPUT_DENIED` / `SYSTEM_INPUT_APPROVAL_CANCELLED` | the user declined or dismissed real pointer input for this session | use element actions; ask again only if the user requests it |
| `SYSTEM_INPUT_UNAVAILABLE` | a subagent cannot request system input | use element actions, or leave the step to the main task |
| `screen_locked` | the desktop is locked (LockApp) | stop and ask the user to unlock |
| `hard_denied` | the surface is never automatable | tell the user, do not route around it |
| `hard_denied` naming an address bar | the address bar holds something other than an existing folder | type an absolute folder path and press Return; start programs with `launch_app` |
| empty tree | Electron/Canvas surface | observe with the screenshot and act by coordinates |
