export const moduleNames = Object.freeze({
    Update: 'Total update',
    GameSession: 'Game session',
    Level: 'Level',
    Characters: 'Characters',
    StatusEffects: 'Status effects',
    MapEntities: 'Map entities',
    AnimationAndRagdolls: 'Animation and ragdolls',
    Submarines: 'Submarines',
    Physics: 'Physics',
    Networking: 'Server and network',
    Items: 'Items including power',
    Power: 'Power total',
    PowerTopology: 'Power grid topology',
    PowerDistribution: 'Power distribution',
    ItemConditions: 'Pending item conditions',
    ItemSchedule: 'Item scheduling and updates',
    NetworkSend: 'Network send phase'
});

export const historySeconds = 300;
export const chartMetrics = {
    update: { label: 'Update time', unit: 'ms', series: [
        { key: 'averageUpdateMs', label: 'Update time', color: 'primary' }
    ] },
    tps: { label: 'Simulation TPS', unit: 'TPS', series: [
        { key: 'updatesPerSecond', label: 'Simulation TPS', color: 'primary' },
        { key: 'targetUpdateRate', label: 'Target TPS', color: 'mean', dash: [5, 4] }
    ] },
    cpu: { label: 'CPU usage', unit: '%', series: [{ key: 'cpuPercent', label: 'Process CPU', color: 'primary' }] },
    memory: { label: 'Process memory', unit: 'MiB', series: [{ key: 'workingSetBytes', label: 'Working set', color: 'primary', divisor: 1048576 }] },
    heap: { label: 'Managed heap', unit: 'MiB', series: [{ key: 'managedHeapBytes', label: 'Managed heap', color: 'mean', divisor: 1048576 }] },
    upload: { label: 'Upload', unit: 'KiB/s', series: [{ key: 'uploadBytesPerSecond', label: 'Upload', color: 'primary', divisor: 1024 }] },
    download: { label: 'Download', unit: 'KiB/s', series: [{ key: 'downloadBytesPerSecond', label: 'Download', color: 'mean', divisor: 1024 }] },
    gcPause: { label: 'GC pause total', unit: 'ms/sample', series: [{ key: 'gcPauseMilliseconds', label: 'GC pause per sample', color: 'primary' }] },
    gcRatio: { label: 'GC pause ratio', unit: '%', series: [{ key: 'gcPausePercent', label: 'GC pause ratio', color: 'mean' }] },
    allocation: { label: 'Allocation rate', unit: 'MiB/s', series: [{ key: 'allocatedBytesPerSecond', label: 'Allocation rate', color: 'primary', divisor: 1048576 }] }
};

for (const generation of [0, 1, 2])
{
    const label = 'GC generation ' + generation;
    chartMetrics['gc' + generation] = { label, unit: 'GC/s', series: [
        {
            read: sample => sample.gcCollectionsPerSecond?.[generation],
            label,
            color: 'series-' + (generation + 1),
            // Older generations often share a point with younger ones.
            dash: [[], [8, 5], [2, 5]][generation]
        }
    ] };
}

for (const [module, label] of Object.entries(moduleNames))
{
    if (module === 'Update') { continue; }
    const timing = sample => sample.modules?.find(entry => entry.module === module);
    chartMetrics['module:' + module] = { label, unit: 'ms', series: [
        { read: sample => timing(sample)?.averageMilliseconds, label, color: 'primary' }
    ] };
}

export function combineChartMetrics(selected, previousAxes)
{
    // Keep each unit on its current side when a metric earlier in the picker is added.
    const groups = new Map(previousAxes.map(axis => [axis.unit, []]));
    for (const key of selected)
    {
        const { unit, series } = chartMetrics[key];
        if (!groups.has(unit)) { groups.set(unit, []); }
        groups.get(unit).push(...series);
    }
    let colorIndex = 0;
    return [...groups].filter(([, lines]) => lines.length).map(([unit, lines], index) => ({
        unit,
        label: (index === 0 ? 'Left' : 'Right') + ' (' + unit + ')',
        series: selected.length === 1 ? lines : lines.map(line => ({
            ...line, color: 'series-' + (++colorIndex)
        }))
    }));
}

const tickCount = 4;

function seriesValue(sample, series)
{
    const raw = series.read ? series.read(sample) : sample[series.key];
    return Number.isFinite(raw) ? raw / (series.divisor ?? 1) : null;
}

function axisScale(axis, samples)
{
    let maximum = null;
    for (const line of axis.series)
    {
        for (const sample of samples)
        {
            const value = seriesValue(sample, line);
            if (value !== null) { maximum = Math.max(maximum ?? 0, value); }
        }
    }
    if (maximum === null) { return null; }

    // Use the same number of grid lines, but choose a readable step for each axis.
    const target = (maximum || 1) / tickCount;
    const magnitude = 10 ** Math.floor(Math.log10(target));
    const multiple = [1, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10].find(n => n * magnitude >= target);
    const step = (multiple ?? 10) * magnitude;
    const labels = Array.from({ length: tickCount + 1 }, (_, i) => String(Number((i * step).toPrecision(5))));
    return { limit: step * tickCount, labels };
}

export function classifyTps(value)
{
    if (!Number.isFinite(value))
    {
        return 'unavailable';
    }
    if (value < 50)
    {
        return 'critical';
    }
    if (value < 55)
    {
        return 'warning';
    }
    return 'normal';
}

export function drawHistory(canvas, samples, axes, chartWindowSeconds)
{
    const width = canvas.clientWidth;
    const height = canvas.clientHeight;
    if (!width || !height) { return; }
    const ratio = window.devicePixelRatio || 1;
    const pixelWidth = Math.round(width * ratio);
    const pixelHeight = Math.round(height * ratio);
    if (canvas.width !== pixelWidth || canvas.height !== pixelHeight)
    {
        canvas.width = pixelWidth;
        canvas.height = pixelHeight;
    }

    const context = canvas.getContext('2d');
    context.setTransform(ratio, 0, 0, ratio, 0, 0);
    context.clearRect(0, 0, width, height);
    const styles = getComputedStyle(canvas);
    const color = name => styles.getPropertyValue('--' + name).trim();
    context.font = '12px Arial, sans-serif';
    context.fillStyle = color('muted');
    if (!axes.length)
    {
        context.textAlign = 'center';
        context.fillText('Select data to show on the chart', width / 2, height / 2);
        return;
    }
    const end = samples.at(-1)?.uptimeSeconds ?? 0;
    const visibleSamples = samples.filter(sample => sample.uptimeSeconds >= end - chartWindowSeconds);
    const scales = axes.map(axis => axisScale(axis, visibleSamples));
    if (!scales.some(Boolean))
    {
        context.textAlign = 'center';
        context.fillText('Waiting for samples', width / 2, height / 2);
        return;
    }
    const margin = scale => Math.min(width / 5, Math.max(32,
        ...(scale?.labels ?? []).map(label => Math.ceil(context.measureText(label).width) + 10)));
    const left = margin(scales[0]);
    const right = width - (axes.length === 2 ? margin(scales[1]) : 16);
    const top = 32;
    const bottom = height - 26;
    const x = time => right - (end - time) / chartWindowSeconds * (right - left);
    const y = fraction => bottom - fraction * (bottom - top);

    context.lineWidth = 1;
    context.setLineDash([]);
    context.strokeStyle = color('chart-track');
    for (let tick = 0; tick <= tickCount; tick++)
    {
        const row = y(tick / tickCount);
        context.beginPath();
        context.moveTo(left, row);
        context.lineTo(right, row);
        context.stroke();
    }
    axes.forEach((axis, index) => {
        const scale = scales[index];
        const onLeft = index === 0;
        context.fillStyle = scale ? color(axis.series[0].color) : color('muted');
        context.textAlign = onLeft ? 'left' : 'right';
        context.fillText(axis.unit + (scale ? '' : ' (no data)'), onLeft ? 0 : width, 13, width / 2 - 4);
        if (!scale) { return; }
        context.textAlign = onLeft ? 'right' : 'left';
        scale.labels.forEach((label, tick) => {
            context.fillText(label, onLeft ? left - 8 : right + 8, y(tick / tickCount) + 4,
                (onLeft ? left : width - right) - 9);
        });
    });
    context.fillStyle = color('muted');
    context.textAlign = 'center';
    const intervals = width < 420 ? [1, 0.5, 0] : [1, 0.75, 0.5, 0.25, 0];
    for (const fraction of intervals)
    {
        const offset = fraction * chartWindowSeconds;
        const roundedOffset = Math.round(offset);
        const minutes = Math.floor(roundedOffset / 60);
        const seconds = roundedOffset % 60;
        const elapsed = [minutes ? minutes + 'm' : '', seconds ? seconds + 's' : ''].filter(Boolean).join(' ');
        const label = offset === 0 ? 'Now' : elapsed + ' ago';
        const halfWidth = context.measureText(label).width / 2;
        context.fillText(label, Math.max(halfWidth, Math.min(width - halfWidth, x(end - offset))), height - 5);
    }

    context.save();
    context.beginPath();
    context.rect(left - 3, top - 3, right - left + 6, bottom - top + 6);
    context.clip();
    context.lineWidth = 2;
    axes.forEach((axis, index) => {
        const scale = scales[index];
        if (!scale) { return; }
        for (const series of axis.series)
        {
            drawSeries(series, scale.limit);
        }
    });
    context.restore();

    function drawSeries(series, limit)
    {
        const { color: seriesColor, dash = [] } = series;
        let point = null;
        let isolated = false;
        context.beginPath();
        context.strokeStyle = color(seriesColor);
        context.fillStyle = color(seriesColor);
        context.setLineDash(dash);
        for (const sample of visibleSamples)
        {
            const value = seriesValue(sample, series);
            if (value === null) { continue; }
            const next = { x: x(sample.uptimeSeconds), y: y(value / limit), sample };
            const gap = !point || sample.sampleSequence !== point.sample.sampleSequence + 1
                || sample.uptimeSeconds - point.sample.uptimeSeconds > 3;
            if (gap)
            {
                if (isolated) { context.fillRect(point.x - 2, point.y - 2, 4, 4); }
                context.moveTo(next.x, next.y);
            }
            else { context.lineTo(next.x, next.y); }
            isolated = gap;
            point = next;
        }
        context.stroke();
        if (point)
        {
            context.beginPath();
            context.arc(point.x, point.y, 3, 0, 2 * Math.PI);
            context.fill();
        }
    }
}
