import assert from 'node:assert/strict';
import { createHash, randomBytes } from 'node:crypto';
import { execFileSync, spawn } from 'node:child_process';
import { closeSync, existsSync, mkdirSync, mkdtempSync, openSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { once } from 'node:events';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const providerScenario = process.argv.includes('--providers');
const directory = mkdtempSync(join(tmpdir(), 'mwb-discussions-ui-'));
const fixture = JSON.parse(readFileSync(join(root, 'fixtures/discussions/discussions-v1.json'), 'utf8'));
const fixtureThread = fixture.revisionRequest.threadId;
const project = fixture.revisionRequest.project;
const secret = randomBytes(32).toString('hex');
const digest = createHash('sha256').update(secret).digest('hex');
const password = randomBytes(16).toString('hex');
const container = 'mwb-ui-' + randomBytes(6).toString('hex');
const isolatedHome = join(directory, 'home');
const isolatedTemp = join(directory, 'tmp');
mkdirSync(isolatedHome, { mode: 0o700 });
mkdirSync(isolatedTemp, { mode: 0o700 });
const env = { PATH: process.env.PATH, HOME: isolatedHome, TMPDIR: isolatedTemp, DOTNET_ENVIRONMENT: 'Production' };
const fakeCodex = join(directory, 'fake-codex');
if (providerScenario) writeFileSync(fakeCodex, `#!/usr/bin/python3
import sys, json
assert sys.argv[1] == "app-server"
for line in sys.stdin:
    request = json.loads(line)
    if "id" not in request: continue
    result = {"initialize": {}, "account/read": {"account": {"type": "chatgpt"}},
        "model/list": {"data": [{"model": model} for model in ["gpt-6-luna", "gpt-6.2-sol", "gpt-6.3-astra"]]}}
    print(json.dumps(dict(id=request["id"], result=result[request["method"]])), flush=True)
`, { mode: 0o700 });
let api;
let chrome;
let socket;
let dbPort;
let base;
let phase = 0;
let messageId = 0;
const calls = new Map();

function docker(...args) {
  return execFileSync('docker', args, { encoding: 'utf8' }).trim();
}

function loggedProcess(program, args, log, options) {
  const descriptor = openSync(join(directory, log), 'w');
  try {
    return spawn(program, args, { ...options, stdio: ['ignore', descriptor, descriptor] });
  } finally {
    closeSync(descriptor);
  }
}

async function until(check, label) {
  let finalError;
  for (let i = 0; i < 250; i++) {
    try {
      const result = await check();
      if (result) return result;
    } catch (error) {
      finalError = error;
    }
    await sleep(100);
  }
  throw new Error('Timed out: ' + label + (finalError ? ': ' + finalError : ''));
}

async function stop(process) {
  if (process && process.exitCode === null && process.signalCode === null) {
    const exited = once(process, 'exit');
    process.kill('SIGTERM');
    await exited;
  }
}

async function startApi(restricted) {
  const label = 'api' + ++phase + '.log';
  const config = {
    ...env,
    ConnectionStrings__workbench: `Host=127.0.0.1;Port=${dbPort};Database=workbench;Username=postgres;Password=${password}`
  };
  if (providerScenario) Object.assign(config, {
    SemanticCurator__Executables__agy: '/bin/true',
    SemanticCurator__Executables__codex: fakeCodex,
    Verifier__Executables__agy: '/bin/true',
    Verifier__Executables__codex: fakeCodex,
    SemanticCurator__Provider: 'agy',
    Verifier__Provider: 'codex'
  });
  if (restricted) Object.assign(config, {
    CompanionAccess__Mode: 'Restricted',
    CompanionAccess__Grants__0__Caller: fixture.revisionRequest.submittedBy,
    CompanionAccess__Grants__0__Project: project,
    CompanionAccess__Grants__0__SourceIds__0: fixture.revisionRequest.sourceId,
    CompanionAccess__Grants__0__TokenSha256: digest
  });
  api = loggedProcess('dotnet', ['MemoryWorkbench.Api.dll', '--urls', 'http://127.0.0.1:0'], label,
    { cwd: join(directory, 'api'), env: config });
  base = await until(() => readFileSync(join(directory, label), 'utf8').match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/)?.[1], 'API address');
  await until(async () => (await fetch(base + '/health')).ok, 'API health');
}

async function restricted(operation, body) {
  const response = await fetch(base + '/api/discussions/' + operation, {
    method: 'POST',
    headers: { Authorization: 'Bearer ' + secret, 'Content-Type': 'application/json' },
    body: JSON.stringify(body)
  });
  return { status: response.status, data: await response.json().catch(() => undefined) };
}

function cdp(method, params = {}) {
  if (socket?.readyState !== WebSocket.OPEN) return Promise.reject(new Error('Chromium debugging connection is unavailable.'));
  const id = ++messageId;
  return new Promise((resolve, reject) => {
    calls.set(id, { resolve, reject });
    socket.send(JSON.stringify({ id, method, params }));
  });
}
async function startBrowser() {
  chrome = loggedProcess('chromium', [
    '--headless', '--disable-gpu', '--user-data-dir=' + join(directory, 'chrome'),
    '--remote-debugging-port=0', '--window-size=1280,900', 'about:blank'
  ], 'chrome.log', { env });
  const port = await until(() => readFileSync(join(directory, 'chrome', 'DevToolsActivePort'), 'utf8').split('\n')[0], 'Chromium port');
  const [page] = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
  socket = new WebSocket(page.webSocketDebuggerUrl);
  await once(socket, 'open');
  socket.addEventListener('message', message => {
    const { id, result, error } = JSON.parse(message.data);
    const call = calls.get(id);
    if (!call) return;
    calls.delete(id);
    if (error) call.reject(error); else call.resolve(result);
  });
  socket.addEventListener('close', () => {
    for (const { reject } of calls.values()) reject(new Error('Chromium debugging connection closed.'));
    calls.clear();
  });
  await cdp('Page.navigate', { url: base });
  await until(() => evaluate("document.readyState === 'complete' && typeof createDiscussionsDashboard === 'function'"), 'Workbench page');
}

async function evaluate(expression) {
  const result = await cdp('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  assert.equal(result.exceptionDetails, undefined, result.exceptionDetails?.exception?.description);
  return result.result.value;
}
async function click(selector) {
  const rect = await evaluate(`(() => {
    const control = document.querySelector(${JSON.stringify(selector)});
    control.scrollIntoView({block:'center'});
    const { x, y, width, height } = control.getBoundingClientRect();
    return { x: x + width / 2, y: y + height / 2, visible: width > 0 && height > 0 };
  })()`);
  assert.equal(rect.visible, true, selector);
  const position = { x: rect.x, y: rect.y, button: 'left', clickCount: 1 };
  await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', ...position });
  await cdp('Input.dispatchMouseEvent', { type: 'mouseReleased', ...position });
}
async function enter(id, value) {
  await evaluate(`(() => { const input = document.getElementById(${JSON.stringify(id)}); input.focus(); input.select(); })()`);
  await cdp('Input.insertText', { text: value });
}
async function contains(selector, value) {
  await until(() => evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent.includes(${JSON.stringify(value)})`), value);
}
async function browserOperator(operation, body) {
  return evaluate(`(async () => {
    const { token } = await (await fetch('/api/antiforgery')).json();
    const response = await fetch('/api/discussions/operator/${operation}', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
      body: JSON.stringify(${JSON.stringify(body)})
    });
    return response.status;
  })()`);
}

async function testDiscussions() {
  await startApi(true);
  assert.deepEqual(await restricted('revisions', fixture.revisionRequest), { status: 200, data: fixture.revisionResponse });
  assert.equal((await restricted('recall', fixture.recallRequest)).data.items[0].revision, 1);
  assert.equal((await restricted('operator/inspect', { project, threadId: fixtureThread })).status, 403);
  await stop(api);
  await startApi(false);
  await startBrowser();

  await click('[aria-controls=discussions-view]');
  await enter('discussion-project', project);
  await enter('discussion-query', 'offline queue');

  await evaluate(`window.nativeFetch = window.fetch;
    window.fetch = async (url, options) => {
      if (!String(url).endsWith('/operator/recall')) return window.nativeFetch(url, options);
      const response = await window.nativeFetch(url, { ...options, signal: undefined });
      return new Promise(resolve => window.releaseRecall = () => resolve(response));
    };`);
  await click('#discussion-recall button');
  await until(() => evaluate("typeof window.releaseRecall === 'function'"), 'delayed recall');
  await enter('discussion-project', 'agentos');
  await evaluate('window.releaseRecall(); window.fetch = window.nativeFetch;');
  await sleep(350);
  assert.equal(await evaluate("document.querySelector('#discussion-matches').childElementCount"), 0);

  await click('#discussion-recall button');
  await contains('#discussion-recall-status', 'No discussions recalled');
  await enter('discussion-project', project);
  await click('#discussion-recall button');
  await contains('#discussion-matches', fixture.recallResponse.items[0].reason);
  await click('.discussion-match');
  await contains('#discussion-detail', 'Why it was recalled');
  await contains('#discussion-detail', 'discussion-01');
  await contains('#discussion-detail', 'trial-agent');

  await click('.discussion-actions button:first-child');
  await enter('discussion-correction', 'The synthetic trial uses a durable journal with an undecided capacity.');
  await click('#discussion-action-submit');
  await contains('#discussion-status', 'Correction saved.');
  await contains('#discussion-detail', 'Current revision 2 · Operator correction');
  await click('.discussion-revision summary');
  await contains('.discussion-revision[open]', 'Montréal');
  assert.equal(await evaluate("document.querySelector('#discussion-matches').childElementCount"), 0);

  await click('.discussion-actions button:first-child');
  await enter('discussion-correction', 'This stale draft must never become current.');
  assert.equal(await browserOperator('correct', { project, threadId: fixtureThread, expectedRevision: 2,
    submissionId: 'stale-browser-conflict', summary: 'The trial adopted a synthetic handover journal.' }), 200);
  await click('#discussion-action-submit');
  await contains('#discussion-status', 'The thread changed.');
  await contains('#discussion-detail', 'Current revision 3');
  assert.equal(await evaluate("document.querySelector('#discussion-detail').textContent.includes('stale draft')"), false);
  await click('.discussion-actions button:nth-child(2)');
  await click('#discussion-action-submit');
  await contains('#discussion-status', 'Thread retired.');
  await contains('.discussion-thread-header', 'Retired');
  assert.equal(await evaluate("document.querySelectorAll('.discussion-actions button').length"), 1);

  await enter('discussion-query', 'handover journal');
  await click('#discussion-recall button');
  await contains('#discussion-recall-status', 'No discussions recalled.');
  await click('#discussion-lookup button');
  await contains('.discussion-thread-header', 'Retired');

  await evaluate(`window.fetch = async (url, options) => {
    if (!String(url).endsWith('/operator/inspect')) return window.nativeFetch(url, options);
    const response = await window.nativeFetch(url, { ...options, signal: undefined });
    return new Promise(resolve => window.releaseInspection = () => resolve(response));
  };`);
  await click('#discussion-lookup button');
  await until(() => evaluate("typeof window.releaseInspection === 'function'"), 'delayed inspection');
  await enter('discussion-thread', 'different-thread');
  await evaluate('window.releaseInspection(); window.fetch = window.nativeFetch;');
  await sleep(350);
  assert.equal(await evaluate("document.querySelector('#discussion-detail').childElementCount"), 0);

  await enter('discussion-thread', fixtureThread);
  await click('#discussion-lookup button');
  await contains('.discussion-thread-header', 'Retired');
  await click('.discussion-actions button');
  await enter('discussion-confirmation', 'wrong-id');
  await click('#discussion-action-submit');
  assert.equal(await evaluate("document.querySelector('#discussion-action').open"), true);
  assert.equal(await evaluate("document.querySelector('#discussion-confirmation').validity.customError"), true);
  await enter('discussion-confirmation', fixtureThread);
  await click('#discussion-action-submit');
  await contains('#discussion-status', 'Thread forgotten.');
  assert.equal(await evaluate("document.querySelector('#discussion-query').value"), '');
  assert.equal(await evaluate("document.querySelector('#discussion-action-description').textContent"), '');
  assert.equal(await evaluate("document.querySelector('#discussion-detail').childElementCount"), 0);
  await enter('discussion-thread', fixtureThread);
  await click('#discussion-lookup button');
  await contains('#discussion-status', 'No discussion thread found');

  socket.close();
  await stop(chrome);
  await stop(api);
  await startApi(true);
  const forgottenRecall = await restricted('recall', { project, query: 'handover journal', limit: 3 });
  assert.deepEqual(forgottenRecall, { status: 200, data: { project, items: [] } });
  assert.equal((await restricted('revisions', fixture.revisionRequest)).status, 409);
  assert.equal((await restricted('revisions', {
    ...fixture.revisionRequest, expectedRevision: 3, submissionId: 'late-submission'
  })).status, 409);
  console.log('Chromium operator lifecycle and restricted access/replay passed against isolated PostgreSQL.');
}

async function testProviders() {
  const tags = '#provider-tags';
  const curator = '#provider-curator';
  const verifier = '#provider-verifier';
  const curatorChoice = { provider: 'codex', model: 'gpt-6.2-sol', fallbackProvider: 'agy', fallbackModel: null };
  const verifierChoice = { provider: 'agy', model: null, fallbackProvider: 'codex', fallbackModel: 'gpt-6.3-astra' };

  async function dashboard() {
    const response = await fetch(base + '/api/dashboard', { headers: { 'X-Provider-Picker': 'open' } });
    assert.equal(response.status, 200);
    return response.json();
  }

  async function select(form, name, value) {
    await evaluate(`(() => {
      const control = document.querySelector('${form} select[name=${name}]');
      if (control.matches(':disabled') || ![...control.options].some(option => option.value === ${JSON.stringify(value)} && !option.disabled))
        throw new Error('Choice unavailable: ${form} ${name}');
      control.value = ${JSON.stringify(value)};
      control.dispatchEvent(new Event('change', { bubbles: true }));
    })()`);
  }

  function expectSelection(actual, expected) {
    const projection = Object.fromEntries(Object.keys(expected).map(key => [key, actual[key]]));
    assert.deepEqual(projection, expected);
  }

  await startApi(true);
  const authorization = { Authorization: 'Bearer ' + secret };
  assert.equal((await fetch(base + '/api/dashboard', { headers: authorization })).status, 403);
  for (const role of ['curator', 'tags', 'verifier']) {
    assert.equal((await fetch(base + '/api/operator/providers/' + role, {
      method: 'PUT', headers: { ...authorization, 'Content-Type': 'application/json' }, body: JSON.stringify(curatorChoice)
    })).status, 403);
  }
  await stop(api);
  await startApi(false);
  await startBrowser();
  await click('#open-providers');
  await contains(`${curator} [data-next]`, 'Antigravity · Provider default');
  await contains(`${verifier} [data-next]`, 'Codex · Provider default');
  await contains(`${verifier} [data-context]`, '0 mapped project scopes');
  for (const form of [curator, tags, verifier]) {
    await contains(`${form} [data-fallback]`, 'Off');
    await contains(`${form} [data-attempt]`, 'No attempts recorded');
    assert.equal(await evaluate(`document.querySelector('${form} select[name=fallbackModel]').disabled`), true);
    assert.equal(await evaluate(`document.querySelector('${form} button').disabled`), true);
    assert.deepEqual(await evaluate(`Array.from(document.querySelector('${form} select[name=provider]').options, option => option.value)`), ['', 'copilot', 'agy', 'codex', 'claude']);
  }

  await until(() => evaluate("document.querySelector('#provider-tags select[name=model]')?.disabled === false"), 'tag discovery');
  await select(tags, 'provider', 'codex');
  await select(tags, 'model', 'gpt-6-luna');
  await click(`${tags} button`);
  await contains(`${tags} [role=status]`, 'Preferences saved');
  await select(curator, 'provider', 'codex');
  await select(curator, 'model', curatorChoice.model);
  await select(curator, 'fallbackProvider', curatorChoice.fallbackProvider);
  await select(verifier, 'provider', verifierChoice.provider);
  await select(verifier, 'fallbackProvider', verifierChoice.fallbackProvider);
  await select(verifier, 'fallbackModel', verifierChoice.fallbackModel);
  const before = await dashboard();
  for (const role of [before.semanticCurator, before.verifier]) {
    assert.deepEqual(role.allowedProviders, ['agy', 'codex']);
    assert.equal(Object.hasOwn(role.models, 'copilot'), false);
    assert.equal(Object.hasOwn(role.models, 'claude'), false);
  }
  expectSelection(before.semanticCurator, { provider: 'agy', model: null, fallbackProvider: null, fallbackModel: null });
  expectSelection(before.verifier, { provider: 'codex', model: null, fallbackProvider: null, fallbackModel: null });

  await click(`${curator} button`);
  await contains(`${curator} [role=status]`, 'Preferences saved');
  await contains(`${curator} [data-next]`, 'Codex · gpt-6.2-sol');
  await contains(`${curator} [data-fallback]`, 'Antigravity · Provider default');
  await contains(`${verifier} [data-next]`, 'Codex · Provider default');
  assert.equal(await evaluate(`document.querySelector('${verifier} select[name=fallbackModel]').value`), verifierChoice.fallbackModel);
  await click(`${verifier} button`);
  await contains(`${verifier} [role=status]`, 'Preferences saved');
  await contains(`${verifier} [data-next]`, 'Antigravity · Provider default');
  await contains(`${verifier} [data-fallback]`, 'Codex · gpt-6.3-astra');

  const missingToken = await fetch(base + '/api/operator/providers/curator', {
    method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(verifierChoice)
  });
  assert.equal(missingToken.status, 400);
  const invalidModel = await evaluate(`(async () => {
    const { token } = await (await fetch('/api/antiforgery')).json();
    return (await fetch('/api/operator/providers/verifier', {
      method: 'PUT', headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
      body: JSON.stringify(${JSON.stringify({ ...verifierChoice, model: curatorChoice.model })})
    })).status;
  })()`);
  assert.equal(invalidModel, 400);

  await stop(api);
  await startApi(false);
  const restarted = await dashboard();
  expectSelection(restarted.tagGeneration, { provider: 'codex', model: 'gpt-6-luna' });
  expectSelection(restarted.semanticCurator, curatorChoice);
  expectSelection(restarted.verifier, verifierChoice);
  await cdp('Page.navigate', { url: base });
  await until(() => evaluate("document.readyState === 'complete' && !document.querySelector('#provider-settings')?.open"), 'restarted Workbench page');
  await click('#open-providers');
  await contains(`${curator} [data-next]`, 'Codex · gpt-6.2-sol');
  await contains(`${verifier} [data-fallback]`, 'Codex · gpt-6.3-astra');

  // Supply an attempt to the browser only. The operator and persistence checks above use the real API.
  await evaluate(`window.nativeFetch = window.fetch;
    window.fetch = async (url, options) => {
      const response = await window.nativeFetch(url, options);
      if (url !== '/api/dashboard') return response;
      const data = await response.json();
      data.semanticCurator.lastAttempt = { provider: 'agy', model: null, fallbackUsed: true, attemptedAtUtc: '2026-12-12T10:00:00Z' };
      data.verifier = { ...data.verifier, modelHidden: true };
      return Response.json(data);
    };`);
  await click('#refresh-providers');
  await contains(`${curator} [data-attempt]`, 'Antigravity · Provider default · Quota fallback used');
  await contains(`${curator} [data-next]`, 'Codex · gpt-6.2-sol');
  await contains(`${verifier} [data-next]`, 'Antigravity · Local model');
  assert.equal(await evaluate(`document.querySelector('${verifier} select[name=model]').selectedOptions[0].disabled`), true);
  await click('#provider-settings [data-close]');
  assert.equal(await evaluate("document.querySelector('#provider-fallback-indicator').hidden"), false);

  await evaluate('window.fetch = window.nativeFetch;');
  await click('#open-providers');
  await contains(`${curator} [data-attempt]`, 'No attempts recorded');
  await select(curator, 'fallbackProvider', '');
  assert.equal(await evaluate(`document.querySelector('${curator} select[name=fallbackModel]').disabled`), true);
  await click(`${curator} button`);
  await contains(`${curator} [data-fallback]`, 'Off');
  const final = await dashboard();
  expectSelection(final.semanticCurator, { ...curatorChoice, fallbackProvider: null });
  expectSelection(final.verifier, verifierChoice);
  console.log('Chromium provider controls, restart persistence and restricted access passed against isolated PostgreSQL.');
}

let passed = false;
let containerStarted = false;
try {
  execFileSync('chromium', ['--version']);
  execFileSync('dotnet', ['publish', join(root, 'src/MemoryWorkbench.Api'), '-o', join(directory, 'api')], { cwd: root, stdio: 'inherit' });
  docker('run', '--detach', '--rm', '--pull=never', '--name', container, '-p', '127.0.0.1::5432',
    '-e', 'POSTGRES_DB=workbench', '-e', 'POSTGRES_PASSWORD=' + password, 'postgres:18.3');
  containerStarted = true;
  dbPort = docker('port', container, '5432/tcp').split(':').at(-1);
  await until(() => docker('exec', container, 'pg_isready', '-h', '127.0.0.1', '-U', 'postgres', '-d', 'workbench'), 'Postgres');
  await (providerScenario ? testProviders() : testDiscussions());
  passed = true;
} finally {
  try {
    if (socket?.readyState === WebSocket.OPEN) socket.close();
    await stop(chrome);
    await stop(api);
    if (!passed) {
      for (const name of [`api${phase}.log`, 'chrome.log']) {
        const path = join(directory, name);
        if (existsSync(path)) console.error(readFileSync(path, 'utf8').trimEnd().split('\n').slice(-12).join('\n'));
      }
    }
    if (containerStarted) docker('rm', '-f', container);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
}
