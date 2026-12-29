const byId = id => document.getElementById(id);
const pageSize = 100;

export function createEntityTimings(headers)
{
    const search = byId('entitySearch');
    const type = byId('entityType');
    const sort = byId('entitySort');
    const pause = byId('pauseEntities');
    const status = byId('entityStatus');
    const rows = byId('entityRows');
    const columns = [...rows.closest('table').querySelectorAll('th')].map(th => th.textContent);
    const previous = byId('previousEntities');
    const next = byId('nextEntities');
    let visible = false;
    let paused = false;
    let offset = 0;
    let sample = null;
    let request = null;
    let monitorId = null;

    function render()
    {
        const query = search.value.trim().toLowerCase();
        const byIdOnly = /^\d+$/.test(query);
        const entities = sample?.entities ?? [];
        const filtered = entities.filter(row => {
            if (type.value && type.value !== row.type) { return false; }
            if (byIdOnly) { return row.id === Number(query); }
            return !query || row.type.toLowerCase().includes(query) || row.identifier.toLowerCase().includes(query);
        });
        const key = sort.value;
        const mean = row => row.calls ? row.totalMicroseconds / row.calls : 0;
        const value = key === 'mean' ? mean : row => row[key];
        const direction = key === 'id' ? 1 : -1;
        filtered.sort((a, b) => direction * (value(a) - value(b)) || a.id - b.id || a.creationIndex - b.creationIndex);

        if (offset >= filtered.length) { offset = 0; }
        const end = Math.min(offset + pageSize, filtered.length);
        previous.disabled = offset === 0;
        next.disabled = end === filtered.length;
        byId('entityCount').textContent = !sample ? '' : filtered.length
            ? (offset + 1) + '-' + end + ' of ' + filtered.length + ' entities'
            : entities.length ? 'No matching entities' : 'No entities in this sample';
        rows.replaceChildren(...filtered.slice(offset, end).map(row => {
            const tr = document.createElement('tr');
            tr.title = 'Creation index ' + row.creationIndex;
            const times = row.calls
                ? [(row.totalMicroseconds / 1000).toFixed(4), mean(row).toFixed(2), row.maxMicroseconds.toFixed(2)]
                : ['-', '-', '-'];
            for (const text of [row.id, row.type, row.identifier || '-', row.submarineId ?? '-', row.calls, ...times])
            {
                const cell = document.createElement('td');
                cell.dataset.label = columns[tr.cells.length];
                cell.textContent = text;
                tr.append(cell);
            }
            return tr;
        }));
    }

    function show(data)
    {
        sample = data;
        pause.disabled = !sample;
        pause.textContent = paused ? 'Resume live updates' : 'Pause live updates';
        const types = [...new Set(sample?.entities.map(row => row.type))].sort();
        const selected = type.value;
        if (selected && data && !types.includes(selected)) { types.push(selected); }
        if (type.options.length !== types.length + 1 || types.some((t, i) => type.options[i + 1].value !== t))
        {
            type.replaceChildren(new Option('All types', ''), ...types.map(t => new Option(t, t)));
            if (data) { type.value = selected; }
        }
        if (sample)
        {
            const updated = sample.entities.filter(row => row.calls > 0).length;
            status.textContent = (paused ? 'Paused' : 'Live') + ' | ' + new Date(sample.sampledAtUtc).toLocaleTimeString()
                + ' | ' + sample.sampleSeconds.toFixed(2) + ' s sample | ' + updated + ' of '
                + sample.entities.length + ' entities updated';
        }
        render();
    }

    function cancel()
    {
        request?.abort();
        request = null;
    }

    async function refresh()
    {
        if (!visible || paused || document.hidden || request) { return; }
        const controller = new AbortController();
        request = controller;
        const timeout = setTimeout(() => controller.abort(), 5000);
        try
        {
            const response = await fetch('/api/performance/entities', {
                headers: { ...headers(), 'X-Barotrauma-Panel': '1' }, cache: 'no-store', signal: controller.signal
            });
            if (!response.ok) { throw new Error('HTTP ' + response.status); }
            const data = response.status === 204 ? null : await response.json();
            if (request !== controller || (data && data.monitorId !== monitorId)) { return; }
            show(data);
            if (!data) { status.textContent = 'Waiting for a full sample...'; }
        }
        catch
        {
            if (request === controller) { status.textContent = 'Entity data unavailable. Retrying...'; }
        }
        finally
        {
            clearTimeout(timeout);
            if (request === controller) { request = null; }
        }
    }

    function goTo(start)
    {
        offset = start;
        rows.closest('.table-wrap').scrollTop = 0;
        render();
    }
    previous.addEventListener('click', () => goTo(offset - pageSize));
    next.addEventListener('click', () => goTo(offset + pageSize));
    search.addEventListener('input', () => goTo(0));
    type.addEventListener('change', () => goTo(0));
    sort.addEventListener('change', () => goTo(0));
    pause.addEventListener('click', () => {
        paused = !paused;
        cancel();
        show(sample);
        if (!paused) { refresh(); }
    });
    document.addEventListener('visibilitychange', () => document.hidden ? cancel() : refresh());

    return {
        refresh,
        setVisible(active, latest)
        {
            if (!active && !visible) { return; }
            if (!active || monitorId !== latest?.monitorId || !latest?.roundStarted)
            {
                cancel();
                paused = false;
                offset = 0;
                show(null);
                status.textContent = latest && !latest.roundStarted
                    ? 'Waiting for the next round.' : 'Waiting for a full sample...';
            }
            visible = active;
            monitorId = latest?.monitorId;
            if (latest?.roundStarted) { refresh(); }
        }
    };
}
