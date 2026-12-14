function createProviderControls({ request, refresh, formatTime }) {
  const dialog = document.getElementById('provider-settings');
  const template = document.getElementById('provider-role-template');
  const container = document.getElementById('provider-roles');
  const providerNames = {
    copilot: 'GitHub Copilot',
    agy: 'Antigravity',
    codex: 'Codex',
    claude: 'Claude Code'
  };
  const hiddenModel = '__hidden_model__';

  function displayChoice(provider, model, modelHidden, stale = false) {
    const name = providerNames[provider] || 'Unknown provider';
    const modelName = modelHidden ? (stale ? 'Unavailable saved model' : 'Local model') : model || 'Provider default';
    return `${name} · ${modelName}`;
  }

  function setOptions(select, options, value) {
    select.replaceChildren(...options.map(([name, label, disabled]) => {
      const option = new Option(label, name);
      option.disabled = Boolean(disabled);
      return option;
    }));
    select.value = value || '';
  }

  function setupRole(role, label) {
    const form = template.content.firstElementChild.cloneNode(true);
    const heading = form.querySelector('h3');
    heading.textContent = label;
    heading.id = `provider-${role}-title`;
    form.setAttribute('aria-labelledby', heading.id);
    form.id = `provider-${role}`;
    container.append(form);

    const { provider, model, fallbackProvider, fallbackModel } = form.elements;
    const fields = form.querySelector('fieldset');
    const save = form.querySelector('button');
    const status = form.querySelector('[role=status]');
    const availability = form.querySelector('[data-availability]');
    const context = form.querySelector('[data-context]');
    const details = form.querySelector('[data-provider-details]');
    details.id = `provider-${role}-details`;
    for (const select of [provider, fallbackProvider]) select.setAttribute('aria-describedby', details.id);
    const next = form.querySelector('[data-next]');
    const fallback = form.querySelector('[data-fallback]');
    const attempt = form.querySelector('[data-attempt]');
    let settings;
    let draft;
    let saving = false;

    const readSelection = () => ({
      provider: provider.value || null,
      model: model.value || null,
      fallbackProvider: fallbackProvider.value || null,
      fallbackModel: fallbackModel.value || null
    });

    function providerStatus(id) {
      if (!settings) return { available: false, reason: 'Provider status unavailable.' };
      const entry = settings.providers?.find(entry => entry.id === id);
      if (!settings.allowedProviders.includes(id)) {
        return { ...entry, available: false, reason: entry?.reason || 'Restricted for this role.' };
      }
      return entry || (settings.providers
        ? { available: false, reason: 'Provider status unavailable.' } : { available: true });
    }

    function renderSelection(selection) {
      const choices = Object.entries(providerNames).map(([id, name]) =>
        [id, name, !providerStatus(id).available]);
      setOptions(provider, [['', 'Choose provider'], ...choices], selection.provider);

      function renderModels(select, providerId, selectedModel) {
        const listed = settings?.models[providerId] || [];
        const options = [['', 'Provider default'], ...listed.map(id => [id, id])];
        if (selectedModel && !listed.includes(selectedModel)) {
          const label = selectedModel === hiddenModel
            ? (settings.stale ? 'Unavailable saved model' : 'Local model')
            : `${selectedModel} (unavailable)`;
          options.push([selectedModel, label, true]);
        }
        setOptions(select, options, selectedModel);
        select.disabled = !providerId || !providerStatus(providerId).available;
      }

      renderModels(model, provider.value, selection.model);
      const alternatives = choices.map(([id, name, disabled]) =>
        id === provider.value ? [id, `${name} (primary)`, true] : [id, name, disabled]);
      setOptions(fallbackProvider, [['', 'Off'], ...alternatives], selection.fallbackProvider);
      fallbackProvider.disabled = !provider.value;
      renderModels(fallbackModel, fallbackProvider.value, selection.fallbackModel);
    }

    function draftProblem() {
      if (!draft || !settings) return '';
      if (!draft.provider) return 'Choose a primary provider.';
      if (draft.provider === draft.fallbackProvider) return 'Choose a different fallback provider or turn fallback off.';
      if ([provider, fallbackProvider].some(select => select.selectedOptions[0]?.disabled)) {
        return 'Choose an available provider or turn off an unavailable fallback.';
      }
      if ([model, fallbackModel].some(select => select.selectedOptions[0]?.disabled)) {
        return 'Choose a listed model or the provider default to replace an unavailable model.';
      }
      return '';
    }

    function updateControls() {
      fields.disabled = saving || !settings;
      save.disabled = fields.disabled || !draft || Boolean(draftProblem());
    }

    function savedSelection() {
      const { provider, model, modelHidden, fallbackProvider, fallbackModel, fallbackModelHidden } = settings;
      return {
        provider, model: modelHidden ? hiddenModel : model,
        fallbackProvider, fallbackModel: fallbackModelHidden ? hiddenModel : fallbackModel
      };
    }

    function recordDraft() {
      const selection = readSelection();
      const saved = savedSelection();
      draft = Object.keys(selection).some(key => selection[key] !== saved[key]) ? selection : null;
    }

    function setStatus(message, error = false) {
      status.textContent = message;
      status.toggleAttribute('data-error', error);
    }

    form.addEventListener('change', event => {
      const selection = readSelection();
      const saved = savedSelection();
      if (event.target === provider) selection.model = selection.provider === saved.provider ? saved.model : null;
      if (event.target === fallbackProvider) {
        selection.fallbackModel = selection.fallbackProvider === saved.fallbackProvider ? saved.fallbackModel : null;
      }
      if (event.target === provider || event.target === fallbackProvider) renderSelection(selection);
      recordDraft();
      setStatus(draftProblem() || (draft ? 'Unsaved changes' : ''));
      updateControls();
    });

    form.addEventListener('submit', async event => {
      event.preventDefault();
      if (save.disabled) return;
      const selection = draft;
      saving = true;
      updateControls();
      setStatus('Saving…');
      try {
        const { token } = await request('/api/antiforgery', { cache: 'no-store' });
        await request(`/api/operator/providers/${role}`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
          body: JSON.stringify(selection)
        });
        draft = null;
        await refresh();
        setStatus(settings?.enabled === false
          ? 'Preferences saved. This role is disabled in settings.'
          : 'Saved. Effective on the next job.');
      } catch (error) {
        setStatus(`Could not save settings. ${error.message}`, true);
      } finally {
        saving = false;
        updateControls();
      }
    });

    renderSelection({});

    return value => {
      settings = value;
      const ready = value?.enabled && value.active && value.executableAvailable;
      availability.textContent = !value ? 'Unavailable' : ready ? 'Configured' : value.enabled ? 'Inactive' : 'Off';
      availability.classList.toggle('degraded', !ready);
      const reason = value?.reason || (value && !value.enabled ? 'Disabled in settings.'
        : value && !ready ? 'Provider unavailable.' : '');
      const stale = value?.stale ? 'A saved selection is stale. Review the provider and model selections.' : '';
      const scopes = value?.mappedScopeCount != null
        ? `${value.mappedScopeCount} mapped project ${value.mappedScopeCount === 1 ? 'scope' : 'scopes'}` : '';
      const section = role !== 'verifier' ? 'SemanticCurator' : 'Verifier';
      const allowed = value?.allowedProviders.map(id => providerNames[id]).join(', ') || 'None';
      const policy = value ? `${section}:Enabled is ${value.enabled}. ${section}:AllowedProviders allows ${allowed}.` : '';
      context.textContent = [reason, stale, scopes, policy].filter(Boolean).join(' · ');
      context.hidden = !context.textContent;
      next.textContent = !value ? 'Unavailable' : value.provider
        ? displayChoice(value.provider, value.model, value.modelHidden, value.stale) : 'No provider configured';
      fallback.textContent = !value ? 'Unavailable' : value.fallbackProvider
        ? displayChoice(value.fallbackProvider, value.fallbackModel, value.fallbackModelHidden, value.stale) : 'Off';
      const last = value?.lastAttempt;
      attempt.textContent = !value ? 'Unavailable' : last
        ? `${displayChoice(last.provider, last.model, last.modelHidden)} · ${last.fallbackUsed ? 'Quota fallback used' : 'Primary'} · ${formatTime(last.attemptedAtUtc)}`
        : 'No attempts recorded';
      details.replaceChildren(...Object.entries(providerNames).map(([id, name]) => {
        const { available, reason, discovery } = providerStatus(id);
        const item = document.createElement('li');
        const summary = reason || (available ? 'Available' : 'Unavailable');
        item.textContent = [name, summary, discovery].filter(Boolean).join(' · ');
        return item;
      }));
      renderSelection(value ? draft || savedSelection() : {});
      if (value && draft) {
        recordDraft();
        if (!saving) setStatus(draftProblem() || (draft ? 'Unsaved changes' : ''));
      }
      updateControls();
    };
  }

  const updateCurator = setupRole('curator', 'Semantic assessment');
  const updateTags = setupRole('tags', 'Tag generation and backfill');
  const updateVerifier = setupRole('verifier', 'Tier 2 Verifier');
  const openButton = document.getElementById('open-providers');
  const fallbackIndicator = document.getElementById('provider-fallback-indicator');

  openButton.addEventListener('click', () => {
    dialog.showModal();
    refresh();
  });
  document.getElementById('refresh-providers').addEventListener('click', refresh);

  return {
    update(curator, verifier, tags) {
      updateTags(tags);
      updateCurator(curator);
      updateVerifier(verifier);
      fallbackIndicator.hidden = !tags?.lastAttempt?.fallbackUsed && !curator?.lastAttempt?.fallbackUsed && !verifier?.lastAttempt?.fallbackUsed;
    }
  };
}
