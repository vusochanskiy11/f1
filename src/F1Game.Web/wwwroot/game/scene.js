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
        const a = inner(i), b = outer(i);
        pos.set([track.x[i] + normals.nx[i] * a, y, track.z[i] + normals.nz[i] * a,
                 track.x[i] + normals.nx[i] * b, y, track.z[i] + normals.nz[i] * b], k * 6);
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

/** Vertical wall following an offset line, split into runs where a barrier exists. */
function walls(track, normals, side, runoff, material, group) {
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
            pos.set([x, 0, z, x, 1.1, z], k * 6);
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
    const ground = new THREE.Mesh(new THREE.PlaneGeometry(size, size), new THREE.MeshLambertMaterial({ map: tex.grass }));
    ground.rotation.x = -Math.PI / 2;
    ground.position.set((minX + maxX) / 2, Y.ground, (minZ + maxZ) / 2);
    scene.add(ground);

    const n = track.n;
    const runL = i => spec.runoffLeft[i] < 0 ? 3 : spec.runoffLeft[i];
    const runR = i => spec.runoffRight[i] < 0 ? 3 : spec.runoffRight[i];
    tex.gravel.repeat.set(4, 1);
    const gravel = new THREE.MeshLambertMaterial({ map: tex.gravel, side: THREE.DoubleSide });
    scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, i => -(w + runL(i)), () => -w, Y.runoff, 20), gravel));
    scene.add(new THREE.Mesh(ribbon(track, normals, 0, n, () => w, i => w + runR(i), Y.runoff, 20), gravel));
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
    walls(track, normals, -1, spec.runoffLeft, barrierMat, barriers);
    walls(track, normals, 1, spec.runoffRight, barrierMat, barriers);
    scene.add(barriers);

    // Start line and grid boxes.
    const heading0 = Math.atan2(track.tz[0], track.tx[0]);
    const start = new THREE.Mesh(new THREE.PlaneGeometry(1.6, 2 * w), new THREE.MeshBasicMaterial({ map: tex.checker, side: THREE.DoubleSide }));
    start.rotation.order = 'YXZ';
    start.rotation.set(-Math.PI / 2, -heading0, 0);
    start.position.set(track.x[0], Y.kerb, track.z[0]);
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
        if (d.kind === 'gantry') lights = gantry(scene, d, decorMat.pillar);
        else if (d.kind === 'stand') stand(scene, d, decorMat);
    }
    if (trees.length) {
        const crown = new THREE.InstancedMesh(new THREE.ConeGeometry(1, 2.2, 7), new THREE.MeshLambertMaterial({ color: '#2f5a2a' }), trees.length);
        const trunk = new THREE.InstancedMesh(new THREE.CylinderGeometry(0.15, 0.2, 1, 5), new THREE.MeshLambertMaterial({ color: '#5a4030' }), trees.length);
        const m = new THREE.Matrix4(), q = new THREE.Quaternion();
        trees.forEach((t, i) => {
            m.compose(new THREE.Vector3(t.x, t.size * 0.25 + t.size * 0.55, t.z), q, new THREE.Vector3(t.size * 0.32, t.size * 0.5, t.size * 0.32));
            crown.setMatrixAt(i, m);
            m.compose(new THREE.Vector3(t.x, t.size * 0.15, t.z), q, new THREE.Vector3(1, t.size * 0.3, 1));
            trunk.setMatrixAt(i, m);
        });
        scene.add(crown, trunk);
    }
    return { scene, lights };
}

function gantry(scene, d, material) {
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
    group.position.set(d.x, 0, d.z);
    group.rotation.y = -d.yaw;
    scene.add(group);
    return lights;
}

function stand(scene, d, m) {
    const group = new THREE.Group();
    for (let row = 0; row < 5; row++) {
        const step = new THREE.Mesh(new THREE.BoxGeometry(d.size, 1, 1.6), row % 2 ? m.stand : m.seats);
        step.position.set(0, 0.5 + row, -row * 1.6);
        step.scale.y = 1 + row;
        step.position.y = (1 + row) / 2;
        group.add(step);
    }
    const roof = new THREE.Mesh(new THREE.BoxGeometry(d.size + 2, 0.3, 9), m.roof);
    roof.position.set(0, 7.5, -3.2);
    group.add(roof);
    group.position.set(d.x, 0, d.z);
    group.rotation.y = -d.yaw;
    scene.add(group);
    return group;
}

// ---- Cars ----

const carGeometry = (() => {
    const g = {};
    g.tub = new THREE.BoxGeometry(3.6, 0.42, 0.78);
    g.nose = new THREE.BoxGeometry(1.5, 0.26, 0.36);
    g.pod = new THREE.BoxGeometry(1.9, 0.42, 1.55);
    g.cover = new THREE.BoxGeometry(1.7, 0.5, 0.5);
    g.cockpit = new THREE.BoxGeometry(0.75, 0.3, 0.55);
    g.fwing = new THREE.BoxGeometry(0.4, 0.07, 1.9);
    g.rwing = new THREE.BoxGeometry(0.35, 0.08, 1.05);
    g.plate = new THREE.BoxGeometry(0.7, 0.55, 0.05);
    g.wheel = new THREE.CylinderGeometry(0.34, 0.34, 0.38, 14);
    g.wheel.rotateX(Math.PI / 2);
    g.shadow = new THREE.PlaneGeometry(5.4, 2.1);
    g.shadow.rotateX(-Math.PI / 2);
    return g;
})();

const dark = new THREE.MeshLambertMaterial({ color: '#1c1e20' });
const tyre = new THREE.MeshLambertMaterial({ color: '#141414' });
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

/** A low-poly open-wheel car, nose along +x, in the team's colour. */
export function makeCar(color, code) {
    const body = new THREE.MeshLambertMaterial({ color });
    const car = new THREE.Group();
    const add = (geo, mat, x, y, z) => { const m = new THREE.Mesh(geo, mat); m.position.set(x, y, z); car.add(m); return m; };
    add(carGeometry.tub, body, 0, 0.42, 0);
    add(carGeometry.nose, body, 2.4, 0.33, 0);
    add(carGeometry.pod, body, -0.3, 0.38, 0);
    add(carGeometry.cover, body, -1.0, 0.82, 0);
    add(carGeometry.cockpit, dark, 0.55, 0.72, 0);
    add(carGeometry.fwing, dark, 3.05, 0.14, 0);
    add(carGeometry.rwing, body, -2.15, 0.98, 0);
    add(carGeometry.rwing, dark, -2.15, 0.72, 0);
    add(carGeometry.plate, dark, -2.15, 0.78, 0.55);
    add(carGeometry.plate, dark, -2.15, 0.78, -0.55);
    const wheels = [], front = [];
    for (const [x, z] of [[1.75, 0.92], [1.75, -0.92], [-1.65, 0.92], [-1.65, -0.92]]) {
        const pivot = new THREE.Group();
        pivot.position.set(x, 0.34, z);
        const wheel = new THREE.Mesh(carGeometry.wheel, tyre);
        pivot.add(wheel);
        car.add(pivot);
        wheels.push(wheel);
        if (x > 0) front.push(pivot);
    }
    const shadow = new THREE.Mesh(carGeometry.shadow, shadowMat);
    shadow.position.y = 0.07;
    car.add(shadow);
    const tag = label(code, color);
    car.add(tag);
    car.userData = { wheels, front, tag, spin: 0, body };
    return car;
}

/** Places a car and turns its wheels. Heading follows the game's convention (forward = cos h, sin h). */
export function poseCar(car, x, z, heading, speed, steer, dt) {
    car.position.set(x, 0, z);
    car.rotation.y = -heading;
    const u = car.userData;
    u.spin += (speed / 0.34) * dt;
    for (const w of u.wheels) w.rotation.z = -u.spin;
    for (const f of u.front) f.rotation.y = -steer * 0.35;
}
