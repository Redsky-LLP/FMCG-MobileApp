// NEW: live location tracking for the salesman app.
// • Uses the Capacitor Geolocation add-on, which works inside the Android app
//   (the app opens the site over plain http, where browser location is not
//   allowed). In a normal browser it falls back to the browser's location
//   (works on https and on http://localhost).
// • Runs only while the app is open; stops when the phone is locked or the
//   app is in the background, and starts again on return.
// • Sends the position about once a minute (or after moving ~100 m). The
//   server only saves it while the salesman has a route in progress.
// • Points that couldn't be sent (no network) are kept and sent later.

import { Capacitor } from '@capacitor/core';
import { Geolocation } from '@capacitor/geolocation';
import { locationApi } from '../api/services';

export type LocationStatus = 'idle' | 'waiting' | 'on' | 'off' | 'denied';

export interface LocationFix {
  latitude: number;
  longitude: number;
  accuracy?: number;
  at: number; // ms timestamp
}

interface QueuedPoint {
  latitude: number;
  longitude: number;
  accuracy?: number;
  recordedAt: string; // ISO (UTC)
}

const SEND_EVERY_MS      = 60_000;   // send at most once a minute…
const SEND_IF_MOVED_M    = 100;      // …or sooner after moving this far
const OFF_PING_EVERY_MS  = 60_000;   // "location off" report at most once a minute
const FRESH_FIX_MS       = 2 * 60_000;
const QUEUE_KEY          = 'fmcg_location_queue';
const QUEUE_MAX          = 300;

let status: LocationStatus = 'idle';
let lastFix: LocationFix | null = null;
let started = false;
let watchId: string | null = null;
let sendTimer: ReturnType<typeof setInterval> | null = null;
let lastSentAt = 0;
let lastSentFix: LocationFix | null = null;
let lastOffPingAt = 0;
let sending = false;
const listeners = new Set<() => void>();

function setStatus(s: LocationStatus) {
  if (status === s) return;
  status = s;
  listeners.forEach(l => l());
}

function distanceM(a: LocationFix, b: LocationFix): number {
  const R = 6371000;
  const toRad = (d: number) => (d * Math.PI) / 180;
  const dLat = toRad(b.latitude - a.latitude);
  const dLng = toRad(b.longitude - a.longitude);
  const h = Math.sin(dLat / 2) ** 2 +
    Math.cos(toRad(a.latitude)) * Math.cos(toRad(b.latitude)) * Math.sin(dLng / 2) ** 2;
  return 2 * R * Math.asin(Math.sqrt(h));
}

// ── Offline queue (survives app restarts) ──
function readQueue(): QueuedPoint[] {
  try { return JSON.parse(localStorage.getItem(QUEUE_KEY) || '[]'); } catch { return []; }
}
function writeQueue(q: QueuedPoint[]) {
  try { localStorage.setItem(QUEUE_KEY, JSON.stringify(q.slice(-QUEUE_MAX))); } catch { /* storage full/blocked */ }
}

async function flush(locationOff = false) {
  if (sending) return;
  const queue = readQueue();
  if (queue.length === 0 && !locationOff) return;
  sending = true;
  try {
    await locationApi.ping({ locationOff, points: queue });
    writeQueue(readQueue().slice(queue.length));   // keep points added while sending
  } catch {
    // Offline / server error: keep the queue and try again next time.
  } finally {
    sending = false;
  }
}

function onFix(fix: LocationFix) {
  lastFix = fix;
  setStatus('on');

  const now = Date.now();
  const moved = lastSentFix ? distanceM(lastSentFix, fix) : Infinity;
  if (now - lastSentAt >= SEND_EVERY_MS || moved >= SEND_IF_MOVED_M) {
    const q = readQueue();
    q.push({
      latitude: fix.latitude,
      longitude: fix.longitude,
      accuracy: fix.accuracy,
      recordedAt: new Date(fix.at).toISOString(),
    });
    writeQueue(q);
    lastSentAt = now;
    lastSentFix = fix;
    flush();
  }
}

function onError(err: unknown) {
  const msg = String((err as any)?.message ?? err ?? '').toLowerCase();
  const code = (err as any)?.code;
  const denied = code === 1 || msg.includes('denied') || msg.includes('permission');
  setStatus(denied ? 'denied' : 'off');

  const now = Date.now();
  if (now - lastOffPingAt >= OFF_PING_EVERY_MS) {
    lastOffPingAt = now;
    flush(true);   // tell the server "location off" so the admin sees it
  }
}

async function beginWatch() {
  if (watchId) return;
  if (status === 'idle' || status === 'denied' || status === 'off') setStatus('waiting');

  try {
    if (Capacitor.isNativePlatform()) {
      let perm = await Geolocation.checkPermissions();
      if (perm.location !== 'granted') perm = await Geolocation.requestPermissions();
      if (perm.location !== 'granted') {
        onError({ code: 1, message: 'permission denied' });
        return;
      }
    }

    watchId = await Geolocation.watchPosition(
      { enableHighAccuracy: true, timeout: 20_000, maximumAge: 30_000 },
      (position, err) => {
        if (err || !position) { onError(err); return; }
        onFix({
          latitude: position.coords.latitude,
          longitude: position.coords.longitude,
          accuracy: position.coords.accuracy ?? undefined,
          at: position.timestamp || Date.now(),
        });
      },
    );
  } catch (err) {
    onError(err);
  }
}

async function endWatch() {
  if (!watchId) return;
  const id = watchId;
  watchId = null;
  try { await Geolocation.clearWatch({ id }); } catch { /* ignore */ }
}

function onVisibility() {
  if (!started) return;
  if (document.visibilityState === 'visible') {
    beginWatch();
    flush();
  } else {
    endWatch();   // app in background / phone locked — track only while open
  }
}

export const locationTracker = {
  /** Start tracking (safe to call many times). */
  start() {
    if (started) return;
    started = true;
    document.addEventListener('visibilitychange', onVisibility);
    if (document.visibilityState === 'visible') beginWatch();
    sendTimer = setInterval(() => {
      // Keep the server updated even when standing still in a shop —
      // only while GPS is actually working (never mask "location off").
      if (status === 'on' && lastFix && Date.now() - lastSentAt >= SEND_EVERY_MS) onFix({ ...lastFix, at: Date.now() });
      else flush();
    }, SEND_EVERY_MS);
  },

  /** Stop tracking completely. */
  stop() {
    started = false;
    document.removeEventListener('visibilitychange', onVisibility);
    if (sendTimer) { clearInterval(sendTimer); sendTimer = null; }
    endWatch();
    setStatus('idle');
  },

  /** Try again after the salesman turned location on / allowed permission. */
  async retry() {
    await endWatch();
    if (!started) this.start(); else beginWatch();
  },

  getStatus: (): LocationStatus => status,
  getLastFix: (): LocationFix | null => lastFix,
  hasFreshFix: (): boolean => status === 'on' && !!lastFix && Date.now() - lastFix.at < FRESH_FIX_MS,

  /** A recent position, or one fresh reading (up to ~15 s). Null if location is off. */
  async ensureFix(): Promise<LocationFix | null> {
    if (status === 'on' && lastFix && Date.now() - lastFix.at < FRESH_FIX_MS) return lastFix;
    try {
      const p = await Geolocation.getCurrentPosition({ enableHighAccuracy: true, timeout: 15_000, maximumAge: 60_000 });
      const fix = {
        latitude: p.coords.latitude,
        longitude: p.coords.longitude,
        accuracy: p.coords.accuracy ?? undefined,
        at: p.timestamp || Date.now(),
      };
      onFix(fix);
      return fix;
    } catch (err) {
      onError(err);
      return null;
    }
  },

  subscribe(listener: () => void) {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  },
};