// Lobby: seats, nickname, ready, host settings and start. Preloads the 3D map so the race starts quickly.
import { loadMesh, nickname, setNickname, el } from './common.js';
import { RoomSocket } from '../game/net.js';

const root = document.getElementById('lobby');
const { code, slug, layout, hash } = root.dataset;
const state = document.getElementById('lobby-state');
const slots = document.getElementById('slots');
const ready = document.getElementById('ready');
const start = document.getElementById('start');
const settings = document.getElementById('settings');
const nick = document.getElementById('nick');
let me = { slot: null, host: false, spectator: true }, loaded = false, isReady = false, last = null;

const link = `${location.origin}/lobby/${code}`;
document.getElementById('invite-link').value = link;
document.getElementById('copy-link').addEventListener('click', async e => {
    try { await navigator.clipboard.writeText(link); e.target.textContent = 'Copied'; }
    catch { document.getElementById('invite-link').select(); }
});
if (navigator.share) {
    const share = document.getElementById('share-link');
    share.hidden = false;
    share.addEventListener('click', () => navigator.share({ title: 'F1 Track 3D', text: `Race me: room ${code}`, url: link }).catch(() => { }));
}

nick.value = nickname();
if (!nick.value) {
    nick.value = `Driver ${Math.floor(Math.random() * 900 + 100)}`;
    setNickname(nick.value);
}
nick.addEventListener('change', () => { setNickname(nick.value); socket.send({ t: 'nick', name: nick.value }); });

const socket = new RoomSocket(code, {
    open: () => { if (loaded) socket.send({ t: 'loaded', hash }); },
    close: () => { state.textContent = 'Connection lost, reconnecting…'; },
    message: m => {
        if (m.t === 'welcome') {
            me = m.you;
            if (m.phase !== 'Lobby' && m.phase !== 'Finished') { location.href = `/race/${m.raceId}`; return; }
            if (loaded) socket.send({ t: 'loaded', hash });
        }
        if (m.t === 'phase' && m.phase === 'Loading') location.href = `/race/${m.raceId}`;
        if (m.t === 'roster') render(m);
    }
});

loadMesh(slug, layout, hash).then(() => {
    loaded = true;
    document.getElementById('mesh-state').textContent = '3D track ready.';
    socket.send({ t: 'loaded', hash });
    render(last);
}).catch(() => { document.getElementById('mesh-state').textContent = 'Could not download the 3D track. Reload to try again.'; });

ready.addEventListener('click', () => socket.send({ t: 'ready', ready: !isReady }));
start.addEventListener('click', () => { start.disabled = true; socket.send({ t: 'start' }); });
settings.addEventListener('change', () => socket.send({
    t: 'settings',
    laps: Number(settings.laps.value),
    maxHumans: Number(settings.maxHumans.value),
    preset: settings.preset.value,
    allowBots: settings.allowBots.checked
}));

function render(m) {
    if (!m) return;
    last = m;
    const mine = m.slots.find(s => s.slot === me.slot && s.kind === 'human');
    me.host = !!mine?.host;
    isReady = !!mine?.ready;
    const humans = m.slots.filter(s => s.kind === 'human');
    const s = m.settings;

    if (m.phase === 'Finished') state.textContent = 'The last race has finished. Waiting for the host to start the next one.';
    else if (me.spectator || !mine) state.textContent = humans.length >= s.maxHumans ? 'The room is full; you can watch the race.' : 'Watching.';
    else state.textContent = me.host ? 'You are the host. Start when everyone is ready.' : 'Waiting for the host to start.';

    ready.disabled = !mine || !loaded;
    ready.textContent = isReady ? 'Ready ✓' : "I'm ready";
    ready.setAttribute('aria-pressed', String(isReady));

    settings.hidden = !me.host;
    if (me.host && document.activeElement?.form !== settings) {
        settings.laps.value = s.lapCount;
        settings.maxHumans.value = s.maxHumans;
        settings.preset.value = s.preset;
        settings.allowBots.checked = s.allowBots;
    }
    document.getElementById('settings-summary').textContent =
        `${s.lapCount} lap${s.lapCount === 1 ? '' : 's'} · ${s.preset === 'Arcade' ? 'Arcade' : 'Arcade-sim'} physics · up to ${s.maxHumans} players${s.allowBots ? ', bots in the other seats' : ', no bots'}`;

    start.hidden = !me.host || m.phase !== 'Lobby';
    start.disabled = false;
    const waiting = humans.filter(h => !h.ready).map(h => h.nickname);
    const startNote = document.getElementById('start-note');
    startNote.hidden = !me.host || waiting.length === 0;
    startNote.textContent = `Not ready yet: ${waiting.join(', ')}. A bot holds their car until they load in.`;
    document.getElementById('seat-count').textContent = `${humans.length} of ${s.maxHumans} players · ${m.spectators} watching`;

    slots.replaceChildren(...m.slots.map(slot => {
        const free = slot.kind === 'bot';
        const canTake = free && mine && m.phase === 'Lobby';
        const isMe = slot.slot === me.slot && !free;
        const tags = isMe ? ['You'] : [];
        if (!free) {
            if (slot.host) tags.push('Host');
            tags.push(slot.ready ? 'Ready' : slot.loaded ? 'Loaded' : 'Loading');
            if (!slot.connected) tags.push('Away');
            if (slot.ping != null) tags.push(`${slot.ping} ms`);
        } else if (!s.allowBots) tags.push('Empty');
        else tags.push('Bot');
        return el('li', { class: [isMe ? 'me' : '', free ? 'bot' : 'human'].join(' ') },
            el('span', { class: 'pos' }, `P${slot.slot + 1}`),
            el('i', { style: { background: slot.color } }),
            el('span', { class: 'who' }, el('b', {}, free ? slot.code : slot.nickname), ' ', el('small', {}, free ? `${slot.name}, ${slot.team}${slot.fromSeason ? ' · ' + slot.fromSeason : ''}` : `in ${slot.code}'s ${slot.team}`)),
            el('span', { class: 'tags' }, tags.join(' · ')),
            canTake ? el('button', { type: 'button', class: 'chip', onclick: () => socket.send({ t: 'take', slot: slot.slot }) }, 'Take') : null);
    }));
}
