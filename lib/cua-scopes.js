/**
 * Per-Agent registration of the cua surface, following the dsh-cua 0.2.3 rule.
 *
 * Agents on the configured preset (agentPreset, default 'ptc') get the raw
 * `cua` tool and the bridge guidance for their own run_code. Every other Agent
 * gets `cua_run_code` and the program guidance, or the raw tool while no
 * TypeScript PTC runtime is mounted. With agentPreset: false, on a host
 * without ctx.inject, and for Agents without a dsh-scope tag, both tools are
 * registered for every Agent as earlier versions did.
 *
 * @module deepseek-computer-use/cua-scopes
 */
import { CUA_SECTION } from './cua-guidance.js';
import { service } from './safety.js';

const RETIREMENT = 'The deepseek-computer-use Computer Use instructions no longer apply.';
const PREFIX = '[dsh-computer-use] ';

/**
 * Whether agent.ctx carries its own dsh-scope tag. dsh-scope keeps the tag
 * symbol (Symbol('dsh.scope')) private, so it is found by its description on
 * the context chain; the nearest tag must be the Agent itself. Registrations
 * made through a child of such a context reach only that Agent.
 */
export function scopedToAgent(agent) {
  try {
    for (let ctx = agent?.ctx; ctx !== null && typeof ctx === 'object'; ctx = Object.getPrototypeOf(ctx)) {
      const tag = Object.getOwnPropertySymbols(ctx).find(symbol => symbol.description === 'dsh.scope');
      if (tag !== undefined) return ctx[tag] === agent;
    }
  } catch { /* a context that cannot be inspected is treated as unscoped */ }
  return false;
}

/** A child fiber of agent.ctx: it inherits the Agent's scope tag and is disposed with the Agent. */
function agentScope(agent) {
  const fiber = agent.ctx.plugin(function deepseekComputerUseAgentScope() {});
  let disposing;
  return {
    ctx: fiber.ctx,
    dispose: () => (disposing ??= (async () => {
      await fiber.dispose();
      while (fiber.inertia !== undefined) await fiber.inertia;
    })()),
  };
}

/**
 * Register the cua tools and their prompt section.
 * @param {object} ctx - plugin context.
 * @param {object} options
 * @param {object} options.config - resolved plugin config.
 * @param {ReturnType<import('./cua-host.js').installCua>} options.cua - the installed surface.
 * @param {() => Promise<unknown>} options.preparePtc - start the persistent runtime cua_run_code uses.
 * @param {(message: string) => void} options.warn - logger.
 * @param {() => boolean} options.draining - whether the provider is shutting down.
 * @returns {() => Promise<void>} disposer of every registration.
 */
export function installCuaScopes(ctx, { config, cua, preparePtc, warn, draining }) {
  const order = () => service(ctx, 'systemPrompt')?.getSectionOrder?.('TOOL_COMPUTER_USE') ?? 0;
  // PromptSection.retirement arrived with the tool registry roots (DSH 0.2.3-alpha), which add tools.include.
  const retires = typeof service(ctx, 'tools')?.include === 'function';
  const section = mode => ({ name: CUA_SECTION, order: order(), text: () => cua.guidance(mode), ...(retires ? { retirement: RETIREMENT } : {}) });

  /** Every Agent sees both tools and the raw guidance: agentPreset false, or no Agent scopes. */
  function installGlobal() {
    const removers = [];
    const keep = remove => { if (typeof remove === 'function') removers.push(remove); };
    keep(ctx.tools.register(cua.raw));
    if (cua.runtimeAvailable()) {
      keep(ctx.tools.register(cua.program));
      void preparePtc();
    } else if (typeof ctx.inject === 'function') {
      const ptc = ctx.inject(['ptcRuntime'], host => {
        if (!draining() && cua.runtimeAvailable()) {
          host.effect(() => host.tools.register(cua.program));
          void preparePtc();
        }
      });
      if (ptc?.dispose) keep(() => ptc.dispose());
    }
    const prompt = service(ctx, 'systemPrompt');
    if (prompt?.section) keep(prompt.section(section('raw')));
    return async () => { for (const remove of removers.reverse()) await remove(); };
  }

  // DSH provides the agents service after this plugin applies, so wait for it instead of reading it once.
  if (config.agentPreset === false || typeof ctx.inject !== 'function') return installGlobal();

  /** Agent → its scope and the mode registered in it. */
  const entries = new Map();
  let closing = false;
  let global;
  let tearing;

  function register(target, mode) {
    const removeTool = target.tools.register(mode === 'raw' ? cua.raw : cua.program);
    let removePrompt;
    try { removePrompt = service(target, 'systemPrompt')?.section?.(section(mode)); }
    catch (error) { removeTool?.(); throw error; }
    return () => { try { removePrompt?.(); } finally { removeTool?.(); } };
  }
  function drop(entry) {
    try { entry.current?.remove(); }
    finally { delete entry.current; }
  }
  /** An Agent context without its own scope tag: fall back to one registration for every Agent. */
  function useGlobal() {
    if (global) return;
    warn(PREFIX + 'Agent contexts carry no dsh-scope tag; registering cua and cua_run_code for every Agent');
    const scoped = [...entries.values()];
    entries.clear();
    for (const entry of scoped) { drop(entry); void entry.scope.dispose(); }
    global = installGlobal();
  }

  const consumer = ctx.inject(['agents'], base => {
    const presetOf = agent => {
      try { return service(base, 'agentPresets')?.composedPreset?.(agent.ctx); }
      catch { return undefined; }
    };
    // Raw cua drives the Agent's own run_code; without a TypeScript runtime the raw tool is called directly.
    const modeOf = agent => presetOf(agent) === config.agentPreset || !cua.runtimeAvailable() ? 'raw' : 'program';
    function sync(agent) {
      if (closing || global || draining() || !agent?.ctx) return;
      if (!scopedToAgent(agent)) { useGlobal(); return; }
      const mode = modeOf(agent);
      let entry = entries.get(agent);
      if (entry?.current?.mode === mode) return;
      if (entry) drop(entry);
      if (!entry) {
        const created = { scope: agentScope(agent) };
        entries.set(agent, created);
        created.scope.ctx.effect(() => () => { if (entries.get(agent) === created) entries.delete(agent); }, 'deepseek-computer-use agent tools');
        entry = created;
      }
      entry.current = { mode, remove: register(entry.scope.ctx, mode) };
      if (mode === 'program') void preparePtc();
    }
    // One failed registration leaves the other Agents current.
    const resync = agent => {
      try { sync(agent); } catch (error) { warn(PREFIX + 'CUA tool scope update failed: ' + (error?.message ?? error)); }
    };
    const resyncAll = () => { for (const agent of base.agents.list?.() ?? []) resync(agent); };
    base.on('agent/created', event => resync(event?.agent));
    base.on('agent-preset/selected', id => {
      const agent = base.agents.get?.(id);
      if (agent !== undefined) resync(agent);
    });
    // Both services are optional and can come and go: the preset decides raw or program, the runtime whether a program can run.
    for (const name of ['agentPresets', 'ptcRuntime']) {
      base.inject([name], host => {
        host.effect(() => () => { if (!closing) resyncAll(); }, 'deepseek-computer-use ' + name);
        resyncAll();
      });
    }
    base.effect(() => () => teardown(), 'deepseek-computer-use agent scopes');
    resyncAll();
  });

  function teardown() {
    tearing ??= (async () => {
      closing = true;
      const scoped = [...entries.values()];
      entries.clear();
      for (const entry of scoped) {
        try { drop(entry); } catch (error) { warn(PREFIX + 'cleanup: ' + (error?.message ?? error)); }
      }
      await Promise.allSettled(scoped.map(entry => entry.scope.dispose()));
      await global?.();
    })();
    return tearing;
  }
  return async () => {
    await consumer?.dispose?.();
    await teardown();
  };
}
