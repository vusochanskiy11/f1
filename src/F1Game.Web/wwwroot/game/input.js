// Keyboard, gamepad, touch wheel/pedals and tilt steering, merged into one control state.
const clamp = (v, lo, hi) => (v < lo ? lo : v > hi ? hi : v);

export class Controls {
    constructor(root) {
        this.keys = new Set();
        this.steer = 0;
        this.touch = { steer: 0, gas: 0, brake: 0, drs: false, active: false };
        this.tilt = { on: false, zero: 0, value: 0, invert: localStorage.getItem('f1game.tiltInvert') === '1' };
        this.oneShot = { reset: false, camera: false };
        this.drsLatch = false;

        addEventListener('keydown', e => {
            if (e.target instanceof HTMLInputElement) return;
            this.keys.add(e.code);
            if (e.code === 'KeyR') this.oneShot.reset = true;
            if (e.code === 'KeyC') this.oneShot.camera = true;
            if (['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Space'].includes(e.code)) e.preventDefault();
        });
        addEventListener('keyup', e => this.keys.delete(e.code));
        addEventListener('blur', () => this.keys.clear());
        this.bindTouch(root);
    }

    bindTouch(root) {
        const zone = root.querySelector('[data-steer]');
        const knob = root.querySelector('[data-knob]');
        let pointer = null, x0 = 0;
        const width = () => Math.max(120, zone.clientWidth * 0.32);
        zone.addEventListener('pointerdown', e => {
            if (this.tilt.on) return;
            pointer = e.pointerId;
            x0 = e.clientX;
            try { zone.setPointerCapture(pointer); } catch { /* pointer already gone */ }
            this.touch.active = true;
        });
        zone.addEventListener('pointermove', e => {
            if (e.pointerId !== pointer) return;
            this.touch.steer = clamp((e.clientX - x0) / width(), -1, 1);
            knob.style.transform = `translateX(${this.touch.steer * 60}px) rotate(${this.touch.steer * 90}deg)`;
        });
        const release = e => {
            if (e.pointerId !== pointer) return;
            pointer = null;
            this.touch.steer = 0;
            knob.style.transform = '';
        };
        zone.addEventListener('pointerup', release);
        zone.addEventListener('pointercancel', release);

        for (const [name, prop] of [['gas', 'gas'], ['brake', 'brake'], ['drs', 'drs']]) {
            const button = root.querySelector(`[data-${name}]`);
            const held = new Set();
            const update = () => {
                this.touch[prop] = prop === 'drs' ? held.size > 0 : held.size > 0 ? 1 : 0;
                button.classList.toggle('held', held.size > 0);
            };
            button.addEventListener('pointerdown', e => { held.add(e.pointerId); try { button.setPointerCapture(e.pointerId); } catch { /* pointer already gone */ } this.touch.active = true; update(); e.preventDefault(); });
            for (const type of ['pointerup', 'pointercancel', 'lostpointercapture']) button.addEventListener(type, e => { held.delete(e.pointerId); update(); });
        }
        root.querySelector('[data-reset]')?.addEventListener('click', () => { this.oneShot.reset = true; });
        root.querySelector('[data-camera]')?.addEventListener('click', () => { this.oneShot.camera = true; });
        root.querySelector('[data-tilt]')?.addEventListener('click', e => this.toggleTilt(e.currentTarget));
    }

    async toggleTilt(button) {
        if (this.tilt.on) {
            this.tilt.on = false;
            button.setAttribute('aria-pressed', 'false');
            return;
        }
        // iOS asks for permission, and only from a tap.
        if (typeof DeviceMotionEvent !== 'undefined' && typeof DeviceMotionEvent.requestPermission === 'function') {
            try { if (await DeviceMotionEvent.requestPermission() !== 'granted') return; } catch { return; }
        }
        if (!this.motionBound) {
            addEventListener('devicemotion', e => {
                const g = e.accelerationIncludingGravity;
                if (!g || g.y == null) return;
                const angle = screen.orientation?.angle ?? window.orientation ?? 90;
                // In landscape the device's y axis is horizontal; turning the phone like a wheel tips it.
                this.tilt.value = (angle === 270 || angle === -90 ? -g.y : g.y);
            });
            this.motionBound = true;
        }
        setTimeout(() => { this.tilt.zero = this.tilt.value; }, 150);
        this.tilt.on = true;
        button.setAttribute('aria-pressed', 'true');
    }

    calibrateTilt() { this.tilt.zero = this.tilt.value; }

    invertTilt() {
        this.tilt.invert = !this.tilt.invert;
        localStorage.setItem('f1game.tiltInvert', this.tilt.invert ? '1' : '0');
    }

    /** Current controls; call once per physics input sample. */
    poll(dt) {
        const k = this.keys;
        const left = k.has('ArrowLeft') || k.has('KeyA');
        const right = k.has('ArrowRight') || k.has('KeyD');
        let throttle = k.has('ArrowUp') || k.has('KeyW') ? 1 : 0;
        let brake = k.has('ArrowDown') || k.has('KeyS') ? 1 : 0;
        let drs = k.has('Space') || k.has('ShiftLeft') || k.has('ShiftRight');

        // Keys steer progressively so a tap is a small correction.
        const target = (right ? 1 : 0) - (left ? 1 : 0);
        const rate = target === 0 ? 5 : Math.sign(target) !== Math.sign(this.steer) ? 6 : 2.6;
        this.steer += clamp(target - this.steer, -rate * dt, rate * dt);
        let steer = this.steer;

        const pad = navigator.getGamepads?.().find(p => p && p.connected);
        if (pad) {
            const axis = pad.axes[0] ?? 0;
            if (Math.abs(axis) > 0.08) steer = Math.sign(axis) * ((Math.abs(axis) - 0.08) / 0.92) ** 1.4;
            throttle = Math.max(throttle, pad.buttons[7]?.value ?? 0);
            brake = Math.max(brake, pad.buttons[6]?.value ?? 0);
            drs ||= !!pad.buttons[0]?.pressed;
            if (pad.buttons[3]?.pressed && !this.padReset) this.oneShot.reset = true;
            this.padReset = !!pad.buttons[3]?.pressed;
            if (pad.buttons[5]?.pressed && !this.padCamera) this.oneShot.camera = true;
            this.padCamera = !!pad.buttons[5]?.pressed;
        }

        if (this.tilt.on) {
            const value = (this.tilt.value - this.tilt.zero) / 4.5 * (this.tilt.invert ? -1 : 1);
            steer = clamp(Math.abs(value) < 0.04 ? 0 : value, -1, 1);
        } else if (this.touch.steer !== 0) steer = this.touch.steer;
        throttle = Math.max(throttle, this.touch.gas);
        brake = Math.max(brake, this.touch.brake);
        drs ||= this.touch.drs;

        const reset = this.oneShot.reset;
        const camera = this.oneShot.camera;
        this.oneShot.reset = this.oneShot.camera = false;
        return { steer: clamp(steer, -1, 1), throttle, brake, drs, reset, camera };
    }
}
