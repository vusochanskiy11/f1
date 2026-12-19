// Physics view of a track. Mirrors F1Game.Core/Track/TrackModel.cs line for line.
const WINDOW = 25;
const LOST = 60;

export class TrackModel {
    constructor(spec) {
        this.spec = spec;
        const n = spec.center.length / 2;
        this.n = n;
        this.x = new Float64Array(n);
        this.z = new Float64Array(n);
        for (let i = 0; i < n; i++) {
            this.x[i] = spec.center[2 * i];
            this.z[i] = spec.center[2 * i + 1];
        }
        this.s = new Float64Array(n);
        this.segLen = new Float64Array(n);
        this.tx = new Float64Array(n);
        this.tz = new Float64Array(n);
        let total = 0;
        for (let i = 0; i < n; i++) {
            const j = (i + 1) % n;
            const dx = this.x[j] - this.x[i], dz = this.z[j] - this.z[i];
            const len = Math.sqrt(dx * dx + dz * dz);
            this.s[i] = total;
            this.segLen[i] = len;
            this.tx[i] = len > 0 ? dx / len : 1;
            this.tz[i] = len > 0 ? dz / len : 0;
            total += len;
        }
        this.length = total;
        this.halfWidth = spec.halfWidthM;
        this.runoffLeft = spec.runoffLeft;
        this.runoffRight = spec.runoffRight;
        this.elevation = spec.elevation || new Float64Array(n);
        this.ground = spec.ground || new Float64Array(n);
    }

    locate(x, z, hint) {
        let best = this.search(x, z, hint - WINDOW, hint + WINDOW);
        if (best.d2 > LOST * LOST) best = this.search(x, z, 0, this.n - 1);
        return best;
    }

    search(x, z, from, to) {
        const n = this.n;
        let bestD = Infinity, seg = 0, s = 0, offset = 0, bt = 0;
        for (let k = from; k <= to; k++) {
            const i = ((k % n) + n) % n;
            const rx = x - this.x[i], rz = z - this.z[i];
            let t = this.segLen[i] > 0 ? (rx * this.tx[i] + rz * this.tz[i]) / this.segLen[i] : 0;
            if (t < 0) t = 0;
            else if (t > 1) t = 1;
            const px = this.x[i] + this.tx[i] * this.segLen[i] * t, pz = this.z[i] + this.tz[i] * this.segLen[i] * t;
            const dx = x - px, dz = z - pz;
            const d2 = dx * dx + dz * dz;
            if (d2 < bestD) {
                bestD = d2;
                seg = i;
                s = this.s[i] + this.segLen[i] * t;
                offset = -dx * this.tz[i] + dz * this.tx[i];
                bt = t;
            }
        }
        return { seg, s, offset, t: bt, d2: bestD };
    }

    runoffAt(pos) {
        const side = pos.offset >= 0 ? this.runoffRight : this.runoffLeft;
        const a = side[pos.seg], b = side[(pos.seg + 1) % this.n];
        if (a < 0 || b < 0) return -1;
        return a + (b - a) * pos.t;
    }

    indexAt(s) {
        s = this.wrap(s);
        let lo = 0, hi = this.n - 1;
        while (lo < hi) {
            const mid = (lo + hi + 1) >> 1;
            if (this.s[mid] <= s) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /** Rise per metre of segment seg; positive is uphill. */
    slopeAt(seg) { return this.segLen[seg] > 0 ? (this.elevation[(seg + 1) % this.n] - this.elevation[seg]) / this.segLen[seg] : 0; }

    /** Road height at a distance along the track (hills, bridges and their ramps). */
    elevationAt(s) {
        s = this.wrap(s);
        const i = this.indexAt(s);
        const t = this.segLen[i] > 0 ? (s - this.s[i]) / this.segLen[i] : 0;
        return this.elevation[i] + (this.elevation[(i + 1) % this.n] - this.elevation[i]) * t;
    }

    wrap(s) { return ((s % this.length) + this.length) % this.length; }

    pointAt(s, offset) {
        s = this.wrap(s);
        const i = this.indexAt(s);
        const t = this.segLen[i] > 0 ? (s - this.s[i]) / this.segLen[i] : 0;
        const x = this.x[i] + this.tx[i] * this.segLen[i] * t, z = this.z[i] + this.tz[i] * this.segLen[i] * t;
        return { x: x - this.tz[i] * offset, z: z + this.tx[i] * offset, heading: Math.atan2(this.tz[i], this.tx[i]) };
    }
}
