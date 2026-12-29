import { h, toast, busy, badge, ask } from './dom.js';

// The buttons that start the wizard again, and the note on results that came from a saved draft.
// `folder()` gives the folder text as it is when the button is pressed.

/** Back to the empty first screen to pick another folder. Nothing is analyzed here. `reset()` drops the draft and draws the folder step. */
export function chooseAnotherButton({ drafts, folder, reset }) {
  return h('button', { type: 'button', 'data-part': 'choose-another', onclick: async () => {
    if (await ask({ title: 'Start again?', body: 'Your changes on this page and the draft saved in this browser are dropped, and you go back to the first screen to choose a folder.', confirm: 'Start again' })) {
      drafts.remove(folder());
      reset();
    }
  } }, 'Choose another folder (start again)');
}

/** The same folder is read again; the settings you changed here are replaced by what the folder says now. `reanalyze(folder)` runs the analysis and draws. */
export function analyzeAgainButton({ drafts, folder, reanalyze }) {
  const button = h('button', { type: 'button', 'data-part': 'analyze-again' }, 'Analyze again');
  button.addEventListener('click', async () => {
    if (!await ask({ title: 'Analyze again?', body: 'Your changes on this page and the draft saved in this browser are dropped, and the same folder is read again.', confirm: 'Analyze again' })) return;
    await busy(button, async () => {
      const text = folder();
      drafts.remove(text);
      try { await reanalyze(text); } catch (e) { toast(e.message, true); }
    });
  });
  return button;
}

export const earlierNote = () => h('p', {}, badge('From earlier', 'info'), ' ', h('span', { class: 'muted' }, 'These results were saved when you were here before. The checks run again before the project is created.'));
