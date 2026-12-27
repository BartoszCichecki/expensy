import { api } from './api.js';
import { state } from './state.js';
import { getLanguagePreference, setLanguagePreference } from './i18n.js';

export async function loadPreferences() {
  const prefs = await api.preferences();
  state.preferences = prefs;

  if (prefs.language && prefs.language !== getLanguagePreference()) {
    setLanguagePreference(prefs.language);
    if (getLanguagePreference() === prefs.language) { location.reload(); return false; }
  }
  return true;
}

export async function savePreferences(changes) {
  state.preferences = await api.savePreferences(changes);
  if (changes.language) setLanguagePreference(changes.language);
}
