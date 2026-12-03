function createStatisticsDashboard({ request, el, formatNumber, formatTime, openScope, openMemory, shortScopeName }) {
  const view = document.getElementById('statistics-view');
  const get = id => document.getElementById(id);
  const charts = new Map();
  const colors = { hit: '#34d399', abstain: '#fbbf24', rest: '#38bdf8', mcp: '#a5b4fc', legacy: '#94a3b8' };
  const labels = {
    totalRetrievals: 'Retrievals', hitCount: 'Hits', abstentionCount: 'Abstentions', hitRate: 'Hit rate',
    activeMemoryCount: 'Active memories', supersededMemoryCount: 'Superseded',
    retiredMemoryCount: 'Retired', pendingMemoryCount: 'Pending', neverRetrievedActiveCount: 'Never retrieved'
  };
  const percent = new Intl.NumberFormat(undefined, { style: 'percent', maximumFractionDigits: 1 });
  let controller;

  function chart(id, config, emptyMessage) {
    charts.get(id)?.destroy();
    charts.delete(id);
    const canvas = get(id);
    const container = canvas.parentElement;
    const empty = container.nextElementSibling;
    container.hidden = Boolean(emptyMessage) || !window.Chart;
    empty.hidden = !container.hidden;
    empty.textContent = emptyMessage || 'Chart unavailable.';
    if (!container.hidden) {
      config.options = {
        responsive: true, maintainAspectRatio: false, color: '#b5c3d6',
        animation: matchMedia('(prefers-reduced-motion: reduce)').matches ? false : { duration: 220 },
        ...config.options
      };
      charts.set(id, new window.Chart(canvas, config));
    }
  }

  function ring(id, entries, emptyMessage) {
    chart(id, {
      type: 'doughnut',
      data: {
        labels: entries.map(entry => entry[0]),
        datasets: [{
          data: entries.map(entry => entry[1]), backgroundColor: entries.map(entry => entry[2]),
          borderColor: '#12161b', borderWidth: 3, hoverOffset: 6
        }]
      },
      options: { cutout: '72%', plugins: { legend: { position: 'bottom' } } }
    }, entries.some(entry => entry[1] > 0) ? '' : emptyMessage);
  }

  function memoryList(id, entries, hot) {
    const list = get(id);
    list.replaceChildren(...entries.map(item => {
      const row = el('li');
      const button = el('button', 'statistics-link', item.textSnippet);
      button.type = 'button';
      button.onclick = () => openMemory(item.id);
      const detail = hot
        ? `${formatNumber(item.retrievalCount)} reads · ${formatTime(item.lastRetrievedAtUtc)}`
        : `Submitted ${formatTime(item.submittedAtUtc)}`;
      row.append(button, el('small', '', `${item.scope} · ${item.kind} · ${detail}`));
      return row;
    }));
    list.nextElementSibling.hidden = entries.length > 0;
  }

  function render(stats) {
    get('statistics-metrics').replaceChildren(...Object.entries(labels).map(([field, label]) => {
      const card = el('div');
      card.append(el('dt', '', label), el('dd', '', field === 'hitRate' ? percent.format(stats[field]) : formatNumber(stats[field])));
      return card;
    }));

    const countsAxis = { beginAtZero: true, ticks: { precision: 0 }, grid: { color: '#252d36' } };
    chart('statistics-daily', {
      type: 'bar',
      data: {
        labels: stats.daily.map(day => day.date),
        datasets: [
          { label: 'Hits', data: stats.daily.map(day => day.hitCount), backgroundColor: colors.hit },
          { label: 'Abstentions', data: stats.daily.map(day => day.abstentionCount), backgroundColor: colors.abstain }
        ]
      },
      options: {
        interaction: { intersect: false, mode: 'index' },
        plugins: {
          legend: { position: 'bottom' },
          tooltip: { callbacks: { footer: items => {
            const day = stats.daily[items[0].dataIndex];
            return `${formatNumber(day.restCount)} REST · ${formatNumber(day.mcpCount)} MCP`;
          } } }
        },
        scales: {
          x: { stacked: true, grid: { display: false }, ticks: {
            maxRotation: 0, maxTicksLimit: 9, callback(index) { return this.getLabelForValue(index).slice(5); }
          } },
          y: { ...countsAxis, stacked: true }
        }
      }
    }, stats.daily.some(day => day.retrievalCount > 0) ? '' : 'Daily activity will appear here as context is retrieved.');

    ring('statistics-hit', [['Hits', stats.hitCount, colors.hit], ['Abstentions', stats.abstentionCount, colors.abstain]],
      'No retrievals recorded yet.');
    const channels = [['REST', stats.restCount, colors.rest], ['MCP', stats.mcpCount, colors.mcp]];
    const unattributed = stats.totalRetrievals - stats.restCount - stats.mcpCount;
    if (unattributed > 0) channels.push(['Unattributed', unattributed, colors.legacy]);
    ring('statistics-channel', channels, 'No retrievals recorded yet.');

    const ranked = stats.scopes.filter(scope => scope.retrievalCount > 0).slice(0, 10);
    chart('statistics-scopes', {
      type: 'bar',
      data: {
        labels: ranked.map(scope => shortScopeName(scope.scope)),
        datasets: [{ label: 'Retrievals', data: ranked.map(scope => scope.retrievalCount),
          backgroundColor: colors.rest, borderRadius: 4 }]
      },
      options: {
        indexAxis: 'y', plugins: {
          legend: { display: false },
          tooltip: { callbacks: { title: items => ranked[items[0].dataIndex].scope } }
        },
        scales: { x: countsAxis, y: { grid: { display: false }, ticks: {
          callback(index) {
            const label = this.getLabelForValue(index);
            return label.length > 24 ? label.slice(0, 23) + '…' : label;
          }
        } } },
        onClick: (_, elements) => {
          if (elements.length) openScope(ranked[elements[0].index].scope);
        }
      }
    }, ranked.length ? '' : 'No scopes have recorded retrievals yet.');

    get('statistics-scope-rows').replaceChildren(...stats.scopes.map(scope => {
      const row = el('tr');
      const cell = el('td');
      const link = el('button', 'statistics-link', scope.scope);
      link.type = 'button';
      link.onclick = () => openScope(scope.scope);
      cell.append(link);
      row.append(cell, el('td', '', scope.scopeKind));
      for (const field of ['retrievalCount', 'activeCount', 'totalCount', 'hitCount', 'abstentionCount', 'restCount', 'mcpCount']) {
        row.append(el('td', 'tabular', formatNumber(scope[field])));
      }
      row.append(el('td', '', scope.lastRetrievedAtUtc ? formatTime(scope.lastRetrievedAtUtc) : '—'));
      return row;
    }));
    get('statistics-table').hidden = !stats.scopes.length;
    get('statistics-no-scopes').hidden = Boolean(stats.scopes.length);
    get('statistics-cold-count').textContent = `${formatNumber(stats.neverRetrievedActiveCount)} active memories never retrieved`;
    memoryList('statistics-hot-memories', stats.hotMemories, true);
    memoryList('statistics-cold-memories', stats.coldMemories, false);
  }

  async function load() {
    controller?.abort();
    const current = new AbortController();
    controller = current;
    const status = get('statistics-status');
    status.hidden = false;
    status.textContent = 'Loading statistics…';
    const days = get('statistics-days').value;
    try {
      const stats = await request(`/api/memory/stats?days=${days}`, { signal: current.signal });
      if (current.signal.aborted) return;
      get('statistics-content').hidden = false;
      render(stats);
      status.hidden = true;
    } catch (error) {
      if (current.signal.aborted) return;
      get('statistics-content').hidden = true;
      status.textContent = `Failed to load statistics. ${error.message}`;
    }
  }

  get('statistics-days').onchange = load;
  get('statistics-refresh').onclick = load;
  return {
    load,
    hide() {
      controller?.abort();
      for (const instance of charts.values()) instance.destroy();
      charts.clear();
      view.querySelector('#statistics-content').hidden = true;
    }
  };
}
