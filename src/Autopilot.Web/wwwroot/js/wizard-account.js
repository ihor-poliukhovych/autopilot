import { cachedAccount } from './claudeaccount.js';

// Server texts (ClaudeAuth.StatusAsync): "...did not answer in N seconds." (timeout) and "Claude Code was not found ..."
// (CLI missing) mean the check could not be done. "...is not signed in on this computer." and a failed real call
// after a stored profile mean not signed in. Anything else printed by the CLI is also not a sign-in answer.
export const isUnknownProblem = problem => {
  const p = problem || '';
  if (/did not answer|was not found|ended with exit code/i.test(p)) return true;
  if (/not signed in|not logged in|real call failed/i.test(p)) return false;
  return p.length > 0 && !/sign|log ?in|auth/i.test(p);
};

/** Reads the agent CLI account (kept ten minutes unless `force`) and says what it means: state 'ok', 'no' or 'unknown', with the account for the notice. */
export async function readAccount(force = false) {
  let account;
  try { account = await cachedAccount({ force }); }
  catch (e) { return { state: 'unknown', account: { problem: e.message } }; }
  if (!account || typeof account.loggedIn !== 'boolean') return { state: 'unknown', account: {} };
  if (account.loggedIn) return { state: 'ok', account };
  return { state: isUnknownProblem(account.problem) ? 'unknown' : 'no', account };
}
