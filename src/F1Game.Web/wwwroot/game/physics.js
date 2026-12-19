// Client-side prediction. Mirrors F1Game.Core/Physics/CarPhysics.cs line for line: change both together.
export const DT = 1 / 60;
export const KERB_WIDTH = 1.2;
export const CAR_HALF_WIDTH = 1.0;
export const GRAVITY = 9.81;

export const PRESETS = {
    ArcadeSim: { maxDrive: 13, powerPerMass: 940, dragK: 0.0012, rolling: 0.15, brakeBase: 18, brakeAero: 0.004, gripBase: 16, gripAero: 0.0045, wheelbase: 3.6, steerMax: 0.38, steerFalloff: 25, yawOverGrip: 1.12 },
    Arcade: { maxDrive: 14, powerPerMass: 1000, dragK: 0.0012, rolling: 0.15, brakeBase: 21, brakeAero: 0.0045, gripBase: 20, gripAero: 0.0055, wheelbase: 3.6, steerMax: 0.42, steerFalloff: 22, yawOverGrip: 1.1 }
};

const clamp = (v, lo, hi) => (v < lo ? lo : v > hi ? hi : v);

export function newCar() {
    return { x: 0, z: 0, heading: 0, vLong: 0, vLat: 0, seg: 0, s: 0, offset: 0, tyreLaps: 0, offTrack: false, hitWall: false };
}

export function step(c, input, track, p, dragMul, skill) {
    const steer = clamp(input.steer, -1, 1);
    const throttle = clamp(input.throttle, 0, 1);
    const brake = clamp(input.brake, 0, 1);

    const edge = Math.abs(c.offset) - track.halfWidth;
    let surface = 1, rough = 0;
    if (edge > KERB_WIDTH) { surface = 0.55; rough = 3; }
    else if (edge > 0) surface = 0.92;
    c.offTrack = edge > KERB_WIDTH;
    const wear = 1 - Math.min(0.06, 0.003 * c.tyreLaps);
    const grip = surface * wear * skill;

    let v = c.vLong;
    const speed = Math.abs(v);
    const latLimit = grip * (p.gripBase + p.gripAero * v * v);

    if (v < 0 || (v < 0.3 && brake > 0.5 && throttle < 0.05)) {
        v += throttle * 10 * DT;
        if (brake > 0) v = Math.max(-8 * brake, v - 5 * brake * DT);
        else if (throttle === 0) v = Math.min(0, v + 3 * DT);
    } else {
        const drive = throttle * Math.min(p.maxDrive, p.powerPerMass / Math.max(v, 5)) * (0.97 + 0.03 * skill);
        const drag = p.dragK * dragMul * v * v + p.rolling + rough;
        const braking = brake * (p.brakeBase + p.brakeAero * v * v) * surface;
        const climb = GRAVITY * track.slopeAt(c.seg);
        v = Math.max(0, v + (drive - drag - braking - climb) * DT);
    }

    const angle = steer * p.steerMax / (1 + speed / p.steerFalloff);
    let yaw = v * Math.tan(angle) / p.wheelbase;
    const yawMax = latLimit * p.yawOverGrip / Math.max(speed, 1);
    yaw = clamp(yaw, -yawMax, yawMax);
    const turn = yaw * DT;
    c.heading += turn;
    if (c.heading > Math.PI) c.heading -= 2 * Math.PI;
    else if (c.heading < -Math.PI) c.heading += 2 * Math.PI;

    const cos = Math.cos(turn), sin = Math.sin(turn);
    let vLong = v * cos + c.vLat * sin;
    let vLat = -v * sin + c.vLat * cos;
    const hold = latLimit * DT;
    const slide = Math.abs(vLat);
    vLat = slide <= hold ? 0 : vLat - Math.sign(vLat) * hold;
    if (slide > 0.5 && vLong > 0) vLong = Math.max(0, vLong - 0.4 * Math.min(slide, 10) * DT);
    c.vLong = vLong;
    c.vLat = vLat;

    const fx = Math.cos(c.heading), fz = Math.sin(c.heading);
    let wx = vLong * fx - vLat * fz, wz = vLong * fz + vLat * fx;
    c.x += wx * DT;
    c.z += wz * DT;

    let pos = track.locate(c.x, c.z, c.seg);
    c.hitWall = false;
    const runoff = track.runoffAt(pos);
    if (runoff >= 0) {
        const limit = track.halfWidth + runoff - CAR_HALF_WIDTH;
        if (Math.abs(pos.offset) > limit) {
            const side = Math.sign(pos.offset);
            const nx = -track.tz[pos.seg] * side, nz = track.tx[pos.seg] * side;
            const push = Math.abs(pos.offset) - limit;
            c.x -= nx * push;
            c.z -= nz * push;
            const into = wx * nx + wz * nz;
            if (into > 0) {
                wx -= into * 1.25 * nx;
                wz -= into * 1.25 * nz;
            }
            wx *= 0.985;
            wz *= 0.985;
            c.vLong = wx * fx + wz * fz;
            c.vLat = -wx * fz + wz * fx;
            c.hitWall = true;
            pos = track.locate(c.x, c.z, pos.seg);
        }
    }
    c.seg = pos.seg;
    c.s = pos.s;
    c.offset = pos.offset;
}
