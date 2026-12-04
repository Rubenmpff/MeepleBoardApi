// DeviceTests only: ending a session revokes that device's refresh token and its push token, and a push token belongs to
// one account at a time, so a phone never receives another person's notifications (SEG02) — real SQL, real tokens.
//   node tools/DeviceTestApi/verify-logout-push.cjs
// Two fresh people (disposable.cjs), removed at the end. The push token is a fake Expo token: DeviceTests sends no push.
// Never the iPhone accounts; never prints credentials or tokens.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does.
const assert = require('node:assert/strict');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';

const call = async (token, method, route, body) => {
  const r = await fetch(base + route, { method, headers: { ...(token ? { Authorization: `Bearer ${token}` } : {}), 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
  return r.status;
};

run({ label: 'logout', people: [{ role: 'autor' }, { role: 'participante' }] }, async world => {
  const pass = name => console.log('PASS ' + name);
  const { autor, participante } = world.people;
  const state = async () => {
    const r = await fetch(`${base}/device-test/disposable/state`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify([autor.id, participante.id]) });
    assert.equal(r.status, 200);
    const users = (await r.json()).users;
    return Object.fromEntries(users.map(u => [u.id === autor.id ? 'autor' : 'participante', u]));
  };
  const device = `ExponentPushToken[verify-logout-${world.stamp}]`;

  // 1. The same phone, one person after the other: the second registration takes the token away from the first.
  const A = await world.login('autor', 'phone-1');
  assert.ok([200, 204].includes(await call(A.token, "POST", "/MeepleBoard/users/push-token", { expoPushToken: device })), "push token saved");
  assert.equal((await state()).autor.hasPushToken, true);
  const B = await world.login('participante', 'phone-1');
  assert.ok([200, 204].includes(await call(B.token, "POST", "/MeepleBoard/users/push-token", { expoPushToken: device })), "push token saved");
  let s = await state();
  assert.equal(s.autor.hasPushToken, false, 'the first account no longer holds this phone’s token');
  assert.equal(s.participante.hasPushToken, true);
  pass('one phone, one account: registering the token for a second person removes it from the first');

  // 2. Logout on this device: its refresh token is revoked and its push token cleared; the old refresh no longer renews.
  assert.equal(await call(B.token, 'POST', '/MeepleBoard/auth/logout', { refreshToken: B.refresh, expoPushToken: device }), 200);
  s = await state();
  assert.equal(s.participante.hasPushToken, false, 'push token cleared on logout');
  assert.equal(s.participante.activeRefreshTokens, 0, 'refresh token revoked on logout');
  assert.notEqual(await call(null, 'POST', '/MeepleBoard/auth/refresh-token', { refreshToken: B.refresh }), 200, 'revoked refresh token does not renew');
  pass('logout revokes this device’s refresh token and clears its push token; the old refresh token no longer renews');

  // 3. Logout never touches another device or another account.
  const A2 = await world.login('autor', 'phone-2');
  const otherPhone = `ExponentPushToken[verify-logout-other-${world.stamp}]`;
  assert.ok([200, 204].includes(await call(A2.token, "POST", "/MeepleBoard/users/push-token", { expoPushToken: otherPhone })), "push token saved");
  const A3 = await world.login('autor', 'phone-3');
  assert.equal(await call(A3.token, 'POST', '/MeepleBoard/auth/logout', { refreshToken: A3.refresh, expoPushToken: device }), 200);
  s = await state();
  assert.equal(s.autor.hasPushToken, true, 'a different token (another phone) is kept');
  assert.ok(s.autor.activeRefreshTokens >= 1, 'the other devices keep their sessions');
  assert.equal(await call(A.token, 'POST', '/MeepleBoard/auth/logout', { refreshToken: participante.id }), 200, 'a foreign or invalid refresh token is ignored');
  pass('logout leaves other phones (their push token and sessions) untouched; foreign refresh tokens are ignored');

  // 4. Older clients that send no body still log out.
  assert.equal(await call(A2.token, 'POST', '/MeepleBoard/auth/logout'), 200);
  assert.equal(await call(null, 'POST', '/MeepleBoard/auth/logout', {}), 401);
  pass('logout without a body still answers 200; without a session 401');
}).catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
