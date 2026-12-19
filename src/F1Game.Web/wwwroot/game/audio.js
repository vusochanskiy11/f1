// Race sounds, all synthesised with Web Audio (no sound files): engine with gear changes, tyre squeal
// under braking and sliding, kerb and grass rumble, wind, nearby cars, impacts, start beeps, DRS,
// lap and finish chimes. Browsers only allow sound after a tap or key press, so it starts on the first one.

const GEARS = [0, 22, 32, 42, 52, 62, 72, 83, 999]; // top speed of each gear, m/s

export class RaceAudio {
    constructor() {
        this.enabled = localStorage.getItem('f1game.sound') !== 'off';
        this.ctx = null;
        this.gear = 1;
        this.rpm = 4000;
        this.lastImpact = 0;
        const start = () => this.start();
        addEventListener('pointerdown', start, { once: false, passive: true });
        addEventListener('keydown', start, { once: false });
    }

    start() {
        if (!this.enabled) return;
        if (this.ctx) { if (this.ctx.state === 'suspended') this.ctx.resume(); return; }
        const AC = window.AudioContext || window.webkitAudioContext;
        if (!AC) return;
        const ctx = this.ctx = new AC();
        this.master = ctx.createGain();
        this.master.gain.value = 0.55;
        const comp = ctx.createDynamicsCompressor();
        this.master.connect(comp).connect(ctx.destination);
        this.noise = this.makeNoise();

        // Own engine: two detuned oscillators, shaped and filtered, plus a little intake noise.
        this.engine = this.makeEngine(0.0);
        // The nearest other car, quieter.
        this.other = this.makeEngine(0.0, 0.5);

        // Tyres: band-passed noise with a wobble.
        this.squeal = this.noiseVoice('bandpass', 2200, 6);
        const wobble = ctx.createOscillator();
        const wobbleDepth = ctx.createGain();
        wobble.frequency.value = 11;
        wobbleDepth.gain.value = 500;
        wobble.connect(wobbleDepth).connect(this.squeal.filter.frequency);
        wobble.start();

        // Kerbs: a low buzz; grass and gravel: low rumble; wind: airy noise.
        this.kerb = ctx.createOscillator();
        this.kerb.type = 'square';
        this.kerb.frequency.value = 38;
        this.kerbGain = ctx.createGain();
        this.kerbGain.gain.value = 0;
        const kerbFilter = ctx.createBiquadFilter();
        kerbFilter.type = 'lowpass';
        kerbFilter.frequency.value = 300;
        this.kerb.connect(kerbFilter).connect(this.kerbGain).connect(this.master);
        this.kerb.start();
        this.grass = this.noiseVoice('lowpass', 260, 1);
        this.wind = this.noiseVoice('highpass', 900, 0.5);
    }

    makeNoise() {
        const ctx = this.ctx, length = ctx.sampleRate * 2;
        const buffer = ctx.createBuffer(1, length, ctx.sampleRate);
        const data = buffer.getChannelData(0);
        for (let i = 0; i < length; i++) data[i] = Math.random() * 2 - 1;
        return buffer;
    }

    noiseVoice(type, freq, q) {
        const ctx = this.ctx;
        const src = ctx.createBufferSource();
        src.buffer = this.noise;
        src.loop = true;
        const filter = ctx.createBiquadFilter();
        filter.type = type;
        filter.frequency.value = freq;
        filter.Q.value = q;
        const gain = ctx.createGain();
        gain.gain.value = 0;
        src.connect(filter).connect(gain).connect(this.master);
        src.start();
        return { filter, gain };
    }

    makeEngine(level, volume = 1) {
        const ctx = this.ctx;
        const a = ctx.createOscillator(), b = ctx.createOscillator(), sub = ctx.createOscillator();
        a.type = 'sawtooth';
        b.type = 'square';
        sub.type = 'triangle';
        b.detune.value = 12;
        const shaper = ctx.createWaveShaper();
        const curve = new Float32Array(256);
        for (let i = 0; i < 256; i++) { const x = i / 128 - 1; curve[i] = Math.tanh(2.2 * x); }
        shaper.curve = curve;
        const filter = ctx.createBiquadFilter();
        filter.type = 'lowpass';
        filter.frequency.value = 1200;
        filter.Q.value = 3;
        const mix = ctx.createGain();
        mix.gain.value = 0.25;
        const subGain = ctx.createGain();
        subGain.gain.value = 0.35;
        const out = ctx.createGain();
        out.gain.value = level;
        a.connect(mix); b.connect(mix);
        sub.connect(subGain).connect(filter);
        mix.connect(shaper).connect(filter).connect(out).connect(this.master);
        a.start(); b.start(); sub.start();
        return { a, b, sub, filter, out, volume };
    }

    setEngine(e, rpm, load, level) {
        const t = this.ctx.currentTime;
        // A V6 fires three times a revolution; play the firing note an octave down for body.
        const f = rpm / 60 * 1.5;
        e.a.frequency.setTargetAtTime(f, t, 0.03);
        e.b.frequency.setTargetAtTime(f * 2, t, 0.03);
        e.sub.frequency.setTargetAtTime(f / 2, t, 0.03);
        e.filter.frequency.setTargetAtTime(500 + 2600 * load + rpm / 8, t, 0.05);
        e.out.gain.setTargetAtTime(level * e.volume, t, 0.05);
    }

    /**
     * Called every frame with the focused car's state.
     * @param car {speed m/s, throttle 0..1, brake 0..1, slide m/s sideways, surface: 'track'|'kerb'|'grass', active}
     * @param near distance in metres to the nearest other car and its speed, or null
     */
    update(car, near, dt) {
        if (!this.ctx || !this.enabled) return;
        const t = this.ctx.currentTime;
        const speed = Math.abs(car.speed);

        // Gearbox: change up near the top of each gear, down when slowing.
        const prevGear = this.gear;
        while (this.gear < GEARS.length - 1 && speed > GEARS[this.gear] * 0.98) this.gear++;
        while (this.gear > 1 && speed < GEARS[this.gear - 1] * 0.82) this.gear--;
        const lo = GEARS[this.gear - 1] * 0.75, hi = GEARS[this.gear];
        const target = car.active ? 4200 + 7600 * Math.min(1, Math.max(0, (speed - lo) / (hi - lo))) + 900 * car.throttle : 3800;
        if (this.gear > prevGear) this.rpm -= 2200; // the drop you hear on an upshift
        this.rpm += (target - this.rpm) * Math.min(1, dt * 9);
        this.setEngine(this.engine, this.rpm, car.throttle, 0.1 + 0.32 * car.throttle + 0.05 * Math.min(1, speed / 60));

        // Other car: louder the closer it is.
        if (near && near.distance < 60) {
            const rpm = 6000 + Math.min(1, near.speed / 90) * 5000;
            this.setEngine(this.other, rpm, 0.6, 0.3 * (1 - near.distance / 60) ** 2);
        } else this.other.out.gain.setTargetAtTime(0, t, 0.2);

        // Tyre squeal from sliding, and from heavy braking at speed.
        const braking = car.brake > 0.5 && speed > 12 ? (car.brake - 0.5) * Math.min(1, speed / 40) : 0;
        const squeal = Math.min(0.5, Math.max(0, (car.slide - 1.2) / 8) + braking * 0.7) * (car.surface === 'grass' ? 0.2 : 1);
        this.squeal.gain.gain.setTargetAtTime(squeal, t, 0.04);

        this.kerb.frequency.setTargetAtTime(20 + speed * 0.9, t, 0.05);
        this.kerbGain.gain.setTargetAtTime(car.surface === 'kerb' && speed > 3 ? 0.22 : 0, t, 0.03);
        this.grass.gain.gain.setTargetAtTime(car.surface === 'grass' && speed > 2 ? Math.min(0.5, 0.1 + speed / 80) : 0, t, 0.05);
        this.wind.gain.gain.setTargetAtTime(Math.min(0.12, (speed / 90) ** 2 * 0.12), t, 0.1);
    }

    /** A thump and a crunch; strength in m/s of speed lost. */
    impact(strength) {
        if (!this.ctx || !this.enabled) return;
        const now = performance.now();
        if (now - this.lastImpact < 180) return;
        this.lastImpact = now;
        const ctx = this.ctx, t = ctx.currentTime, level = Math.min(1, 0.25 + strength / 15);
        const src = ctx.createBufferSource();
        src.buffer = this.noise;
        const filter = ctx.createBiquadFilter();
        filter.type = 'lowpass';
        filter.frequency.value = 900;
        const gain = ctx.createGain();
        gain.gain.setValueAtTime(level, t);
        gain.gain.exponentialRampToValueAtTime(0.001, t + 0.35);
        src.connect(filter).connect(gain).connect(this.master);
        src.start(t, Math.random(), 0.4);
        const thump = ctx.createOscillator();
        thump.frequency.setValueAtTime(110, t);
        thump.frequency.exponentialRampToValueAtTime(40, t + 0.2);
        const tg = ctx.createGain();
        tg.gain.setValueAtTime(level * 0.8, t);
        tg.gain.exponentialRampToValueAtTime(0.001, t + 0.25);
        thump.connect(tg).connect(this.master);
        thump.start(t);
        thump.stop(t + 0.3);
    }

    beep(freq, length = 0.18, level = 0.3, type = 'square', delay = 0) {
        if (!this.ctx || !this.enabled) return;
        const ctx = this.ctx, t = ctx.currentTime + delay;
        const o = ctx.createOscillator();
        o.type = type;
        o.frequency.value = freq;
        const g = ctx.createGain();
        g.gain.setValueAtTime(0, t);
        g.gain.linearRampToValueAtTime(level, t + 0.01);
        g.gain.setValueAtTime(level, t + length * 0.7);
        g.gain.linearRampToValueAtTime(0, t + length);
        o.connect(g).connect(this.master);
        o.start(t);
        o.stop(t + length + 0.05);
    }

    light() { this.beep(440, 0.16, 0.22); }
    go() { this.beep(880, 0.5, 0.3); }
    drs(open) { this.beep(open ? 1400 : 900, 0.06, 0.12, 'triangle'); }
    lap(best) { [660, 880].concat(best ? [1320] : []).forEach((f, i) => this.beep(f, 0.14, 0.2, 'triangle', i * 0.12)); }
    finish() { [523, 659, 784, 1047, 784, 1047].forEach((f, i) => this.beep(f, i === 5 ? 0.6 : 0.16, 0.22, 'triangle', i * 0.15)); }
    click() { this.beep(1200, 0.03, 0.08, 'triangle'); }

    toggle() {
        this.enabled = !this.enabled;
        localStorage.setItem('f1game.sound', this.enabled ? 'on' : 'off');
        if (!this.ctx) { this.start(); return this.enabled; }
        if (this.enabled) this.ctx.resume(); else this.ctx.suspend();
        return this.enabled;
    }
}
