import { moduleNames, classifyTps, chartMetrics, combineChartMetrics, historySeconds, drawHistory } from './performance.js';
import { tokenEnabled, enableManagement, serverName as initialServerName } from './panel-config.js';
import { createServerManagement, isTokenRejected } from './management.js';
import { createEntityTimings } from './entities.js';

const byId = id => document.getElementById(id);
const tokenStorageKey = 'barotraumaPerformanceToken';
const cutoffStorageKey = 'barotraumaPerformanceClearedThrough';
const themeStorageKey = 'barotraumaMonitorTheme';
const themeMedia = window.matchMedia('(prefers-color-scheme: dark)');

let token = '';
let busy = false;
let authenticated = false;
let lastData = null;
let history = [];
let historyLoaded = false;
let clearedThrough = 0;
let exporting = false;
let recordingState = null;
let recordingRevision = 0;
let changingRecording = false;
let recordingError = '';
let preferredTheme = null;
let activeTheme = themeMedia.matches ? 'dark' : 'light';
const managementPanel = enableManagement ? createServerManagement(
    () => tokenEnabled ? token : null,
    () => {
        forget();
        message('Invalid access token. Please try again.', true);
    },
    updateNavStatus
) : null;
const entityPanel = createEntityTimings(() => performanceHeaders(token));

try
{
    clearedThrough = Number(sessionStorage.getItem(cutoffStorageKey)) || 0;
    if (tokenEnabled)
    {
        token = sessionStorage.getItem(tokenStorageKey) || '';
    }
    const storedTheme = localStorage.getItem(themeStorageKey);
    if (storedTheme === 'light' || storedTheme === 'dark')
    {
        preferredTheme = storedTheme;
        activeTheme = storedTheme;
    }
}
catch
{
    // Authentication and theme selection also work without browser storage.
}

function number(value, digits = 1)
{
    return Number.isFinite(value) ? value.toFixed(digits) : '-';
}

function duration(value)
{
    const seconds = Math.max(0, Math.floor(value));
    return Math.floor(seconds / 3600) + 'h '
        + Math.floor(seconds % 3600 / 60) + 'm '
        + seconds % 60 + 's';
}

function currentPage()
{
    const page = window.location.hash.slice(1);
    if (page === 'verbose-logging') { return page; }
    return enableManagement && ['server-management', 'mod-settings'].includes(page) ? page : 'dashboard';
}

function updatePage()
{
    const canViewPanel = !tokenEnabled || authenticated;
    const page = currentPage();
    byId('login').hidden = canViewPanel;
    byId('dashboard').hidden = !canViewPanel || page !== 'dashboard';
    byId('verboseLogging').hidden = !canViewPanel || page !== 'verbose-logging';
    entityPanel.setVisible(!byId('verboseLogging').hidden, lastData);
    byId('serverManagement').hidden = !canViewPanel || page !== 'server-management';
    byId('modSettings').hidden = !canViewPanel || page !== 'mod-settings';
    byId('pageTabs').hidden = !canViewPanel;
    byId('managementTab').hidden = byId('modSettingsTab').hidden = !enableManagement;
    byId('panelRefresh').hidden = !canViewPanel;
    byId('logout').hidden = !tokenEnabled || !authenticated;
    byId('shutdownServer').hidden = !canViewPanel || !enableManagement;
    managementPanel?.setPage(page, canViewPanel);
    updateNavStatus();

    document.title = !canViewPanel || page === 'server-management' ? 'Server Management'
        : page === 'verbose-logging' ? 'Verbose Logging'
        : page === 'mod-settings' ? 'Mod Settings' : 'Server Performance';

    for (const tab of byId('pageTabs').querySelectorAll('a'))
    {
        if (!byId('pageTabs').hidden && tab.hash === '#' + page)
        {
            tab.setAttribute('aria-current', 'page');
        }
        else
        {
            tab.removeAttribute('aria-current');
        }
    }
}

function applyTheme(theme, persist = false)
{
    activeTheme = theme;
    document.documentElement.dataset.theme = theme;
    const dark = theme === 'dark';
    byId('themeToggle').textContent = dark ? 'Light Mode' : 'Dark Mode';
    byId('themeToggle').setAttribute('aria-label', dark ? 'Switch to light mode' : 'Switch to dark mode');
    byId('themeToggle').setAttribute('aria-pressed', String(dark));

    if (persist)
    {
        preferredTheme = theme;
        try
        {
            localStorage.setItem(themeStorageKey, theme);
        }
        catch
        {
            // Keep the selected theme for the current page.
        }
    }
    if (lastData)
    {
        render(lastData);
    }
}

function updateNavStatus()
{
    const showManagement = !byId('serverManagement').hidden || !byId('modSettings').hidden ||
        (byId('login').hidden && managementPanel?.isShuttingDown());
    byId('managementStatus').hidden = !showManagement;
    byId('status').hidden = showManagement || !byId('status').textContent;
    byId('navStatus').hidden = byId('server').hidden && byId('status').hidden && byId('managementStatus').hidden;
}

function updateServerName(value)
{
    const label = byId('server');
    const name = value || 'Barotrauma server';
    if (label.textContent !== name)
    {
        label.textContent = name;
        label.title = name;
    }
    label.hidden = false;
}

function message(value, warning = false)
{
    byId('status').textContent = value;
    byId('status').classList.toggle('warning', warning);
    updateNavStatus();
}

const performanceChart = byId('performanceChart');
const selectChartData = byId('selectChartData');
const metricPicker = byId('chartMetrics');
const metricGroupList = byId('chartMetricGroups');
let chartAxes = [];
const chartRange = byId('chartRange');
const chartRangeValue = byId('chartRangeValue');
const metricGroups = new Map();
const metricInputs = [];
for (const [key, { label, unit }] of Object.entries(chartMetrics))
{
    if (!metricGroups.has(unit))
    {
        const group = document.createElement('fieldset');
        const heading = document.createElement('legend');
        const choices = document.createElement('div');
        heading.textContent = unit;
        choices.className = 'chart-metric-options';
        group.append(heading, choices);
        metricGroupList.append(group);
        metricGroups.set(unit, choices);
    }
    const checkbox = document.createElement('input');
    checkbox.type = 'checkbox';
    checkbox.value = key;
    checkbox.checked = key === 'update';
    const choice = document.createElement('label');
    choice.append(checkbox, label);
    metricGroups.get(unit).append(choice);
    metricInputs.push(checkbox);
}

function renderChart()
{
    byId('clearHistory').disabled = !history.length;
    byId('exportPerformance').disabled = exporting || !history.length;
    drawHistory(performanceChart, history, chartAxes, chartRange.valueAsNumber);
}

function updateChartRange()
{
    const rounded = Math.round(chartRange.valueAsNumber);
    const minutes = Math.floor(rounded / 60);
    const seconds = rounded % 60;
    const rangeLabel = minutes + (minutes === 1 ? ' minute' : ' minutes')
        + (seconds ? ' ' + seconds + (seconds === 1 ? ' second' : ' seconds') : '');
    chartRangeValue.textContent = minutes + ':' + String(seconds).padStart(2, '0');
    chartRange.setAttribute('aria-valuetext', rangeLabel);
    const chartLabel = chartAxes.length
        ? chartAxes.map(axis => axis.label + ', ' + axis.series.map(line => line.label).join(', ')).join('. ')
            + ' over the last ' + rangeLabel
        : 'No chart data selected';
    performanceChart.setAttribute('aria-label', chartLabel);
    renderChart();
}

function updateChartMetric()
{
    const selected = metricInputs.filter(input => input.checked).map(input => input.value);
    chartAxes = combineChartMetrics(selected, chartAxes);
    for (const [unit, choices] of metricGroups)
    {
        const axis = chartAxes.find(axis => axis.unit === unit);
        const group = choices.closest('fieldset');
        group.disabled = chartAxes.length === 2 && !axis;
        group.querySelector('legend').textContent = axis?.label ?? unit;
    }
    byId('chartMetricHint').textContent = chartAxes.length === 2
        ? 'Both axes are in use. Uncheck all metrics of one unit to choose another.'
        : 'Select up to two units. The first uses the left axis and the second uses the right.';
    byId('chartLegend').replaceChildren(...chartAxes.flatMap(axis => axis.series.map(line => {
        const label = document.createElement('li');
        label.dataset.color = line.color;
        if (line.dash?.length) { label.dataset.dash = line.dash[0] <= 2 ? 'dotted' : 'dashed'; }
        label.textContent = line.label;
        if (chartAxes.length === 2)
        {
            const side = document.createElement('span');
            side.className = 'detail';
            side.textContent = axis.label;
            label.append(side);
        }
        return label;
    })));
    updateChartRange();
}

function historyQuery()
{
    return clearedThrough ? '?after=' + clearedThrough : '';
}

function afterClear(sample)
{
    return !clearedThrough || Date.parse(sample.sampledAtUtc) > clearedThrough;
}

function addHistorySample(data)
{
    if (lastData && data.monitorId !== lastData.monitorId)
    {
        history = [];
        historyLoaded = false;
    }
    if (!afterClear(data)) { return; }
    if (clearedThrough && Date.parse(data.sampledAtUtc) - clearedThrough >= historySeconds * 1000)
    {
        clearedThrough = 0;
        try { sessionStorage.removeItem(cutoffStorageKey); } catch { }
    }
    // Keep checking continuity against the last poll even when Clear emptied the chart.
    if (lastData && data.monitorId === lastData.monitorId)
    {
        if (data.sampleSequence === lastData.sampleSequence) { return; }
        if (data.sampleSequence !== lastData.sampleSequence + 1) { historyLoaded = false; }
    }

    const update = data.modules.find(module => module.module === 'Update');
    history.push({
        ...data,
        averageUpdateMs: update?.averageMilliseconds
    });
    history = history.filter(sample => data.uptimeSeconds - sample.uptimeSeconds < historySeconds).slice(-historySeconds);
}

async function loadHistory(requestToken, signal)
{
    try
    {
        const response = await fetch('/api/performance/history' + historyQuery(), {
            headers: performanceHeaders(requestToken), cache: 'no-store', signal
        });
        if (!response.ok) { return; }
        const samples = await response.json();
        if (token !== requestToken || !lastData) { return; }
        // Respect a local Clear during the request and keep history on the same server
        // instance and snapshot as the cards, even if another sample arrived.
        const recovered = samples.filter(sample => sample.monitorId === lastData.monitorId
            && sample.sampleSequence <= lastData.sampleSequence && afterClear(sample));
        if (afterClear(lastData) && recovered.at(-1)?.sampleSequence !== lastData.sampleSequence) { return; }
        history = recovered;
        historyLoaded = true;
        renderGc();
        renderChart();
        renderModules();
    }
    catch
    {
        // Live samples are still available. Retry loading history on a later poll.
    }
}

function performanceHeaders(requestToken)
{
    return tokenEnabled ? { Authorization: 'Bearer ' + requestToken } : {};
}

function renderRecording()
{
    const toggle = byId('recordPerformance');
    if (!changingRecording) { toggle.checked = recordingState?.enabled ?? false; }
    toggle.disabled = !recordingState || changingRecording;
    byId('exportRecording').disabled = exporting || !recordingState?.hasArchive;
    const status = byId('recordingStatus');
    const text = recordingError || recordingState?.errorMessage || 'Saved every 5 minutes and at server shutdown.';
    if (status.textContent !== text) { status.textContent = text; }
}

async function setRecording(enabled)
{
    const requestToken = token;
    const revision = ++recordingRevision;
    changingRecording = true;
    recordingError = '';
    renderRecording();
    try
    {
        const response = await fetch('/api/performance/recording', {
            method: 'POST',
            headers: { ...performanceHeaders(requestToken), 'Content-Type': 'application/json', 'X-Barotrauma-Panel': '1' },
            body: JSON.stringify(enabled),
            signal: AbortSignal.timeout(7000)
        });
        if (!response.ok) { throw new Error('HTTP ' + response.status); }
        const state = await response.json();
        if (revision === recordingRevision) { recordingState = state; }
    }
    catch
    {
        if (revision === recordingRevision) { recordingError = 'Could not change full performance recording.'; }
    }
    finally
    {
        if (revision === recordingRevision)
        {
            changingRecording = false;
            renderRecording();
        }
    }
}

async function exportPerformance(fullRecording)
{
    const requestToken = token;
    exporting = true;
    byId('exportPerformance').disabled = true;
    renderRecording();
    try
    {
        const path = fullRecording ? '/api/performance/recording/export' : '/api/performance/export' + historyQuery();
        const response = await fetch(path, {
            headers: performanceHeaders(requestToken), cache: 'no-store',
            signal: fullRecording ? undefined : AbortSignal.timeout(7000)
        });
        if (!response.ok) { throw new Error('HTTP ' + response.status); }
        const contents = await response.blob();
        if (token !== requestToken) { return; }
        const url = URL.createObjectURL(contents);
        const link = document.createElement('a');
        link.href = url;
        const prefix = fullRecording ? 'performance-recording-' : 'performance-';
        link.download = prefix + new Date().toISOString().replace(/[:.]/g, '-') + '.csv';
        link.click();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    }
    catch
    {
        if (token === requestToken) { message('Could not export performance history. Try again.', true); }
    }
    finally
    {
        exporting = false;
        byId('exportPerformance').disabled = !history.length;
        renderRecording();
    }
}

function render(data)
{
    lastData = data;
    updateServerName(data.serverName);
    updatePage();

    const state = classifyTps(data.updatesPerSecond);
    const stateLabels = {
        normal: 'Normal',
        warning: 'Below 55 TPS',
        critical: 'Below 50 TPS',
        unavailable: 'Unavailable'
    };
    byId('ratePanel').dataset.state = state;
    byId('rateState').textContent = stateLabels[state];
    byId('rate').textContent = number(data.updatesPerSecond) + ' TPS';
    byId('rateDetail').textContent = 'Target ' + data.targetUpdateRate
        + ' TPS | Network TickRate ' + data.networkTickRate;

    const status = data.roundStatus ?? (data.roundStarted ? (data.paused ? 'paused' : 'running') : 'lobby');
    const roundLabels = { lobby: 'Waiting in lobby', starting: 'Starting round', loading: 'Loading', running: 'In progress', paused: 'Paused' };
    byId('round').textContent = roundLabels[status] ?? 'Unavailable';
    const roundDuration = byId('roundDuration');
    roundDuration.hidden = !data.roundStarted;
    roundDuration.textContent = data.roundStarted ? duration(data.roundSeconds) : '';

    byId('cpu').textContent = number(data.cpuPercent) + ' %';
    byId('cpuDetail').textContent = 'Using ' + number(data.cpuCores, 2) + ' cores';
    byId('memory').textContent = data.workingSetBytes === null
        ? 'Unavailable'
        : number(data.workingSetBytes / 1048576) + ' MiB';
    byId('heap').textContent = 'Managed heap ' + number(data.managedHeapBytes / 1048576) + ' MiB';
    byId('players').textContent = String(data.onlinePlayers);
    byId('uptime').textContent = duration(data.uptimeSeconds);
    const bandwidth = value => Number.isFinite(value) ? number(value / 1024, 2) + ' KiB/s' : 'Unavailable';
    byId('upload').textContent = 'Upload ' + bandwidth(data.uploadBytesPerSecond);
    byId('download').textContent = 'Download ' + bandwidth(data.downloadBytesPerSecond);
    renderGc();
    renderRecording();
    renderChart();
    renderModules();
}

function renderGc()
{
    const latest = history.at(-1);
    const pauses = history.map(sample => sample.gcPauseMilliseconds).filter(Number.isFinite);
    const lastGc = history.findLast(sample => Number.isFinite(sample.latestGcLongestPauseMilliseconds));
    const ms = value => Number.isFinite(value) ? number(value, 2) + ' ms' : '-';
    byId('gcWindow').textContent = !historyLoaded && latest ? 'Recovering history...'
        : clearedThrough ? 'Since Clear' : 'Last 5 min';
    byId('gcPause').textContent = ms(latest?.gcPauseMilliseconds);
    byId('gcRatio').textContent = latest
        ? number(latest.gcPausePercent, 2) + '% of ' + number(latest.sampleSeconds, 2) + ' s' : '-';
    byId('allocation').textContent = latest
        ? 'Allocation ~' + number(latest.allocatedBytesPerSecond / 1048576, 2) + ' MiB/s' : '-';
    byId('gcPeak').textContent = pauses.length ? ms(Math.max(...pauses)) : '-';
    byId('gcMean').textContent = pauses.length ? ms(pauses.reduce((sum, value) => sum + value, 0) / pauses.length) : '-';
    byId('gcLast').textContent = ms(lastGc?.latestGcLongestPauseMilliseconds);
    byId('gcAge').textContent = lastGc
        ? 'Observed ' + Math.floor(latest.uptimeSeconds - lastGc.uptimeSeconds) + ' s ago' : 'No GC observed';
    for (const generation of [0, 1, 2])
    {
        byId('gcRate' + generation).textContent = number(latest?.gcCollectionsPerSecond?.[generation], 2);
        byId('gcTotal' + generation).textContent = lastData.gcCollections[generation];
    }
}

function renderModules()
{
    // Until the cutoff leaves the five-minute window, use only this tab's samples.
    const totals = new Map();
    if (clearedThrough)
    {
        for (const sample of history)
        {
            for (const timing of sample.modules)
            {
                const total = totals.get(timing.module) ?? { spike: 0, sum: 0, count: 0 };
                total.spike = Math.max(total.spike, timing.maxMilliseconds);
                total.sum += timing.averageMilliseconds * timing.samples;
                total.count += timing.samples;
                totals.set(timing.module, total);
            }
        }
    }
    const rows = [];
    for (const [key, label] of Object.entries(moduleNames))
    {
        const rolling = lastData?.moduleTimings5m?.[key];
        const total = totals.get(key);
        const row = document.createElement('tr');
        const name = document.createElement('td');
        const moduleLabel = document.createElement('span');
        moduleLabel.className = 'module-label';
        if (key === 'Update')
        {
            row.className = 'total-row';
        }
        const text = document.createElement('span');
        text.textContent = label;
        moduleLabel.append(text);
        name.append(moduleLabel);
        row.append(name);

        for (const value of [
            number(clearedThrough ? total?.spike : rolling?.spikeMilliseconds, 3),
            number(clearedThrough ? total?.sum / total?.count : rolling?.meanMilliseconds, 3)
        ])
        {
            const cell = document.createElement('td');
            cell.textContent = value;
            row.append(cell);
        }
        rows.push(row);
    }
    byId('modules').replaceChildren(...rows);
}

function forget()
{
    token = '';
    byId('freshness').hidden = true;
    authenticated = false;
    lastData = null;
    history = [];
    historyLoaded = false;
    recordingState = null;
    recordingRevision++;
    changingRecording = false;
    recordingError = '';
    renderRecording();
    try
    {
        sessionStorage.removeItem(tokenStorageKey);
    }
    catch
    {
        // Clearing the in-memory token still logs out this page.
    }
    byId('token').value = '';
    updatePage();
}

async function poll()
{
    if (busy || (tokenEnabled && !token))
    {
        return;
    }

    busy = true;
    const requestToken = token;
    const revision = recordingRevision;
    const readRecordingState = !changingRecording;
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 5000);
    try
    {
        const response = await fetch('/api/performance', {
            headers: performanceHeaders(requestToken),
            cache: 'no-store',
            signal: controller.signal
        });
        if (token !== requestToken)
        {
            return;
        }
        if (tokenEnabled && isTokenRejected(response))
        {
            forget();
            message('Invalid access token. Please try again.', true);
            return;
        }
        if (response.status === 503)
        {
            byId('freshness').hidden = true;
            message('Waiting for a server sample. Retrying automatically.', true);
            return;
        }
        if (!response.ok)
        {
            throw new Error('HTTP ' + response.status);
        }

        const data = await response.json();
        if (token !== requestToken)
        {
            return;
        }
        const recordingHeader = response.headers.get('X-Barotrauma-Recording');
        if (recordingHeader && readRecordingState && revision === recordingRevision)
        {
            recordingState = JSON.parse(recordingHeader);
        }
        if (tokenEnabled)
        {
            authenticated = true;
            try
            {
                sessionStorage.setItem(tokenStorageKey, requestToken);
            }
            catch
            {
                // Keep the current login when browser storage is unavailable.
            }
        }
        addHistorySample(data);
        byId('freshness').hidden = true;
        render(data);
        message('Connected');
        if (!historyLoaded) { await loadHistory(requestToken, controller.signal); }
    }
    catch
    {
        if (token === requestToken)
        {
            byId('freshness').hidden = false;
            message(byId('login').hidden ? 'Disconnected' : 'Connection interrupted. Retrying.', true);
        }
    }
    finally
    {
        clearTimeout(timeout);
        busy = false;
    }
}

if (tokenEnabled)
{
    byId('form').addEventListener('submit', event => {
        event.preventDefault();
        token = byId('token').value.trim();
        message('Connecting...');
        poll();
    });
    byId('logout').addEventListener('click', async () => {
        const button = byId('logout');
        button.disabled = true;
        await managementPanel?.finishEdits();
        forget();
        button.disabled = false;
        message('Logged out.');
    });
}
byId('themeToggle').addEventListener('click', () => {
    applyTheme(activeTheme === 'dark' ? 'light' : 'dark', true);
});
byId('panelRefresh').addEventListener('click', () => {
    if (['server-management', 'mod-settings'].includes(currentPage())) { managementPanel?.refresh(); }
    else
    {
        if (managementPanel?.isShuttingDown()) { managementPanel.refresh(); }
        if (currentPage() === 'verbose-logging') { entityPanel.refresh(); }
        poll();
    }
});
byId('clearHistory').addEventListener('click', () => {
    clearedThrough = Date.parse(history.at(-1).sampledAtUtc);
    try { sessionStorage.setItem(cutoffStorageKey, String(clearedThrough)); } catch { }
    history = [];
    renderGc();
    renderChart();
    renderModules();
});
selectChartData.addEventListener('click', () => {
    metricPicker.hidden = !metricPicker.hidden;
    selectChartData.setAttribute('aria-expanded', String(!metricPicker.hidden));
});
metricGroupList.addEventListener('change', updateChartMetric);
chartRange.addEventListener('input', updateChartRange);
byId('recordPerformance').addEventListener('change', event => setRecording(event.target.checked));
byId('exportPerformance').addEventListener('click', () => exportPerformance(false));
byId('exportRecording').addEventListener('click', () => exportPerformance(true));
new ResizeObserver(renderChart).observe(performanceChart);
window.addEventListener('hashchange', () => {
    updatePage();
    window.scrollTo(0, 0);
});
themeMedia.addEventListener('change', event => {
    if (!preferredTheme)
    {
        applyTheme(event.matches ? 'dark' : 'light');
    }
});

updateServerName(initialServerName);
applyTheme(activeTheme);
updateChartMetric();
updatePage();
setInterval(poll, 1000);
if (!tokenEnabled)
{
    poll();
}
else if (token)
{
    message('Reconnecting...');
    poll();
}
