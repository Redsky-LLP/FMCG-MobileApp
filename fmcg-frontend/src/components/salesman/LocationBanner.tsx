// NEW: shows the salesman whether location is on. Hidden when it's working.
import { useEffect, useState } from 'react';
import { MapPin, MapPinOff, RefreshCw } from 'lucide-react';
import { locationTracker, type LocationStatus } from '../../services/locationTracker';

export function useLocationStatus(): LocationStatus {
  const [status, setStatus] = useState<LocationStatus>(locationTracker.getStatus());
  useEffect(() => locationTracker.subscribe(() => setStatus(locationTracker.getStatus())), []);
  return status;
}

export function LocationBanner() {
  const status = useLocationStatus();
  if (status === 'on' || status === 'idle') return null;

  const waiting = status === 'waiting';
  const color = waiting ? '#f59e0b' : '#ef4444';
  const bg = waiting ? 'rgba(245,158,11,0.12)' : 'rgba(239,68,68,0.12)';

  return (
    <div style={{
      margin: '0 0 10px', padding: '10px 12px', borderRadius: 10,
      background: bg, border: `1px solid ${color}55`, color,
      display: 'flex', alignItems: 'flex-start', gap: 8, fontSize: 12, fontWeight: 600,
    }}>
      {waiting ? <MapPin size={16} style={{ flexShrink: 0 }} /> : <MapPinOff size={16} style={{ flexShrink: 0 }} />}
      <div style={{ flex: 1, lineHeight: 1.45 }}>
        {waiting && 'Getting your location…'}
        {status === 'off' && 'Turn on location (GPS) to take orders.'}
        {status === 'denied' && (
          <>
            Location permission is blocked. To take orders, open Settings → Apps →
            FMCG Distribution → Permissions → Location → "Allow only while using the app".
          </>
        )}
      </div>
      {!waiting && (
        <button
          onClick={() => locationTracker.retry()}
          style={{
            display: 'flex', alignItems: 'center', gap: 4, flexShrink: 0,
            padding: '4px 10px', borderRadius: 8, border: `1px solid ${color}66`,
            background: 'transparent', color, fontSize: 11, fontWeight: 700,
            cursor: 'pointer', fontFamily: 'inherit',
          }}
        >
          <RefreshCw size={12} /> Retry
        </button>
      )}
    </div>
  );
}