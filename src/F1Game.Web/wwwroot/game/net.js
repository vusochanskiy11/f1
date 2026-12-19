// Room socket: JSON text for lobby events, binary for inputs (14 bytes) and snapshots.
// The binary layouts match F1Game.Core/Protocol/Wire.cs.
import { socketUrl, playerToken, nickname } from '../js/common.js';

export const Phase = ['Lobby', 'Loading', 'Countdown', 'Racing', 'Finished'];
export const CarFlags = { IsBot: 1, AiStandIn: 2, Ghost: 4, InPitLane: 8, Finished: 16, Dnf: 32, OffTrack: 64, DrsActive: 128 };
export const InputFlags = { Drs: 1, Boost: 2, ResetCar: 4, HornPing: 8 };
const HEADER = 23, CAR = 30;

export function decodeSnapshot(buffer) {
    const v = new DataView(buffer);
    const snap = {
        kind: v.getUint8(0),
        generation: v.getUint16(1, true),
        tick: v.getUint32(3, true),
        unixMs: Number(v.getBigInt64(7, true)),
        phase: Phase[v.getUint8(15)],
        count: v.getUint8(16),
        leaderLap: v.getUint8(17),
        mask: v.getUint32(18, true),
        cars: []
    };
    for (let at = HEADER; at + CAR <= buffer.byteLength; at += CAR) {
        snap.cars.push({
            slot: v.getUint8(at),
            ack: v.getUint32(at + 1, true),
            x: v.getInt32(at + 5, true) / 100,
            z: v.getInt32(at + 9, true) / 100,
            heading: v.getInt16(at + 13, true) / 100 * Math.PI / 180,
            vLong: v.getInt16(at + 15, true) / 10,
            offset: v.getInt16(at + 17, true) / 100,
            progress: v.getFloat32(at + 19, true),
            lap: v.getUint8(at + 23),
            sector: v.getUint8(at + 24),
            rank: v.getUint8(at + 25),
            flags: v.getUint16(at + 26, true),
            vLat: v.getInt16(at + 28, true) / 100
        });
    }
    return snap;
}

export function encodeInput(seq, lastTick, steer, throttle, brake, flags) {
    const buffer = new ArrayBuffer(14);
    const v = new DataView(buffer);
    v.setUint32(0, seq, true);
    v.setUint32(4, lastTick, true);
    v.setInt8(8, Math.max(-127, Math.min(127, Math.round(steer * 127))));
    v.setUint8(9, Math.max(0, Math.min(255, Math.round(throttle * 255))));
    v.setUint8(10, Math.max(0, Math.min(255, Math.round(brake * 255))));
    v.setUint8(11, flags);
    v.setUint16(12, performance.now() & 0xffff, true);
    return buffer;
}

/** Keeps a socket to a room open, reconnecting with the same player token after drops. */
export class RoomSocket {
    constructor(code, handlers) {
        this.code = code;
        this.handlers = handlers;
        this.retry = 0;
        this.closed = false;
        this.open();
    }

    open() {
        const url = socketUrl(`/ws/rooms/${encodeURIComponent(this.code)}?token=${encodeURIComponent(playerToken())}&name=${encodeURIComponent(nickname() || 'Driver')}`);
        const ws = new WebSocket(url);
        ws.binaryType = 'arraybuffer';
        this.ws = ws;
        ws.onopen = () => { this.retry = 0; this.handlers.open?.(); };
        ws.onmessage = e => {
            if (typeof e.data === 'string') {
                const message = JSON.parse(e.data);
                if (message.t === 'ping') this.send({ t: 'pong' });
                this.handlers.message?.(message);
            } else {
                this.handlers.snapshot?.(decodeSnapshot(e.data));
            }
        };
        ws.onclose = e => {
            this.handlers.close?.(e);
            if (this.closed || e.code === 1008 || e.code === 4404) return;
            const wait = Math.min(8000, 500 * 2 ** this.retry++);
            setTimeout(() => this.open(), wait);
        };
    }

    get connected() { return this.ws?.readyState === WebSocket.OPEN; }
    send(message) { if (this.connected) this.ws.send(JSON.stringify(message)); }
    sendBinary(buffer) { if (this.connected) this.ws.send(buffer); }
    close() { this.closed = true; this.ws?.close(); }
}
