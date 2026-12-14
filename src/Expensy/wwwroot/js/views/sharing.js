import { api } from '../api.js';
import { t } from '../i18n.js';
import { html, attr } from '../html.js';
import { displayName } from '../state.js';
import { handleClick, toastError } from '../ui.js';
import { initial } from './account.js';

let people = [];

export async function loadSharing() {
  people = await api.sharing();
}

export function sharingSection() {
  const sharedWithMe = people.filter((p) => p.sharesWithMe);
  return html`
    <section class="card">
      <h2>${t('sharing.whoSeesMine')}</h2>
      ${people.length === 0
        ? html`<p class="muted small">${t('sharing.noOtherUsers')}</p>`
        : people.map((p) => html`
          <label class="toggle-row sharing-row">
            <span class="account-name">
              <span class="avatar">${initial(p)}</span>
              <span>${displayName(p)}<br><span class="muted small">${t('account.username', { username: p.username })}</span></span>
            </span>
            <input type="checkbox" data-share="${p.id}" ${attr('checked', p.seesMine)}>
          </label>`)}
      <p class="muted small section-note">${t('sharing.hint')}</p>
    </section>
    <section class="card">
      <h2>${t('sharing.sharedWithMe')}</h2>
      ${sharedWithMe.length === 0
        ? html`<p class="muted small">${t('sharing.noneSharedWithMe')}</p>`
        : sharedWithMe.map((p) => html`
          <div class="cat-row">
            <span class="avatar">${initial(p)}</span>
            <span class="name">${displayName(p)}</span>
            <button class="link-btn" type="button" data-view-shared="${p.id}">${t('sharing.view')}</button>
          </div>`)}
    </section>`;
}

export function bindSharing(view) {
  view.querySelectorAll('[data-share]').forEach((box) => {
    box.onchange = async () => {
      try {
        await api.setSharing(Number(box.dataset.share), box.checked);
      } catch (err) {
        box.checked = !box.checked;
        toastError(err);
      }
    };
  });
}

export const onSharingClick = (target) => handleClick(target, {
  '[data-view-shared]': (b) => viewShared(Number(b.dataset.viewShared)),
});

async function viewShared(ownerId) {
  try {
    await api.viewShared(ownerId);
    location.hash = '#/';
    location.reload();
  } catch (err) { toastError(err); }
}
