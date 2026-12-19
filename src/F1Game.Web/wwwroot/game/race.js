// The race page: 3D scene, own car predicted locally and reconciled with the server,
// other cars interpolated ~120 ms behind, HUD, and the start/finish flow.
import * as THREE from '../lib/three/three.module.js';
import { loadMesh, clock } from '../js/common.js';
import { TrackModel } from './track.js';
import { PRESETS, DT, newCar, step } from './physics.js';
import { RoomSocket, CarFlags, InputFlags, encodeInput } from './net.js';
import { buildWorld, makeCar, poseCar, ghostCar } from './scene.js';
import { RaceAudio } from './audio.js';
import { Controls } from './input.js';

const root = document.getElementById('race');
const cfg = root.dataset;
const $ = sel => root.querySelector(sel);
const TICK = 60;
const INTERP_TICKS = 7;
const CAMERAS = ['chase', 'tcam', 'tv'];

const hud = {
    status: $('[data-status]'), pos: $('[data-pos]'), lap: $('[data-lap]'), time: $('[data-time]'), best: $('[data-best]'),
    last: $('[data-last]'), gap: $('[data-gap]'), speed: $('[data-speed]'), drs: $('[data-drs-flag]'), top: $('[data-top]'),
    countdown: $('[data-countdown]'), toast: $('[data-toast]'), net: $('[data-net]'), finish: $('[data-finish]'), map: $('[data-map]')
};

let track, world, renderer, camera;
const cars = new Map();          // slot -> { mesh, buffer: [{tick, x, z, heading, vLong}], latest, roster }
let roster = new Map();
let me = { slot: null, spectator: true };
let generation = 0, phase = cfg.phase, goTick = 0;
let lastSnap = { tick: 0, at: 0 };
let predicting = false, predicted = null, visual = { x: 0, z: 0, h: 0 };
let pending = [], seq = 1, localTicks = 0, accumulator = 0, held = { steer: 0, throttle: 0, brake: 0, flags: 0 };
let serverDrs = false, myLap = 0, myFlags = 0;
let lapInfo = { start: 0, best: null, last: null, gap: null };
let cameraMode = localStorage.getItem('f1game.camera') || 'chase';
let finished = false, toastTimer = 0;
const params = PRESETS[cfg.preset] || PRESETS.ArcadeSim;
const controls = new Controls(root);
const audio = new RaceAudio();
let litCount = 0, wentGreen = false, lastDrs = false;

async function init() {
    hud.status.textContent = 'Loading the track…';
    const spec = await loadMesh(cfg.slug, cfg.layout, cfg.hash);
    track = new TrackModel(spec);
    const low = matchMedia('(pointer: coarse)').matches;
    world = buildWorld(track, { low });

    const canvas = $('canvas.view');
    renderer = new THREE.WebGLRenderer({ canvas, antialias: !low, powerPreference: 'high-performance' });
    renderer.setPixelRatio(Math.min(devicePixelRatio, low ? 1.5 : 2));
    camera = new THREE.PerspectiveCamera(62, 1, 0.3, 4000);
    resize();
    addEventListener('resize', resize);
    drawMapBase();

    const socket = new RoomSocket(cfg.code, {
        open: () => { hud.net.hidden = true; socket.send({ t: 'joinRace', raceId: cfg.raceId, hash: spec.hash }); },
        close: () => { hud.net.hidden = finished; },
        message: onMessage,
        snapshot: onSnapshot
    });
    window.__race = { socket };
    hud.status.textContent = 'Waiting for the other drivers…';
    requestAnimationFrame(frame);

    function onMessage(m) {
        switch (m.t) {
            case 'welcome':
                me = { slot: m.you.slot, spectator: m.you.spectator };
                generation = m.generation;
                if (m.raceId !== cfg.raceId) { location.href = m.phase === 'Lobby' ? `/lobby/${cfg.code}` : `/race/${m.raceId}`; return; }
                setPhase(m.phase, m.goTick);
                break;
            case 'phase':
                if (m.phase === 'Lobby') { location.href = `/lobby/${cfg.code}`; return; }
                if (m.raceId !== cfg.raceId) { location.href = `/race/${m.raceId}`; return; }
                setPhase(m.phase, m.goTick);
                break;
            case 'roster':
                roster = new Map(m.slots.map(s => [s.slot, s]));
                for (const s of m.slots) ensureCar(s.slot);
                break;
            case 'lap':
                onLap(m);
                break;
            case 'finish':
                if (!finished) audio.finish();
                finished = true;
                hud.finish.hidden = false;
                hud.finish.querySelector('a').href = m.results;
                setTimeout(() => { location.href = m.results; }, 8000);
                break;
        }
    }
}

function setPhase(p, go) {
    phase = p;
    if (go) goTick = go;
    hud.status.textContent = p === 'Loading' ? 'Waiting for the other drivers…' : '';
    hud.status.hidden = p !== 'Loading';
}

function ensureCar(slot) {
    if (cars.has(slot)) return cars.get(slot);
    const r = roster.get(slot);
    const mesh = makeCar(r?.color || '#888', r?.code || String(slot + 1));
    world.scene.add(mesh);
    const car = { mesh, buffer: [], latest: null };
    cars.set(slot, car);
    return car;
}

function onSnapshot(snap) {
    if (snap.generation !== generation && generation !== 0) return;
    lastSnap = { tick: snap.tick, at: performance.now() };
    if (snap.phase === 'Racing' && phase !== 'Racing') setPhase('Racing');
    for (const c of snap.cars) {
        const car = ensureCar(c.slot);
        car.latest = c;
        const s = c.progress * track.length;
        car.buffer.push({ tick: snap.tick, x: c.x, z: c.z, heading: c.heading, vLong: c.vLong,
            y: track.elevationAt(s), pitch: Math.atan(track.slopeAt(track.indexAt(s))) });
        if (car.buffer.length > 40) car.buffer.shift();
        if (c.slot === me.slot) mine(c);
    }
}

/** Server state for our car: replay inputs it has not seen yet, then smooth over the difference. */
function mine(c) {
    myFlags = c.flags;
    myLap = c.lap;
    serverDrs = (c.flags & CarFlags.DrsActive) !== 0;
    const canDrive = !me.spectator && phase === 'Racing' && !(c.flags & (CarFlags.AiStandIn | CarFlags.Finished | CarFlags.Dnf));
    if (!canDrive) {
        predicting = false;
        predicted = null;
        pending = [];
        return;
    }
    const fresh = newCar();
    Object.assign(fresh, { x: c.x, z: c.z, heading: c.heading, vLong: c.vLong, vLat: c.vLat, tyreLaps: c.lap });
    const pos = track.locate(fresh.x, fresh.z, track.indexAt(c.progress * track.length));
    Object.assign(fresh, { seg: pos.seg, s: pos.s, offset: pos.offset });
    pending = pending.filter(p => p.seq > c.ack);
    // The newest input may have run for only one of its two ticks so far.
    pending.forEach((p, i) => {
        const ticks = i === pending.length - 1 && localTicks % 2 === 1 ? 1 : 2;
        for (let k = 0; k < ticks; k++) step(fresh, p, track, params, serverDrs ? 0.75 : 1, 1);
    });
    if (predicted) {
        const dx = predicted.x - fresh.x, dz = predicted.z - fresh.z;
        if (dx * dx + dz * dz < 36) {
            visual.x += dx;
            visual.z += dz;
            let dh = predicted.heading - fresh.heading;
            if (dh > Math.PI) dh -= 2 * Math.PI; else if (dh < -Math.PI) dh += 2 * Math.PI;
            visual.h += dh;
        } else visual = { x: 0, z: 0, h: 0 };
    }
    predicted = fresh;
    predicting = true;
}

function onLap(m) {
    const r = roster.get(m.slot);
    if (m.slot === me.slot) {
        lapInfo.last = m.lapMs;
        if (m.pb) lapInfo.best = m.lapMs;
        lapInfo.gap = m.gapToLeaderMs;
        lapInfo.start = m.tick;
        toast(`Lap ${m.lap}: ${clock(m.lapMs)}${m.pb ? ' · personal best' : ''}`);
        audio.lap(m.pb);
    } else if (r && m.lap === Number(cfg.laps)) {
        toast(`${r.code} takes the flag`);
    }
}

function toast(text) {
    hud.toast.textContent = text;
    hud.toast.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { hud.toast.hidden = true; }, 2600);
}

function serverTickNow() {
    if (!lastSnap.at) return 0;
    return lastSnap.tick + Math.min(15, (performance.now() - lastSnap.at) / 1000 * TICK);
}

function interpolated(car, at) {
    const b = car.buffer;
    if (b.length === 0) return null;
    if (at <= b[0].tick) return b[0];
    for (let i = b.length - 1; i > 0; i--) {
        const a = b[i - 1], c = b[i];
        if (at >= a.tick && at <= c.tick) {
            const t = (at - a.tick) / Math.max(1, c.tick - a.tick);
            let dh = c.heading - a.heading;
            if (dh > Math.PI) dh -= 2 * Math.PI; else if (dh < -Math.PI) dh += 2 * Math.PI;
            return { x: a.x + (c.x - a.x) * t, z: a.z + (c.z - a.z) * t, heading: a.heading + dh * t, vLong: a.vLong + (c.vLong - a.vLong) * t,
                y: a.y + (c.y - a.y) * t, pitch: a.pitch + (c.pitch - a.pitch) * t };
        }
    }
    // Short gap in the stream: carry on along the last heading for up to a quarter of a second.
    const last = b[b.length - 1];
    const ahead = Math.min(at - last.tick, 15) / TICK;
    return { x: last.x + Math.cos(last.heading) * last.vLong * ahead, z: last.z + Math.sin(last.heading) * last.vLong * ahead, heading: last.heading, vLong: last.vLong, y: last.y, pitch: last.pitch };
}

let previous = performance.now(), hudTimer = 0;
function frame(now) {
    const dt = Math.min(0.1, (now - previous) / 1000);
    previous = now;
    const input = controls.poll(dt);
    if (input.camera) {
        cameraMode = CAMERAS[(CAMERAS.indexOf(cameraMode) + 1) % CAMERAS.length];
        localStorage.setItem('f1game.camera', cameraMode);
    }

    if (predicting && predicted) {
        accumulator += dt;
        while (accumulator >= DT) {
            if (localTicks % 2 === 0) {
                let flags = 0;
                if (input.drs) flags |= InputFlags.Drs;
                if (input.reset) { flags |= InputFlags.ResetCar; input.reset = false; }
                // Use the same quantized values the server will see.
                held = {
                    seq: seq++,
                    steer: Math.round(input.steer * 127) / 127,
                    throttle: Math.round(input.throttle * 255) / 255,
                    brake: Math.round(input.brake * 255) / 255,
                    flags
                };
                pending.push(held);
                if (pending.length > 120) pending.shift();
                window.__race.socket.sendBinary(encodeInput(held.seq, lastSnap.tick, held.steer, held.throttle, held.brake, flags));
            }
            const before = predicted.vLong;
            step(predicted, held, track, params, serverDrs ? 0.75 : 1, 1);
            const bump = collide(predicted);
            const lost = before - predicted.vLong;
            if (bump > 1.5) audio.impact(bump);
            else if (predicted.hitWall && lost > 1) audio.impact(lost * 3);
            localTicks++;
            accumulator -= DT;
        }
        const decay = Math.exp(-dt / 0.1);
        visual.x *= decay; visual.z *= decay; visual.h *= decay;
    } else accumulator = 0;

    const renderTick = serverTickNow() - INTERP_TICKS;
    let focus = null;
    for (const [slot, car] of cars) {
        let pose;
        if (slot === me.slot && predicting && predicted) {
            pose = { x: predicted.x + visual.x, z: predicted.z + visual.z, heading: predicted.heading + visual.h, vLong: predicted.vLong, steer: held.steer,
                y: track.elevationAt(predicted.s), pitch: Math.atan(track.slopeAt(predicted.seg)) };
        } else {
            pose = slot === me.slot ? (car.buffer[car.buffer.length - 1] || null) : interpolated(car, renderTick);
            if (pose) pose = { ...pose, steer: 0 };
        }
        if (!pose) continue;
        const ghost = !!(car.latest && (car.latest.flags & CarFlags.Ghost) && phase === 'Racing');
        if (car.ghost !== ghost) { ghostCar(car.mesh, ghost); car.ghost = ghost; }
        // A retired car is taken off the track.
        car.mesh.visible = !(car.latest && car.latest.flags & CarFlags.Dnf);
        car.mesh.userData.tag.visible = slot !== me.slot;
        poseCar(car.mesh, pose.x, pose.z, pose.heading, pose.vLong, pose.steer, dt, pose.y || 0, pose.pitch || 0);
        car.pose = pose;
        if (slot === me.slot) focus = pose;
    }
    // Watching the leader: as a spectator, or after retiring.
    if (!focus || me.spectator || cars.get(me.slot)?.latest?.flags & CarFlags.Dnf) {
        const leader = [...cars.values()].filter(c => c.latest).sort((a, b) => a.latest.rank - b.latest.rank)[0];
        focus = leader?.pose || focus;
    }
    // The name tag of the car the camera follows would fill the screen.
    for (const [slot, c] of cars) c.mesh.userData.tag.visible = slot !== me.slot && c.pose !== focus;
    if (focus) moveCamera(focus, dt);
    sound(focus, input, dt);
    lights(renderTick + INTERP_TICKS);
    renderer.render(world.scene, camera);

    hudTimer += dt;
    if (hudTimer > 0.1) { hudTimer = 0; updateHud(focus); }
    requestAnimationFrame(frame);
}

const camPos = new THREE.Vector3(), camLook = new THREE.Vector3();
function moveCamera(p, dt) {
    const fx = Math.cos(p.heading), fz = Math.sin(p.heading);
    let pos, look;
    if (cameraMode === 'tcam') {
        const y = p.y || 0, ahead = track.elevationAt((predicted?.s ?? 0) + 20) - y;
        pos = new THREE.Vector3(p.x + fx * 0.2, y + 1.35, p.z + fz * 0.2);
        look = new THREE.Vector3(p.x + fx * 20, y + 0.9 + (cameraMode === 'tcam' && predicted ? ahead : 0), p.z + fz * 20);
        camPos.copy(pos);
        camLook.copy(look);
    } else if (cameraMode === 'tv') {
        pos = new THREE.Vector3(p.x - fx * 26, (p.y || 0) + 22, p.z - fz * 26);
        look = new THREE.Vector3(p.x + fx * 10, p.y || 0, p.z + fz * 10);
        const k = 1 - Math.exp(-dt * 3);
        camPos.lerp(pos, camPos.lengthSq() ? k : 1);
        camLook.lerp(look, camLook.lengthSq() ? k : 1);
    } else {
        pos = new THREE.Vector3(p.x - fx * 8.5, (p.y || 0) + 3.1, p.z - fz * 8.5);
        look = new THREE.Vector3(p.x + fx * 6, (p.y || 0) + 1.1, p.z + fz * 6);
        const k = 1 - Math.exp(-dt * 7);
        camPos.lerp(pos, camPos.lengthSq() ? k : 1);
        camLook.lerp(look, camLook.lengthSq() ? 1 - Math.exp(-dt * 12) : 1);
    }
    camera.position.copy(camPos);
    camera.lookAt(camLook);
    const speed = Math.abs(p.vLong || 0);
    camera.fov = cameraMode === 'tcam' ? 70 : 60 + Math.min(12, speed / 8);
    camera.updateProjectionMatrix();
}

/** Start lights: one comes on each 0.8 s, all go out at GO. */
function lights(tick) {
    const showCount = phase === 'Countdown' || (phase === 'Racing' && tick - goTick < TICK);
    const toGo = (goTick - tick) / TICK;
    const on = phase === 'Countdown' ? Math.max(0, Math.min(5, Math.floor((4 - toGo) / 0.8) + 1)) : 0;
    world.lights.forEach((l, i) => l.material.color.set(i < on ? '#ff1a10' : '#330000'));
    if (on > litCount) audio.light();
    litCount = on;
    if (phase === 'Racing' && toGo <= 0 && !wentGreen && tick - goTick < TICK) { wentGreen = true; audio.go(); }
    hud.countdown.hidden = !showCount;
    if (showCount) hud.countdown.textContent = toGo > 0 ? String(Math.ceil(toGo)) : 'GO';
}

function updateHud(focus) {
    const mine = cars.get(me.slot)?.latest;
    const total = cars.size;
    const laps = Number(cfg.laps);
    if (mine) {
        hud.pos.textContent = `P${mine.rank}/${total}`;
        hud.lap.textContent = `Lap ${Math.min(laps, mine.lap + 1)}/${laps}`;
    } else {
        hud.pos.textContent = me.spectator ? 'Watching' : '';
        hud.lap.textContent = '';
    }
    const tick = serverTickNow();
    const lapStart = lapInfo.start || goTick;
    hud.time.textContent = phase === 'Racing' && tick > lapStart && !(myFlags & CarFlags.Finished) ? clock((tick - lapStart) / TICK * 1000) : '–';
    hud.best.textContent = clock(lapInfo.best);
    hud.last.textContent = clock(lapInfo.last);
    hud.gap.textContent = lapInfo.gap == null ? '–' : lapInfo.gap === 0 ? 'Leader' : `+${(lapInfo.gap / 1000).toFixed(3)}`;
    hud.speed.textContent = focus ? Math.round(Math.abs(focus.vLong) * 3.6) : 0;
    hud.drs.classList.toggle('on', serverDrs);
    if (serverDrs !== lastDrs) { audio.drs(serverDrs); lastDrs = serverDrs; }
    hud.net.hidden = finished || performance.now() - lastSnap.at < 1500 || phase === 'Loading' || !lastSnap.at;

    const order = [...cars.entries()].filter(([, c]) => c.latest).sort((a, b) => a[1].latest.rank - b[1].latest.rank);
    const rows = order.slice(0, 5);
    if (mine && mine.rank > 5) rows.push(order.find(([slot]) => slot === me.slot));
    hud.top.replaceChildren(...rows.map(([slot, c]) => {
        const r = roster.get(slot) || {};
        const tags = [];
        if (slot === me.slot) tags.push('YOU');
        if (r.kind === 'bot') tags.push('BOT');
        else if (r.standIn || c.latest.flags & CarFlags.AiStandIn) tags.push('AI');
        else if (r.ping != null) tags.push(`${r.ping} ms`);
        if (c.latest.flags & CarFlags.Finished) tags.push('🏁');
        const li = document.createElement('li');
        li.className = slot === me.slot ? 'you' : '';
        li.innerHTML = `<b>${c.latest.rank}</b><i style="background:${r.color || '#888'}"></i><span>${r.code || slot + 1}</span><small>${tags.join(' · ')}</small>`;
        return li;
    }));
    drawMapCars();
}

let mapScale = 1, mapBase = null;
function drawMapBase() {
    const canvas = hud.map;
    const ratio = devicePixelRatio || 1;
    canvas.width = canvas.clientWidth * ratio;
    canvas.height = canvas.clientHeight * ratio;
    const [minX, minZ, maxX, maxZ] = track.spec.bounds;
    mapScale = Math.min((canvas.width - 16) / (maxX - minX), (canvas.height - 16) / (maxZ - minZ));
    const ox = (canvas.width - (maxX - minX) * mapScale) / 2 - minX * mapScale;
    const oz = (canvas.height - (maxZ - minZ) * mapScale) / 2 - minZ * mapScale;
    mapBase = { ox, oz };
    const off = document.createElement('canvas');
    off.width = canvas.width;
    off.height = canvas.height;
    const c = off.getContext('2d');
    c.strokeStyle = 'rgba(255,255,255,0.85)';
    c.lineWidth = 3 * ratio;
    c.lineJoin = 'round';
    c.beginPath();
    for (let i = 0; i <= track.n; i++) {
        const k = i % track.n;
        const x = ox + track.x[k] * mapScale, y = oz + track.z[k] * mapScale;
        i ? c.lineTo(x, y) : c.moveTo(x, y);
    }
    c.stroke();
    mapBase.image = off;
}

function drawMapCars() {
    const canvas = hud.map, c = canvas.getContext('2d');
    if (!mapBase?.image || !mapBase.image.width || !canvas.width) return;
    c.clearRect(0, 0, canvas.width, canvas.height);
    c.drawImage(mapBase.image, 0, 0);
    const ratio = devicePixelRatio || 1;
    for (const [slot, car] of cars) {
        if (!car.pose) continue;
        c.fillStyle = roster.get(slot)?.color || '#888';
        c.beginPath();
        c.arc(mapBase.ox + car.pose.x * mapScale, mapBase.oz + car.pose.z * mapScale, (slot === me.slot ? 5 : 3.2) * ratio, 0, Math.PI * 2);
        c.fill();
        if (slot === me.slot) { c.strokeStyle = '#fff'; c.lineWidth = 2 * ratio; c.stroke(); }
    }
}

/**
 * Our car against the other cars as drawn: two circles per car, like the server. Pushes our car out and
 * takes away the speed towards the other car, so contact feels solid before the server's answer arrives.
 * Returns the closing speed, for the crash sound.
 */
function collide(c) {
    if (phase !== 'Racing' || myFlags & (CarFlags.Ghost | CarFlags.Finished)) return 0;
    const radius = 1.05, half = 1.3, y = track.elevationAt(c.s);
    let hit = 0, moved = false;
    for (const [slot, car] of cars) {
        const o = car.pose;
        if (slot === me.slot || !o || !car.latest || car.latest.flags & (CarFlags.Ghost | CarFlags.Dnf)) continue;
        if (Math.abs((o.y || 0) - y) > 2.5 || (o.x - c.x) ** 2 + (o.z - c.z) ** 2 > 49) continue;
        for (const ia of [-1, 1]) for (const ib of [-1, 1]) {
            const ax = c.x + Math.cos(c.heading) * half * ia, az = c.z + Math.sin(c.heading) * half * ia;
            const bx = o.x + Math.cos(o.heading) * half * ib, bz = o.z + Math.sin(o.heading) * half * ib;
            const dx = bx - ax, dz = bz - az, d = Math.hypot(dx, dz);
            if (d >= 2 * radius || d < 1e-6) continue;
            const nx = dx / d, nz = dz / d, push = 2 * radius - d;
            c.x -= nx * push; c.z -= nz * push;
            moved = true;
            const fx = Math.cos(c.heading), fz = Math.sin(c.heading);
            let wx = c.vLong * fx - c.vLat * fz, wz = c.vLong * fz + c.vLat * fx;
            const closing = (wx - Math.cos(o.heading) * o.vLong) * nx + (wz - Math.sin(o.heading) * o.vLong) * nz;
            if (closing > 0) {
                wx -= nx * closing * 0.65;
                wz -= nz * closing * 0.65;
                c.vLong = wx * fx + wz * fz;
                c.vLat = -wx * fz + wz * fx;
                hit = Math.max(hit, closing);
            }
        }
    }
    if (moved) {
        const pos = track.locate(c.x, c.z, c.seg);
        c.seg = pos.seg; c.s = pos.s; c.offset = pos.offset;
    }
    return hit;
}

function sound(focus, input, dt) {
    if (!focus) return;
    const own = predicting && predicted;
    const edge = own ? Math.abs(predicted.offset) - track.halfWidth : -1;
    let near = null;
    for (const [slot, car] of cars) {
        if (!car.pose || car.pose === focus || slot === me.slot || !car.mesh.visible) continue;
        const d = Math.hypot(car.pose.x - focus.x, car.pose.z - focus.z);
        if (!near || d < near.distance) near = { distance: d, speed: Math.abs(car.pose.vLong || 0) };
    }
    audio.update({
        speed: focus.vLong || 0,
        throttle: own ? held.throttle : 0.6,
        brake: own ? held.brake : 0,
        slide: own ? Math.abs(predicted.vLat) : 0,
        surface: edge > 1.2 ? 'grass' : edge > 0 ? 'kerb' : 'track',
        active: phase === 'Racing' || phase === 'Countdown'
    }, near, dt);
}

function leave() {
    window.__race?.socket?.send({ t: 'leave' });
    setTimeout(() => { location.href = `/tracks/${cfg.slug}`; }, 150);
}

function toggleSound() {
    const on = audio.toggle();
    const b = root.querySelector('[data-sound]');
    b.setAttribute('aria-pressed', String(on));
    b.textContent = on ? 'Sound' : 'Muted';
}

function resize() {
    const w = root.clientWidth, h = root.clientHeight;
    renderer.setSize(w, h, false);
    camera.aspect = w / h;
    camera.updateProjectionMatrix();
    if (track) drawMapBase();
}

// Landscape on phones: full screen and lock the orientation where the browser allows it.
root.querySelector('[data-fullscreen]')?.addEventListener('click', async () => {
    try {
        await document.documentElement.requestFullscreen?.({ navigationUI: 'hide' });
        await screen.orientation?.lock?.('landscape');
    } catch { /* Not supported (iOS Safari): the rotate hint stays until the phone is turned. */ }
});
root.querySelector('[data-calibrate]')?.addEventListener('click', () => controls.calibrateTilt());
root.querySelector('[data-leave]')?.addEventListener('click', leave);
root.querySelector('[data-sound]')?.addEventListener('click', toggleSound);
addEventListener('keydown', e => { if (e.code === 'KeyM' && !(e.target instanceof HTMLInputElement)) toggleSound(); });
{
    const b = root.querySelector('[data-sound]');
    if (b && !audio.enabled) { b.textContent = 'Muted'; b.setAttribute('aria-pressed', 'false'); }
}
root.querySelector('[data-invert]')?.addEventListener('click', () => controls.invertTilt());

init().catch(e => {
    console.error(e);
    hud.status.hidden = false;
    hud.status.textContent = `Could not start the race: ${e.message}`;
});
