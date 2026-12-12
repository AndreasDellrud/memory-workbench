function createProviderControls({ request, refresh, formatTime }) {
  const dialog = document.getElementById('provider-settings');
  const template = document.getElementById('provider-role-template');
  const container = document.getElementById('provider-roles');
  const localModel = '__local_model__';

  function displayChoice(provider, model, modelHidden) {
    return `${provider} · ${modelHidden ? 'Local model' : model || 'Provider default'}`;
  }

  function setOptions(select, options, value) {
    select.replaceChildren(...options.map(([name, label]) => new Option(label, name)));
    select.value = options.some(([name]) => name === value) ? value : '';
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

    function renderSelection(selection) {
      const { allowedProviders, models } = settings;
      const modelOptions = selectedProvider => [
        ['', 'Provider default'],
        ...(models[selectedProvider] || []).map(value => [value, value])
      ];
      const allowed = allowedProviders.map(value => [value, value]);
      setOptions(provider, [['', allowed.length ? 'Choose provider' : 'No allowed providers'], ...allowed], selection.provider);

      const primaryModels = modelOptions(provider.value);
      if (settings.modelHidden && provider.value === settings.provider) {
        primaryModels.unshift([localModel, 'Local model']);
      }
      setOptions(model, primaryModels, selection.model);
      if (primaryModels[0][0] === localModel) model.options[0].disabled = true;
      model.disabled = !provider.value;

      const alternatives = allowed.filter(([value]) => value !== provider.value);
      setOptions(fallbackProvider, [['', 'Off'], ...alternatives], selection.fallbackProvider);
      fallbackProvider.disabled = !provider.value || !alternatives.length;
      setOptions(fallbackModel, modelOptions(fallbackProvider.value), selection.fallbackModel);
      fallbackModel.disabled = !fallbackProvider.value;
    }

    function updateControls() {
      fields.disabled = saving || !settings;
      save.disabled = fields.disabled || !draft?.provider || draft.model === localModel;
    }

    function savedSelection() {
      const { provider, model, modelHidden, fallbackProvider, fallbackModel } = settings;
      return { provider, model: modelHidden ? localModel : model, fallbackProvider, fallbackModel };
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
      if (event.target === provider) selection.model = null;
      if (event.target === fallbackProvider) selection.fallbackModel = null;
      if (selection.fallbackProvider === selection.provider) {
        selection.fallbackProvider = null;
        selection.fallbackModel = null;
      }
      if (event.target === provider || event.target === fallbackProvider) renderSelection(selection);
      recordDraft();
      setStatus(draft?.model === localModel ? 'Choose a listed model or the provider default to save changes.'
        : draft ? 'Unsaved changes' : '');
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
        setStatus('Saved. Effective on the next job.');
      } catch (error) {
        setStatus(`Could not save settings. ${error.message}`, true);
      } finally {
        saving = false;
        updateControls();
      }
    });

    return value => {
      settings = value;
      const ready = value?.active && value.executableAvailable;
      availability.textContent = !value ? 'Unavailable' : ready ? 'Configured' : value.enabled ? 'Inactive' : 'Off';
      availability.classList.toggle('degraded', !ready);
      const reason = value?.reason || (value?.enabled && !ready ? 'Provider unavailable.' : '');
      const scopes = value?.mappedScopeCount != null
        ? `${value.mappedScopeCount} mapped project ${value.mappedScopeCount === 1 ? 'scope' : 'scopes'}` : '';
      context.textContent = [reason, scopes].filter(Boolean).join(' · ');
      context.hidden = !context.textContent;
      next.textContent = !value ? 'Unavailable' : value.provider
        ? displayChoice(value.provider, value.model, value.modelHidden) : 'No provider configured';
      fallback.textContent = !value ? 'Unavailable' : value.fallbackProvider
        ? displayChoice(value.fallbackProvider, value.fallbackModel) : 'Off';
      const last = value?.lastAttempt;
      attempt.textContent = !value ? 'Unavailable' : last
        ? `${displayChoice(last.provider, last.model, last.modelHidden)} · ${last.fallbackUsed ? 'Quota fallback used' : 'Primary'} · ${formatTime(last.attemptedAtUtc)}`
        : 'No attempts recorded';
      if (value) {
        renderSelection(draft || savedSelection());
        if (draft) recordDraft();
      }
      updateControls();
    };
  }

  const updateCurator = setupRole('curator', 'Semantic Curator');
  const updateVerifier = setupRole('verifier', 'Tier 2 Verifier');
  const openButton = document.getElementById('open-providers');
  const fallbackIndicator = document.getElementById('provider-fallback-indicator');

  openButton.addEventListener('click', () => {
    dialog.showModal();
    refresh();
  });
  document.getElementById('refresh-providers').addEventListener('click', refresh);

  return {
    update(curator, verifier) {
      updateCurator(curator);
      updateVerifier(verifier);
      fallbackIndicator.hidden = !curator?.lastAttempt?.fallbackUsed && !verifier?.lastAttempt?.fallbackUsed;
    }
  };
}
