// Page behaviour. Each block runs only on the page that has its elements.
const $ = (selector, root = document) => root.querySelector(selector);
const $$ = (selector, root = document) => [...root.querySelectorAll(selector)];

function el(tag, props = {}, ...children) {
    const node = Object.assign(document.createElement(tag), props);
    node.append(...children);
    return node;
}

function svgEl(tag, attributes = {}, text) {
    const node = document.createElementNS('http://www.w3.org/2000/svg', tag);
    for (const [name, value] of Object.entries(attributes)) node.setAttribute(name, value);
    if (text !== undefined) node.textContent = text;
    return node;
}

/* Saved comparisons, kept in this browser */
const presets = {
    key: 'f1compare.presets',
    read() {
        try {
            const list = JSON.parse(localStorage.getItem(this.key));
            return Array.isArray(list) ? list.filter(p => typeof p?.url === 'string' && p.url.startsWith('/compare?')) : [];
        } catch { return []; }
    },
    write(list) {
        try { localStorage.setItem(this.key, JSON.stringify(list)); return true; } catch { return false; }
    }
};

const saved = $('#saved');
if (saved) {
    const draw = () => {
        const list = presets.read();
        saved.hidden = list.length === 0;
        $('ul', saved).replaceChildren(...list.map(p => {
            const remove = el('button', { type: 'button', className: 'quiet', textContent: 'Remove' });
            remove.setAttribute('aria-label', `Remove ${p.name}`);
            remove.onclick = () => { presets.write(presets.read().filter(x => x.url !== p.url)); draw(); };
            return el('li', {}, el('a', { href: p.url, textContent: p.name }), remove);
        }));
    };
    draw();
}

const save = $('#save');
if (save) {
    const url = location.pathname + location.search;
    const draw = () => { save.textContent = presets.read().some(p => p.url === url) ? 'Saved. Remove it?' : 'Save comparison'; };
    save.onclick = () => {
        const list = presets.read();
        const without = list.filter(p => p.url !== url);
        const next = without.length < list.length ? without : [{ name: save.dataset.title, url }, ...list];
        if (presets.write(next)) draw();
        else save.textContent = 'This browser blocks saving';
    };
    draw();
}

/* Track gallery */
const tracks = $('#tracks');
if (tracks) {
    const items = $$('li', tracks);
    const search = $('#track-search'), sort = $('#track-sort'), current = $('#track-current');
    const latest = Math.max(...items.map(i => +i.dataset.recent));
    const plain = text => text.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();
    const byName = (a, b) => a.dataset.name.localeCompare(b.dataset.name);
    const orders = {
        name: byName,
        races: (a, b) => b.dataset.races - a.dataset.races || byName(a, b),
        recent: (a, b) => b.dataset.recent - a.dataset.recent || byName(a, b)
    };
    const draw = () => {
        const words = plain(search.value).split(/\s+/).filter(Boolean);
        for (const i of items) i.hidden = !words.every(w => plain(i.dataset.find).includes(w)) || (current.checked && +i.dataset.recent !== latest);
        tracks.append(...items.sort(orders[sort.value]));
        $('#no-tracks').hidden = items.some(i => !i.hidden);
    };
    for (const control of [search, sort, current]) control.addEventListener('input', draw);
    draw();
}

/* Race picker */
const eras = $('#eras');
if (eras) {
    const draw = () => {
        const era = $(':checked', eras).value;
        for (const g of $$('.era-map g')) g.toggleAttribute('hidden', g.dataset.era !== era);
        for (const row of $$('.races li')) row.classList.toggle('other', row.dataset.era !== era);
        $('#era-key').style.visibility = $(`.era-map g[data-era="${era}"] .changed`) ? 'visible' : 'hidden';
    };
    eras.addEventListener('change', draw);
    draw();
    // Rows are only dimmed once someone picks an era.
    for (const row of $$('.races li')) row.classList.remove('other');
}

const pick = $('#pick');
if (pick) {
    const boxes = $$('input[type=checkbox]', pick), max = +pick.dataset.max;
    const draw = () => {
        const count = boxes.filter(b => b.checked).length;
        for (const b of boxes) b.disabled = count >= max && !b.checked;
        $('#pick-count').textContent = count === 0 ? 'No races chosen' : `${count} ${count === 1 ? 'race' : 'races'} chosen${count >= max ? ', the most you can compare' : ''}`;
        $('[type=submit]', pick).disabled = count === 0;
    };
    pick.addEventListener('change', draw);
    $('#pick-clear').onclick = () => { for (const b of boxes) b.checked = false; draw(); };
    pick.addEventListener('submit', e => {
        e.preventDefault();
        const years = boxes.filter(b => b.checked).map(b => b.value).reverse().join(',');
        location.href = `/compare?track=${encodeURIComponent(pick.elements.track.value)}&years=${years}`;
    });
    // Restores the right state after Back, when the browser refills the boxes.
    addEventListener('pageshow', draw);
    draw();
}

/* Download progress */
const download = $('#download');
if (download) {
    const source = new EventSource(download.dataset.url);
    let failed = false;
    const fail = message => {
        const box = $('#download-error');
        box.hidden = false;
        const retry = el('button', { type: 'button', textContent: 'Try again' });
        retry.onclick = () => location.reload();
        box.replaceChildren(message + ' ', retry);
    };
    source.addEventListener('progress', e => {
        const p = JSON.parse(e.data);
        const row = $(`[data-race="${p.raceId}"]`, download);
        if (!row) return;
        $('progress', row).value = p.percent;
        $('span', row).textContent = p.message;
        if (p.state === 3) { failed = true; fail('Some races could not be downloaded.'); }
    });
    source.addEventListener('complete', () => {
        source.close();
        if (!failed) location.reload();
    });
    source.onerror = () => { source.close(); fail('The connection to the server was lost.'); };
}

/* Comparison charts */
const time = ms => {
    const s = Math.abs(ms) / 1000, m = Math.floor(s / 60);
    return m ? `${m}:${(s - m * 60).toFixed(3).padStart(6, '0')}` : s.toFixed(3);
};
const shortTime = ms => {
    const s = Math.round(ms / 100) / 10, m = Math.floor(s / 60), rest = +(s - m * 60).toFixed(1);
    return `${m}:${String(Math.floor(rest)).padStart(2, '0')}${rest % 1 ? '.' + Math.round(rest % 1 * 10) : ''}`;
};

function ticks(low, high, count) {
    const raw = (high - low) / count, power = 10 ** Math.floor(Math.log10(raw));
    const step = [1, 2, 2.5, 5, 10].map(f => f * power).find(s => s >= raw);
    const out = [];
    for (let v = Math.ceil(low / step) * step; v <= high + step / 1e6; v += step) out.push(Math.round(v * 1e6) / 1e6);
    return out;
}

// series: [{ name, color, points: [{ x, y, hollow }] }]. Lines break wherever a lap is missing.
function lineChart(host, { series, formatY, formatValue, zero, bands = [], yLabel }) {
    const all = series.flatMap(s => s.points);
    if (all.length === 0) { host.replaceChildren(el('p', { className: 'note', textContent: 'No laps to show.' })); return; }
    const width = host.clientWidth, height = Math.max(300, Math.min(440, width * .48));
    const left = 62, right = 64, top = 26, bottom = 34;
    const maxX = Math.max(...all.map(p => p.x));
    let low = Math.min(...all.map(p => p.y)), high = Math.max(...all.map(p => p.y));
    if (zero) { low = Math.min(low, 0); high = Math.max(high, 0); }
    const pad = (high - low || 1) * .05;
    low -= pad; high += pad;
    const X = x => left + (x - 1) / Math.max(1, maxX - 1) * (width - left - right);
    const Y = y => top + (high - y) / (high - low) * (height - top - bottom);

    const svg = svgEl('svg', { viewBox: `0 0 ${width} ${height}`, height, tabindex: 0, role: 'img', 'aria-label': `${yLabel} by lap. Use the arrow keys to read each lap.` });
    for (const b of bands) svg.append(svgEl('rect', { class: 'caution', x: X(b.from - .5), y: top, width: Math.max(2, X(b.to + .5) - X(b.from - .5)), height: height - top - bottom }));
    for (const t of ticks(low, high, 5)) {
        svg.append(svgEl('line', { class: zero && t === 0 ? 'zero' : 'grid', x1: left, x2: width - right, y1: Y(t), y2: Y(t) }));
        svg.append(svgEl('text', { x: left - 8, y: Y(t) + 4, 'text-anchor': 'end' }, formatY(t)));
    }
    svg.append(svgEl('text', { x: 0, y: 12 }, yLabel));
    for (const t of ticks(1, maxX, Math.min(8, width / 90)).filter(Number.isInteger)) svg.append(svgEl('text', { x: X(t), y: height - 12, 'text-anchor': 'middle' }, `Lap ${t}`));

    for (const s of series) {
        let d = '', previous;
        for (const p of s.points) {
            if (p.hollow) { previous = undefined; continue; }
            d += `${previous === p.x - 1 ? 'L' : 'M'}${X(p.x).toFixed(1)} ${Y(p.y).toFixed(1)}`;
            previous = p.x;
        }
        svg.append(svgEl('path', { d, fill: 'none', stroke: s.color, 'stroke-width': 2, 'stroke-linejoin': 'round', 'stroke-linecap': 'round' }));
        for (const p of s.points.filter(p => p.hollow)) svg.append(svgEl('circle', { cx: X(p.x), cy: Y(p.y), r: 3.5, fill: 'var(--bg)', stroke: s.color, 'stroke-width': 1.5 }));
    }

    // Labels at the line ends, nudged apart.
    const ends = series.filter(s => s.points.length).map(s => ({ s, p: s.points.at(-1) })).map(e => ({ ...e, y: Y(e.p.y) })).sort((a, b) => a.y - b.y);
    for (let i = 1; i < ends.length; i++) ends[i].y = Math.max(ends[i].y, ends[i - 1].y + 15);
    const overflow = ends.length ? ends.at(-1).y - (height - bottom) : 0;
    for (const e of ends) svg.append(svgEl('text', { class: 'end', x: width - right + 8, y: e.y + 4 - Math.max(0, overflow) }, e.s.short ?? e.s.name));

    const cursor = svgEl('line', { class: 'cursor', y1: top, y2: height - bottom, visibility: 'hidden' });
    svg.append(cursor);
    const tip = el('div', { className: 'tip', hidden: true });
    const byLap = series.map(s => new Map(s.points.map(p => [p.x, p])));
    let lap = 0;
    const show = next => {
        lap = Math.max(1, Math.min(maxX, next));
        const rows = series.map((s, i) => [s, byLap[i].get(lap)]).filter(([, p]) => p);
        cursor.setAttribute('x1', X(lap)); cursor.setAttribute('x2', X(lap)); cursor.setAttribute('visibility', 'visible');
        tip.replaceChildren(el('b', { textContent: `Lap ${lap}` }), ...rows.map(([s, p]) => {
            const key = el('i');
            key.style.setProperty('--c', s.color);
            return el('div', {}, key, el('b', { textContent: formatValue(p.y) }), el('span', { textContent: s.name + (p.note ? `, ${p.note}` : '') }));
        }));
        tip.hidden = false;
        tip.style.left = `${X(lap) > width / 2 ? Math.max(0, X(lap) - tip.offsetWidth - 14) : X(lap) + 14}px`;
    };
    const hide = () => { tip.hidden = true; cursor.setAttribute('visibility', 'hidden'); };
    svg.addEventListener('pointermove', e => show(Math.round((e.clientX - svg.getBoundingClientRect().left - left) / (width - left - right) * (maxX - 1)) + 1));
    svg.addEventListener('pointerdown', e => show(Math.round((e.clientX - svg.getBoundingClientRect().left - left) / (width - left - right) * (maxX - 1)) + 1));
    svg.addEventListener('pointerleave', hide);
    svg.addEventListener('blur', hide);
    svg.addEventListener('keydown', e => {
        const move = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
        if (move) { e.preventDefault(); show(lap + move); }
    });

    const legend = el('ul', { className: 'legend' }, ...series.map(s => {
        const dot = el('i', { className: 'dot' });
        dot.style.setProperty('--c', s.color);
        return el('li', {}, dot, s.name);
    }));
    host.replaceChildren(...(series.length > 1 ? [legend] : []), svg, tip);
}

const data = $('#comparison');
if (data) {
    const { races } = JSON.parse(data.textContent);
    const color = i => `var(--s${i + 1})`;

    for (const input of $$('#finish-scale input')) input.onchange = () => { $('.finishes').dataset.scale = input.value; };
    $('.finishes').dataset.scale = $('#finish-scale :checked').value;

    if ($('#trace')) {
        const mode = $('#trace-mode'), ref = $('#trace-ref'), note = $('#trace-note');
        const lines = () => mode.value === 'winners'
            ? races.map((r, i) => ({ key: r.token, name: `${r.label} ${r.traces[0]?.name ?? ''}`, short: r.label, color: color(i), sum: r.traces[0]?.cumulativeMs })).filter(l => l.sum?.length)
            : races.find(r => r.token === mode.value).traces.map((t, i) => ({ key: t.driverId, name: t.name, short: t.code, color: color(i), sum: t.cumulativeMs })).filter(l => l.sum.length);

        const draw = () => {
            const list = lines(), base = list.find(l => l.key === ref.value) ?? list[0];
            const race = races.find(r => r.token === mode.value);
            note.textContent = race
                ? 'Lines above zero are ahead of the reference car. Shaded laps were slowed or stopped.'
                : 'Elapsed race time of each winner. Lines above zero are ahead of the reference race at that lap. Time stopped under red flags is left out.';
            lineChart($('#trace'), {
                zero: true,
                yLabel: 'Seconds ahead or behind',
                series: list.map(l => ({ ...l, points: l.sum.slice(0, base.sum.length).map((ms, i) => ({ x: i + 1, y: (base.sum[i] - ms) / 1000 })) })),
                bands: race ? race.neutralisations.map(n => ({ from: n.startLap, to: n.endLap })) : [],
                formatY: v => v > 0 ? `+${v}` : String(v).replace('-', '−'),
                formatValue: v => v === 0 ? '0.000' : `${v > 0 ? '+' : '−'}${time(v * 1000)}`
            });
        };
        const fill = () => {
            ref.replaceChildren(...lines().map(l => el('option', { value: l.key, textContent: l.name })));
            draw();
        };
        mode.onchange = fill;
        ref.onchange = draw;
        fill();

        const everything = $('#pace-all');
        const paceDraw = () => {
            const who = $('#pace-who :checked').value;
            const why = flags => flags & 8 ? 'slowed lap' : flags & 6 ? 'pit lap' : flags & 1 ? 'opening lap' : '';
            // A red-flag lap can last half an hour and would flatten everything else. It stays in the table.
            const limit = 2 * Math.max(...races.flatMap(r => r[who].filter(l => !l.flags).map(l => l.ms)));
            $('#pace-note').hidden = !everything.checked || !races.some(r => r[who].some(l => l.ms > limit));
            lineChart($('#pace'), {
                yLabel: 'Lap time',
                series: races.map((r, i) => ({
                    name: who === 'winnerPace' ? `${r.label} ${r.finishers[0].name}` : r.label, short: r.label, color: color(i),
                    points: r[who].filter(l => !l.flags || (everything.checked && l.ms <= limit)).map(l => ({ x: l.lap, y: l.ms, hollow: l.flags > 0, note: why(l.flags) }))
                })).filter(s => s.points.length),
                formatY: shortTime,
                formatValue: time
            });
            const laps = Math.max(...races.map(r => r[who].length));
            const cell = (r, lap) => {
                const l = r[who].find(x => x.lap === lap);
                return el('td', { textContent: l ? time(l.ms) + (l.flags ? ` (${why(l.flags)})` : '') : '' });
            };
            $('#pace-table').replaceChildren(el('table', {},
                el('thead', {}, el('tr', {}, el('th', { textContent: 'Lap' }), ...races.map(r => el('th', { textContent: r.label })))),
                el('tbody', {}, ...Array.from({ length: laps }, (_, i) => el('tr', {}, el('td', { textContent: i + 1 }), ...races.map(r => cell(r, i + 1)))))));
        };
        for (const input of [...$$('#pace-who input'), everything]) input.addEventListener('change', paceDraw);
        paceDraw();

        let width = $('#trace').clientWidth;
        new ResizeObserver(() => {
            if ($('#trace').clientWidth === width) return;
            width = $('#trace').clientWidth;
            draw();
            paceDraw();
        }).observe($('#trace'));
    }

    // Tooltips on tyre stints
    const tip = el('div', { className: 'tip', id: 'float-tip', hidden: true });
    document.body.append(tip);
    for (const bar of $$('[data-tip]')) {
        bar.setAttribute('aria-label', bar.dataset.tip);
        bar.setAttribute('role', 'img');
        const show = () => {
            tip.textContent = bar.dataset.tip;
            tip.hidden = false;
            const box = bar.getBoundingClientRect();
            tip.style.left = `${Math.max(8, Math.min(innerWidth - tip.offsetWidth - 8, box.left))}px`;
            tip.style.top = `${box.top - tip.offsetHeight - 6}px`;
        };
        const hide = () => { tip.hidden = true; };
        bar.addEventListener('pointerenter', show);
        bar.addEventListener('focus', show);
        bar.addEventListener('pointerleave', hide);
        bar.addEventListener('blur', hide);
    }
}
