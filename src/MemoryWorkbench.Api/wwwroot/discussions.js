function createDiscussionsDashboard({ el, formatTime }) {
  const byId = name => document.getElementById(`discussion-${name}`);
  const project = byId('project');
  const query = byId('query');
  const thread = byId('thread');
  const matches = byId('matches');
  const recallStatus = byId('recall-status');
  const detail = byId('detail');
  const status = byId('status');
  const dialog = byId('action');
  const correction = byId('correction');
  const confirmation = byId('confirmation');
  const submit = byId('action-submit');

  const actions = {
    correct: { title: 'Correct summary', submit: 'Save correction', success: 'Correction saved.' },
    retire: { title: 'Retire thread', submit: 'Retire thread', success: 'Thread retired.' },
    forget: { title: 'Forget thread', submit: 'Forget permanently', success: 'Thread forgotten.' }
  };

  let visible = false;
  let writing = false;
  let recallRead = null;
  let inspectionRead = null;
  let inspectionFromRecall = false;
  let target = null;
  let action = null;

  async function post(name, body, signal) {
    const tokenResponse = await fetch('/api/antiforgery', { cache: 'no-store', signal });
    if (!tokenResponse.ok) throw new Error('Could not get an operator request token.');
    const { token } = await tokenResponse.json();
    const response = await fetch(`/api/discussions/operator/${name}`, {
      method: 'POST',
      cache: 'no-store',
      headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
      body: JSON.stringify(body),
      signal
    });
    if (response.status === 204) return null;
    const result = await response.json().catch(() => ({}));
    if (!response.ok) {
      const error = new Error(result.error || `Request failed (${response.status}).`);
      error.status = response.status;
      throw error;
    }
    return result;
  }

  function exactScope() {
    const value = project.value;
    project.setCustomValidity(value && value !== value.trim() ? 'Enter the exact scope without surrounding whitespace.' : '');
    return project.reportValidity() ? value : null;
  }

  function clearRecall() {
    recallRead?.abort();
    recallRead = null;
    matches.replaceChildren();
    recallStatus.textContent = '';
  }

  function clearInspection() {
    inspectionRead?.abort();
    inspectionRead = null;
    inspectionFromRecall = false;
    target = null;
    detail.replaceChildren();
    status.textContent = '';
    if (dialog.open) dialog.close();
  }

  function renderMatches(result) {
    recallStatus.textContent = result.items.length
      ? `${result.items.length} recalled ${result.items.length === 1 ? 'thread' : 'threads'}`
      : 'No discussions recalled.';
    for (const item of result.items) {
      const button = el('button', 'discussion-match');
      button.type = 'button';
      button.append(el('strong', 'mono', item.threadId),
        el('span', 'discussion-muted', ` · Revision ${item.revision}`),
        el('span', 'discussion-match-summary', item.summary),
        el('span', 'discussion-match-summary discussion-muted', item.reason));
      button.addEventListener('click', () => {
        thread.value = item.threadId;
        inspect({ project: result.project, threadId: item.threadId }, item);
      });
      const row = el('li');
      row.append(button);
      matches.append(row);
    }
  }

  async function recall(scope) {
    clearRecall();
    clearInspection();
    const controller = new AbortController();
    recallRead = controller;
    recallStatus.textContent = 'Checking recall…';
    try {
      const result = await post('recall', { project: scope, query: query.value, limit: 3 }, controller.signal);
      if (recallRead === controller) renderMatches(result);
    } catch (error) {
      if (recallRead === controller) recallStatus.textContent = error.message;
    } finally {
      if (recallRead === controller) recallRead = null;
    }
  }

  function renderRevision(revision, current) {
    const section = el(current ? 'section' : 'details', 'discussion-revision');
    const label = `${current ? 'Current revision' : 'Revision'} ${revision.revision}${revision.correctedByOperator ? ' · Operator correction' : ''}`;
    section.append(el(current ? 'h3' : 'summary', '', label), el('p', 'claim-box', revision.summary));

    const provenance = el('dl', 'discussion-provenance');
    for (const [label, value] of [
      ['Source ID', revision.sourceId], ['Locator', revision.locator],
      ['Submitted by', revision.submittedBy], ['Updated', formatTime(revision.updatedAtUtc)]
    ]) {
      provenance.append(el('dt', '', label), el('dd', '', value));
    }
    section.append(provenance);
    return section;
  }

  function renderInspection(data, recalled) {
    const heading = el('header', 'discussion-thread-header');
    heading.append(el('h2', '', data.threadId), el('p', 'discussion-muted', data.project),
      el('span', data.isRetired ? 'pill pill-deduped' : 'pill pill-active', data.isRetired ? 'Retired' : 'Active'));
    detail.append(heading);
    if (recalled && !data.isRetired && recalled.revision === data.currentRevision.revision) {
      detail.append(el('h3', '', 'Why it was recalled'), el('p', 'discussion-muted', recalled.reason));
    }
    detail.append(renderRevision(data.currentRevision, true));

    const history = el('section', 'discussion-list');
    history.append(el('h3', '', 'Revision history'));
    for (const revision of data.historicalRevisions) history.append(renderRevision(revision, false));
    if (data.historicalRevisions.length === 0) history.append(el('p', 'discussion-muted', 'No earlier revisions.'));
    detail.append(history);

    const buttons = el('div', 'discussion-actions');
    const availableActions = data.isRetired ? ['forget'] : ['correct', 'retire', 'forget'];
    for (const name of availableActions) {
      const button = el('button', name === 'forget' ? 'btn btn-danger' : 'btn', `${actions[name].title}…`);
      button.type = 'button';
      button.addEventListener('click', () => openAction(name, data));
      buttons.append(button);
    }
    detail.append(buttons);
  }

  async function inspect(nextTarget, recalled, notice = '') {
    clearInspection();
    target = nextTarget;
    inspectionFromRecall = Boolean(recalled);
    const controller = new AbortController();
    inspectionRead = controller;
    status.textContent = notice || 'Loading thread…';
    try {
      const data = await post('inspect', nextTarget, controller.signal);
      if (inspectionRead !== controller) return;
      if (recalled && (data.isRetired || recalled.revision !== data.currentRevision.revision)) {
        clearRecall();
        notice = 'The thread changed since recall. Preview recall again for current results.';
      }
      status.textContent = notice;
      renderInspection(data, recalled);
    } catch (error) {
      if (inspectionRead !== controller) return;
      if (error.status === 404) {
        clearRecall();
        status.textContent = 'No discussion thread found in this exact scope.';
      } else {
        status.textContent = error.message;
      }
    } finally {
      if (inspectionRead === controller) inspectionRead = null;
    }
  }

  function openAction(name, data) {
    action = { name, project: data.project, threadId: data.threadId, expectedRevision: data.currentRevision.revision };
    if (name === 'forget') action.expectedRetired = data.isRetired;
    const scope = `${data.threadId} in ${data.project}`;
    const descriptions = {
      correct: `Save a new revision for ${scope}. Earlier revisions stay in history.`,
      retire: `Remove ${scope} from recall. Its revisions stay available for inspection.`,
      forget: `Permanently remove every stored revision of ${scope} from this Workbench. Existing backups may still contain copies.`
    };
    byId('action-title').textContent = actions[name].title;
    byId('action-description').textContent = descriptions[name];
    byId('correction-field').hidden = name !== 'correct';
    byId('confirmation-field').hidden = name !== 'forget';
    correction.required = name === 'correct';
    confirmation.required = name === 'forget';
    correction.value = name === 'correct' ? data.currentRevision.summary : '';
    confirmation.value = '';
    correction.setCustomValidity('');
    confirmation.setCustomValidity('');
    submit.textContent = actions[name].submit;
    submit.className = name === 'correct' ? 'btn btn-primary' : 'btn btn-danger';
    dialog.showModal();
    if (name === 'correct') correction.focus();
    if (name === 'forget') confirmation.focus();
  }

  function setWriting(value) {
    writing = value;
    for (const control of [project, query, thread, ...document.querySelectorAll('#discussion-recall button, #discussion-lookup button')]) {
      control.disabled = value;
    }
  }

  byId('action-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (!action || writing) return;
    const { name, ...body } = action;
    if (name === 'forget') {
      confirmation.setCustomValidity(confirmation.value === body.threadId ? '' : 'Enter the exact thread ID.');
      if (!confirmation.reportValidity()) return;
      body.confirmThreadId = confirmation.value;
    }
    if (name === 'correct') {
      correction.setCustomValidity(correction.value.trim() ? '' : 'Enter a corrected summary.');
      if (!correction.reportValidity()) return;
      body.summary = correction.value;
      body.submissionId = Array.from(crypto.getRandomValues(new Uint32Array(4)), word => word.toString(16).padStart(8, '0')).join('');
    }

    const nextTarget = { project: body.project, threadId: body.threadId };
    clearRecall();
    clearInspection();
    setWriting(true);
    status.textContent = 'Saving discussion changes…';
    try {
      await post(name, body);
      if (!visible) return;
      if (name === 'forget') {
        query.value = '';
        thread.value = '';
        status.textContent = actions[name].success;
      } else {
        await inspect(nextTarget, null, actions[name].success);
      }
    } catch (error) {
      if (!visible) return;
      if (error.status === 409) {
        await inspect(nextTarget, null, 'The thread changed. Review the current revision before trying again.');
      } else if (error.status === 404) {
        status.textContent = 'No discussion thread found in this exact scope.';
      } else {
        status.textContent = error.message;
      }
    } finally {
      setWriting(false);
    }
  });

  byId('action-cancel').addEventListener('click', () => dialog.close());
  dialog.addEventListener('close', () => {
    if (dialog.open) return;
    action = null;
    byId('action-description').textContent = '';
    correction.value = '';
    confirmation.value = '';
  });
  correction.addEventListener('input', () => correction.setCustomValidity(''));
  confirmation.addEventListener('input', () => confirmation.setCustomValidity(''));

  project.addEventListener('input', () => {
    project.setCustomValidity('');
    clearRecall();
    clearInspection();
  });
  query.addEventListener('input', () => {
    clearRecall();
    if (inspectionFromRecall) clearInspection();
  });
  thread.addEventListener('input', clearInspection);
  byId('recall').addEventListener('submit', event => {
    event.preventDefault();
    const scope = exactScope();
    if (scope && !writing) recall(scope);
  });
  byId('lookup').addEventListener('submit', event => {
    event.preventDefault();
    const scope = exactScope();
    if (scope && !writing) {
      clearRecall();
      inspect({ project: scope, threadId: thread.value });
    }
  });

  return {
    show() {
      visible = true;
    },
    hide() {
      visible = false;
      query.value = '';
      clearRecall();
      clearInspection();
    },
    refresh() {
      if (writing) return;
      clearRecall();
      if (target) inspect(target);
    }
  };
}
