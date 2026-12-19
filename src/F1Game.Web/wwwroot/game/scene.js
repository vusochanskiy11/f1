// Builds the 3D map from the server's TrackMeshSpec: tarmac, kerbs, run-off, barriers, start line,
// gantry, grandstands and trees. Textures are drawn on canvases, so no image assets are needed.
import * as THREE from '../lib/three/three.module.js';

const Y = { ground: -0.1, runoff: 0.02, tarmac: 0.05, line: 0.07, kerb: 0.08 };

function canvasTexture(w, h, draw, repeat = true) {
    const canvas = document.createElement('canvas');
    canvas.width = w;
    canvas.height = h;
    draw(canvas.getContext('2d'), w, h);
    const tex = new THREE.CanvasTexture(canvas);
    if (repeat) tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
    tex.colorSpace = THREE.SRGBColorSpace;
    tex.anisotropy = 4;
    return tex;
}

function noise(ctx, w, h, base, spread, count) {
    ctx.fillStyle = base;
    ctx.fillRect(0, 0, w, h);
    for (let i = 0; i < count; i++) {
        const l = Math.random() * spread;
        ctx.fillStyle = `rgba(${l > spread / 2 ? '255,255,255' : '0,0,0'},${Math.random() * 0.08})`;
        ctx.fillRect(Math.random() * w, Math.random() * h, 1 + Math.random() * 2, 1 + Math.random() * 2);
    }
}

const textures = () => ({
    asphalt: canvasTexture(256, 256, (c, w, h) => {
        noise(c, w, h, '#3a3d40', 10, 9000);
        // A darker racing line worn into the middle.
        const g = c.createLinearGradient(0, 0, w, 0);
        g.addColorStop(0.3, 'rgba(0,0,0,0)');
        g.addColorStop(0.5, 'rgba(0,0,0,0.18)');
        g.addColorStop(0.7, 'rgba(0,0,0,0)');
        c.fillStyle = g;
        c.fillRect(0, 0, w, h);
    }),
    grass: canvasTexture(256, 256, (c, w, h) => {
        noise(c, w, h, '#4e7d34', 10, 7000);
        c.fillStyle = 'rgba(255,255,255,0.04)';
        for (let y = 0; y < h; y += 64) c.fillRect(0, y, w, 32);
    }),
    gravel: canvasTexture(128, 128, (c, w, h) => noise(c, w, h, '#b9ad93', 10, 5000)),
    kerb: canvasTexture(16, 64, (c, w, h) => {
        c.fillStyle = '#d7261e'; c.fillRect(0, 0, w, h / 2);
        c.fillStyle = '#f4f4f4'; c.fillRect(0, h / 2, w, h / 2);
    }),
    barrier: canvasTexture(64, 16, (c, w, h) => {
        c.fillStyle = '#e8e8e8'; c.fillRect(0, 0, w, h);
        c.fillStyle = '#c8102e'; c.fillRect(0, 0, w / 2, h);
        c.fillStyle = 'rgba(0,0,0,0.25)'; c.fillRect(0, h - 3, w, 3);
    }),
    checker: canvasTexture(64, 16, (c, w, h) => {
        for (let x = 0; x < 16; x++) for (let y = 0; y < 4; y++) {
            c.fillStyle = (x + y) % 2 ? '#111' : '#fff';
            c.fillRect(x * 4, y * 4, 4, 4);
        }
    }, false)
});

/** Unit normals at each centreline point (average of the two neighbouring segments), pointing right. */
function pointNormals(track) {
    const n = track.n, nx = new Float64Array(n), nz = new Float64Array(n);
    for (let i = 0; i < n; i++) {
        const p = (i - 1 + n) % n;
        let x = -(track.tz[p] + track.tz[i]), z = track.tx[p] + track.tx[i];
        const len = Math.hypot(x, z) || 1;
        nx[i] = x / len; nz[i] = z / len;
    }
    return { nx, nz };
}

/** A strip along the track between two offsets, for points from..to (inclusive, wrapping). */
function ribbon(track, normals, from, to, inner, outer, y, vScale) {
    const n = track.n;
    // to = n means the whole loop, closing back on the first point.
    const count = to >= n ? n + 1 : ((to - from + n) % n) + 1;
    const pos = new Float32Array(count * 6), uv = new Float32Array(count * 4), index = [];
    for (let k = 0; k < count; k++) {
        const i = (from + k) % n;
        const a = inner(i), b = outer(i), base = track.elevation[i];
        const ya = base + (Array.isArray(y) ? y[0] : y), yb = base + (Array.isArray(y) ? y[1] : y);
        pos.set([track.x[i] + normals.nx[i] * a, ya, track.z[i] + normals.nz[i] * a,
                 track.x[i] + normals.nx[i] * b, yb, track.z[i] + normals.nz[i] * b], k * 6);
        const v = (track.s[i] + (k > 0 && i === 0 ? track.length : 0)) / vScale;
        uv.set([0, v, 1, v], k * 4);
        if (k > 0) {
            const q = (k - 1) * 2;
            index.push(q, q + 2, q + 1, q + 1, q + 2, q + 3);
        }
    }
    const g = new THREE.BufferGeometry();
    g.setAttribute('position', new THREE.BufferAttribute(pos, 3));
    g.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
    g.setIndex(index);
    g.computeVertexNormals();
    return g;
}

/** Vertical wall following an offset line, split into runs where a barrier exists. top(i) is its height above the road. */
function walls(track, normals, side, runoff, material, group, top = () => 1.1) {
    const n = track.n, w = track.halfWidth;
    const has = i => runoff[i] >= 0;
    if (!Array.from({ length: n }, (_, i) => i).some(i => !has(i))) {
        group.add(wall(0, n));
        return;
    }
    let start = -1;
    const first = Array.from({ length: n }, (_, i) => i).find(i => !has(i));
    for (let k = 1; k <= n; k++) {
        const i = (first + k) % n;
        if (has(i) && start < 0) start = i;
        if ((!has(i) || k === n) && start >= 0) {
            const end = has(i) ? i : (i - 1 + n) % n;
            group.add(wall(start, ((end - start + n) % n) + 1));
            start = -1;
        }
    }

    function wall(from, count) {
        const pos = new Float32Array((count + 1) * 6), uv = new Float32Array((count + 1) * 4), index = [];
        let run = 0;
        for (let k = 0; k <= count; k++) {
            const i = (from + k) % n;
            const off = side * (w + Math.max(0, runoff[i]) + 0.3);
            const x = track.x[i] + normals.nx[i] * off, z = track.z[i] + normals.nz[i] * off;
            const y = track.elevation[i];
            pos.set([x, y, z, x, y + top(i), z], k * 6);
            uv.set([run / 4, 0, run / 4, 1], k * 4);
            run += track.segLen[i];
            if (k > 0) {
                const q = (k - 1) * 2;
                index.push(q, q + 1, q + 2, q + 2, q + 1, q + 3);
            }
        }
        const g = new THREE.BufferGeometry();
        g.setAttribute('position', new THREE.BufferAttribute(pos, 3));
        g.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
        g.setIndex(index);
        g.computeVertexNormals();
        return new THREE.Mesh(g, material);
    }
}

/**
 * Land height anywhere on the map, from the ground height of nearby centreline points; null when the
 * track is flat. Far from the track it eases towards the average, so the edges of the map stay calm.
 */
function groundField(track) {
    const n = track.n, g = track.ground;
    if (!Array.prototype.some.call(g, v => Math.abs(v) > 0.05)) return null;
    const cell = 40, cells = new Map();
    const key = (cx, cz) => cx * 100003 + cz;
    for (let i = 0; i < n; i += 2) {
        const k = key(Math.floor(track.x[i] / cell), Math.floor(track.z[i] / cell));
        if (!cells.has(k)) cells.set(k, []);
        cells.get(k).push(i);
    }
    let mean = 0;
    for (let i = 0; i < n; i++) mean += g[i];
    mean /= n;
    return (x, z) => {
        const cx = Math.floor(x / cell), cz = Math.floor(z / cell);
        for (const r of [2, 5, 9]) {
            let sum = 0, weight = 0, nearest = Infinity;
            for (let i = cx - r; i <= cx + r; i++) for (let j = cz - r; j <= cz + r; j++) {
                const list = cells.get(key(i, j));
                if (!list) continue;
                for (const p of list) {
                    const d = Math.hypot(track.x[p] - x, track.z[p] - z);
                    nearest = Math.min(nearest, d);
                    const w = 1 / (d + 3) ** 3;
                    sum += g[p] * w;
                    weight += w;
                }
            }
            if (weight > 0) {
                const fade = Math.min(1, Math.max(0, (nearest - 120) / 300));
                return sum / weight * (1 - fade) + mean * fade;
            }
        }
        return mean;
    };
}

/** Under a bridge the walls of the lower road rise to the deck, so it passes through a short tunnel. */
function tunnelHeights(track) {
    const n = track.n, e = track.elevation, g = track.ground, w = track.halfWidth;
    const high = [];
    for (let i = 0; i < n; i++) if (e[i] - g[i] > 3) high.push(i);
    if (!high.length) return () => 1.1;
    const top = new Float32Array(n).fill(1.1);
    for (let i = 0; i < n; i++) {
        if (e[i] - g[i] > 1) continue;
        for (const j of high) {
            const d = Math.hypot(track.x[j] - track.x[i], track.z[j] - track.z[i]);
            if (d < w + 6 && e[j] - e[i] > 4) top[i] = Math.max(top[i], e[j] - e[i] - 1.1);
        }
    }
    return i => top[i];
}

/**
 * Raised road: a concrete embankment either side of the ramps, a deck slab, and an opening with
 * pillars where the lower road passes underneath.
 */
function bridges(track, normals, runL, runR, scene) {
    const n = track.n, e = track.elevation, g = track.ground, w = track.halfWidth;
    if (!Array.prototype.some.call(e, (v, i) => v - g[i] > 0.3)) return;
    const concrete = new THREE.MeshLambertMaterial({ color: '#a3a29b', side: THREE.DoubleSide });
    const low = [];
    for (let i = 0; i < n; i++) if (e[i] - g[i] < 1) low.push(i);
    const underRoad = (x, z) => {
        let best = Infinity;
        for (const j of low) best = Math.min(best, (track.x[j] - x) ** 2 + (track.z[j] - z) ** 2);
        return Math.sqrt(best) < w + 3.2;
    };
    const raised = [];
    for (let i = 0; i < n; i++) if (e[i] - g[i] > 0.3) raised.push(i);

    // Deck slab under the road surface.
    const runs = [];
    for (const i of raised) {
        const last = runs[runs.length - 1];
        if (last && (last.to + 1) % n === i) last.to = i; else runs.push({ from: i, to: i });
    }
    if (runs.length > 1 && (runs[runs.length - 1].to + 1) % n === runs[0].from) { runs[0].from = runs.pop().from; }
    for (const r of runs) {
        const deck = ribbon(track, normals, r.from, r.to, i => -(w + runL(i) + 0.6), i => w + runR(i) + 0.6, -1.1, 20);
        scene.add(new THREE.Mesh(deck, concrete));
    }

    // Side faces: solid down to the ground, except over the lower road where only the deck edge shows.
    for (const side of [-1, 1]) {
        const pos = [], index = [];
        let prev = -1;
        for (const i of raised) {
            const off = side * (w + (side < 0 ? runL(i) : runR(i)) + 0.6);
            const x = track.x[i] + normals.nx[i] * off, z = track.z[i] + normals.nz[i] * off;
            const open = underRoad(x, z);
            const bottom = open ? e[i] - 1.1 : track.ground[i] - 1;
            const v = pos.length / 3;
            pos.push(x, bottom, z, x, e[i] + 0.05, z);
            if (prev >= 0 && (prev + 1) % n === i) index.push(v - 2, v - 1, v, v, v - 1, v + 1);
            prev = i;
            // Pillars where the opening starts and ends.
            if (open && i % 3 === 0 && !underRoad(x + normals.nx[i] * side * 2, z + normals.nz[i] * side * 2)) {
                const tall = e[i] - track.ground[i] + 1;
                const pillar = new THREE.Mesh(new THREE.BoxGeometry(1, tall, 1), concrete);
                pillar.position.set(x + normals.nx[i] * side * 0.6, track.ground[i] - 1 + tall / 2, z + normals.nz[i] * side * 0.6);
                scene.add(pillar);
            }
        }
        const g = new THREE.BufferGeometry();
        g.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
        g.setIndex(index);
        g.computeVertexNormals();
        scene.add(new THREE.Mesh(g, concrete));
    }
}

export function buildWorld(track, { low = false } = {}) {
    const spec = track.spec;
    const tex = textures();
    const scene = new THREE.Scene();
    scene.background = new THREE.Color('#9cc7ea');
    scene.fog = new THREE.Fog('#9cc7ea', 400, low ? 1400 : 2600);
    scene.add(new THREE.HemisphereLight('#ddeeff', '#4e6b34', 1.6));
    const sun = new THREE.DirectionalLight('#fff4e0', 1.8);
    sun.position.set(300, 600, 200);
    scene.add(sun);

    const normals = pointNormals(track);
    const w = track.halfWidth;
    const [minX, minZ, maxX, maxZ] = spec.bounds;
    const size = Math.max(maxX - minX, maxZ - minZ) + 1200;

    tex.grass.repeat.set(size / 40, size / 40);
    const heightAt = groundField(track);
    const segments = heightAt ? (low ? 120 : 200) : 1;
    const plane = new THREE.PlaneGeometry(size, size, segments, segments);
    plane.rotateX(-Math.PI / 2);
    plane.translate((minX + maxX) / 2, 0, (minZ + maxZ) / 2);
    if (heightAt) {
        const p = plane.attributes.position;
        for (let k = 0; k < p.count; k++) p.setY(k, heightAt(p.getX(k), p.getZ(k)) - 0.7);
        plane.computeVertexNormals();
    } else plane.translate(0, Y.ground, 0);
    const grassMat = new THREE.MeshLambertMaterial({ map: tex.grass });
    scene.add(new THREE.Mesh(plane, grassMat));
    const h0 = heightAt || (() => 0);

    const n = track.n;
    const runL = i => spec.runoffLeft[i] < 0 ? 3 : spec.runoffLeft[i];
    const runR = i => spec.runoffRight[i] < 0 ? 3 : spec.runoffRight[i];
    tex.gravel.repeat.set(4, 1);
    const gravel = new THREE.MeshLambertMaterial({ map: tex.gravel, side: THREE.DoubleSide });
    scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, i => -(w + runL(i)), () => -w, Y.runoff, 20), gravel));
    scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, () => w, i => w + runR(i), Y.runoff, 20), gravel));
    if (heightAt) {
        // Grass verges sloping from the run-off down into the land, so no edge floats on a hillside.
        const verge = new THREE.MeshLambertMaterial({ map: tex.grass, side: THREE.DoubleSide });
        scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, i => -(w + runL(i) + 14), i => -(w + runL(i)), [-1.2, Y.runoff], 20), verge));
        scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, i => w + runR(i), i => w + runR(i) + 14, [Y.runoff, -1.2], 20), verge));
    }
    scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, () => -w, () => w, Y.tarmac, 24), new THREE.MeshLambertMaterial({ map: tex.asphalt, side: THREE.DoubleSide })));

    const lineMat = new THREE.MeshBasicMaterial({ color: '#f2f2f2', side: THREE.DoubleSide });
    scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, () => -w + 0.15, () => -w + 0.45, Y.line, 50), lineMat));
    scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, () => w - 0.45, () => w - 0.15, Y.line, 50), lineMat));

    tex.kerb.repeat.set(1, 1);
    const kerbMat = new THREE.MeshLambertMaterial({ map: tex.kerb, side: THREE.DoubleSide });
    for (const [from, to] of spec.kerbs) {
        scene.add(new THREE.Mesh(ribbon(track, normals, from, to, () => -w - 1.2, () => -w, Y.kerb, 3), kerbMat));
        scene.add(new THREE.Mesh(ribbon(track, normals, from, to, () => w, () => w + 1.2, Y.kerb, 3), kerbMat));
    }

    const barrierMat = new THREE.MeshLambertMaterial({ map: tex.barrier, side: THREE.DoubleSide });
    const barriers = new THREE.Group();
    const tunnel = tunnelHeights(track);
    walls(track, normals, -1, spec.runoffLeft, barrierMat, barriers, tunnel);
    walls(track, normals, 1, spec.runoffRight, barrierMat, barriers, tunnel);
    scene.add(barriers);
    bridges(track, normals, runL, runR, scene);

    // Start line and grid boxes.
    const heading0 = Math.atan2(track.tz[0], track.tx[0]);
    const start = new THREE.Mesh(new THREE.PlaneGeometry(1.6, 2 * w), new THREE.MeshBasicMaterial({ map: tex.checker, side: THREE.DoubleSide }));
    start.rotation.order = 'YXZ';
    start.rotation.set(-Math.PI / 2, -heading0, 0);
    start.position.set(track.x[0], Y.kerb + track.elevation[0], track.z[0]);
    scene.add(start);
    for (const slot of spec.grid) {
        const box = new THREE.Mesh(new THREE.PlaneGeometry(0.25, 2.2), lineMat);
        box.rotation.order = 'YXZ';
        box.rotation.set(-Math.PI / 2, -slot.yaw, 0);
        box.position.set(slot.x + Math.cos(slot.yaw) * 3, Y.line + 0.01, slot.z + Math.sin(slot.yaw) * 3);
        scene.add(box);
    }

    let lights = [];
    const decorMat = {
        pillar: new THREE.MeshLambertMaterial({ color: '#2b2f33' }),
        stand: new THREE.MeshLambertMaterial({ color: '#7e8a96' }),
        roof: new THREE.MeshLambertMaterial({ color: '#c8102e' }),
        seats: new THREE.MeshLambertMaterial({ color: '#2f5fa8' })
    };
    const trees = spec.decor.filter(d => d.kind === 'tree');
    for (const d of spec.decor) {
        if (d.kind === 'gantry') lights = gantry(scene, d, decorMat.pillar, track.elevation[0]);
        else if (d.kind === 'stand') stand(scene, d, decorMat, h0(d.x, d.z) - 0.6);
    }
    if (trees.length) {
        const crown = new THREE.InstancedMesh(new THREE.ConeGeometry(1, 2.2, 7), new THREE.MeshLambertMaterial({ color: '#2f5a2a' }), trees.length);
        const trunk = new THREE.InstancedMesh(new THREE.CylinderGeometry(0.15, 0.2, 1, 5), new THREE.MeshLambertMaterial({ color: '#5a4030' }), trees.length);
        const m = new THREE.Matrix4(), q = new THREE.Quaternion();
        trees.forEach((t, i) => {
            const y = h0(t.x, t.z) - 0.7;
            m.compose(new THREE.Vector3(t.x, y + t.size * 0.25 + t.size * 0.55, t.z), q, new THREE.Vector3(t.size * 0.32, t.size * 0.5, t.size * 0.32));
            crown.setMatrixAt(i, m);
            m.compose(new THREE.Vector3(t.x, y + t.size * 0.15, t.z), q, new THREE.Vector3(1, t.size * 0.3, 1));
            trunk.setMatrixAt(i, m);
        });
        scene.add(crown, trunk);
    }
    return { scene, lights };
}

function gantry(scene, d, material, y = 0) {
    const group = new THREE.Group();
    const half = d.size / 2 + 1;
    for (const side of [-1, 1]) {
        const pillar = new THREE.Mesh(new THREE.BoxGeometry(0.6, 7, 0.6), material);
        pillar.position.set(0, 3.5, side * half);
        group.add(pillar);
    }
    const beam = new THREE.Mesh(new THREE.BoxGeometry(0.8, 1.2, 2 * half + 0.6), material);
    beam.position.set(0, 7, 0);
    group.add(beam);
    const lights = [];
    for (let k = 0; k < 5; k++) {
        const light = new THREE.Mesh(new THREE.CircleGeometry(0.32, 16), new THREE.MeshBasicMaterial({ color: '#330000' }));
        light.position.set(-0.42, 7, (k - 2) * 0.9);
        light.rotation.y = -Math.PI / 2;
        group.add(light);
        lights.push(light);
    }
    group.position.set(d.x, y, d.z);
    group.rotation.y = -d.yaw;
    scene.add(group);
    return lights;
}

function stand(scene, d, m, y = 0) {
    const group = new THREE.Group();
    for (let row = 0; row < 5; row++) {
        const step = new THREE.Mesh(new THREE.BoxGeometry(d.size, 1, 1.6), row % 2 ? m.stand : m.seats);
        step.position.set(0, 0.5 + row, -row * 1.6);
        step.scale.y = 1 + row;
        step.position.y = (1 + row) / 2;
        group.add(step);
    }
    const plinth = new THREE.Mesh(new THREE.BoxGeometry(d.size, 6, 8.5), m.stand);
    plinth.position.set(0, -3, -3.2);
    group.add(plinth);
    const roof = new THREE.Mesh(new THREE.BoxGeometry(d.size + 2, 0.3, 9), m.roof);
    roof.position.set(0, 7.5, -3.2);
    group.add(roof);
    group.position.set(d.x, y, d.z);
    group.rotation.y = -d.yaw;
    scene.add(group);
    return group;
}

// ---- Cars ----

/** Joins geometries (each with its own transform) into one, so a car costs a few draw calls. */
function merge(parts) {
    const geos = parts.map(([g, m]) => { const x = g.index ? g.toNonIndexed() : g.clone(); x.applyMatrix4(m); return x; });
    const total = geos.reduce((a, g) => a + g.attributes.position.count, 0);
    const pos = new Float32Array(total * 3), nor = new Float32Array(total * 3);
    let o = 0;
    for (const g of geos) {
        pos.set(g.attributes.position.array, o * 3);
        nor.set(g.attributes.normal.array, o * 3);
        o += g.attributes.position.count;
    }
    const out = new THREE.BufferGeometry();
    out.setAttribute('position', new THREE.BufferAttribute(pos, 3));
    out.setAttribute('normal', new THREE.BufferAttribute(nor, 3));
    return out;
}

const M = (x, y, z, rx = 0, ry = 0, rz = 0, sx = 1, sy = 1, sz = 1) =>
    new THREE.Matrix4().compose(new THREE.Vector3(x, y, z), new THREE.Quaternion().setFromEuler(new THREE.Euler(rx, ry, rz)), new THREE.Vector3(sx, sy, sz));
const box = (l, h, w) => new THREE.BoxGeometry(l, h, w);
/** A four-sided frustum along +x: rear section rBack, front section rFront. */
const taper = (length, rBack, rFront) => {
    const g = new THREE.CylinderGeometry(rFront, rBack, length, 4, 1);
    g.rotateY(Math.PI / 4);
    g.rotateZ(-Math.PI / 2);
    return g;
};

const carGeometry = (() => {
    const body = merge([
        [box(2.3, 0.5, 0.82), M(0.55, 0.46, 0)],                       // monocoque
        [taper(1.75, 0.34, 0.1), M(2.55, 0.36, 0, 0, 0, -0.05, 1, 0.75, 1)], // nose
        [box(1.35, 0.46, 0.5), M(-0.2, 0.38, 0.62)],                   // sidepods
        [box(1.35, 0.46, 0.5), M(-0.2, 0.38, -0.62)],
        [taper(1.2, 0.33, 0.12), M(-1.45, 0.36, 0.55, 0, 0, Math.PI, 1, 0.7, 0.8)],
        [taper(1.2, 0.33, 0.12), M(-1.45, 0.36, -0.55, 0, 0, Math.PI, 1, 0.7, 0.8)],
        [box(1.8, 0.42, 0.52), M(-0.95, 0.8, 0)],                      // engine cover
        [taper(0.9, 0.26, 0.1), M(-2.1, 0.74, 0, 0, 0, Math.PI, 1, 0.8, 0.9)],
        [box(0.42, 0.36, 0.34), M(-0.05, 1.08, 0)],                    // airbox
        [box(1.3, 0.32, 0.03), M(-1.25, 1.12, 0)],                     // shark fin
        [box(0.55, 0.06, 1.0), M(-2.3, 1.05, 0)],                      // rear wing main plane
        [box(0.85, 0.72, 0.04), M(-2.3, 0.78, 0.53)],                  // rear endplates
        [box(0.85, 0.72, 0.04), M(-2.3, 0.78, -0.53)],
        [box(0.34, 0.04, 1.72), M(3.0, 0.2, 0, 0, 0, 0.15)],           // front wing flap
        [box(0.7, 0.26, 0.03), M(3.05, 0.18, 0.97)],                   // front endplates
        [box(0.7, 0.26, 0.03), M(3.05, 0.18, -0.97)]
    ]);
    const carbon = merge([
        [box(3.9, 0.05, 1.45), M(-0.15, 0.1, 0)],                      // floor
        [box(0.6, 0.26, 1.1), M(-2.3, 0.22, 0, 0, 0, -0.35)],          // diffuser
        [box(0.55, 0.05, 1.95), M(3.05, 0.11, 0)],                     // front wing main plane
        [box(0.32, 0.05, 1.0), M(-2.15, 1.22, 0, 0, 0, -0.25)],        // rear wing flap
        [box(0.08, 0.5, 0.05), M(-2.2, 0.8, 0)],                       // rear wing pillar
        [box(0.85, 0.24, 0.56), M(0.65, 0.72, 0)],                     // cockpit
        [new THREE.TorusGeometry(0.34, 0.035, 6, 14, Math.PI), M(0.45, 0.86, 0, 0, Math.PI / 2, 0, 1, 0.6, 1.25)], // halo
        [box(0.06, 0.22, 0.06), M(0.85, 0.85, 0, 0, 0, -0.5)],         // halo pillar
        [box(0.12, 0.08, 0.16), M(0.85, 0.82, 0.5)],                   // mirrors
        [box(0.12, 0.08, 0.16), M(0.85, 0.82, -0.5)],
        [box(0.1, 0.05, 0.08), M(-0.05, 1.29, 0)],                     // T-cam
        // Suspension arms to the four wheels.
        ...[[1.75, 0.3], [1.75, 0.5], [-1.65, 0.3], [-1.65, 0.52]].flatMap(([x, y]) => [
            [box(0.06, 0.04, 0.6), M(x, y, 0.62)],
            [box(0.06, 0.04, 0.6), M(x, y, -0.62)]
        ])
    ]);
    const front = new THREE.CylinderGeometry(0.34, 0.34, 0.34, 18); front.rotateX(Math.PI / 2);
    const rear = new THREE.CylinderGeometry(0.36, 0.36, 0.44, 18); rear.rotateX(Math.PI / 2);
    const rim = new THREE.CylinderGeometry(0.21, 0.21, 0.02, 12); rim.rotateX(Math.PI / 2);
    const helmet = new THREE.SphereGeometry(0.17, 12, 8);
    const shadow = new THREE.PlaneGeometry(5.6, 2.2); shadow.rotateX(-Math.PI / 2);
    const number = new THREE.PlaneGeometry(0.9, 0.38); number.rotateX(-Math.PI / 2);
    return { body, carbon, front, rear, rim, helmet, shadow, number };
})();

const tyre = new THREE.MeshLambertMaterial({ color: '#141414' });
const rimMat = new THREE.MeshLambertMaterial({ color: '#8d9399' });
const shadowMat = new THREE.MeshBasicMaterial({ color: '#000', transparent: true, opacity: 0.32, depthWrite: false });

function label(text, color) {
    const tex = canvasTexture(128, 48, (c, w, h) => {
        c.fillStyle = 'rgba(15,17,18,0.78)';
        c.fillRect(0, 0, w, h);
        c.fillStyle = color;
        c.fillRect(0, h - 6, w, 6);
        c.fillStyle = '#fff';
        c.font = 'bold 30px Archivo, sans-serif';
        c.textAlign = 'center';
        c.textBaseline = 'middle';
        c.fillText(text, w / 2, h / 2 - 2);
    }, false);
    const sprite = new THREE.Sprite(new THREE.SpriteMaterial({ map: tex, depthTest: false, transparent: true }));
    sprite.scale.set(2.4, 0.9, 1);
    sprite.position.y = 2.3;
    sprite.renderOrder = 10;
    return sprite;
}

/** Readable text colour on a team colour. */
function ink(color) {
    const c = new THREE.Color(color);
    return c.r * 0.3 + c.g * 0.59 + c.b * 0.11 > 0.55 ? '#111' : '#fff';
}

/** An open-wheel car, nose along +x, in the team's colour. */
export function makeCar(color, code) {
    const body = new THREE.MeshLambertMaterial({ color });
    const carbon = new THREE.MeshLambertMaterial({ color: '#1c1e20' });
    const helmetMat = new THREE.MeshLambertMaterial({ color: '#f2d21b' });
    const car = new THREE.Group();
    const add = (geo, mat, x = 0, y = 0, z = 0) => { const m = new THREE.Mesh(geo, mat); m.position.set(x, y, z); car.add(m); return m; };
    add(carGeometry.body, body);
    add(carGeometry.carbon, carbon);
    add(carGeometry.helmet, helmetMat, 0.3, 0.92, 0);
    const numberTex = canvasTexture(128, 54, (c, w, h) => {
        c.fillStyle = color; c.fillRect(0, 0, w, h);
        c.fillStyle = ink(color);
        c.font = 'bold 40px Archivo, sans-serif';
        c.textAlign = 'center'; c.textBaseline = 'middle';
        c.fillText(code, w / 2, h / 2 + 2);
    }, false);
    const plate = add(carGeometry.number, new THREE.MeshBasicMaterial({ map: numberTex }), -0.95, 1.015, 0);
    plate.rotation.y = -Math.PI / 2;
    const wheels = [], front = [];
    for (const [x, z] of [[1.75, 0.94], [1.75, -0.94], [-1.65, 0.96], [-1.65, -0.96]]) {
        const pivot = new THREE.Group();
        pivot.position.set(x, x > 0 ? 0.34 : 0.36, z);
        const wheel = new THREE.Mesh(x > 0 ? carGeometry.front : carGeometry.rear, tyre);
        const r = new THREE.Mesh(carGeometry.rim, rimMat);
        r.position.z = Math.sign(z) * (x > 0 ? 0.175 : 0.225);
        wheel.add(r);
        pivot.add(wheel);
        car.add(pivot);
        wheels.push(wheel);
        if (x > 0) front.push(pivot);
    }
    const shadow = add(carGeometry.shadow, shadowMat, 0, 0.07, 0);
    shadow.renderOrder = -1;
    const tag = label(code, color);
    car.add(tag);
    car.rotation.order = 'YZX';
    car.userData = { wheels, front, tag, spin: 0, body, fade: [body, carbon, helmetMat] };
    return car;
}

/** Shows a car as a see-through ghost or solid. */
export function ghostCar(car, ghost) {
    for (const m of car.userData.fade) {
        m.transparent = ghost;
        m.opacity = ghost ? 0.5 : 1;
    }
}

/** Places a car and turns its wheels. Heading follows the game's convention (forward = cos h, sin h). */
export function poseCar(car, x, z, heading, speed, steer, dt, y = 0, pitch = 0) {
    car.position.set(x, y, z);
    car.rotation.y = -heading;
    car.rotation.z = pitch;
    const u = car.userData;
    u.spin += (speed / 0.34) * dt;
    for (const w of u.wheels) w.rotation.z = -u.spin;
    for (const f of u.front) f.rotation.y = -steer * 0.35;
}
