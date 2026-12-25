// See docs/companion-restart.md for disposable HTTP and optional CLI-first runs.
import assert from 'node:assert/strict';
import { createHash, randomBytes } from 'node:crypto';
import { execFileSync, spawn } from 'node:child_process';
import { closeSync, mkdirSync, mkdtempSync, openSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { once } from 'node:events';
import { tmpdir } from 'node:os';
import { isAbsolute, join, resolve } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';

const root = process.cwd();
const cli = process.env.AGENTOS_CLI_DLL;
const observe = process.argv.includes('--observe');
const args = process.argv.slice(2).filter(arg => arg !== '--observe');
assert.ok(args.length <= 1 && !args[0]?.startsWith('-'), 'Usage: node tests/companion-restart.mjs [API directory] [--observe]');
const apiDirectory = resolve(root, 'src/MemoryWorkbench.Api/bin', args[0] ?? 'build');
assert.ok(!cli || isAbsolute(cli), 'AGENTOS_CLI_DLL must be an absolute path');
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
let dbPort;
let base;
let phase = 0;

function docker(...args) {
  return execFileSync('docker', args, {
    encoding: 'utf8', env: { ...process.env, POSTGRES_PASSWORD: password }
  }).trim();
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
    { cwd: apiDirectory, env: config });
  base = await until(() => readFileSync(join(directory, label), 'utf8').match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/)?.[1], 'API address');
  const health = await until(async () => {
    const response = await fetch(base + '/health');
    return response.ok && response.json();
  }, 'API health');
  if (restricted && !observe) assert.equal(health.recallWarmupAtStartup, 'succeeded');
}

async function restricted(operation, body) {
  const response = await fetch(base + '/api/discussions/' + operation, {
    method: 'POST',
    headers: { Authorization: 'Bearer ' + secret, 'Content-Type': 'application/json' },
    body: JSON.stringify(body)
  });
  return { status: response.status, data: await response.json().catch(() => undefined) };
}

let containerStarted = false;
try {
  docker('run', '--detach', '--rm', '--pull=never', '--name', container, '-p', '127.0.0.1::5432',
    '-e', 'POSTGRES_DB=workbench', '-e', 'POSTGRES_PASSWORD', 'postgres:18.3');
  containerStarted = true;
  dbPort = docker('port', container, '5432/tcp').split(':').at(-1);
  await until(() => docker('exec', container, 'pg_isready', '-h', '127.0.0.1', '-U', 'postgres', '-d', 'workbench'), 'Postgres');
  const rev=fixture.revisionRequest;
  await startApi(true);
  assert.equal((await restricted('revisions',rev)).status,200);
  const fake=join(directory,'agy');
  if (cli) {
    writeFileSync(fake,`#!/usr/bin/python3
import sys,json
if not any(a.startswith("-p=") for a in sys.argv): print("fixture"); sys.exit(0)
p=next(a for a in sys.argv if a.startswith("-p="))
status=0
print(json.dumps(dict(status="SUCCESS",conversation_id="fixture-thread",response="+".join(name for cue,name in [("Capacity is still uncertain","old"),("Hosted relay","new"),("Offline queue alternative.","peer")] if cue in p) or "empty")))`,{mode:0o700});
    const negativeControl = JSON.parse(execFileSync(fake, ['-p=Capacity is still uncertain Offline queue alternative.'], { encoding: 'utf8' })).response;
    assert.equal(negativeControl, 'old+peer');
  }
  const failures = [];
  let id=0;
  function chat(topic='offline queue',prompt='Could we revisit message buffer?', expected='old', mapped=true, cold=false){
    if (!cli) return;
    const state=join(directory,String(++id));
    mkdirSync(state,{mode:0o700});
    const catalog=join(state,'topics.json');
    writeFileSync(catalog,JSON.stringify({project,sourceId:rev.sourceId,topics:mapped ? [{threadId:fixtureThread,locator:rev.locator,topic,aliases:['message buffer'],entries:[]}] : []}),{mode:0o600});
    const start=performance.now();
    const result = execFileSync('dotnet',[cli,'chat',
      '--compose-continuity',
      '--provider','agy',
      '--executable',fake,
      '--working-directory',state,
      '--state-directory',state,
      '--mwb-url',base,
      '--mwb-project',project,
      '--conversation-id','fixture-thread',
      '--discussion-chat-id',String(id).padStart(32,'0')],{cwd:state,stdio:["pipe","pipe","inherit"],input:prompt,env: {
      ...env,
      AGENTOS_ACCOUNT_DATA_DIRECTORY:state,
      AGENTOS_STATE_DIRECTORY:state,
      XDG_DATA_HOME:state,
      XDG_CONFIG_HOME:state,
      XDG_STATE_HOME:state,
      AGENTOS_DISCUSSION_CATALOG:catalog,
      AGENTOS_MWB_BASE_ADDRESS:base,
      AGENTOS_MWB_PROJECT:project,
      AGENTOS_MWB_SOURCE_ID:rev.sourceId,
      AGENTOS_MWB_CALLER_ID:rev.submittedBy,
      AGENTOS_MWB_BEARER_TOKEN: secret
    }});
    const marker = JSON.parse(result).text;
    if (marker !== expected && !(observe && cold && marker === 'empty')) failures.push({id, expected, actual: marker});
    console.log(topic,prompt,marker,Math.round(performance.now()-start));
  }
  async function restart() {
    await stop(api);
    await startApi(true);
  }
  async function checkCurrent(query, revision, summary, cold) {
    const start = performance.now();
    const response = await restricted('recall', { project, query, limit: 1 });
    assert.equal(response.status, 200);
    const items = response.data.items;
    console.log(cold ? 'first' : 'repeat', query, items.length, Math.round(performance.now() - start));
    if (observe && cold && items.length === 0) return;
    assert.equal(items.length, 1);
    assert.equal(items[0].threadId, fixtureThread);
    assert.equal(items[0].sourceId, rev.sourceId);
    assert.equal(items[0].revision, revision);
    assert.equal(items[0].summary, summary);
  }
  for(let i=0;i<6;i++){
    const start=performance.now();
    await restart();
    console.log('restart',Math.round(performance.now()-start));
    if (cli) {
      chat(undefined, undefined, 'old', true, true);
      chat();
    } else {
      await checkCurrent(fixture.recallRequest.query, 1, rev.summary, true);
      await checkCurrent(fixture.recallRequest.query, 1, rev.summary, false);
    }
  }
  chat('trombone','trombone','empty');
  chat('detached backlog','detached backlog','empty');
  async function recall(query, count, limit = 1) {
    const response = await restricted('recall', {project, query, limit});
    assert.equal(response.status, 200);
    assert.equal(response.data.items.length, count);
    return response.data.items;
  }
  for(const query of ['offline queue','trombone','detached backlog','offline queue']){
    const start=performance.now();
    console.log(query,(await recall(query, query === 'offline queue' ? 1 : 0)).length,performance.now()-start)
  }
  assert.equal((await restricted('revisions',{...rev,threadId:'design-02',submissionId:'peer',locator:'discussion-02',summary:'Offline queue alternative.'})).status,200);
  chat(undefined, 'Could we revisit offline queue?', 'empty', false);
  chat();
  console.log('ambiguous',(await recall('offline queue', 2, 3)).length);
  const corrected = { ...rev, expectedRevision: 1, submissionId: 'second', summary: 'Hosted relay preferred.' };
  assert.equal((await restricted('revisions', corrected)).status, 200);
  await restart();
  chat('hosted relay', undefined, 'new', true, true);
  await checkCurrent('hosted relay', 2, corrected.summary, !cli);
  chat('hosted relay', undefined, 'new');
  chat(undefined, undefined, 'empty');
  assert.equal((await recall('hosted relay', 1))[0].revision, 2);
  assert.equal((await recall('offline queue', 1))[0].threadId, 'design-02');
  await stop(api);
  await startApi(false);
  const anti=await fetch(base+'/api/antiforgery');
  const response=await fetch(base+'/api/discussions/operator/forget',{method:'POST',headers:{Cookie:anti.headers.get('set-cookie').split(';')[0],RequestVerificationToken:(await anti.json()).token,'Content-Type':'application/json'},body:JSON.stringify({project,threadId:fixtureThread,expectedRevision:2,expectedRetired:false,confirmThreadId:fixtureThread})});
  assert.equal(response.status,204);
  await restart();
  chat('hosted relay', undefined, 'empty');
  console.log('forgotten',(await recall('hosted relay', 0)).length);
  chat('hosted relay', undefined, 'empty');
  assert.equal((await restricted('revisions',rev)).status,409);
  await stop(api);
  chat('hosted relay', undefined, 'empty');
  assert.deepEqual(failures, []);

} finally {
  try {
    await stop(api);
  } finally {
    try {
      if (containerStarted) docker('rm', '-f', container);
    } finally {
      rmSync(directory, { recursive: true, force: true });
    }
  }
}
