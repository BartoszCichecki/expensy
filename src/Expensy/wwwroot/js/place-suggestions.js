import { html } from './html.js';

const MAX_SHOWN = 5;

export function bindPlaceSuggestions(note, list, onPick) {
  let places = [];

  const render = () => {
    const query = note.value.trim().toLocaleLowerCase();
    const matches = places
      .filter((p) => {
        const name = p.name.toLocaleLowerCase();
        return name !== query && (!query || name.includes(query));
      })
      .slice(0, MAX_SHOWN);
    const show = document.activeElement === note && matches.length > 0;
    list.hidden = !show;
    if (!show) return;
    list.innerHTML = html`${matches.map((p) => html`
      <button type="button" class="place-option" data-name="${p.name}">
        <span class="name">${p.name}</span>
        <span class="muted small num">${distance(p.distanceMeters)}</span>
      </button>`)}`.s;
  };

  let pressing = false;
  const release = () => { pressing = false; render(); };

  note.addEventListener('focus', () => { pressing = false; render(); });
  note.addEventListener('input', render);
  note.addEventListener('blur', () => { if (!pressing) list.hidden = true; });
  list.addEventListener('pointerdown', (e) => { pressing = true; e.preventDefault(); });
  list.addEventListener('pointercancel', release);
  list.addEventListener('click', (e) => {
    const option = e.target.closest('[data-name]');
    if (option) {
      note.value = option.dataset.name;
      note.dispatchEvent(new Event('input'));
    }
    release();
    if (option) onPick?.();
  });

  return (newPlaces) => { places = newPlaces; render(); };
}

const distance = (meters) => (meters < 1000 ? `${Math.round(meters / 10) * 10 || meters} m` : `${(meters / 1000).toFixed(1)} km`);
