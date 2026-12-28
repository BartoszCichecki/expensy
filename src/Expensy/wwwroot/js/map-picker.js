import { api } from './api.js';
import { t } from './i18n.js';
import { html, raw } from './html.js';
import { icons } from './icons.js';
import { state } from './state.js';
import { showDialog, closeDialog, toastError } from './ui.js';
import { getLocation, coordinatesText } from './location.js';
import { TILE, tileUrl, project, unproject } from './maps.js';

const MIN_ZOOM = 3;
const MAX_ZOOM = 19;
const PLACE_ZOOM = 17;
const OVERVIEW = { lat: 50, lon: 15, zoom: 4 };
const GEOCODE_DELAY = 800;
const TAP_DISTANCE = 6;
const WHEEL_STEP = 100;
const KEY_STEP = 60;

export function pickLocation(start) {
  return new Promise((resolve) => {
    const d = document.createElement('dialog');
    d.className = 'sheet map-picker';
    d.innerHTML = html`
      <div class="sheet-inner">
        <div class="sheet-head"><h2>${t('location.pickTitle')}</h2>
          <button class="icon-btn" type="button" data-close aria-label="${t('common.close')}">${icons.close}</button></div>
        <div class="picker-map" tabindex="0" role="application" aria-label="${t('location.pickHint')}">
          <div class="picker-tiles"></div>
          <span class="pin">${icons.mapPin}</span>
          <div class="picker-controls">
            <button type="button" data-zoom="1" aria-label="${t('location.zoomIn')}">+</button>
            <button type="button" data-zoom="-1" aria-label="${t('location.zoomOut')}">−</button>
            <button type="button" data-here aria-label="${t('location.here')}">${icons.locate}</button>
          </div>
          <span class="attribution">${raw('&copy;')} OpenStreetMap</span>
        </div>
        <p class="picker-address" data-address aria-live="polite"></p>
        <div class="form-actions">
          <button class="btn" type="button" data-cancel>${t('common.cancel')}</button>
          <button class="btn primary" type="button" data-confirm>${icons.check} ${t('location.confirm')}</button>
        </div>
      </div>`.s;

    const $ = (selector) => d.querySelector(selector);
    const map = $('.picker-map');
    const layer = $('.picker-tiles');
    const images = new Map();
    let zoom = start ? PLACE_ZOOM : OVERVIEW.zoom;
    let center = project(start?.lat ?? OVERVIEW.lat, start?.lon ?? OVERVIEW.lon, zoom);
    let chosen = start ? { lat: start.lat, lon: start.lon, place: start.place ?? null } : null;
    let geocodeTimer;
    let geocodeRun = 0;
    let moves = 0;
    let result = null;

    const showAddress = () => {
      $('[data-address]').textContent = chosen
        ? chosen.place ?? coordinatesText(chosen.lat, chosen.lon)
        : t('location.pickHint');
      $('[data-confirm]').disabled = !chosen;
    };

    const draw = () => {
      const { clientWidth: width, clientHeight: height } = map;
      if (!width) return;
      const n = 2 ** zoom;
      const left = center.x * TILE - width / 2;
      const top = center.y * TILE - height / 2;
      const needed = new Set();
      for (let y = Math.max(0, Math.floor(top / TILE)); y <= Math.min(n - 1, Math.floor((top + height) / TILE)); y++) {
        for (let x = Math.floor(left / TILE); x <= Math.floor((left + width) / TILE); x++) {
          const key = `${zoom}/${x}/${y}`;
          needed.add(key);
          let img = images.get(key);
          if (!img) {
            img = new Image(TILE, TILE);
            img.alt = '';
            img.draggable = false;
            img.referrerPolicy = 'strict-origin-when-cross-origin';
            img.src = tileUrl(zoom, ((x % n) + n) % n, y);
            images.set(key, img);
            layer.append(img);
          }
          img.style.transform = `translate(${Math.round(x * TILE - left)}px, ${Math.round(y * TILE - top)}px)`;
        }
      }
      for (const [key, img] of images) {
        if (!needed.has(key)) { img.remove(); images.delete(key); }
      }
    };

    const setCenter = (x, y) => {
      const n = 2 ** zoom;
      center = { x: ((x % n) + n) % n, y: Math.min(n - 0.001, Math.max(0, y)) };
      draw();
    };

    const moved = () => {
      moves++;
      const { lat, lon } = unproject(center.x, center.y, zoom);
      chosen = { lat: Number(lat.toFixed(6)), lon: Number(lon.toFixed(6)), place: null };
      showAddress();
      clearTimeout(geocodeTimer);
      const run = ++geocodeRun;
      if (!state.settings.geocoding) return;
      geocodeTimer = setTimeout(async () => {
        const { place } = await api.geocode(chosen.lat, chosen.lon).catch(() => ({ place: null }));
        if (run === geocodeRun && place) { chosen.place = place; showAddress(); }
      }, GEOCODE_DELAY);
    };

    const panBy = (dx, dy) => { setCenter(center.x + dx / TILE, center.y + dy / TILE); moved(); };

    const zoomBy = (steps) => {
      const next = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, zoom + steps));
      const scale = 2 ** (next - zoom);
      zoom = next;
      setCenter(center.x * scale, center.y * scale);
    };

    const goTo = (lat, lon) => {
      zoom = PLACE_ZOOM;
      const { x, y } = project(lat, lon, zoom);
      setCenter(x, y);
    };

    const pointers = new Map();
    let travelled = 0;
    let pinchStart = 0;
    let pinched = false;
    const pinchDistance = () => {
      const [a, b] = [...pointers.values()];
      return Math.hypot(a.x - b.x, a.y - b.y);
    };

    map.addEventListener('pointerdown', (e) => {
      if (e.button !== 0 || e.target.closest('button')) return;
      map.setPointerCapture(e.pointerId);
      if (pointers.size === 0) { travelled = 0; pinched = false; }
      pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
      if (pointers.size === 2) { pinched = true; pinchStart = pinchDistance(); }
    });

    map.addEventListener('pointermove', (e) => {
      const last = pointers.get(e.pointerId);
      if (!last) return;
      const dx = e.clientX - last.x, dy = e.clientY - last.y;
      pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
      if (pointers.size === 2) {
        const steps = Math.round(Math.log2(pinchDistance() / pinchStart));
        if (steps) { zoomBy(steps); pinchStart = pinchDistance(); }
      } else if (!pinched) {
        travelled += Math.hypot(dx, dy);
        if (travelled >= TAP_DISTANCE) setCenter(center.x - dx / TILE, center.y - dy / TILE);
      }
    });

    const release = (e) => {
      if (!pointers.delete(e.pointerId) || pointers.size > 0 || pinched) return;
      if (travelled >= TAP_DISTANCE) { moved(); return; }
      if (e.type !== 'pointerup') return;
      const box = map.getBoundingClientRect();
      panBy(e.clientX - box.left - box.width / 2, e.clientY - box.top - box.height / 2);
    };
    map.addEventListener('pointerup', release);
    map.addEventListener('pointercancel', release);

    let wheel = 0;
    map.addEventListener('wheel', (e) => {
      e.preventDefault();
      wheel += e.deltaMode ? Math.sign(e.deltaY) * WHEEL_STEP : e.deltaY;
      if (Math.abs(wheel) < WHEEL_STEP) return;
      zoomBy(-Math.sign(wheel));
      wheel = 0;
    }, { passive: false });

    map.addEventListener('keydown', (e) => {
      if (e.target !== map) return;
      const actions = {
        ArrowLeft: () => panBy(-KEY_STEP, 0),
        ArrowRight: () => panBy(KEY_STEP, 0),
        ArrowUp: () => panBy(0, -KEY_STEP),
        ArrowDown: () => panBy(0, KEY_STEP),
        '+': () => zoomBy(1),
        '=': () => zoomBy(1),
        '-': () => zoomBy(-1),
      };
      if (!actions[e.key]) return;
      e.preventDefault();
      actions[e.key]();
    });

    $('[data-here]').onclick = async (e) => {
      const button = e.currentTarget;
      const movesBefore = moves;
      button.disabled = true;
      try {
        const { lat, lon } = await getLocation();
        if (moves === movesBefore) { goTo(lat, lon); moved(); }
      } catch (err) {
        if (d.isConnected) toastError(err);
      } finally {
        button.disabled = false;
      }
    };

    d.onclick = (e) => {
      const step = e.target.closest('[data-zoom]')?.dataset.zoom;
      if (step) zoomBy(Number(step));
      else if (e.target.closest('[data-confirm]')) { result = chosen; closeDialog(d); }
      else if (e.target === d || e.target.closest('[data-close], [data-cancel]')) closeDialog(d);
    };

    const resize = new ResizeObserver(draw);
    d.addEventListener('close', () => {
      clearTimeout(geocodeTimer);
      geocodeRun++;
      resize.disconnect();
      d.remove();
      resolve(result);
    });

    document.body.append(d);
    showDialog(d);
    showAddress();
    resize.observe(map);

    if (!start) {
      api.expenses().then((expenses) => {
        const recent = expenses.find((x) => x.latitude != null);
        if (recent && moves === 0 && zoom === OVERVIEW.zoom) goTo(recent.latitude, recent.longitude);
      }).catch(() => {});
    }
  });
}
