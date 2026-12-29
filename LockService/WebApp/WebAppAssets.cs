namespace LockService.WebApp;

public static class WebAppAssets
{
    public const string ManifestJson = """
{
  "name": "FocusLock",
  "short_name": "FocusLock",
  "description": "Secure remote FocusLock parental control console",
  "start_url": "/app",
  "scope": "/app",
  "display": "standalone",
  "orientation": "portrait-primary",
  "theme_color": "#0F172A",
  "background_color": "#0B1120",
  "icons": [
    {
      "src": "/app/icon.svg",
      "sizes": "any",
      "type": "image/svg+xml",
      "purpose": "any maskable"
    }
  ]
}
""";

    public const string IconSvg = """
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512" role="img" aria-label="FocusLock Shield">
  <defs>
    <linearGradient id="bg" x1="0%" y1="0%" x2="100%" y2="100%">
      <stop offset="0%" stop-color="#0F172A"/>
      <stop offset="100%" stop-color="#1E1B4B"/>
    </linearGradient>
    <linearGradient id="shield" x1="15%" y1="5%" x2="85%" y2="95%">
      <stop offset="0%" stop-color="#818CF8"/>
      <stop offset="55%" stop-color="#6366F1"/>
      <stop offset="100%" stop-color="#4338CA"/>
    </linearGradient>
    <linearGradient id="lock" x1="0%" y1="0%" x2="0%" y2="100%">
      <stop offset="0%" stop-color="#F8FAFC"/>
      <stop offset="100%" stop-color="#E2E8F0"/>
    </linearGradient>
  </defs>
  <rect width="512" height="512" rx="112" fill="url(#bg)"/>
  <path d="M256 64L404 122V244C404 342 340 416 256 448C172 416 108 342 108 244V122L256 64Z" fill="url(#shield)" stroke="#A5B4FC" stroke-width="10" stroke-linejoin="round"/>
  <path d="M256 96L376 144V242C376 322 324 384 256 412C188 384 136 322 136 242V144L256 96Z" fill="#0F172A" fill-opacity="0.22"/>
  <path d="M206 232V200C206 172.4 228.4 150 256 150C283.6 150 306 172.4 306 200V232" fill="none" stroke="url(#lock)" stroke-width="24" stroke-linecap="round"/>
  <rect x="182" y="226" width="148" height="118" rx="26" fill="url(#lock)"/>
  <circle cx="256" cy="276" r="16" fill="#4338CA"/>
  <rect x="249" y="282" width="14" height="32" rx="7" fill="#4338CA"/>
</svg>
""";

    public const string ServiceWorkerJs = """
const CACHE_NAME = 'focuslock-shell-v1';
const SHELL_ASSETS = ['/app', '/app/manifest.json', '/app/icon.svg'];

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => cache.addAll(SHELL_ASSETS))
  );
  self.skipWaiting();
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) =>
      Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k)))
    )
  );
  self.clients.claim();
});

self.addEventListener('fetch', (event) => {
  if (event.request.method !== 'GET') {
    return;
  }

  const url = new URL(event.request.url);
  // Never intercept or cache any /api/* requests or cross-origin traffic.
  if (url.origin !== self.location.origin || url.pathname === '/api' || url.pathname.startsWith('/api/')) {
    return;
  }

  if (!SHELL_ASSETS.includes(url.pathname)) {
    return;
  }

  event.respondWith(
    fetch(event.request)
      .then((response) => {
        if (response && response.ok) {
          const copy = response.clone();
          caches.open(CACHE_NAME).then((cache) => cache.put(event.request, copy));
        }
        return response;
      })
      .catch(() => caches.match(event.request))
  );
});
""";

    public const string IndexHtml = """
<!DOCTYPE html>
<html lang="en" data-theme="dark">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
  <meta name="theme-color" content="#0F172A">
  <meta name="apple-mobile-web-app-capable" content="yes">
  <meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
  <title>FocusLock Console</title>
  <link rel="manifest" href="/app/manifest.json">
  <link rel="icon" type="image/svg+xml" href="/app/icon.svg">
  <style>
    :root {
      --bg: #0B1120;
      --bg-elev: #111827;
      --surface: #162032;
      --surface-2: #1E293B;
      --surface-hover: #273449;
      --border: #263348;
      --text: #F8FAFC;
      --text-muted: #94A3B8;
      --accent: #6366F1;
      --accent-hover: #4F46E5;
      --accent-soft: rgba(99, 102, 241, 0.16);
      --accent-glow: rgba(99, 102, 241, 0.35);
      --success: #10B981;
      --success-soft: rgba(16, 185, 129, 0.15);
      --warn: #F59E0B;
      --warn-soft: rgba(245, 158, 11, 0.16);
      --danger: #EF4444;
      --danger-soft: rgba(239, 68, 68, 0.16);
      --ring-track: #1E293B;
      --shadow: 0 12px 32px rgba(2, 6, 23, 0.45);
      --radius: 16px;
      --radius-sm: 10px;
      --nav-h: 68px;
    }

    html[data-theme="light"] {
      --bg: #F1F5F9;
      --bg-elev: #FFFFFF;
      --surface: #FFFFFF;
      --surface-2: #F8FAFC;
      --surface-hover: #E2E8F0;
      --border: #E2E8F0;
      --text: #0F172A;
      --text-muted: #475569;
      --accent: #4F46E5;
      --accent-hover: #4338CA;
      --accent-soft: rgba(79, 70, 229, 0.1);
      --accent-glow: rgba(79, 70, 229, 0.2);
      --success: #059669;
      --success-soft: rgba(5, 150, 105, 0.12);
      --warn: #D97706;
      --warn-soft: rgba(217, 119, 6, 0.13);
      --danger: #DC2626;
      --danger-soft: rgba(220, 38, 38, 0.12);
      --ring-track: #E2E8F0;
      --shadow: 0 8px 24px rgba(15, 23, 42, 0.08);
    }

    * { box-sizing: border-box; }
    html, body {
      margin: 0;
      padding: 0;
      background: var(--bg);
      color: var(--text);
      font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Inter, system-ui, sans-serif;
      -webkit-font-smoothing: antialiased;
      min-height: 100dvh;
    }

    body {
      display: flex;
      flex-direction: column;
      padding-bottom: calc(var(--nav-h) + env(safe-area-inset-bottom, 0px) + 12px);
    }

    @media (min-width: 768px) {
      body { padding-bottom: 32px; }
    }

    .topbar {
      position: sticky;
      top: 0;
      z-index: 30;
      background: color-mix(in srgb, var(--bg-elev) 88%, transparent);
      backdrop-filter: blur(14px);
      -webkit-backdrop-filter: blur(14px);
      border-bottom: 1px solid var(--border);
    }

    .topbar-inner {
      max-width: 960px;
      margin: 0 auto;
      padding: 12px 16px;
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 12px;
      flex-wrap: wrap;
    }

    .brand {
      display: flex;
      align-items: center;
      gap: 10px;
      min-width: 0;
    }

    .brand-icon {
      width: 34px;
      height: 34px;
      border-radius: 9px;
      flex-shrink: 0;
    }

    .brand-title {
      font-size: 1.05rem;
      font-weight: 700;
      letter-spacing: -0.02em;
      line-height: 1.1;
    }

    .brand-sub {
      font-size: 0.74rem;
      color: var(--text-muted);
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
      max-width: 190px;
    }

    .desktop-nav {
      display: none;
      gap: 4px;
      background: var(--surface-2);
      padding: 4px;
      border-radius: 12px;
      border: 1px solid var(--border);
    }

    @media (min-width: 768px) {
      .desktop-nav { display: flex; }
      .brand-sub { max-width: 260px; }
    }

    .nav-btn {
      appearance: none;
      border: none;
      background: transparent;
      color: var(--text-muted);
      font: inherit;
      font-size: 0.85rem;
      font-weight: 600;
      padding: 8px 14px;
      border-radius: 9px;
      cursor: pointer;
      transition: background 0.16s ease, color 0.16s ease;
      display: inline-flex;
      align-items: center;
      gap: 6px;
    }

    .nav-btn:hover { color: var(--text); background: var(--surface-hover); }
    .nav-btn.active { background: var(--accent); color: #FFFFFF; }

    .topbar-actions {
      display: flex;
      align-items: center;
      gap: 8px;
    }

    .icon-btn {
      appearance: none;
      border: 1px solid var(--border);
      background: var(--surface-2);
      color: var(--text);
      border-radius: 10px;
      padding: 7px 11px;
      font: inherit;
      font-size: 0.8rem;
      font-weight: 600;
      cursor: pointer;
      display: inline-flex;
      align-items: center;
      gap: 6px;
      transition: background 0.16s ease, border-color 0.16s ease;
    }

    .icon-btn:hover { background: var(--surface-hover); }
    .icon-btn.key-ready { border-color: color-mix(in srgb, var(--success) 50%, var(--border)); color: var(--success); }
    .icon-btn.key-missing { border-color: color-mix(in srgb, var(--warn) 60%, var(--border)); color: var(--warn); }

    .container {
      width: 100%;
      max-width: 960px;
      margin: 0 auto;
      padding: 16px;
      display: flex;
      flex-direction: column;
      gap: 16px;
    }

    .status-strip {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 8px;
    }

    .pill {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      padding: 5px 11px;
      border-radius: 999px;
      font-size: 0.76rem;
      font-weight: 700;
      letter-spacing: 0.02em;
      border: 1px solid var(--border);
      background: var(--surface);
      color: var(--text-muted);
    }

    .pill .dot {
      width: 8px;
      height: 8px;
      border-radius: 50%;
      background: currentColor;
    }

    .pill.ok { background: var(--success-soft); color: var(--success); border-color: color-mix(in srgb, var(--success) 35%, transparent); }
    .pill.warn { background: var(--warn-soft); color: var(--warn); border-color: color-mix(in srgb, var(--warn) 35%, transparent); }
    .pill.danger { background: var(--danger-soft); color: var(--danger); border-color: color-mix(in srgb, var(--danger) 35%, transparent); }
    .pill.accent { background: var(--accent-soft); color: var(--accent); border-color: color-mix(in srgb, var(--accent) 35%, transparent); }

    .banner {
      border-radius: var(--radius-sm);
      padding: 12px 14px;
      font-size: 0.86rem;
      line-height: 1.45;
      border: 1px solid var(--border);
      display: flex;
      align-items: flex-start;
      justify-content: space-between;
      gap: 12px;
    }

    .banner.warn { background: var(--warn-soft); border-color: color-mix(in srgb, var(--warn) 45%, transparent); color: var(--text); }
    .banner.danger { background: var(--danger-soft); border-color: color-mix(in srgb, var(--danger) 45%, transparent); color: var(--text); }
    .banner.info { background: var(--accent-soft); border-color: color-mix(in srgb, var(--accent) 45%, transparent); color: var(--text); }
    .hidden { display: none !important; }

    .grid-2 {
      display: grid;
      grid-template-columns: 1fr;
      gap: 16px;
    }

    @media (min-width: 768px) {
      .grid-2 { grid-template-columns: 1fr 1fr; align-items: start; }
    }

    .card {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: var(--radius);
      padding: 18px;
      box-shadow: var(--shadow);
    }

    .card-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 10px;
      margin-bottom: 14px;
    }

    .card-title {
      margin: 0;
      font-size: 0.98rem;
      font-weight: 700;
      letter-spacing: -0.01em;
    }

    .card-sub {
      font-size: 0.8rem;
      color: var(--text-muted);
      margin: 2px 0 0;
    }

    .ring-wrap {
      position: relative;
      width: 216px;
      height: 216px;
      margin: 8px auto 14px;
    }

    .ring-svg {
      width: 100%;
      height: 100%;
      transform: rotate(-90deg);
    }

    .ring-track {
      fill: none;
      stroke: var(--ring-track);
      stroke-width: 12;
    }

    .ring-progress {
      fill: none;
      stroke: var(--accent);
      stroke-width: 12;
      stroke-linecap: round;
      transition: stroke-dashoffset 0.55s cubic-bezier(0.22, 1, 0.36, 1), stroke 0.25s ease;
    }

    .ring-progress.locked { stroke: var(--danger); }
    .ring-progress.grace { stroke: var(--warn); }
    .ring-progress.unlocked { stroke: var(--success); }

    .ring-center {
      position: absolute;
      inset: 0;
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      text-align: center;
      padding: 16px;
    }

    .ring-state {
      font-size: 0.72rem;
      font-weight: 800;
      letter-spacing: 0.1em;
      text-transform: uppercase;
      color: var(--text-muted);
      margin-bottom: 4px;
    }

    .ring-time {
      font-size: 2rem;
      font-weight: 800;
      font-variant-numeric: tabular-nums;
      letter-spacing: -0.03em;
      line-height: 1.1;
    }

    .ring-meta {
      font-size: 0.76rem;
      color: var(--text-muted);
      margin-top: 6px;
    }

    .restrictions-row {
      display: flex;
      flex-wrap: wrap;
      justify-content: center;
      gap: 6px;
      margin-top: 6px;
    }

    .preset-grid {
      display: grid;
      grid-template-columns: repeat(4, 1fr);
      gap: 8px;
      margin-bottom: 12px;
    }

    .btn {
      appearance: none;
      border: 1px solid var(--border);
      background: var(--surface-2);
      color: var(--text);
      font: inherit;
      font-size: 0.88rem;
      font-weight: 600;
      padding: 10px 14px;
      border-radius: 11px;
      cursor: pointer;
      transition: transform 0.08s ease, background 0.16s ease, border-color 0.16s ease, opacity 0.16s ease;
      display: inline-flex;
      align-items: center;
      justify-content: center;
      gap: 6px;
    }

    .btn:hover:not(:disabled) { background: var(--surface-hover); }
    .btn:active:not(:disabled) { transform: scale(0.98); }
    .btn:disabled { opacity: 0.48; cursor: not-allowed; }
    .btn.primary { background: var(--accent); border-color: transparent; color: #FFFFFF; box-shadow: 0 4px 14px var(--accent-glow); }
    .btn.primary:hover:not(:disabled) { background: var(--accent-hover); }
    .btn.danger { background: var(--danger); border-color: transparent; color: #FFFFFF; }
    .btn.danger:hover:not(:disabled) { filter: brightness(0.92); }
    .btn.danger-outline { background: var(--danger-soft); border-color: color-mix(in srgb, var(--danger) 40%, transparent); color: var(--danger); }
    .btn.success-outline { background: var(--success-soft); border-color: color-mix(in srgb, var(--success) 40%, transparent); color: var(--success); }
    .btn.sm { padding: 7px 11px; font-size: 0.8rem; border-radius: 9px; }

    .row {
      display: flex;
      gap: 8px;
      align-items: center;
      flex-wrap: wrap;
    }

    .field {
      display: flex;
      flex-direction: column;
      gap: 6px;
      margin-bottom: 12px;
      flex: 1;
      min-width: 120px;
    }

    .field label {
      font-size: 0.78rem;
      font-weight: 600;
      color: var(--text-muted);
    }

    input[type="text"], input[type="number"], input[type="password"], input[type="time"], select {
      width: 100%;
      background: var(--surface-2);
      border: 1px solid var(--border);
      color: var(--text);
      font: inherit;
      font-size: 0.9rem;
      padding: 9px 12px;
      border-radius: 10px;
      outline: none;
      transition: border-color 0.16s ease, box-shadow 0.16s ease;
    }

    input:focus, select:focus {
      border-color: var(--accent);
      box-shadow: 0 0 0 3px var(--accent-soft);
    }

    .checkbox-row {
      display: flex;
      align-items: center;
      gap: 9px;
      font-size: 0.86rem;
      color: var(--text-muted);
      cursor: pointer;
      user-select: none;
      margin-top: 8px;
    }

    .checkbox-row input[type="checkbox"] {
      width: 17px;
      height: 17px;
      accent-color: var(--accent);
      cursor: pointer;
    }

    .switch {
      display: inline-flex;
      align-items: center;
      gap: 10px;
      cursor: pointer;
      font-size: 0.88rem;
      font-weight: 600;
    }

    .switch input {
      appearance: none;
      width: 44px;
      height: 24px;
      border-radius: 999px;
      background: var(--surface-hover);
      border: 1px solid var(--border);
      position: relative;
      cursor: pointer;
      transition: background 0.18s ease;
      flex-shrink: 0;
    }

    .switch input::after {
      content: "";
      position: absolute;
      width: 18px;
      height: 18px;
      border-radius: 50%;
      background: #FFFFFF;
      top: 2px;
      left: 2px;
      transition: transform 0.18s ease;
      box-shadow: 0 1px 3px rgba(0, 0, 0, 0.35);
    }

    .switch input:checked { background: var(--accent); border-color: var(--accent); }
    .switch input:checked::after { transform: translateX(20px); }

    .progress-bar {
      height: 11px;
      border-radius: 999px;
      background: var(--ring-track);
      overflow: hidden;
      margin: 10px 0 8px;
    }

    .progress-fill {
      height: 100%;
      border-radius: 999px;
      background: linear-gradient(90deg, var(--accent), #818CF8);
      transition: width 0.35s ease;
    }

    .progress-fill.warn { background: linear-gradient(90deg, var(--warn), #FBBF24); }
    .progress-fill.danger { background: linear-gradient(90deg, var(--danger), #F87171); }

    .window-item {
      display: grid;
      grid-template-columns: 1.2fr 1fr 1fr auto;
      gap: 8px;
      align-items: center;
      padding: 10px;
      background: var(--surface-2);
      border: 1px solid var(--border);
      border-radius: 12px;
      margin-bottom: 8px;
    }

    @media (max-width: 560px) {
      .window-item {
        grid-template-columns: 1fr 1fr;
      }
      .window-item select { grid-column: span 2; }
      .window-item .remove-win { grid-column: span 2; }
    }

    .chart-bars {
      display: grid;
      grid-template-columns: repeat(7, 1fr);
      gap: 10px;
      align-items: end;
      height: 168px;
      padding-top: 16px;
    }

    .chart-col {
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: 6px;
      height: 100%;
      justify-content: flex-end;
    }

    .chart-val {
      font-size: 0.7rem;
      color: var(--text-muted);
      font-variant-numeric: tabular-nums;
    }

    .chart-track {
      width: 100%;
      max-width: 34px;
      height: 112px;
      background: var(--ring-track);
      border-radius: 8px;
      overflow: hidden;
      display: flex;
      align-items: flex-end;
    }

    .chart-fill {
      width: 100%;
      border-radius: 8px 8px 0 0;
      background: linear-gradient(180deg, #818CF8, var(--accent));
      transition: height 0.35s ease;
    }

    .chart-fill.over { background: linear-gradient(180deg, #F87171, var(--danger)); }

    .chart-day {
      font-size: 0.72rem;
      font-weight: 600;
      color: var(--text-muted);
    }

    .audit-list {
      display: flex;
      flex-direction: column;
      gap: 8px;
      max-height: 520px;
      overflow-y: auto;
    }

    .audit-row {
      background: var(--surface-2);
      border: 1px solid var(--border);
      border-radius: 12px;
      padding: 11px 13px;
      display: flex;
      flex-direction: column;
      gap: 5px;
    }

    .audit-top {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
      flex-wrap: wrap;
    }

    .audit-event {
      font-weight: 700;
      font-size: 0.86rem;
    }

    .audit-time {
      font-size: 0.74rem;
      color: var(--text-muted);
      font-variant-numeric: tabular-nums;
    }

    .audit-meta {
      display: flex;
      flex-wrap: wrap;
      gap: 8px;
      align-items: center;
      font-size: 0.76rem;
      color: var(--text-muted);
    }

    .hash-chip {
      font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
      font-size: 0.7rem;
      background: var(--surface);
      border: 1px solid var(--border);
      padding: 2px 7px;
      border-radius: 6px;
    }

    .filter-chips {
      display: flex;
      flex-wrap: wrap;
      gap: 6px;
      margin-bottom: 10px;
    }

    .chip {
      appearance: none;
      border: 1px solid var(--border);
      background: var(--surface-2);
      color: var(--text-muted);
      border-radius: 999px;
      padding: 5px 12px;
      font: inherit;
      font-size: 0.76rem;
      font-weight: 600;
      cursor: pointer;
    }

    .chip.active { background: var(--accent); color: #FFFFFF; border-color: var(--accent); }

    .mobile-nav {
      position: fixed;
      left: 0;
      right: 0;
      bottom: 0;
      z-index: 40;
      background: color-mix(in srgb, var(--bg-elev) 94%, transparent);
      backdrop-filter: blur(16px);
      -webkit-backdrop-filter: blur(16px);
      border-top: 1px solid var(--border);
      display: grid;
      grid-template-columns: repeat(4, 1fr);
      padding: 6px 8px calc(6px + env(safe-area-inset-bottom, 0px));
    }

    @media (min-width: 768px) {
      .mobile-nav { display: none; }
    }

    .mobile-nav-btn {
      appearance: none;
      border: none;
      background: transparent;
      color: var(--text-muted);
      font: inherit;
      font-size: 0.72rem;
      font-weight: 600;
      padding: 6px 4px;
      border-radius: 10px;
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: 4px;
      cursor: pointer;
    }

    .mobile-nav-btn.active { color: var(--accent); background: var(--accent-soft); }
    .mobile-nav-btn svg { width: 20px; height: 20px; }

    .modal-backdrop {
      position: fixed;
      inset: 0;
      z-index: 60;
      background: rgba(2, 6, 23, 0.72);
      backdrop-filter: blur(6px);
      display: flex;
      align-items: center;
      justify-content: center;
      padding: 16px;
    }

    .modal {
      width: 100%;
      max-width: 440px;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 18px;
      padding: 20px;
      box-shadow: var(--shadow);
    }

    .modal h3 { margin: 0 0 8px; font-size: 1.05rem; }
    .modal p { margin: 0 0 14px; font-size: 0.85rem; color: var(--text-muted); line-height: 1.5; }

    .toast-wrap {
      position: fixed;
      top: 72px;
      right: 16px;
      z-index: 80;
      display: flex;
      flex-direction: column;
      gap: 8px;
      max-width: min(360px, calc(100vw - 32px));
    }

    .toast {
      padding: 11px 14px;
      border-radius: 12px;
      font-size: 0.84rem;
      font-weight: 600;
      background: var(--surface-2);
      border: 1px solid var(--border);
      color: var(--text);
      box-shadow: var(--shadow);
    }

    .toast.ok { border-color: var(--success); }
    .toast.err { border-color: var(--danger); }

    .empty-state {
      text-align: center;
      padding: 26px 12px;
      color: var(--text-muted);
      font-size: 0.86rem;
    }

    .divider {
      height: 1px;
      background: var(--border);
      margin: 14px 0;
    }
  </style>
</head>
<body>
  <header class="topbar">
    <div class="topbar-inner">
      <div class="brand">
        <img class="brand-icon" src="/app/icon.svg" alt="FocusLock">
        <div>
          <div class="brand-title">FocusLock</div>
          <div class="brand-sub" id="brandSub">Remote Console</div>
        </div>
      </div>

      <nav class="desktop-nav" aria-label="Primary navigation">
        <button class="nav-btn active" data-tab="control" type="button">Control</button>
        <button class="nav-btn" data-tab="schedule" type="button">Schedule</button>
        <button class="nav-btn" data-tab="quota" type="button">Quota</button>
        <button class="nav-btn" data-tab="audit" type="button">Audit</button>
      </nav>

      <div class="topbar-actions">
        <button class="icon-btn key-missing" id="openKeyBtn" type="button" title="Configure HMAC shared key">Key</button>
        <button class="icon-btn" id="themeBtn" type="button" title="Toggle light or dark theme">Theme</button>
      </div>
    </div>
  </header>

  <main class="container">
    <div class="status-strip">
      <span class="pill" id="connPill"><span class="dot"></span><span id="connText">Key Required</span></span>
      <span class="pill" id="statePill"><span class="dot"></span><span id="stateText">UNKNOWN</span></span>
      <span class="pill accent" id="modePill">Timer Only</span>
      <span class="pill hidden" id="lanPill">LAN mTLS</span>
    </div>

    <div class="banner danger hidden" id="cryptoBanner">
      <span><strong>Web Crypto API unavailable.</strong> Open FocusLock over HTTPS (or localhost) so HMAC-SHA256 request signing and response verification can run.</span>
    </div>

    <div class="banner warn hidden" id="graceBanner">
      <span id="graceBannerText">Grace warning active.</span>
    </div>

    <div class="banner danger hidden" id="recoveryBanner">
      <span id="recoveryBannerText">Recovery required.</span>
    </div>

    <div class="banner info hidden" id="keyBanner">
      <span>Set your FocusLock 256-bit shared secret (stored only in this tab's sessionStorage) to sign commands and verify responses.</span>
      <button class="btn primary sm" id="bannerKeyBtn" type="button">Set Key</button>
    </div>

    <!-- TAB 1: CONTROL -->
    <section id="tab-control">
      <div class="grid-2">
        <div class="card">
          <div class="card-header">
            <div>
              <h2 class="card-title">Lock Status</h2>
              <p class="card-sub" id="statusSubtitle">Waiting for service status</p>
            </div>
            <button class="btn sm" id="refreshStatusBtn" type="button">Refresh</button>
          </div>

          <div class="ring-wrap">
            <svg class="ring-svg" viewBox="0 0 220 220" aria-hidden="true">
              <circle class="ring-track" cx="110" cy="110" r="96"></circle>
              <circle class="ring-progress unlocked" id="ringProgress" cx="110" cy="110" r="96" stroke-dasharray="603.19" stroke-dashoffset="0"></circle>
            </svg>
            <div class="ring-center">
              <div class="ring-state" id="ringState">UNLOCKED</div>
              <div class="ring-time" id="ringTime">00:00:00</div>
              <div class="ring-meta" id="ringMeta">No active lock</div>
            </div>
          </div>

          <div class="restrictions-row" id="restrictionsRow"></div>

          <div class="divider"></div>

          <div id="lockedActions" class="hidden">
            <div class="row" style="justify-content:center; margin-bottom:10px;">
              <button class="btn" id="extend15Btn" type="button">+15m Extend</button>
              <button class="btn" id="extend30Btn" type="button">+30m Extend</button>
              <button class="btn danger-outline" id="earlyUnlockBtn" type="button">Early Unlock</button>
            </div>
          </div>

          <div id="dailyQuotaCard" class="hidden">
            <div class="card-header" style="margin-bottom:4px;">
              <div>
                <div style="font-size:0.86rem; font-weight:700;">Today's Daily Quota</div>
                <div class="card-sub" id="quotaTodayMeta">0m used</div>
              </div>
              <span class="pill" id="quotaTodayPill">Active</span>
            </div>
            <div class="progress-bar">
              <div class="progress-fill" id="quotaTodayBar" style="width:0%;"></div>
            </div>
            <div class="row" style="justify-content:space-between;">
              <span class="card-sub" id="quotaRemainText">Remaining: --</span>
              <div class="row">
                <button class="btn sm success-outline" id="bonus15Btn" type="button">+15m Bonus</button>
                <button class="btn sm success-outline" id="bonus30Btn" type="button">+30m Bonus</button>
              </div>
            </div>
          </div>
        </div>

        <div class="card">
          <div class="card-header">
            <div>
              <h2 class="card-title">Start Lock</h2>
              <p class="card-sub">Choose a preset or enter custom duration (1–720 min)</p>
            </div>
          </div>

          <div class="preset-grid">
            <button class="btn primary preset-btn" data-mins="15" type="button">15m</button>
            <button class="btn primary preset-btn" data-mins="30" type="button">30m</button>
            <button class="btn primary preset-btn" data-mins="60" type="button">1h</button>
            <button class="btn primary preset-btn" data-mins="120" type="button">2h</button>
          </div>

          <div class="row">
            <div class="field" style="margin-bottom:0;">
              <label for="customMinutes">Custom Minutes</label>
              <input id="customMinutes" type="number" min="1" max="720" value="45" inputmode="numeric">
            </div>
            <button class="btn primary" id="customLockBtn" type="button" style="align-self:flex-end; height:40px;">Lock Now</button>
          </div>

          <label class="checkbox-row">
            <input type="checkbox" id="skipGraceChk">
            <span>Skip grace warning (lock immediately)</span>
          </label>

          <div class="divider"></div>
          <div class="card-sub" id="enforcementNote">
            All commands are signed with Web Crypto HMAC-SHA256 and every server response signature is verified before display.
          </div>
        </div>
      </div>
    </section>

    <!-- TAB 2: SCHEDULE -->
    <section id="tab-schedule" class="hidden">
      <div class="card">
        <div class="card-header">
          <div>
            <h2 class="card-title">Weekly Restricted Schedule</h2>
            <p class="card-sub">Automatically enforce lock windows on selected days</p>
          </div>
          <button class="btn sm" id="reloadScheduleBtn" type="button">Reload</button>
        </div>

        <div class="row" style="justify-content:space-between; margin-bottom:14px;">
          <label class="switch">
            <input type="checkbox" id="scheduleEnabledChk">
            <span>Schedule Enforcement Enabled</span>
          </label>
          <div class="field" style="max-width:260px; margin-bottom:0;">
            <label for="scheduleTzInput">Time Zone ID</label>
            <input type="text" id="scheduleTzInput" placeholder="UTC">
          </div>
        </div>

        <div id="scheduleWindowsList"></div>

        <div class="row" style="justify-content:space-between; margin-top:12px;">
          <button class="btn" id="addWindowBtn" type="button">+ Add Window</button>
          <button class="btn primary" id="saveScheduleBtn" type="button">Save Schedule</button>
        </div>
      </div>
    </section>

    <!-- TAB 3: QUOTA -->
    <section id="tab-quota" class="hidden">
      <div class="grid-2">
        <div class="card">
          <div class="card-header">
            <div>
              <h2 class="card-title">Daily Quota Limits</h2>
              <p class="card-sub">Configure daily screen time allowance</p>
            </div>
            <button class="btn sm" id="reloadQuotaBtn" type="button">Reload</button>
          </div>

          <div style="margin-bottom:14px;">
            <label class="switch">
              <input type="checkbox" id="quotaEnabledChk">
              <span>Daily Quota Enabled</span>
            </label>
          </div>

          <div class="row">
            <div class="field">
              <label for="weekdayLimitInput">Weekday Limit (min)</label>
              <input type="number" id="weekdayLimitInput" min="1" max="1440" value="120" inputmode="numeric">
            </div>
            <div class="field">
              <label for="weekendLimitInput">Weekend Limit (min)</label>
              <input type="number" id="weekendLimitInput" min="1" max="1440" value="240" inputmode="numeric">
            </div>
          </div>

          <div class="field">
            <label for="quotaTzInput">Time Zone ID</label>
            <input type="text" id="quotaTzInput" placeholder="UTC">
          </div>

          <div class="row" style="justify-content:space-between;">
            <div class="row">
              <button class="btn sm success-outline" id="quotaTabBonus15" type="button">+15m Bonus</button>
              <button class="btn sm success-outline" id="quotaTabBonus30" type="button">+30m Bonus</button>
            </div>
            <button class="btn primary" id="saveQuotaBtn" type="button">Save Quota</button>
          </div>
        </div>

        <div class="card">
          <div class="card-header">
            <div>
              <h2 class="card-title">7-Day Usage History</h2>
              <p class="card-sub">Minutes used relative to daily limit + bonus</p>
            </div>
          </div>
          <div class="chart-bars" id="quotaHistoryChart">
            <div class="empty-state" style="grid-column:span 7;">No usage history loaded yet.</div>
          </div>
        </div>
      </div>
    </section>

    <!-- TAB 4: AUDIT -->
    <section id="tab-audit" class="hidden">
      <div class="card">
        <div class="card-header">
          <div>
            <h2 class="card-title">Security Audit Trail</h2>
            <p class="card-sub">Tamper-evident hash-chained service events</p>
          </div>
          <div class="row">
            <span class="pill" id="chainBadge">Chain Status</span>
            <button class="btn sm" id="reloadAuditBtn" type="button">Refresh</button>
          </div>
        </div>

        <div class="filter-chips" id="auditFilterChips">
          <button class="chip active" data-filter="all" type="button">All</button>
          <button class="chip" data-filter="lock" type="button">Lock</button>
          <button class="chip" data-filter="unlock" type="button">Unlock</button>
          <button class="chip" data-filter="auth" type="button">Auth / Security</button>
          <button class="chip" data-filter="account" type="button">Account</button>
          <button class="chip" data-filter="policy" type="button">Policy / Quota</button>
        </div>

        <div class="field" style="margin-bottom:12px;">
          <input type="text" id="auditSearchInput" placeholder="Filter events or reason codes...">
        </div>

        <div class="audit-list" id="auditList">
          <div class="empty-state">No audit entries loaded yet.</div>
        </div>
      </div>
    </section>
  </main>

  <nav class="mobile-nav" aria-label="Mobile navigation">
    <button class="mobile-nav-btn active" data-tab="control" type="button">
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><polyline points="12 7 12 12 15 15"/></svg>
      <span>Control</span>
    </button>
    <button class="mobile-nav-btn" data-tab="schedule" type="button">
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="18" rx="2"/><line x1="16" y1="2" x2="16" y2="6"/><line x1="8" y1="2" x2="8" y2="6"/><line x1="3" y1="10" x2="21" y2="10"/></svg>
      <span>Schedule</span>
    </button>
    <button class="mobile-nav-btn" data-tab="quota" type="button">
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><line x1="18" y1="20" x2="18" y2="10"/><line x1="12" y1="20" x2="12" y2="4"/><line x1="6" y1="20" x2="6" y2="14"/></svg>
      <span>Quota</span>
    </button>
    <button class="mobile-nav-btn" data-tab="audit" type="button">
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/></svg>
      <span>Audit</span>
    </button>
  </nav>

  <!-- Key Modal -->
  <div class="modal-backdrop hidden" id="keyModal" role="dialog" aria-modal="true" aria-labelledby="keyModalTitle">
    <div class="modal">
      <h3 id="keyModalTitle">Shared Secret Setup</h3>
      <p>Paste the Base64-encoded 32-byte FocusLock shared secret. It is kept only in <code>sessionStorage</code> and cleared automatically when you close this tab.</p>
      <div class="field">
        <label for="secretInput">Base64 Shared Secret (32 bytes)</label>
        <input type="password" id="secretInput" autocomplete="off" spellcheck="false" placeholder="44-character base64 key...">
      </div>
      <label class="checkbox-row" style="margin-bottom:14px;">
        <input type="checkbox" id="revealSecretChk">
        <span>Show secret while typing</span>
      </label>
      <div class="row" style="justify-content:space-between;">
        <button class="btn danger-outline" id="clearKeyBtn" type="button">Lock / Clear Key</button>
        <div class="row">
          <button class="btn" id="closeKeyBtn" type="button">Cancel</button>
          <button class="btn primary" id="saveKeyBtn" type="button">Save Key</button>
        </div>
      </div>
    </div>
  </div>

  <!-- Early Unlock Confirmation Modal -->
  <div class="modal-backdrop hidden" id="unlockModal" role="dialog" aria-modal="true" aria-labelledby="unlockModalTitle">
    <div class="modal">
      <h3 id="unlockModalTitle">Confirm Early Unlock</h3>
      <p>Unlocking now will end the current manual lock immediately and re-enable the managed account if no other restriction is active.</p>
      <div class="row" style="justify-content:flex-end;">
        <button class="btn" id="cancelUnlockBtn" type="button">Cancel</button>
        <button class="btn danger" id="confirmUnlockBtn" type="button">Unlock Now</button>
      </div>
    </div>
  </div>

  <div class="toast-wrap" id="toastWrap" aria-live="polite"></div>

  <script>
    (() => {
      'use strict';

      const KEY_STORAGE = 'focuslock_shared_key';
      const THEME_STORAGE = 'focuslock_theme';
      const RING_CIRCUMFERENCE = 2 * Math.PI * 96;
      const BASE_POLL_MS = 5000;
      const MAX_POLL_BACKOFF_MS = 60000;
      const DAY_NAMES = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

      class RateLimitError extends Error {
        constructor(message, retryAfterSeconds) {
          super(message);
          this.name = 'RateLimitError';
          this.code = 'RATE_LIMITED';
          this.isRateLimit = true;
          this.retryAfterSeconds = retryAfterSeconds;
        }
      }

      const state = {
        activeTab: 'control',
        cryptoKey: null,
        status: null,
        lockTotalSeconds: 0,
        localRemainingSeconds: 0,
        localGraceSeconds: 0,
        schedule: { enabled: false, timeZoneId: 'UTC', restrictedWindows: [] },
        quota: null,
        audit: null,
        auditFilter: 'all',
        pollHandle: null,
        pollDelayMs: BASE_POLL_MS,
        rateLimitedUntil: 0,
        lastRateLimitToastAt: 0,
        tickHandle: null
      };

      const $ = (id) => document.getElementById(id);
      const encoder = new TextEncoder();
      const decoder = new TextDecoder();

      function showToast(message, kind = 'ok') {
        const wrap = $('toastWrap');
        const node = document.createElement('div');
        node.className = 'toast ' + kind;
        node.textContent = message;
        wrap.appendChild(node);
        setTimeout(() => node.remove(), 4200);
      }

      function bytesToHex(bytes) {
        let hex = '';
        for (let i = 0; i < bytes.length; i++) {
          hex += bytes[i].toString(16).padStart(2, '0');
        }
        return hex;
      }

      function base64ToBytes(b64) {
        const clean = b64.trim();
        const bin = atob(clean);
        const out = new Uint8Array(bin.length);
        for (let i = 0; i < bin.length; i++) {
          out[i] = bin.charCodeAt(i);
        }
        return out;
      }

      function bytesToBase64(bytes) {
        let bin = '';
        for (let i = 0; i < bytes.length; i++) {
          bin += String.fromCharCode(bytes[i]);
        }
        return btoa(bin);
      }

      async function sha256Hex(bytes) {
        const digest = await crypto.subtle.digest('SHA-256', bytes);
        return bytesToHex(new Uint8Array(digest));
      }

      function newNonceHex64() {
        const buf = new Uint8Array(32);
        crypto.getRandomValues(buf);
        return bytesToHex(buf);
      }

      async function importSharedKey(base64Key) {
        if (!window.crypto || !window.crypto.subtle) {
          throw new Error('Web Crypto API requires HTTPS or localhost.');
        }
        const raw = base64ToBytes(base64Key);
        if (raw.length !== 32) {
          throw new Error('Shared secret must decode to exactly 32 bytes (256 bits).');
        }
        return await crypto.subtle.importKey(
          'raw',
          raw,
          { name: 'HMAC', hash: 'SHA-256' },
          false,
          ['sign', 'verify']
        );
      }

      async function signedApiRequest(method, path, payloadObj) {
        if (!state.cryptoKey) {
          throw new Error('Shared secret is not configured.');
        }

        const upperMethod = method.toUpperCase();
        const hasPayload = payloadObj !== undefined && payloadObj !== null;
        const bodyBytes = hasPayload ? encoder.encode(JSON.stringify(payloadObj)) : new Uint8Array(0);
        const timestamp = String(Math.floor(Date.now() / 1000));
        const nonce = newNonceHex64();
        const bodyHash = await sha256Hex(bodyBytes);

        // Matches FocusLock.Security.RequestSigning.CanonicalBytes byte-for-byte
        const canonicalRequest = [
          'FocusLock-HMAC-SHA256-v1',
          upperMethod,
          path,
          timestamp,
          nonce,
          bodyHash
        ].join('\n');

        const sigBuf = await crypto.subtle.sign('HMAC', state.cryptoKey, encoder.encode(canonicalRequest));
        const signatureB64 = bytesToBase64(new Uint8Array(sigBuf));

        const headers = {
          'X-FocusLock-Timestamp': timestamp,
          'X-FocusLock-Nonce': nonce,
          'X-FocusLock-Signature': signatureB64
        };

        const init = {
          method: upperMethod,
          headers,
          cache: 'no-store',
          credentials: 'same-origin'
        };

        if (hasPayload) {
          headers['Content-Type'] = 'application/json';
          init.body = bodyBytes;
        }

        const response = await fetch(path, init);

        if (response.status === 429) {
          const retryAfterRaw = response.headers.get('Retry-After');
          const retryAfterSec = retryAfterRaw && /^\d+$/.test(retryAfterRaw.trim())
            ? Math.min(60, Math.max(5, parseInt(retryAfterRaw.trim(), 10)))
            : null;
          const nextDelayMs = retryAfterSec !== null
            ? retryAfterSec * 1000
            : Math.min(MAX_POLL_BACKOFF_MS, Math.max(state.pollDelayMs * 2, 10000));
          state.pollDelayMs = nextDelayMs;
          state.rateLimitedUntil = Date.now() + nextDelayMs;
          scheduleNextPoll(nextDelayMs);
          setConnectionState('warn', 'Rate Limited');
          const waitSeconds = Math.ceil(nextDelayMs / 1000);
          throw new RateLimitError(
            'Rate limit reached. Slowing automatic refresh for ' + waitSeconds + 's — please wait a moment.',
            waitSeconds
          );
        }

        if (response.status === 401 || response.status === 403) {
          setConnectionState('auth', 'Auth Failed');
          throw new Error('Authentication failed. Verify your shared secret and device clock.');
        }

        const responseBytes = new Uint8Array(await response.arrayBuffer());

        // Verify X-FocusLock-Response-Signature before trusting any response payload
        const suppliedSigHeader = response.headers.get('X-FocusLock-Response-Signature');
        if (!suppliedSigHeader) {
          throw new Error('Server response missing X-FocusLock-Response-Signature header.');
        }

        let suppliedSigBytes;
        try {
          suppliedSigBytes = base64ToBytes(suppliedSigHeader);
        } catch {
          throw new Error('Server response signature is malformed.');
        }

        if (suppliedSigBytes.length !== 32) {
          throw new Error('Server response signature has invalid length.');
        }

        const responseHash = await sha256Hex(responseBytes);
        const canonicalResponse = [
          'FocusLock-HMAC-SHA256-Response-v1',
          String(response.status),
          nonce,
          responseHash
        ].join('\n');

        const verified = await crypto.subtle.verify(
          'HMAC',
          state.cryptoKey,
          suppliedSigBytes,
          encoder.encode(canonicalResponse)
        );

        if (!verified) {
          throw new Error('Server response signature verification failed — refusing untrusted response.');
        }

        if (state.pollDelayMs !== BASE_POLL_MS || state.rateLimitedUntil !== 0) {
          state.pollDelayMs = BASE_POLL_MS;
          state.rateLimitedUntil = 0;
          scheduleNextPoll(BASE_POLL_MS);
        }
        setConnectionState('ok', 'Connected');

        const text = decoder.decode(responseBytes);
        let parsed = null;
        if (text.length > 0) {
          try {
            parsed = JSON.parse(text);
          } catch {
            if (!response.ok) {
              throw new Error('Request failed with HTTP ' + response.status + '.');
            }
            throw new Error('Service returned invalid JSON.');
          }
        }

        if (!response.ok) {
          const msg = parsed && typeof parsed.message === 'string'
            ? parsed.message
            : 'Request failed (' + response.status + ').';
          throw new Error(msg);
        }

        return parsed;
      }

      function setConnectionState(kind, label) {
        const pill = $('connPill');
        pill.className = 'pill ' + (kind === 'ok' ? 'ok' : (kind === 'auth' || kind === 'warn') ? 'warn' : kind === 'err' ? 'danger' : '');
        $('connText').textContent = label;
      }

      function formatHms(totalSeconds) {
        const s = Math.max(0, Math.floor(totalSeconds || 0));
        const hrs = Math.floor(s / 3600);
        const mins = Math.floor((s % 3600) / 60);
        const secs = s % 60;
        return [hrs, mins, secs].map((v) => String(v).padStart(2, '0')).join(':');
      }

      function formatMins(minutes) {
        const m = Math.max(0, Math.round(minutes || 0));
        if (m < 60) return m + 'm';
        const h = Math.floor(m / 60);
        const r = m % 60;
        return r === 0 ? h + 'h' : h + 'h ' + r + 'm';
      }

      function updateRing() {
        const st = state.status;
        const circle = $('ringProgress');
        if (!st) {
          circle.style.strokeDashoffset = '0';
          circle.setAttribute('class', 'ring-progress unlocked');
          $('ringState').textContent = 'IDLE';
          $('ringTime').textContent = '00:00:00';
          $('ringMeta').textContent = 'Waiting for status';
          return;
        }

        if (st.graceWarningActive) {
          const total = Math.max(1, st.configuredGraceSeconds || 60);
          const ratio = Math.min(1, Math.max(0, state.localGraceSeconds / total));
          circle.style.strokeDashoffset = String(RING_CIRCUMFERENCE * (1 - ratio));
          circle.setAttribute('class', 'ring-progress grace');
          $('ringState').textContent = 'GRACE WARNING';
          $('ringTime').textContent = formatHms(state.localGraceSeconds);
          $('ringMeta').textContent = 'Account locks when countdown ends';
          return;
        }

        if (st.locked) {
          const total = Math.max(1, state.lockTotalSeconds, state.localRemainingSeconds);
          const ratio = state.localRemainingSeconds > 0 ? Math.min(1, state.localRemainingSeconds / total) : 1;
          circle.style.strokeDashoffset = String(RING_CIRCUMFERENCE * (1 - ratio));
          circle.setAttribute('class', 'ring-progress locked');
          $('ringState').textContent = 'LOCKED';
          $('ringTime').textContent = state.localRemainingSeconds > 0 ? formatHms(state.localRemainingSeconds) : 'ACTIVE';
          $('ringMeta').textContent = st.lockUntilUtc
            ? 'Until ' + new Date(st.lockUntilUtc).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
            : (st.restrictionSource || 'Policy active');
          return;
        }

        circle.style.strokeDashoffset = '0';
        circle.setAttribute('class', 'ring-progress unlocked');
        $('ringState').textContent = 'UNLOCKED';
        $('ringTime').textContent = '00:00:00';
        $('ringMeta').textContent = st.targetUsername ? 'Target: ' + st.targetUsername : 'Ready to lock';
      }

      function renderStatus(st) {
        state.status = st;
        state.localRemainingSeconds = Math.max(0, st.remainingSeconds || 0);
        state.localGraceSeconds = Math.max(0, st.graceRemainingSeconds || 0);
        if (st.locked && state.localRemainingSeconds > state.lockTotalSeconds) {
          state.lockTotalSeconds = state.localRemainingSeconds;
        } else if (!st.locked) {
          state.lockTotalSeconds = 0;
        }

        const machine = st.machineName || 'FocusLock Host';
        $('brandSub').textContent = st.targetUsername ? machine + ' · ' + st.targetUsername : machine;
        $('statusSubtitle').textContent = st.restrictionSource
          ? 'Source: ' + st.restrictionSource
          : 'Host: ' + machine;

        const statePill = $('statePill');
        const stateText = $('stateText');
        if (st.recoveryRequired) {
          statePill.className = 'pill danger';
          stateText.textContent = 'RECOVERY REQUIRED';
        } else if (st.graceWarningActive) {
          statePill.className = 'pill warn';
          stateText.textContent = 'GRACE WARNING';
        } else if (st.locked) {
          statePill.className = 'pill danger';
          stateText.textContent = 'LOCKED';
        } else {
          statePill.className = 'pill ok';
          stateText.textContent = 'UNLOCKED';
        }

        const modePill = $('modePill');
        if (!st.enforcementEnabled) {
          modePill.textContent = 'Timer Only';
          modePill.className = 'pill accent';
        } else if (st.dryRun) {
          modePill.textContent = 'DryRun';
          modePill.className = 'pill warn';
        } else {
          modePill.textContent = 'Enforced';
          modePill.className = 'pill ok';
        }

        $('lanPill').classList.toggle('hidden', !st.lanEnabled);

        const graceBanner = $('graceBanner');
        if (st.graceWarningActive) {
          graceBanner.classList.remove('hidden');
          $('graceBannerText').textContent =
            'Grace warning active: target account will be locked in ' + formatHms(state.localGraceSeconds) + '.';
        } else {
          graceBanner.classList.add('hidden');
        }

        const recoveryBanner = $('recoveryBanner');
        if (st.recoveryRequired) {
          recoveryBanner.classList.remove('hidden');
          $('recoveryBannerText').textContent =
            'Recovery required: ' + (st.enforcementMessage || 'Run the admin recovery script on the host.');
        } else {
          recoveryBanner.classList.add('hidden');
        }

        const row = $('restrictionsRow');
        row.textContent = '';
        const list = Array.isArray(st.activeRestrictions) ? st.activeRestrictions : [];
        for (const item of list) {
          const pill = document.createElement('span');
          pill.className = 'pill accent';
          pill.textContent = item;
          row.appendChild(pill);
        }

        $('lockedActions').classList.toggle('hidden', !(st.locked || st.graceWarningActive));

        const dq = st.dailyQuota;
        const dqCard = $('dailyQuotaCard');
        if (dq && dq.enabled) {
          dqCard.classList.remove('hidden');
          const usedMin = Math.floor((dq.usedSecondsToday || 0) / 60);
          const totalMin = Math.max(1, (dq.limitMinutesToday || 0) + (dq.bonusMinutesToday || 0));
          const pct = Math.min(100, Math.round((usedMin / totalMin) * 100));
          $('quotaTodayMeta').textContent =
            formatMins(usedMin) + ' used of ' + formatMins(dq.limitMinutesToday) +
            (dq.bonusMinutesToday > 0 ? ' (+' + formatMins(dq.bonusMinutesToday) + ' bonus)' : '');
          $('quotaRemainText').textContent = 'Remaining: ' + formatHms(dq.remainingSecondsToday);
          const bar = $('quotaTodayBar');
          bar.style.width = pct + '%';
          bar.className = 'progress-fill ' + (dq.quotaExhausted ? 'danger' : pct >= 85 ? 'warn' : '');
          const qPill = $('quotaTodayPill');
          qPill.textContent = dq.quotaExhausted ? 'Exhausted' : pct + '%';
          qPill.className = 'pill ' + (dq.quotaExhausted ? 'danger' : pct >= 85 ? 'warn' : 'ok');
        } else {
          dqCard.classList.add('hidden');
        }

        updateRing();
      }

      async function loadStatus(silent = false) {
        if (!state.cryptoKey) return;
        try {
          const st = await signedApiRequest('GET', '/api/status');
          renderStatus(st);
        } catch (err) {
          if (err && err.isRateLimit) {
            const now = Date.now();
            if (!silent || now - state.lastRateLimitToastAt >= 15000) {
              state.lastRateLimitToastAt = now;
              showToast(err.message, 'err');
            }
            return;
          }
          if (!silent) showToast(err.message, 'err');
          if (err.message.indexOf('Authentication') === -1) {
            setConnectionState('err', 'Offline');
          }
        }
      }

      async function lockFor(minutes) {
        const mins = parseInt(minutes, 10);
        if (!Number.isFinite(mins) || mins < 1 || mins > 720) {
          showToast('Duration must be between 1 and 720 minutes.', 'err');
          return;
        }
        try {
          const immediate = $('skipGraceChk').checked;
          const st = await signedApiRequest('POST', '/api/lock', { durationMinutes: mins, immediate });
          state.lockTotalSeconds = mins * 60;
          renderStatus(st);
          showToast('Lock activated for ' + formatMins(mins) + '.');
        } catch (err) {
          showToast(err.message, 'err');
        }
      }

      async function extendLock(additionalMinutes) {
        try {
          const st = await signedApiRequest('POST', '/api/lock/extend', { additionalMinutes });
          state.lockTotalSeconds = Math.max(state.lockTotalSeconds, st.remainingSeconds || 0);
          renderStatus(st);
          showToast('Extended lock by +' + additionalMinutes + 'm.');
        } catch (err) {
          showToast(err.message, 'err');
        }
      }

      async function unlockNow() {
        try {
          const st = await signedApiRequest('POST', '/api/unlock');
          renderStatus(st);
          showToast('Unlock command accepted.');
        } catch (err) {
          showToast(err.message, 'err');
        }
      }

      async function grantBonus(minutes) {
        try {
          const quota = await signedApiRequest('POST', '/api/policies/bonus', { minutes });
          renderQuota(quota);
          await loadStatus(true);
          showToast('Granted +' + minutes + 'm bonus time.');
        } catch (err) {
          showToast(err.message, 'err');
        }
      }

      function normalizeDayValue(day) {
        if (typeof day === 'number' && day >= 0 && day <= 6) return day;
        if (typeof day === 'string') {
          const idx = DAY_NAMES.findIndex((d) => d.toLowerCase() === day.toLowerCase());
          if (idx >= 0) return idx;
          const n = parseInt(day, 10);
          if (n >= 0 && n <= 6) return n;
        }
        return 1;
      }

      function renderScheduleEditor() {
        $('scheduleEnabledChk').checked = !!state.schedule.enabled;
        $('scheduleTzInput').value = state.schedule.timeZoneId !== undefined && state.schedule.timeZoneId !== null
          ? state.schedule.timeZoneId
          : 'UTC';
        const list = $('scheduleWindowsList');
        list.textContent = '';

        const windows = state.schedule.restrictedWindows || [];
        if (windows.length === 0) {
          const empty = document.createElement('div');
          empty.className = 'empty-state';
          empty.textContent = 'No restricted schedule windows configured. Click "+ Add Window" to create one.';
          list.appendChild(empty);
          return;
        }

        windows.forEach((win, index) => {
          const row = document.createElement('div');
          row.className = 'window-item';

          const daySel = document.createElement('select');
          daySel.setAttribute('aria-label', 'Day of week');
          DAY_NAMES.forEach((name, dayIdx) => {
            const opt = document.createElement('option');
            opt.value = String(dayIdx);
            opt.textContent = name;
            if (normalizeDayValue(win.day) === dayIdx) opt.selected = true;
            daySel.appendChild(opt);
          });
          daySel.addEventListener('change', () => {
            state.schedule.restrictedWindows[index].day = parseInt(daySel.value, 10);
          });

          const startInput = document.createElement('input');
          startInput.type = 'time';
          startInput.value = (win.startTime || '21:00').slice(0, 5);
          startInput.setAttribute('aria-label', 'Start time');
          startInput.addEventListener('change', () => {
            state.schedule.restrictedWindows[index].startTime = startInput.value;
          });

          const endInput = document.createElement('input');
          endInput.type = 'time';
          endInput.value = (win.endTime || '07:00').slice(0, 5);
          endInput.setAttribute('aria-label', 'End time');
          endInput.addEventListener('change', () => {
            state.schedule.restrictedWindows[index].endTime = endInput.value;
          });

          const delBtn = document.createElement('button');
          delBtn.type = 'button';
          delBtn.className = 'btn sm danger-outline remove-win';
          delBtn.textContent = 'Remove';
          delBtn.addEventListener('click', () => {
            state.schedule.restrictedWindows.splice(index, 1);
            renderScheduleEditor();
          });

          row.appendChild(daySel);
          row.appendChild(startInput);
          row.appendChild(endInput);
          row.appendChild(delBtn);
          list.appendChild(row);
        });
      }

      async function loadSchedule() {
        if (!state.cryptoKey) return;
        try {
          const cfg = await signedApiRequest('GET', '/api/policies/schedule');
          state.schedule = {
            enabled: !!cfg.enabled,
            timeZoneId: cfg.timeZoneId || 'UTC',
            restrictedWindows: Array.isArray(cfg.restrictedWindows)
              ? cfg.restrictedWindows.map((w) => ({
                  day: normalizeDayValue(w.day),
                  startTime: String(w.startTime || '21:00').slice(0, 5),
                  endTime: String(w.endTime || '07:00').slice(0, 5)
                }))
              : []
          };
          renderScheduleEditor();
        } catch (err) {
          showToast('Schedule load failed: ' + err.message, 'err');
        }
      }

      async function saveSchedule() {
        try {
          const payload = {
            enabled: $('scheduleEnabledChk').checked,
            timeZoneId: $('scheduleTzInput').value.trim() || 'UTC',
            restrictedWindows: state.schedule.restrictedWindows.map((w) => ({
              day: normalizeDayValue(w.day),
              startTime: w.startTime,
              endTime: w.endTime
            }))
          };
          const saved = await signedApiRequest('PUT', '/api/policies/schedule', payload);
          state.schedule = {
            enabled: !!saved.enabled,
            timeZoneId: saved.timeZoneId || payload.timeZoneId,
            restrictedWindows: (saved.restrictedWindows || []).map((w) => ({
              day: normalizeDayValue(w.day),
              startTime: String(w.startTime).slice(0, 5),
              endTime: String(w.endTime).slice(0, 5)
            }))
          };
          renderScheduleEditor();
          showToast('Weekly schedule saved.');
        } catch (err) {
          showToast(err.message, 'err');
        }
      }

      function renderQuota(q) {
        state.quota = q;
        if (!q || !q.config) return;
        $('quotaEnabledChk').checked = !!q.config.enabled;
        $('weekdayLimitInput').value = String(q.config.weekdayLimitMinutes ?? 120);
        $('weekendLimitInput').value = String(q.config.weekendLimitMinutes ?? 240);
        $('quotaTzInput').value = q.config.timeZoneId || 'UTC';

        const chart = $('quotaHistoryChart');
        chart.textContent = '';
        const history = Array.isArray(q.history) ? q.history.slice(-7) : [];
        if (history.length === 0) {
          const empty = document.createElement('div');
          empty.className = 'empty-state';
          empty.style.gridColumn = 'span 7';
          empty.textContent = 'No 7-day usage data recorded yet.';
          chart.appendChild(empty);
          return;
        }

        const maxScale = Math.max(
          60,
          ...history.map((d) => Math.max(d.usedMinutes || 0, (d.limitMinutes || 0) + (d.bonusMinutes || 0)))
        );

        history.forEach((day) => {
          const col = document.createElement('div');
          col.className = 'chart-col';

          const val = document.createElement('div');
          val.className = 'chart-val';
          val.textContent = (day.usedMinutes || 0) + 'm';

          const track = document.createElement('div');
          track.className = 'chart-track';
          track.title = day.date + ': ' + (day.usedMinutes || 0) + 'm used / ' +
            ((day.limitMinutes || 0) + (day.bonusMinutes || 0)) + 'm allowance';

          const fill = document.createElement('div');
          const cap = Math.max(1, (day.limitMinutes || 0) + (day.bonusMinutes || 0));
          const pct = Math.min(100, Math.round(((day.usedMinutes || 0) / maxScale) * 100));
          fill.className = 'chart-fill' + ((day.usedMinutes || 0) >= cap ? ' over' : '');
          fill.style.height = Math.max(4, pct) + '%';
          track.appendChild(fill);

          const label = document.createElement('div');
          label.className = 'chart-day';
          label.textContent = String(day.date || '').slice(5);

          col.appendChild(val);
          col.appendChild(track);
          col.appendChild(label);
          chart.appendChild(col);
        });
      }

      async function loadQuota() {
        if (!state.cryptoKey) return;
        try {
          const q = await signedApiRequest('GET', '/api/policies/quota');
          renderQuota(q);
        } catch (err) {
          showToast('Quota load failed: ' + err.message, 'err');
        }
      }

      async function saveQuota() {
        try {
          const payload = {
            enabled: $('quotaEnabledChk').checked,
            weekdayLimitMinutes: parseInt($('weekdayLimitInput').value, 10) || 120,
            weekendLimitMinutes: parseInt($('weekendLimitInput').value, 10) || 240,
            timeZoneId: $('quotaTzInput').value.trim() || 'UTC'
          };
          const saved = await signedApiRequest('PUT', '/api/policies/quota', payload);
          renderQuota(saved);
          await loadStatus(true);
          showToast('Daily quota updated.');
        } catch (err) {
          showToast(err.message, 'err');
        }
      }

      function matchesAuditCategory(evName, filter) {
        if (filter === 'all') return true;
        const n = (evName || '').toLowerCase();
        if (filter === 'lock') return n.includes('lock') && !n.includes('unlock');
        if (filter === 'unlock') return n.includes('unlock') || n.includes('expired');
        if (filter === 'auth') return n.includes('auth') || n.includes('replay') || n.includes('secret') || n.includes('cert');
        if (filter === 'account') return n.includes('account') || n.includes('session') || n.includes('recovery');
        if (filter === 'policy') return n.includes('policy') || n.includes('schedule') || n.includes('quota') || n.includes('bonus');
        return true;
      }

      function renderAudit() {
        const data = state.audit;
        const badge = $('chainBadge');
        const list = $('auditList');
        list.textContent = '';

        if (!data) {
          badge.className = 'pill';
          badge.textContent = 'Not Loaded';
          const empty = document.createElement('div');
          empty.className = 'empty-state';
          empty.textContent = 'No audit entries loaded yet.';
          list.appendChild(empty);
          return;
        }

        if (data.chainValid) {
          badge.className = 'pill ok';
          badge.textContent = 'Hash Chain Verified · ' + (data.verifiedEntries ?? 0) + ' entries';
        } else {
          badge.className = 'pill danger';
          badge.textContent = 'Hash Chain Broken at #' + (data.brokenAtIndex ?? '?') + ' (' + (data.verifiedEntries ?? 0) + ' verified)';
        }

        const query = ($('auditSearchInput').value || '').trim().toLowerCase();
        const entries = Array.isArray(data.entries) ? [...data.entries].reverse() : [];
        const filtered = entries.filter((item) => {
          if (!matchesAuditCategory(item.event, state.auditFilter)) return false;
          if (!query) return true;
          const hay = ((item.event || '') + ' ' + (item.reasonCode || '') + ' ' + (item.entryHash || '')).toLowerCase();
          return hay.includes(query);
        });

        if (filtered.length === 0) {
          const empty = document.createElement('div');
          empty.className = 'empty-state';
          empty.textContent = 'No matching audit entries.';
          list.appendChild(empty);
          return;
        }

        filtered.forEach((entry) => {
          const row = document.createElement('div');
          row.className = 'audit-row';

          const top = document.createElement('div');
          top.className = 'audit-top';

          const ev = document.createElement('span');
          ev.className = 'audit-event';
          ev.textContent = entry.event || 'UnknownEvent';

          const ts = document.createElement('span');
          ts.className = 'audit-time';
          ts.textContent = entry.timestampUtc ? new Date(entry.timestampUtc).toLocaleString() : '';

          top.appendChild(ev);
          top.appendChild(ts);

          const meta = document.createElement('div');
          meta.className = 'audit-meta';

          if (entry.reasonCode) {
            const reason = document.createElement('span');
            reason.textContent = 'Reason: ' + entry.reasonCode;
            meta.appendChild(reason);
          }

          if (entry.sequence !== null && entry.sequence !== undefined) {
            const seq = document.createElement('span');
            seq.className = 'hash-chip';
            seq.textContent = '#' + entry.sequence;
            meta.appendChild(seq);
          }

          if (entry.entryHash) {
            const hash = document.createElement('span');
            hash.className = 'hash-chip';
            hash.textContent = String(entry.entryHash).slice(0, 14) + '…';
            hash.title = entry.entryHash;
            meta.appendChild(hash);
          }

          row.appendChild(top);
          if (meta.childNodes.length > 0) row.appendChild(meta);
          list.appendChild(row);
        });
      }

      async function loadAudit() {
        if (!state.cryptoKey) return;
        try {
          state.audit = await signedApiRequest('GET', '/api/audit');
          renderAudit();
        } catch (err) {
          showToast('Audit load failed: ' + err.message, 'err');
        }
      }

      function switchTab(tab) {
        state.activeTab = tab;
        ['control', 'schedule', 'quota', 'audit'].forEach((name) => {
          $('tab-' + name).classList.toggle('hidden', name !== tab);
        });
        document.querySelectorAll('[data-tab]').forEach((btn) => {
          btn.classList.toggle('active', btn.getAttribute('data-tab') === tab);
        });
        if (state.cryptoKey) {
          if (tab === 'control') loadStatus(true);
          else if (tab === 'schedule') loadSchedule();
          else if (tab === 'quota') loadQuota();
          else if (tab === 'audit') loadAudit();
        }
      }

      function updateKeyUi(hasKey) {
        const btn = $('openKeyBtn');
        btn.classList.toggle('key-ready', hasKey);
        btn.classList.toggle('key-missing', !hasKey);
        btn.textContent = hasKey ? 'Key Set' : 'Set Key';
        $('keyBanner').classList.toggle('hidden', hasKey);
        if (!hasKey) {
          setConnectionState('', 'Key Required');
        }
      }

      function openKeyModal() {
        $('secretInput').value = sessionStorage.getItem(KEY_STORAGE) || '';
        $('keyModal').classList.remove('hidden');
        $('secretInput').focus();
      }

      function closeKeyModal() {
        $('keyModal').classList.add('hidden');
        $('secretInput').value = '';
      }

      function clearStoredKey() {
        sessionStorage.removeItem(KEY_STORAGE);
        state.cryptoKey = null;
        state.status = null;
        state.quota = null;
        state.audit = null;
        updateKeyUi(false);
        updateRing();
        closeKeyModal();
        showToast('Shared key cleared from this session.');
      }

      async function saveKeyFromModal() {
        const raw = $('secretInput').value.trim();
        try {
          const imported = await importSharedKey(raw);
          sessionStorage.setItem(KEY_STORAGE, raw);
          state.cryptoKey = imported;
          updateKeyUi(true);
          closeKeyModal();
          setConnectionState('', 'Connecting…');
          await loadStatus(false);
          if (state.activeTab === 'schedule') await loadSchedule();
          if (state.activeTab === 'quota') await loadQuota();
          if (state.activeTab === 'audit') await loadAudit();
          showToast('Shared secret saved for this browser session.');
        } catch (err) {
          showToast(err.message, 'err');
        }
      }

      function applyTheme(theme) {
        document.documentElement.setAttribute('data-theme', theme);
        localStorage.setItem(THEME_STORAGE, theme);
        $('themeBtn').textContent = theme === 'dark' ? 'Light' : 'Dark';
      }

      function scheduleNextPoll(delayMs) {
        if (state.pollHandle) clearTimeout(state.pollHandle);
        const waitMs = Math.max(BASE_POLL_MS, delayMs || state.pollDelayMs || BASE_POLL_MS);
        state.pollHandle = setTimeout(async () => {
          state.pollHandle = null;
          if (state.cryptoKey && document.visibilityState === 'visible' && Date.now() >= state.rateLimitedUntil) {
            await loadStatus(true);
          }
          if (!state.pollHandle) {
            scheduleNextPoll(state.pollDelayMs);
          }
        }, waitMs);
      }

      function startTimers() {
        if (state.tickHandle) clearInterval(state.tickHandle);
        state.tickHandle = setInterval(() => {
          if (!state.status) return;
          if (state.status.graceWarningActive && state.localGraceSeconds > 0) {
            state.localGraceSeconds--;
            updateRing();
          } else if (state.status.locked && state.localRemainingSeconds > 0) {
            state.localRemainingSeconds--;
            updateRing();
          }
        }, 1000);

        scheduleNextPoll(state.pollDelayMs);
      }

      async function init() {
        const savedTheme = localStorage.getItem(THEME_STORAGE) || 'dark';
        applyTheme(savedTheme === 'light' ? 'light' : 'dark');

        if (!window.crypto || !window.crypto.subtle) {
          $('cryptoBanner').classList.remove('hidden');
        }

        document.querySelectorAll('[data-tab]').forEach((btn) => {
          btn.addEventListener('click', () => switchTab(btn.getAttribute('data-tab')));
        });

        $('themeBtn').addEventListener('click', () => {
          const current = document.documentElement.getAttribute('data-theme');
          applyTheme(current === 'dark' ? 'light' : 'dark');
        });

        $('openKeyBtn').addEventListener('click', openKeyModal);
        $('bannerKeyBtn').addEventListener('click', openKeyModal);
        $('closeKeyBtn').addEventListener('click', closeKeyModal);
        $('saveKeyBtn').addEventListener('click', saveKeyFromModal);
        $('clearKeyBtn').addEventListener('click', clearStoredKey);
        $('revealSecretChk').addEventListener('change', (e) => {
          $('secretInput').type = e.target.checked ? 'text' : 'password';
        });

        $('refreshStatusBtn').addEventListener('click', () => loadStatus(false));
        document.querySelectorAll('.preset-btn').forEach((btn) => {
          btn.addEventListener('click', () => lockFor(btn.getAttribute('data-mins')));
        });
        $('customLockBtn').addEventListener('click', () => lockFor($('customMinutes').value));
        $('extend15Btn').addEventListener('click', () => extendLock(15));
        $('extend30Btn').addEventListener('click', () => extendLock(30));

        $('earlyUnlockBtn').addEventListener('click', () => $('unlockModal').classList.remove('hidden'));
        $('cancelUnlockBtn').addEventListener('click', () => $('unlockModal').classList.add('hidden'));
        $('confirmUnlockBtn').addEventListener('click', async () => {
          $('unlockModal').classList.add('hidden');
          await unlockNow();
        });

        $('bonus15Btn').addEventListener('click', () => grantBonus(15));
        $('bonus30Btn').addEventListener('click', () => grantBonus(30));
        $('quotaTabBonus15').addEventListener('click', () => grantBonus(15));
        $('quotaTabBonus30').addEventListener('click', () => grantBonus(30));

        $('scheduleEnabledChk').addEventListener('change', (e) => {
          state.schedule.enabled = !!e.target.checked;
        });
        $('scheduleTzInput').addEventListener('input', (e) => {
          state.schedule.timeZoneId = e.target.value;
        });
        $('scheduleTzInput').addEventListener('change', (e) => {
          state.schedule.timeZoneId = e.target.value;
        });
        $('reloadScheduleBtn').addEventListener('click', loadSchedule);
        $('addWindowBtn').addEventListener('click', () => {
          state.schedule.restrictedWindows.push({ day: 1, startTime: '21:00', endTime: '07:00' });
          renderScheduleEditor();
        });
        $('saveScheduleBtn').addEventListener('click', saveSchedule);

        $('reloadQuotaBtn').addEventListener('click', loadQuota);
        $('saveQuotaBtn').addEventListener('click', saveQuota);

        $('reloadAuditBtn').addEventListener('click', loadAudit);
        $('auditSearchInput').addEventListener('input', renderAudit);
        $('auditFilterChips').querySelectorAll('.chip').forEach((chip) => {
          chip.addEventListener('click', () => {
            state.auditFilter = chip.getAttribute('data-filter') || 'all';
            $('auditFilterChips').querySelectorAll('.chip').forEach((c) => c.classList.toggle('active', c === chip));
            renderAudit();
          });
        });

        startTimers();

        const storedKey = sessionStorage.getItem(KEY_STORAGE);
        if (storedKey) {
          try {
            state.cryptoKey = await importSharedKey(storedKey);
            updateKeyUi(true);
            setConnectionState('', 'Connecting…');
            await loadStatus(true);
          } catch {
            sessionStorage.removeItem(KEY_STORAGE);
            updateKeyUi(false);
          }
        } else {
          updateKeyUi(false);
        }

        if ('serviceWorker' in navigator) {
          navigator.serviceWorker.register('/app/sw.js', { scope: '/app' }).catch((err) => {
            const detail = err && err.message ? err.message : String(err || 'Unknown error');
            console.warn('FocusLock service worker registration failed:', err);
            const note = $('enforcementNote');
            if (note) {
              note.textContent = 'Offline shell unavailable (' + detail + '). Live console commands remain signed and verified.';
            }
          });
        }
      }

      init();
    })();
  </script>
</body>
</html>
""";
}
