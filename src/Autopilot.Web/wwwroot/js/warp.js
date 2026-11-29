// The warp: a two-second burst of light streaks over the live page after Autopilot mode is switched on.
// A transparent canvas sits on top (no dark overlay, clicks pass through), drawn in the theme colours.
// A key or a click skips it. Under prefers-reduced-motion it is a short soft fade instead of streaks.
// The page and the clock can be passed in, so the behaviour can be tested without a browser.

export const WARP_MS = 2000;
export const FADE_MS = 300;

/** What runs: streaks for two seconds, or a short fade when the person asked for less motion. */
export function warpPlan(reducedMotion) {
  return reducedMotion ? { kind: 'fade', ms: FADE_MS } : { kind: 'streaks', ms: WARP_MS };
}

/** The streaks: a direction, a start distance from the centre (0..1), a speed, a length and a width each. */
export function makeStreaks(count, random = Math.random) {
  return Array.from({ length: count }, () => ({
    angle: random() * Math.PI * 2,
    start: 0.02 + random() * 0.25,
    speed: 0.6 + random() * 1.4,
    length: 0.04 + random() * 0.12,
    width: 0.6 + random() * 1.6,
    accent: random() < 0.6,
  }));
}

const easeIn = x => x * x * x;
// Fades in over the first 15% and out over the last 25%.
const envelope = p => Math.min(1, p / 0.15, (1 - p) / 0.25);

function colours(win, doc) {
  const style = win.getComputedStyle(doc.documentElement);
  const read = (name, fallback) => (style.getPropertyValue(name) || '').trim() || fallback;
  return { accent: read('--accent', '#2b6cb0'), text: read('--text', '#24201b') };
}

/**
 * Runs the warp once. Returns { kind, done, skip }: done resolves after the canvas and the listeners are gone,
 * skip() ends it at once.
 */
export function warp({ doc = globalThis.document, win = globalThis.window, now = () => globalThis.performance.now(), random = Math.random } = {}) {
  const reduced = !!win.matchMedia?.('(prefers-reduced-motion: reduce)')?.matches;
  const plan = warpPlan(reduced);
  const canvas = doc.createElement('canvas');
  canvas.setAttribute('aria-hidden', 'true');
  Object.assign(canvas.style, {
    position: 'fixed', inset: '0', width: '100vw', height: '100vh', zIndex: '1000',
    pointerEvents: 'none', background: 'transparent',
  });
  const ratio = win.devicePixelRatio || 1;
  const w = win.innerWidth;
  const hgt = win.innerHeight;
  canvas.width = Math.round(w * ratio);
  canvas.height = Math.round(hgt * ratio);
  doc.body.append(canvas);
  const ctx = canvas.getContext('2d');
  ctx?.setTransform(ratio, 0, 0, ratio, 0, 0);
  const { accent, text } = colours(win, doc);
  const streaks = makeStreaks(Math.round(Math.min(160, Math.max(60, (w * hgt) / 9000))), random);
  const radius = Math.hypot(w, hgt) / 2;

  let started = null;
  let frame = null;
  let finished = false;
  let resolveDone;
  const done = new Promise(resolve => { resolveDone = resolve; });

  const finish = () => {
    if (finished) return;
    finished = true;
    if (frame !== null) win.cancelAnimationFrame?.(frame);
    win.removeEventListener('keydown', finish, true);
    win.removeEventListener('pointerdown', finish, true);
    canvas.remove();
    resolveDone();
  };

  const drawStreaks = p => {
    const travel = easeIn(p);
    ctx.lineCap = 'round';
    for (const s of streaks) {
      const head = Math.min(1.2, s.start + travel * s.speed);
      const tail = Math.max(s.start, head - s.length * (1 + 6 * travel));
      const cos = Math.cos(s.angle);
      const sin = Math.sin(s.angle);
      ctx.globalAlpha = envelope(p) * (0.35 + 0.5 * head);
      ctx.strokeStyle = s.accent ? accent : text;
      ctx.lineWidth = s.width * (0.6 + 1.4 * travel);
      ctx.beginPath();
      ctx.moveTo(w / 2 + cos * tail * radius, hgt / 2 + sin * tail * radius);
      ctx.lineTo(w / 2 + cos * head * radius, hgt / 2 + sin * head * radius);
      ctx.stroke();
    }
  };

  const drawFade = p => {
    const glow = ctx.createRadialGradient(w / 2, hgt / 2, 0, w / 2, hgt / 2, radius);
    glow.addColorStop(0, accent);
    glow.addColorStop(1, 'transparent');
    ctx.globalAlpha = 0.18 * (1 - p);
    ctx.fillStyle = glow;
    ctx.fillRect(0, 0, w, hgt);
  };

  const tick = () => {
    frame = null;
    if (finished) return;
    const t = now();
    if (started === null) started = t;
    const p = (t - started) / plan.ms;
    if (p >= 1) { finish(); return; }
    if (ctx) {
      ctx.clearRect(0, 0, w, hgt);
      if (plan.kind === 'fade') drawFade(p); else drawStreaks(p);
    }
    frame = win.requestAnimationFrame(tick);
  };

  win.addEventListener('keydown', finish, true);
  win.addEventListener('pointerdown', finish, true);
  frame = win.requestAnimationFrame(tick);
  return { kind: plan.kind, done, skip: finish };
}
