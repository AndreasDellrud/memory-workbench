#!/usr/bin/env node
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { closeSync, mkdtempSync, openSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const scratch = mkdtempSync(join(tmpdir(), 'mwb-review-benchmark-'));
const database = `mwb-review-benchmark-${randomUUID()}`;
const password = randomUUID();
const apiProject = join(root, 'src/MemoryWorkbench.Api');
const appPath = join(scratch, 'api');
const logPath = join(scratch, 'api.log');
const schema = 'memory_workbench';
let container;
let api;
let baseUrl;

function docker(...args) {
  return execFileSync('docker', args, { encoding: 'utf8' }).trim();
}

function sql(statement) {
  return docker('exec', container, 'psql', '-XAtq', '-v', 'ON_ERROR_STOP=1', '-U', 'postgres',
    '-d', 'workbench', '-c', statement);
}

async function until(check, timeout = 60_000, interval = 50) {
  const end = performance.now() + timeout;
  do {
    const value = await check();
    if (value) return value;
    await sleep(interval);
  } while (performance.now() < end);
  throw new Error('Timed out waiting for isolated benchmark state');
}

async function get(path, options) {
  const response = await fetch(baseUrl + path, { ...options, signal: AbortSignal.timeout(5_000) });
  return { status: response.status, headers: response.headers, body: await response.json() };
}

async function startApi() {
  const port = docker('port', container, '5432/tcp').split(':').at(-1);
  const fd = openSync(logPath, 'w');
  try {
    api = spawn('dotnet', [join(appPath, 'MemoryWorkbench.Api.dll'), '--urls', 'http://127.0.0.1:0'], {
      cwd: appPath,
      env: {
        PATH: process.env.PATH,
        DOTNET_ENVIRONMENT: 'Production',
        ConnectionStrings__workbench: `Host=127.0.0.1;Port=${port};Database=workbench;Username=postgres;Password=${password}`
      },
      stdio: ['ignore', fd, fd]
    });
  } finally {
    closeSync(fd);
  }
  baseUrl = await until(() => {
    if (api.exitCode !== null) throw new Error(`Benchmark API exited with code ${api.exitCode}`);
    return readFileSync(logPath, 'utf8').match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/)?.[1];
  });
  await until(async () => {
    if (api.exitCode !== null) throw new Error(`Benchmark API exited with code ${api.exitCode}`);
    const response = await get('/health').catch(() => null);
    return response?.status === 200 && response.body.backgroundWorker === 'Healthy';
  });
}

async function stopApi() {
  if (!api) return;
  if (api.exitCode === null && api.signalCode === null) {
    const exited = new Promise(resolve => api.once('exit', resolve));
    api.kill('SIGKILL');
    await exited;
  }
  api = undefined;
}

async function importFixture(count) {
  const token = await get('/api/antiforgery');
  assert.equal(token.status, 200);
  const fixture = JSON.parse(readFileSync(join(root, 'fixtures/session-example.json'), 'utf8'));
  fixture.source_id = `review-benchmark-${randomUUID()}`;
  fixture.records = count === 1 ? [fixture.records[1]] : fixture.records;
  const form = new FormData();
  form.set('source', new Blob([JSON.stringify(fixture)], { type: 'application/json' }), 'benchmark.json');
  const response = await get('/api/imports', {
    method: 'POST',
    headers: {
      Cookie: token.headers.get('set-cookie').split(';')[0],
      RequestVerificationToken: token.body.token
    },
    body: form
  });
  assert.equal(response.status, 202);
  const { archiveId } = response.body;
  assert.match(archiveId, /^[0-9a-f]{64}$/);
  const candidatesPath = `/api/sources/${archiveId}/candidates`;
  const candidates = await until(async () => {
    const result = await get(candidatesPath);
    return result.status === 200 && result.body.length === count && result.body;
  });
  assert.ok(candidates.every(candidate => candidate.reviewDecision === 'Pending'));
  return { archiveId, candidatesPath, ids: candidates.map(candidate => candidate.id) };
}

function submit(candidateId, reviewer, decision = 'Accepted') {
  return get('/api/candidates/review', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ candidateId, reviewer, decision })
  });
}

async function assertReviewed(source) {
  await until(async () => (await get(`/api/sources/${source.archiveId}/status`)).body.status === 'Reviewed');
  const candidates = await get(source.candidatesPath);
  assert.equal(candidates.body.length, source.ids.length);
  assert.ok(candidates.body.every(candidate => candidate.reviewDecision === 'Accepted'));
  assert.equal(sql(`
    select count(*) || ':' || count(distinct data->>'CandidateId')
    from ${schema}.mt_doc_reviewhistory
    where data->>'ArchiveId' = '${source.archiveId}'
  `), `${source.ids.length}:${source.ids.length}`);
}

async function exerciseUi(html, source, expectQueued = false) {
  const start = html.indexOf('      async function submitCandidateReview(');
  assert.ok(start >= 0);
  const end = html.indexOf('\n      }', start);
  assert.ok(end > start);
  const factory = new Function('$', 'request', 'loadSources', 'showSourceDetail',
    `${html.slice(start, end + '\n      }'.length)}\nreturn submitCandidateReview;`);

  return Promise.all(source.ids.map(async id => {
    const messages = [];
    const banner = { set textContent(value) { messages.push(value); } };
    let acknowledgedAt;
    let observedAt;
    let polls = 0;
    const run = factory(() => banner, async (path, options) => {
      const result = await get(path, options);
      if (options?.method === 'POST') {
        assert.equal(result.status, 202);
        assert.equal(result.body.reviewPersisted, false);
        assert.equal(result.body.workflowNotificationQueued, true);
        acknowledgedAt = performance.now();
      } else {
        assert.equal(path, source.candidatesPath);
        assert.equal(result.status, 200);
        polls++;
        if (result.body.some(candidate => candidate.id === id && candidate.reviewDecision === 'Accepted'))
          observedAt ??= performance.now();
      }
      return result.body;
    }, async () => {}, async () => {});
    await run(id, 'Accepted', source.archiveId, {}, {});
    assert.ok(messages.some(message => /queued/i.test(message)), messages.join(' | '));
    if (expectQueued) {
      assert.equal(banner.className, 'alert-banner alert-info', messages.join(' | '));
      assert.match(messages.at(-1), /still queued/i);
      assert.equal(observedAt, undefined);
      return { milliseconds: performance.now() - acknowledgedAt, polls };
    }
    assert.equal(banner.className, 'alert-banner alert-success', messages.join(' | '));
    assert.ok(Number.isFinite(observedAt - acknowledgedAt));
    return { milliseconds: observedAt - acknowledgedAt, polls };
  }));
}

function measure(source) {
  // History xmin is the transaction which atomically committed the candidate and receipt.
  // The enqueue probe records the original insert xid before the worker deletes the job.
  const rows = sql(`
    select extract(epoch from (pg_xact_commit_timestamp(h.xmin) - pg_xact_commit_timestamp(e.enqueued_xid))) * 1000,
           extract(epoch from pg_xact_commit_timestamp(h.xmin)) * 1000,
           extract(epoch from pg_xact_commit_timestamp(e.enqueued_xid)) * 1000,
           extract(epoch from (pg_xact_commit_timestamp(h.xmin) - (h.data->>'ReviewedAtUtc')::timestamptz)) * 1000
    from ${schema}.mt_doc_reviewhistory h
    join ${schema}.mt_doc_acceptedreviewrequest r on r.data->>'CandidateId' = h.data->>'CandidateId'
    join benchmark_enqueue e on e.id = r.id
    where h.data->>'ArchiveId' = '${source.archiveId}'
    order by pg_xact_commit_timestamp(h.xmin)
  `).split('\n').map(line => line.split('|').map(Number));
  assert.equal(rows.length, source.ids.length);
  assert.ok(rows.every(row => row.length === 4 && row.every(Number.isFinite) && row[1] > 0));
  return {
    latencies: rows.map(row => row[0]),
    commitSpan: rows.at(-1)[1] - rows[0][1],
    batchElapsed: rows.at(-1)[1] - Math.min(...rows.map(row => row[2])),
    finalWrite: rows.map(row => row[3])
  };
}

async function verifyCrashAndReplay(html, source) {
  const reviewer = 'local-reviewer';
  const [id] = source.ids;
  sql(`
    create function benchmark_hold_history() returns trigger language plpgsql as $$
    begin
      if new.data->>'ArchiveId' = '${source.archiveId}' then perform pg_sleep(60); end if;
      return new;
    end $$;
    create trigger benchmark_hold_history before insert on ${schema}.mt_doc_reviewhistory
      for each row execute function benchmark_hold_history();
  `);
  const [delayedUi] = await exerciseUi(html, source, true);
  console.log(JSON.stringify({ delayedUi }));
  await until(() => sql("select 1 from pg_stat_activity where wait_event = 'PgSleep' limit 1") === '1');
  await stopApi();
  // Terminate only sessions in the benchmark container so the interrupted transaction rolls back immediately.
  sql("select pg_terminate_backend(pid, 5000) from pg_stat_activity where wait_event = 'PgSleep'");
  assert.equal(sql(`
    select count(*) from ${schema}.mt_doc_durablejob j
    join ${schema}.mt_doc_acceptedreviewrequest r on r.id = j.id
    where r.data->>'ArchiveId' = '${source.archiveId}'
  `), '1');
  assert.equal(sql(`select count(*) from ${schema}.mt_doc_reviewhistory where data->>'ArchiveId' = '${source.archiveId}'`), '0');
  sql(`
    drop trigger benchmark_hold_history on ${schema}.mt_doc_reviewhistory;
    create table benchmark_replay as select * from ${schema}.mt_doc_durablejob;
  `);
  assert.equal(sql('select count(*) from benchmark_replay'), '1');
  await startApi();
  await assertReviewed(source);

  const first = (await get(source.candidatesPath)).body[0];
  const replay = await submit(id, reviewer);
  assert.equal(replay.status, 200);
  assert.equal(replay.body.reviewPersisted, true);
  assert.equal(replay.body.candidate.reviewedAtUtc, first.reviewedAtUtc);
  assert.equal((await submit(id, reviewer, 'Rejected')).status, 409);
  const checkJob = () => sql(`
    select count(*) from ${schema}.mt_doc_durablejob
    where id in (select id from benchmark_replay)
  `) === '0';
  await until(checkJob);
  sql(`insert into ${schema}.mt_doc_durablejob select * from benchmark_replay`);
  await until(checkJob);
  assert.equal((await get(source.candidatesPath)).body[0].reviewedAtUtc, first.reviewedAtUtc);
  await assertReviewed(source);
  console.log('Crash before Marten commit, restart recovery, worker redelivery, identical HTTP replay and conflicting HTTP replay passed.');
}

try {
  execFileSync('dotnet', ['publish', join(apiProject, 'MemoryWorkbench.Api.csproj'), '-c', 'Release', '-o', appPath],
    { stdio: 'inherit' });
  container = docker('run', '--detach', '--rm', '--name', database, '--publish', '127.0.0.1::5432',
    '--env', 'POSTGRES_DB=workbench', '--env', `POSTGRES_PASSWORD=${password}`,
    'postgres:18', '-c', 'track_commit_timestamp=on');
  await until(() => {
    try {
      return docker('exec', container, 'pg_isready', '-h', '127.0.0.1', '-d', 'workbench').includes('accepting');
    } catch { return false; }
  }, 60_000, 250);
  console.log(sql('show server_version'));
  await startApi();
  const response = await fetch(baseUrl);
  assert.equal(response.status, 200);
  const html = await response.text();

  // Warm up HTTP, Marten table creation and the worker before collecting samples.
  const warmup = await importFixture(1);
  await exerciseUi(html, warmup);
  await assertReviewed(warmup);
  sql(`
    create table benchmark_enqueue (id varchar primary key, enqueued_xid xid);
    create function benchmark_observe_enqueue() returns trigger language plpgsql as $$
    begin
      insert into benchmark_enqueue values (new.id, pg_current_xact_id()::text::xid)
      on conflict (id) do nothing;
      return new;
    end $$;
    create trigger benchmark_observe_enqueue after insert on ${schema}.mt_doc_durablejob
      for each row execute function benchmark_observe_enqueue();
  `);

  for (const count of [1, 10]) {
    // Vary submission phase within the worker's 500 ms idle poll interval.
    for (const offset of [0, 100, 225, 350, 475]) {
      const source = await importFixture(count);
      await sleep(offset);
      const ui = await exerciseUi(html, source);
      await assertReviewed(source);
      const measurement = measure(source);
      console.log(JSON.stringify({ count, offset, ...measurement, ui }));
    }
  }

  await verifyCrashAndReplay(html, await importFixture(1));
} catch (error) {
  console.error(error);
  try { console.error(readFileSync(logPath, 'utf8').slice(-8000)); } catch {}
  process.exitCode = 1;
} finally {
  await stopApi();
  if (container) docker('rm', '-fv', container);
  rmSync(scratch, { recursive: true, force: true });
}
