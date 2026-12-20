// NEW: live salesman tracking for the admin.
//  • Map (OpenStreetMap) with the salesman's live dot, the day's track and a
//    ₹ pin where each order was saved. Refreshes every 30 s for today.
//  • The map is created ONCE; refreshing only moves the dot / redraws the
//    line, so map pictures are not downloaded again (OpenStreetMap fair use).
//  • "Open in map" buttons open Google Maps at the exact spot (free, no key).

import { useEffect, useMemo, useRef, useState } from 'react';
import L from 'leaflet';
import 'leaflet/dist/leaflet.css';
import { MapPin, RefreshCw, ExternalLink, Navigation } from 'lucide-react';
import { locationApi } from '../../api/services';
import type { LocationRunDto, LocationTrackDto } from '../../types';
import { Spinner } from '../../components/ui';

// ── Map background ──
// To switch provider later (e.g. a paid plan), change only these two lines.
const TILE_URL = 'https://tile.openstreetmap.org/{z}/{x}/{y}.png';
const TILE_ATTRIBUTION = '&copy; <a href="https://www.openstreetmap.org/copyright" target="_blank" rel="noopener">OpenStreetMap</a> contributors';

const REFRESH_MS = 30_000;
const STALE_MS = 5 * 60_000;            // no update for 5 min → "Not updated"
const DEFAULT_CENTER: [number, number] = [9.25, 76.75];   // central Kerala

const D = {
  bg: '#0f172a', surface: '#1e293b', surface2: '#243447', border: '#334155',
  accent: '#ea580c', text: '#f1f5f9', muted: '#94a3b8', sub: '#64748b',
  green: '#22c55e', red: '#ef4444', amber: '#f59e0b', blue: '#3b82f6',
};

// Backend dates are UTC but may arrive without a "Z" — read them as UTC.
function utc(s?: string | null): Date | null {
  if (!s) return null;
  return new Date(/[zZ]|[+-]\d\d:?\d\d$/.test(s) ? s : s + 'Z');
}
function timeIn(s?: string | null): string {
  const d = utc(s);
  return d ? d.toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit' }) : '—';
}
function agoText(s?: string | null, now = Date.now()): string {
  const d = utc(s);
  if (!d) return 'no location yet';
  const mins = Math.round((now - d.getTime()) / 60000);
  if (mins < 1) return 'just now';
  if (mins < 60) return `${mins} min ago`;
  return `at ${timeIn(s)}`;
}
function googleMapsUrl(lat: number, lng: number): string {
  return `https://www.google.com/maps/search/?api=1&query=${lat}%2C${lng}`;
}
function todayIst(): string {
  const d = new Date(Date.now() + 5.5 * 3600_000);
  return d.toISOString().slice(0, 10);
}

type RunStatus = 'live' | 'off' | 'stale' | 'waiting' | 'finished';
function statusOf(run: LocationRunDto, now: number): RunStatus {
  if (!run.inProgress) return 'finished';
  if (!run.lastUpdateAt) return 'waiting';
  if (run.locationOff) return 'off';
  const last = utc(run.lastUpdateAt)!.getTime();
  return now - last > STALE_MS ? 'stale' : 'live';
}
const STATUS_UI: Record<RunStatus, { label: string; color: string }> = {
  live:     { label: 'Live',                 color: D.green },
  off:      { label: 'Location off',         color: D.red },
  stale:    { label: 'Not updated',          color: D.amber },
  waiting:  { label: 'Waiting for location', color: D.muted },
  finished: { label: 'Route finished',       color: D.sub },
};

export function AdminTracking() {
  const [date, setDate] = useState(todayIst());
  const [runs, setRuns] = useState<LocationRunDto[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [track, setTrack] = useState<LocationTrackDto | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [now, setNow] = useState(Date.now());

  const isToday = date === todayIst();
  const selected = useMemo(() => runs.find(r => String(r.executionId) === selectedId) ?? null, [runs, selectedId]);

  // ── Data ──
  async function loadRuns(showSpinner = false) {
    if (showSpinner) setLoading(true);
    setError('');
    try {
      const list = await locationApi.getDay(date);
      setRuns(list ?? []);
      setSelectedId(prev =>
        prev && list.some(r => String(r.executionId) === prev)
          ? prev
          : list.length ? String(list[0].executionId) : null);
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : 'Failed to load tracking');
    } finally {
      setLoading(false);
      setNow(Date.now());
    }
  }

  async function loadTrack(id: string | null) {
    if (!id) { setTrack(null); return; }
    try {
      setTrack(await locationApi.getTrack(id, date));
    } catch { /* keep the last track on a failed refresh */ }
  }

  useEffect(() => { setSelectedId(null); setTrack(null); loadRuns(true); /* eslint-disable-next-line */ }, [date]);
  useEffect(() => { loadTrack(selectedId); /* eslint-disable-next-line */ }, [selectedId, date]);

  // Live refresh (today only): positions from OUR server, not new map pictures.
  useEffect(() => {
    if (!isToday) return;
    const t = setInterval(() => { loadRuns(); loadTrack(selectedId); }, REFRESH_MS);
    return () => clearInterval(t);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isToday, selectedId, date]);

  // ── Map (created once) ──
  const mapDivRef = useRef<HTMLDivElement | null>(null);
  const mapRef = useRef<L.Map | null>(null);
  const layerRef = useRef<L.LayerGroup | null>(null);
  const fittedForRef = useRef<string | null>(null);

  useEffect(() => {
    if (!mapDivRef.current || mapRef.current) return;
    const map = L.map(mapDivRef.current, { center: DEFAULT_CENTER, zoom: 11 });
    L.tileLayer(TILE_URL, { maxZoom: 19, attribution: TILE_ATTRIBUTION }).addTo(map);
    layerRef.current = L.layerGroup().addTo(map);
    mapRef.current = map;
    setTimeout(() => map.invalidateSize(), 200);
    return () => { map.remove(); mapRef.current = null; layerRef.current = null; };
  }, []);

  // Redraw dot / track / pins when data changes (no map reload).
  useEffect(() => {
    const map = mapRef.current, layer = layerRef.current;
    if (!map || !layer) return;
    layer.clearLayers();
    if (!selected) return;

    const bounds: L.LatLngExpression[] = [];
    const pts = (track?.points ?? []).map(p => [p.latitude, p.longitude] as [number, number]);

    if (pts.length > 1) {
      L.polyline(pts, { color: D.blue, weight: 4, opacity: 0.85, dashArray: '8 6' }).addTo(layer);
    }
    if (pts.length > 0) {
      L.circleMarker(pts[0], { radius: 6, color: '#1d4ed8', fillColor: '#1d4ed8', fillOpacity: 1 })
        .bindTooltip(`Start ${timeIn(track!.points[0].recordedAt)}`).addTo(layer);
      bounds.push(...pts);
    }

    for (const o of track?.orders ?? []) {
      const icon = L.divIcon({
        className: '',
        html: `<div style="width:24px;height:24px;border-radius:50%;background:#e6f1fb;border:2px solid #185fa5;color:#0c447c;font:700 13px sans-serif;display:flex;align-items:center;justify-content:center">₹</div>`,
        iconSize: [24, 24], iconAnchor: [12, 12],
      });
      L.marker([o.latitude, o.longitude], { icon })
        .bindPopup(
          `<b>${escapeHtml(o.customerName)}</b><br>${timeIn(o.takenAt)} · ₹${Math.round(o.totalAmount).toLocaleString('en-IN')}` +
          `<br><a href="${googleMapsUrl(o.latitude, o.longitude)}" target="_blank" rel="noopener">Open in Google Maps</a>`)
        .addTo(layer);
      bounds.push([o.latitude, o.longitude]);
    }

    if (selected.lastLatitude != null && selected.lastLongitude != null) {
      const st = STATUS_UI[statusOf(selected, now)];
      L.circleMarker([selected.lastLatitude, selected.lastLongitude], {
        radius: 11, color: '#ffffff', weight: 3, fillColor: st.color, fillOpacity: 1,
      }).bindTooltip(`${selected.salesmanName} · ${st.label}`, { permanent: true, direction: 'top', offset: [0, -10] })
        .addTo(layer);
      bounds.push([selected.lastLatitude, selected.lastLongitude]);
    }

    // Zoom to the run only when a different run is selected (not on every refresh).
    const key = `${selected.executionId}|${date}`;
    if (bounds.length && fittedForRef.current !== key) {
      map.fitBounds(L.latLngBounds(bounds), { padding: [40, 40], maxZoom: 16 });
      fittedForRef.current = key;
    }
  }, [track, selected, now, date]);

  // ── UI ──
  return (
    <div style={{ background: D.bg, minHeight: '100vh', padding: '14px 16px 90px', color: D.text }}>
      <div style={{ maxWidth: 1100, margin: '0 auto' }}>
        {/* Header */}
        <div style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap', marginBottom: 12 }}>
          <div style={{ width: 32, height: 32, borderRadius: 8, background: D.accent, display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
            <Navigation size={16} color="#fff" />
          </div>
          <div style={{ flex: 1, minWidth: 140 }}>
            <h1 style={{ fontSize: 16, fontWeight: 800, margin: 0 }}>Live Tracking</h1>
            <p style={{ fontSize: 11, color: D.muted, margin: 0 }}>
              {isToday ? 'Updates every 30 seconds' : 'Showing a past day'}
            </p>
          </div>
          <input
            type="date" value={date} max={todayIst()}
            onChange={e => e.target.value && setDate(e.target.value)}
            style={{ padding: '7px 12px', borderRadius: 8, border: `1px solid ${D.border}`, background: D.bg, color: D.text, fontSize: 13, fontFamily: 'inherit', colorScheme: 'dark' }}
          />
          <button
            onClick={() => { loadRuns(); loadTrack(selectedId); }}
            style={{ display: 'flex', alignItems: 'center', gap: 4, padding: '7px 12px', borderRadius: 8, border: `1px solid ${D.border}`, background: D.surface, color: D.muted, fontSize: 12, fontWeight: 600, cursor: 'pointer', fontFamily: 'inherit' }}
          >
            <RefreshCw size={14} /> Refresh
          </button>
        </div>

        {error && (
          <div style={{ marginBottom: 12, padding: '10px 14px', borderRadius: 10, background: 'rgba(239,68,68,0.12)', border: `1px solid ${D.red}66`, color: '#fca5a5', fontSize: 13 }}>
            {error}
          </div>
        )}

        {/* Runs */}
        {loading ? (
          <div style={{ padding: 20, display: 'flex', justifyContent: 'center' }}><Spinner /></div>
        ) : runs.length === 0 ? (
          <div style={{ padding: '12px 14px', borderRadius: 10, background: D.surface, border: `1px solid ${D.border}`, color: D.muted, fontSize: 13, marginBottom: 12 }}>
            {isToday ? 'No route in progress today.' : 'No location data for this day.'}
          </div>
        ) : (
          <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(260px, 1fr))', gap: 8, marginBottom: 12 }}>
            {runs.map(r => {
              const st = STATUS_UI[statusOf(r, now)];
              const isSel = String(r.executionId) === selectedId;
              return (
                <div
                  key={r.executionId}
                  onClick={() => setSelectedId(String(r.executionId))}
                  style={{ padding: '10px 12px', borderRadius: 10, cursor: 'pointer', background: D.surface, border: `${isSel ? 2 : 1}px solid ${isSel ? D.accent : D.border}` }}
                >
                  <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                    <span style={{ width: 10, height: 10, borderRadius: '50%', background: st.color, flexShrink: 0 }} />
                    <span style={{ fontWeight: 700, fontSize: 14, flex: 1, minWidth: 0 }}>{r.salesmanName}</span>
                    <span style={{ fontSize: 10, fontWeight: 700, padding: '2px 8px', borderRadius: 10, color: st.color, border: `1px solid ${st.color}55`, background: `${st.color}1a` }}>
                      {st.label}
                    </span>
                  </div>
                  <div style={{ fontSize: 12, color: D.muted, marginTop: 4 }}>
                    <MapPin size={11} style={{ verticalAlign: -1 }} /> {r.routeName} · {r.ordersCount} order{r.ordersCount !== 1 ? 's' : ''}
                  </div>
                  <div style={{ fontSize: 11, color: D.sub, marginTop: 2 }}>
                    Started {timeIn(r.startedAt)} · {r.inProgress ? `updated ${agoText(r.lastUpdateAt, now)}` : `finished ${timeIn(r.completedAt)}`}
                  </div>
                  {r.lastLatitude != null && r.lastLongitude != null && (
                    <a
                      href={googleMapsUrl(r.lastLatitude, r.lastLongitude)}
                      target="_blank" rel="noopener noreferrer"
                      onClick={e => e.stopPropagation()}
                      style={{ display: 'inline-flex', alignItems: 'center', gap: 4, marginTop: 6, fontSize: 11, fontWeight: 700, color: D.blue, textDecoration: 'none' }}
                    >
                      <ExternalLink size={11} /> {r.inProgress ? 'Current location' : 'Last location'} in Google Maps
                    </a>
                  )}
                </div>
              );
            })}
          </div>
        )}

        {/* Map — always mounted so it's created once */}
        <div style={{ borderRadius: 12, overflow: 'hidden', border: `1px solid ${D.border}` }}>
          <div ref={mapDivRef} style={{ height: 440, width: '100%', background: D.surface }} />
        </div>
        <div style={{ fontSize: 11, color: D.sub, marginTop: 6 }}>
          <span style={{ color: D.blue }}>- - -</span> path · <span style={{ color: '#185fa5' }}>₹</span> order saved here · ● dot = last position
        </div>

        {/* Orders (visits) with Google Maps links */}
        {selected && (
          <div style={{ marginTop: 14, background: D.surface, borderRadius: 12, border: `1px solid ${D.border}` }}>
            <div style={{ padding: '10px 14px', borderBottom: `1px solid ${D.border}`, fontSize: 13, fontWeight: 700 }}>
              Orders taken · {selected.salesmanName} · {selected.routeName}
            </div>
            {(track?.orders ?? []).length === 0 ? (
              <div style={{ padding: '12px 14px', fontSize: 13, color: D.muted }}>No orders with location yet.</div>
            ) : (
              track!.orders.map((o, i) => (
                <div key={o.orderId} style={{ display: 'flex', alignItems: 'center', gap: 10, padding: '9px 14px', borderTop: i ? `1px solid ${D.border}` : 'none', fontSize: 13 }}>
                  <span style={{ width: 62, color: D.muted, fontSize: 12 }}>{timeIn(o.takenAt)}</span>
                  <span style={{ flex: 1, minWidth: 0, fontWeight: 600 }}>{o.customerName}</span>
                  <span style={{ width: 80, textAlign: 'right' }}>₹{Math.round(o.totalAmount).toLocaleString('en-IN')}</span>
                  <a
                    href={googleMapsUrl(o.latitude, o.longitude)}
                    target="_blank" rel="noopener noreferrer"
                    style={{ display: 'inline-flex', alignItems: 'center', gap: 4, padding: '4px 10px', borderRadius: 8, border: `1px solid ${D.border}`, color: D.blue, fontSize: 11, fontWeight: 700, textDecoration: 'none' }}
                  >
                    <ExternalLink size={11} /> Open in map
                  </a>
                </div>
              ))
            )}
          </div>
        )}
      </div>
    </div>
  );
}

function escapeHtml(s: string): string {
  return s.replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]!));
}