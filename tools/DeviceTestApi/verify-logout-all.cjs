// DeviceTests only: ending every session revokes all of the account's tokens and its push token, and nothing of
// another account (SEG13) — real SQL, real tokens.
//   node tools/DeviceTestApi/verify-logout-all.cjs
// Two fresh people (disposable.cjs), removed at the end. Fake Expo push tokens: DeviceTests sends no push.
// Never the iPhone accounts; never prints credentials or tokens.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does.
const assert = require('node:assert/strict');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';

const call = async (token, method, route, body) => (await fetch(base + '/MeepleBoard' + route, { method, headers: { ...(token ? { Authorization: 'Bearer ' + token } : {}), 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) })).status;
const refresh = async token => call(null, 'POST', '/auth/refresh-token', { refreshToken: token });

run({ label: 'logout-all', people: [{ role: 'autor' }, { role: 'participante' }] }, async world => {
  const pass = name => console.log('PASS ' + name);
  const { autor, participante } = world.people;
  const state = async () => {
    const r = await fetch(`${base}/device-test/disposable/state`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify([autor.id, participante.id]) });
    const users = (await r.json()).users;
    return Object.fromEntries(users.map(u => [u.id === autor.id ? 'autor' : 'participante', u]));
  };

  const A1 = await world.login('autor', 'phone-1');
  const A2 = await world.login('autor', 'phone-2');
  const B = await world.login('participante', 'phone-3');
  assert.ok([200, 204].includes(await call(A1.token, 'POST', '/users/push-token', { expoPushToken: `ExponentPushToken[all-a-${world.stamp}]` })));
  assert.ok([200, 204].includes(await call(B.token, 'POST', '/users/push-token', { expoPushToken: `ExponentPushToken[all-b-${world.stamp}]` })));

  assert.equal(await call(A1.token, 'POST', '/auth/logout-all'), 200);
  const s = await state();
  assert.equal(s.autor.hasPushToken, false, 'push token removed');
  assert.equal(s.autor.activeRefreshTokens, 0, 'every refresh token revoked');
  assert.notEqual(await refresh(A2.refresh), 200, 'the other phone no longer renews');
  assert.equal(await call(A2.token, 'GET', '/users/me'), 401, 'the other phone’s access token stops at once');
  assert.equal(await call(A1.token, 'GET', '/users/me'), 401, 'this phone’s access token stops too');
  pass('logout-all: every refresh token revoked, access tokens refused at once, push token removed');

  assert.equal(s.participante.hasPushToken, true, 'another account keeps its push token');
  assert.equal(await call(B.token, 'GET', '/users/me'), 200);
  assert.equal(await refresh(B.refresh), 200, 'another account keeps renewing');
  pass('another account is untouched (push token, access and renewal)');

  await new Promise(r => setTimeout(r, 1100)); // tokens issued in the same second as the revocation are refused
  const again = await world.login('autor', 'phone-1');
  assert.equal(await call(again.token, 'GET', '/users/me'), 200);
  pass('signing in again afterwards works');
}).catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
