import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

async function exerciseProviders() {
  const section = role => document.querySelector('#provider-' + role);
  const control = (form, name) => form.elements.namedItem(name);
  const check = (condition, message) => { if (!condition) throw new Error(message); };
  const change = (form, name, value) => {
    const select = control(form, name);
    check(!select.matches(':disabled') && [...select.options].some(option => option.value === value && !option.disabled),
      'Expected an enabled option for ' + name + ': ' + value);
    select.value = value;
    select.dispatchEvent(new Event('change', { bubbles: true }));
  };

  const disabled = {
    enabled: false, active: false, executableAvailable: false,
    reason: 'Disabled in settings. The saved fallback model is stale.',
    stale: true, modelHidden: false, fallbackModelHidden: true,
    allowedProviders: ['agy', 'codex'],
    providers: [
      { id: 'copilot', available: false, reason: 'Restricted for this role.', discovery: 'Skipped' },
      { id: 'agy', available: true, reason: null, discovery: 'Discovered' },
      { id: 'codex', available: true, reason: null, discovery: 'Discovered' }
    ],
    models: { agy: ['gemini-3.1-pro'], codex: ['gpt-6.2-sol'] },
    provider: 'agy', model: null, fallbackProvider: 'codex', fallbackModel: null
  };
  const unavailable = {
    ...disabled, enabled: true, active: true, executableAvailable: true,
    reason: 'The saved primary model is stale.', stale: true, modelHidden: true, fallbackModelHidden: false,
    allowedProviders: ['copilot', 'agy', 'codex', 'claude'],
    providers: [
      { id: 'copilot', available: true, reason: null, discovery: 'Discovered' },
      { id: 'claude', available: true, reason: null, discovery: 'Operator-configured models and sign-in unverified.' },
      { id: 'agy', available: false, reason: 'Executable missing in settings.', discovery: 'Skipped' },
      { id: 'codex', available: false, reason: 'Model discovery failed.', discovery: 'Discovery timed out' }
    ],
    models: { claude: ['sonnet'], copilot: ['gpt-5.4'], agy: [], codex: [] },
    provider: 'copilot', model: null, fallbackProvider: 'codex', fallbackModel: 'gpt-6.2-sol',
    lastAttempt: { provider: 'copilot', model: null, fallbackUsed: true }
  };
  let saved;
  const refresh = () => controls.update(saved ? {
    ...disabled, ...saved, stale: false, fallbackModelHidden: false, reason: 'Disabled in settings.'
  } : disabled, unavailable);
  const controls = createProviderControls({
    request: async (url, options) => {
      if (url === '/api/antiforgery') return { token: 'fake-token' };
      check(url === '/api/operator/providers/curator' && options.method === 'PUT', 'Unexpected request');
      check(options.headers.RequestVerificationToken === 'fake-token', 'Missing antiforgery header');
      saved = JSON.parse(options.body);
    },
    refresh, formatTime: () => 'Fixture time'
  });

  document.querySelector('#open-providers').click();
  const curator = section('curator');
  const verifier = section('verifier');
  for (const form of [curator, verifier]) {
    for (const name of ['provider', 'fallbackProvider']) {
      const options = [...control(form, name).options].slice(1);
      check(options.map(option => option.value).join(',') === 'copilot,agy,codex,claude', 'Missing provider options');
      check(options.every((option, i) => option.text.startsWith(['GitHub Copilot', 'Antigravity', 'Codex', 'Claude Code'][i])),
        'Missing provider labels');
    }
  }

  check(curator.querySelector('[data-context]').textContent.includes('Disabled in settings'), 'Missing disabled reason');
  check(curator.querySelector('[data-provider-details]').textContent.includes('Restricted for this role'), 'Missing role restriction');
  check([...control(curator, 'provider').options].find(option => option.value === 'copilot').disabled,
    'Restricted provider should be disabled');
  check(control(curator, 'fallbackModel').selectedOptions[0].disabled, 'Hidden fallback model must be preserved');
  check(verifier.querySelector('[data-provider-details]').textContent.includes('Discovery timed out'), 'Missing discovery status');
  check(control(verifier, 'model').selectedOptions[0].disabled, 'Hidden primary model must be preserved');
  check([...control(verifier, 'provider').options].find(option => option.value === 'agy').disabled, 'Missing executable should disable provider');
  check(control(verifier, 'fallbackProvider').selectedOptions[0].disabled, 'Failed provider must remain selected and disabled');
  check(control(verifier, 'fallbackModel').value === 'gpt-6.2-sol', 'Unavailable public model was replaced');
  check(!document.querySelector('#provider-fallback-indicator').hidden, 'Fallback attempt indicator missing');

  check([...control(curator, 'provider').options].find(option => option.value === 'claude').disabled,
    'Claude should be disabled outside the curator allowlist');
  change(verifier, 'fallbackProvider', 'claude');
  check([...control(verifier, 'fallbackModel').options].map(option => option.value).join(',') === ',sonnet',
    'Claude should offer provider default and the configured model');
  change(verifier, 'provider', 'claude');
  check(control(verifier, 'fallbackProvider').selectedOptions[0].disabled, 'Claude cannot fall back to itself');

  const save = curator.querySelector('button');
  change(curator, 'model', 'gemini-3.1-pro');
  check(save.disabled, 'A hidden fallback must block saving unrelated changes');
  change(curator, 'provider', 'codex');
  check(control(curator, 'fallbackProvider').value === 'codex' && save.disabled, 'Changing primary silently cleared fallback');
  change(curator, 'provider', 'agy');
  change(curator, 'model', 'gemini-3.1-pro');
  refresh();
  check(control(curator, 'model').value === 'gemini-3.1-pro' && save.disabled, 'Refresh reset an incomplete draft');
  change(curator, 'fallbackModel', '');
  check(!save.disabled, 'An available selection should be savable for a disabled role');

  const submit = new Event('submit', { cancelable: true });
  const finished = new Promise(resolve => {
    const status = curator.querySelector('[role=status]');
    const observer = new MutationObserver(() => {
      if (!status.textContent.startsWith('Saving')) {
        observer.disconnect();
        resolve();
      }
    });
    observer.observe(status, { childList: true });
  });
  curator.dispatchEvent(submit);
  await finished;
  check(JSON.stringify(saved) === JSON.stringify({
    provider: 'agy', model: 'gemini-3.1-pro', fallbackProvider: 'codex', fallbackModel: null
  }), 'Unexpected save payload');
  check(curator.querySelector('[data-fallback]').textContent.includes('Codex · Provider default'),
    'Saved fallback summary did not refresh');
  controls.update({ ...disabled, allowedProviders: ['agy'] }, unavailable);
  check(control(curator, 'fallbackProvider').selectedOptions[0].disabled, 'Revoked fallback must stay visible');
  change(curator, 'fallbackProvider', '');
  check(!save.disabled && !control(curator, 'fallbackModel').value, 'Cannot clear a revoked fallback');
}

const webRoot = new URL('../src/MemoryWorkbench.Api/wwwroot/', import.meta.url);
const dashboard = readFileSync(new URL('index.html', webRoot), 'utf8');
const readMarkup = pattern => {
  const markup = dashboard.match(pattern)?.[0];
  assert.ok(markup, 'Dashboard provider markup is missing');
  return markup;
};
const directory = mkdtempSync(join(tmpdir(), 'mwb-providers-ui-'));
try {
  const file = join(directory, 'fixture.html');
  writeFileSync(file, `<!doctype html>
    ${readMarkup(/<button id="open-providers"[\s\S]*?<\/button>/)}
    ${readMarkup(/<dialog id="provider-settings"[\s\S]*?<\/dialog>/)}
    ${readMarkup(/<template id="provider-role-template"[\s\S]*?<\/template>/)}
    <output id="result"></output>
    <script>${readFileSync(new URL('providers.js', webRoot), 'utf8')}</script>
    <script>
      const finish = message => { document.querySelector('#result').textContent = message; };
      Promise.resolve().then(${exerciseProviders}).then(() => finish('PASS'), error => finish(error.message));
    </script>`);
  const result = execFileSync('chromium', [
    '--headless', '--disable-gpu', '--disable-background-networking', '--no-first-run',
    '--user-data-dir=' + join(directory, 'profile'), '--dump-dom', file
  ], { encoding: 'utf8', timeout: 30000, stdio: ['ignore', 'pipe', 'pipe'] });
  assert.equal(result.match(/<output id="result">([^<]*)<\/output>/)?.[1], 'PASS');
  console.log('Provider controls passed in Chromium with fake dashboard and save responses.');
} finally {
  rmSync(directory, { recursive: true, force: true });
}
