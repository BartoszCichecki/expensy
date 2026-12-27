// Settings: a menu of sections (account, preferences, users and categories (both admin only), advanced), each on its
// own screen at #/settings/<section>. The bigger sections live in account.js, categories.js and users.js.
// Categories and the currency are shared by everyone, so only the admin can change them.
import { api } from '../api.js';
import { t, tc, lang, LANGUAGES, getLanguagePreference, setLanguagePreference } from '../i18n.js';
import { html, attr } from '../html.js';
import { icons } from '../icons.js';
import { state, displayName, activeCategories, loadCategories, loadSettings, loadUsers } from '../state.js';
import { toast, toastError, fitSelectToValue } from '../ui.js';
import { isApplePlatform, getMapsPreference, setMapsPreference } from '../maps.js';
import { convertibleCurrencies, getHiddenCurrencies, setHiddenCurrencies } from '../exchange.js';
import { accountSection, onAccountClick, initial } from './account.js';
import { categoriesSection, onCategoriesClick } from './categories.js';
import { usersSection, onUsersClick } from './users.js';
import { loadSharing, sharingSection, bindSharing, onSharingClick } from './sharing.js';
import { appFooter, backLink } from './common.js';

/** The sections in menu order; `hint` is the grey line under the name in the menu. */
const sections = () => [
  { id: 'account', title: t('account.title'), render: accountSection },
  { id: 'preferences', title: t('settings.preferences'), render: preferencesSection, hint: preferencesHint },
  !state.viewedBy && { id: 'sharing', title: t('sharing.title'), render: sharingSection, hint: () => t('sharing.menuHint') },
  isAdmin() && { id: 'users', title: t('users.title'), render: usersSection,
    hint: () => tc('count.users', state.users.length) },
  isAdmin() && { id: 'categories', title: t('settings.categories'), render: categoriesSection,
    hint: () => tc('count.categories', activeCategories().length) },
  pickable.length > 1 && { id: 'currencies', title: t('settings.pickerCurrencies'), render: currenciesSection,
    hint: () => tc('count.currencies', visibleCurrencyCount()) },
  { id: 'advanced', title: t('settings.advanced'), render: advancedSection, hint: () => t('settings.advancedHint') },
].filter(Boolean);

const isAdmin = () => state.user.isAdmin && !state.viewedBy;

let pickable = []; // currencies the expense form's picker can offer (see exchange.js); none → no Currencies section

export async function renderSettings(view, sectionId) {
  await Promise.all([loadCategories(), isAdmin() && loadUsers(), sectionId === 'sharing' && loadSharing(),
    convertibleCurrencies().then((codes) => { pickable = codes; })]);
  const section = sections().find((s) => s.id === sectionId);
  if (sectionId && !section) { location.replace('#/settings'); return; } // unknown, or admin only
  const rerender = () => renderSettings(view, sectionId);

  view.innerHTML = section
    ? html`
      ${backLink('#/settings', t('settings.title'))}
      <div class="page-head"><h1>${section.title}</h1></div>
      ${section.render()}`.s
    : html`
      <div class="page-head"><h1>${t('settings.title')}</h1></div>
      ${settingsMenu()}
      ${appFooter()}`.s;

  if (section?.id === 'preferences') bindPreferences(view);
  if (section?.id === 'currencies') bindCurrencies(view);
  if (section?.id === 'sharing') bindSharing(view);
  view.onclick = (e) => {
    onAccountClick(e.target, rerender) || onCategoriesClick(e.target, rerender) || onUsersClick(e.target, rerender)
      || onSharingClick(e.target);
  };
}

/** The account on top (like a profile card), then the other sections as one list. */
function settingsMenu() {
  const me = state.user;
  const [account, ...rest] = sections();
  const row = (s, icon, title, sub) => html`
    <a class="row" href="#/settings/${s.id}">
      ${icon}
      <span class="main"><span class="title">${title}</span>${sub && html`<span class="sub">${sub}</span>`}</span>
      <span class="chev">${icons.chevron}</span>
    </a>`;

  return html`
    <div class="list settings-menu">
      ${row(account, html`<span class="avatar">${initial(me)}</span>`, displayName(me),
        t('account.username', { username: me.username }))}
    </div>
    <div class="list settings-menu">
      ${rest.map((s) => row(s, '', s.title, s.hint?.()))}
    </div>`;
}

function advancedSection() {
  return html`
    <section class="card">
      <a class="btn block" href="${api.exportUrl('all')}" download>${icons.download} ${t('settings.exportAll')}</a>
    </section>`;
}

function bindCurrencies(view) {
  const boxes = [...view.querySelectorAll('[data-picker-currency]')];
  boxes.forEach((box) => box.addEventListener('change', () => {
    setHiddenCurrencies(boxes.filter((b) => !b.checked && !b.disabled).map((b) => b.dataset.pickerCurrency));
  }));
}

// ---------- Preferences: language (per device), maps app (per device, Apple only), currency (shared) ----------

function preferencesHint() {
  const language = getLanguagePreference();
  return [language === 'auto' ? t('settings.languageAuto') : LANGUAGES[language]?.name, state.settings.currency]
    .filter(Boolean).join(' · ');
}

function preferencesSection() {
  const select = (name, label, options, current) => html`
    <div class="setting">
      <span>${label}</span>
      <select class="input" name="${name}">
        ${options.map(([value, text]) => html`<option value="${value}" ${attr('selected', value === current)}>${text}</option>`)}
      </select>
    </div>`;

  return html`
    <section class="card">
      ${select('language', t('settings.language'),
        [['auto', t('settings.languageAuto')], ...Object.entries(LANGUAGES).map(([code, l]) => [code, l.name])],
        getLanguagePreference())}
      ${isApplePlatform() && select('mapsApp', t('maps.setting'),
        ['ask', 'apple', 'google'].map((app) => [app, t(`maps.${app}`)]),
        getMapsPreference())}
      ${state.user.isAdmin
        ? select('currency', t('settings.currency'), state.settings.currencies.map((code) => [code, code]), state.settings.currency)
        : html`<div class="setting"><span>${t('settings.currency')}</span><span class="muted">${state.settings.currency}</span></div>`}
    </section>`;
}

// ---------- Currencies: which ones the expense form offers (per device); the app's own currency is always there ----------

const visibleCurrencyCount = () => {
  const hidden = getHiddenCurrencies();
  return pickable.filter((c) => c === state.settings.currency || !hidden.includes(c)).length;
};

/** Full name in the app's language, e.g. "Danish krone" / "korona duńska"; the code if the browser doesn't know it. */
function currencyName(code) {
  try { return new Intl.DisplayNames([lang], { type: 'currency' }).of(code); } catch { return code; }
}

function currenciesSection() {
  const base = state.settings.currency;
  const hidden = getHiddenCurrencies();
  return html`
    <section class="card">
      ${pickable.map((code) => html`
        <label class="toggle-row currency-row">
          <span class="name">${code}<br><span class="muted small">${currencyName(code)}</span></span>
          <input type="checkbox" data-picker-currency="${code}"
            ${attr('checked', code === base || !hidden.includes(code))} ${attr('disabled', code === base)}>
        </label>`)}
      <p class="muted small section-note">${t('settings.pickerCurrenciesHint')}</p>
    </section>`;
}

function bindPreferences(view) {
  view.querySelectorAll('select').forEach(fitSelectToValue);

  view.querySelector('[name=language]').onchange = (e) => {
    setLanguagePreference(e.target.value);
    location.reload(); // every text is rendered in the language chosen at startup
  };

  view.querySelector('[name=mapsApp]')?.addEventListener('change', (e) => setMapsPreference(e.target.value));

  const currency = view.querySelector('[name=currency]'); // admin only
  if (currency) currency.onchange = async (e) => {
    try {
      await api.saveSettings({ currency: e.target.value });
      await loadSettings();
      toast(t('settings.currencySaved', { currency: e.target.value }));
    } catch (err) { toastError(err); }
  };
}
