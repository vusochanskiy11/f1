// Gallery filter, the create-lobby form, and the results page (PNG card, rematch).
import { api, getJson, playerToken, nickname, setNickname, el } from './common.js';
import { RoomSocket } from '../game/net.js';

// ---- Gallery ----
const list = document.getElementById('tracks');
if (list) {
    const search = document.getElementById('track-search');
    const sort = document.getElementById('track-sort');
    const current = document.getElementById('track-current');
    const items = [...list.children];
    const latest = Math.max(...items.map(li => Number(li.dataset.recent)));
    const apply = () => {
        const q = search.value.trim().toLowerCase().normalize('NFD').replace(/[\u0300-\u036f]/g, '');
        let shown = 0;
        for (const li of items) {
            const match = (!q || li.dataset.find.normalize('NFD').replace(/[\u0300-\u036f]/g, '').includes(q))
                && (!current.checked || Number(li.dataset.recent) === latest);
            li.hidden = !match;
            if (match) shown++;
        }
        document.getElementById('no-tracks').hidden = shown > 0;
        const key = sort.value;
        items.sort((a, b) => key === 'seasons' ? b.dataset.seasons - a.dataset.seasons
            : key === 'recent' ? b.dataset.recent - a.dataset.recent || a.dataset.name.localeCompare(b.dataset.name)
            : a.dataset.name.localeCompare(b.dataset.name));
        list.append(...items);
    };
    search.addEventListener('input', apply);
    sort.addEventListener('change', apply);
    current.addEventListener('change', apply);
}

// ---- Track page: create a lobby ----
const form = document.getElementById('create');
if (form) {
    const slug = form.dataset.slug;
    const seasonSelect = document.getElementById('season');
    const line = document.getElementById('layout-line');
    const status = document.getElementById('create-status');
    form.nickname.value = nickname();
    let previewToken = 0;

    const layoutInput = () => form.querySelector('input[name=layout]:checked');
    const fillSeasons = () => {
        const input = layoutInput();
        line.setAttribute('d', input.dataset.path);
        const seasons = input.dataset.seasons.split(',').map(Number).sort((a, b) => b - a);
        const keep = Number(seasonSelect.value);
        seasonSelect.replaceChildren(...seasons.map(y => el('option', { value: y }, y)));
        if (seasons.includes(keep)) seasonSelect.value = keep;
        preview();
    };

    async function preview() {
        const token = ++previewToken;
        const note = document.getElementById('grid-note');
        const grid = document.getElementById('grid-list');
        note.textContent = 'Loading the grid from Jolpica… this can take up to a minute when the API asks to slow down.';
        grid.replaceChildren();
        try {
            const data = await getJson(`/api/tracks/${slug}/layouts/${layoutInput().value}/grid?season=${seasonSelect.value}`);
            if (token !== previewToken) return;
            note.textContent = `${data.raceName} ${data.season}: ${data.drivers.length} cars, in starting order.${data.note ? ' ' + data.note : ''}`;
            grid.replaceChildren(...data.drivers.map(d => el('li', {},
                el('i', { style: { background: d.teamColor } }), el('b', {}, d.code), ` ${d.name}`, el('small', {}, ` ${d.team}${d.fromSeason ? ' · ' + d.fromSeason : ''}`))));
        } catch {
            if (token === previewToken) note.textContent = 'Jolpica did not answer. You can still create the lobby; it will try again.';
        }
    }

    form.addEventListener('change', e => {
        if (e.target.name === 'layout') fillSeasons();
        if (e.target === seasonSelect) preview();
    });
    form.querySelectorAll('[data-laps]').forEach(b => b.addEventListener('click', () => { form.laps.value = b.dataset.laps; }));
    form.addEventListener('submit', async e => {
        e.preventDefault();
        if (!form.reportValidity()) return;
        setNickname(form.nickname.value);
        const button = document.getElementById('create-button');
        button.disabled = true;
        status.textContent = 'Creating the lobby and loading the grid…';
        try {
            const response = await fetch(api('/api/rooms'), {
                method: 'POST',
                headers: { 'content-type': 'application/json' },
                body: JSON.stringify({
                    trackSlug: slug,
                    layoutId: layoutInput().value,
                    seasonYear: Number(seasonSelect.value),
                    lapCount: Number(form.laps.value),
                    maxHumans: Number(form.maxHumans.value),
                    allowBots: form.bots.checked,
                    physicsPreset: form.preset.value,
                    hostToken: playerToken(),
                    nickname: form.nickname.value.trim()
                })
            });
            const body = await response.json().catch(() => ({}));
            if (!response.ok) throw new Error(body.detail || Object.values(body.errors || {}).flat().join(' ') || body.title || response.statusText);
            location.href = body.lobbyPath;
        } catch (err) {
            status.textContent = `Could not create the lobby: ${err.message}`;
            button.disabled = false;
        }
    });
    fillSeasons();
}

// ---- Results ----
const results = document.getElementById('results');
if (results) {
    document.getElementById('png').addEventListener('click', async () => {
        const svg = document.getElementById('photo-finish');
        const xml = new XMLSerializer().serializeToString(svg);
        const image = new Image();
        image.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(xml);
        await image.decode();
        const canvas = document.createElement('canvas');
        canvas.width = 1200;
        canvas.height = 630;
        canvas.getContext('2d').drawImage(image, 0, 0);
        canvas.toBlob(blob => {
            const a = el('a', { href: URL.createObjectURL(blob), download: `photo-finish-${results.dataset.raceId.slice(0, 8)}.png` });
            document.body.append(a);
            a.click();
            setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
        }, 'image/png');
    });

    // The host can restart the same room; everyone else follows it back to the lobby.
    const code = results.dataset.code;
    const button = document.getElementById('rematch');
    const note = document.getElementById('rematch-note');
    getJson(`/api/rooms/${code}`).then(() => {
        const socket = new RoomSocket(code, {
            message: m => {
                if (m.t === 'welcome') {
                    button.hidden = !m.you.host;
                    note.textContent = m.you.host ? '' : m.phase === 'Finished' ? 'Waiting for the host to start another race…' : '';
                    if (m.phase === 'Lobby') note.textContent = 'The host has opened a new race.';
                }
                if (m.t === 'phase' && m.phase === 'Lobby') location.href = `/lobby/${code}`;
            }
        });
        button.addEventListener('click', () => socket.send({ t: 'rematch' }));
    }).catch(() => {
        document.getElementById('back-lobby').hidden = true;
        note.textContent = 'This room has closed. Pick a track to start a new one.';
    });
}
