// Shared by every page: API address, the anonymous player identity, and the 3D map cache.
export const apiBase = (document.querySelector('meta[name=api-base]')?.content || '').replace(/\/$/, '');

export function api(path) { return apiBase + path; }

export function socketUrl(path) {
    const base = apiBase || location.origin;
    return base.replace(/^http/, 'ws') + path;
}

/** Anonymous id kept in this browser; reconnecting with it gives your car back. */
export function playerToken() {
    let token = localStorage.getItem('f1game.token');
    if (!token || token.length < 16) {
        token = crypto.randomUUID ? crypto.randomUUID() : Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join('');
        localStorage.setItem('f1game.token', token);
    }
    return token;
}

export function nickname() { return localStorage.getItem('f1game.nickname') || ''; }
export function setNickname(name) { localStorage.setItem('f1game.nickname', name.trim().slice(0, 16)); }

export async function getJson(path) {
    const response = await fetch(api(path), { headers: { accept: 'application/json' } });
    if (!response.ok) throw new Error(`${response.status} ${response.statusText}`);
    return response.json();
}

// ---- IndexedDB cache of generated maps, keyed by slug/layout and checked by hash ----

function openDb() {
    return new Promise((resolve, reject) => {
        const request = indexedDB.open('f1game', 1);
        request.onupgradeneeded = () => request.result.createObjectStore('meshes');
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    });
}

async function idb(mode, fn) {
    try {
        const db = await openDb();
        return await new Promise((resolve, reject) => {
            const tx = db.transaction('meshes', mode);
            const request = fn(tx.objectStore('meshes'));
            request.onsuccess = () => resolve(request.result);
            request.onerror = () => reject(request.error);
        });
    } catch {
        return undefined;
    }
}

/** The map for a layout: from IndexedDB when the hash still matches, otherwise from the API. */
export async function loadMesh(slug, layoutId, hash) {
    const key = `${slug}/${layoutId}`;
    const cached = await idb('readonly', store => store.get(key));
    if (cached && cached.hash === hash) return cached;
    const spec = await getJson(`/api/tracks/${encodeURIComponent(slug)}/layouts/${encodeURIComponent(layoutId)}/mesh`);
    await idb('readwrite', store => store.put(spec, key));
    return spec;
}

export function clock(ms) {
    if (ms == null) return '–';
    const total = Math.max(0, ms) / 1000;
    const m = Math.floor(total / 60);
    const s = total - m * 60;
    return m > 0 ? `${m}:${s.toFixed(3).padStart(6, '0')}` : s.toFixed(3);
}

export function el(tag, attrs = {}, ...children) {
    const node = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs)) {
        if (v == null || v === false) continue;
        if (k === 'class') node.className = v;
        else if (k === 'style' && typeof v === 'object') Object.assign(node.style, v);
        else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
        else node.setAttribute(k, v === true ? '' : v);
    }
    for (const child of children.flat()) {
        if (child == null || child === false) continue;
        node.append(child.nodeType ? child : document.createTextNode(String(child)));
    }
    return node;
}
