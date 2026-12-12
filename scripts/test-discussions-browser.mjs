import assert from 'node:assert/strict';
import { createHash, randomBytes } from 'node:crypto';
import { execFileSync, spawn } from 'node:child_process';
import { closeSync, existsSync, mkdirSync, mkdtempSync, openSync, readFileSync, rmSync } from 'node:fs';
import { once } from 'node:events';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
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
  passed = true;
  console.log('Chromium operator lifecycle and restricted access/replay passed against isolated PostgreSQL.');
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
