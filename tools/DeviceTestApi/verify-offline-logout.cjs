// DeviceTests only: a logout made without Internet is completed later with only the hash of the refresh token (SEG14)
// — real SQL, real tokens.
//   node tools/DeviceTestApi/verify-offline-logout.cjs
// One fresh person (disposable.cjs), removed at the end. Fake Expo push tokens. Never the iPhone accounts; never
// prints credentials, tokens or hashes.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';

const hash = token => crypto.createHash('sha256').update(token, 'utf8').digest('base64');
const post = async (route, body, token) => (await fetch(base + '/MeepleBoard' + route, { method: 'POST', headers: { ...(token ? { Authorization: 'Bearer ' + token } : {}), 'Content-Type': 'application/json' }, body: JSON.stringify(body) })).status;

run({ label: 'offline-logout', people: [{ role: 'autor' }] }, async world => {
  const pass = name => console.log('PASS ' + name);
  const { autor } = world.people;
  const state = async () => (await (await fetch(`${base}/device-test/disposable/state`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify([autor.id]) })).json()).users[0];
  const phone = `ExponentPushToken[offline-${world.stamp}]`;

  const A = await world.login('autor', 'phone-1');
  const B = await world.login('autor', 'phone-2');
  assert.ok([200, 204].includes(await post('/users/push-token', { expoPushToken: phone }, A.token)));

  // 1. The hash cannot be used to renew a session.
  assert.notEqual(await post('/auth/refresh-token', { refreshToken: hash(A.refresh) }), 200);
  pass('the hash of a refresh token cannot renew a session');

  // 2. Unknown hash and wrong push token: the same 204, nothing changes.
  assert.equal(await post('/auth/offline-logout', { refreshTokenHash: hash('unknown-' + world.stamp), expoPushToken: phone }), 204);
  assert.equal((await state()).hasPushToken, true);
  pass('an unknown hash answers 204 and changes nothing');

  // 3. The pending logout arrives: that device's refresh token stops renewing and its push token goes; the other phone stays.
  assert.equal(await post('/auth/offline-logout', { refreshTokenHash: hash(A.refresh), expoPushToken: phone }), 204);
  assert.notEqual(await post('/auth/refresh-token', { refreshToken: A.refresh }), 200, 'revoked');
  assert.equal((await state()).hasPushToken, false, 'push token cleared');
  assert.equal(await post('/auth/refresh-token', { refreshToken: B.refresh }), 200, 'the other phone still renews');
  pass('sent later, it revokes that device’s refresh token and clears its push token; the other phone keeps its session');

  // 4. Sending it again is harmless.
  assert.equal(await post('/auth/offline-logout', { refreshTokenHash: hash(A.refresh), expoPushToken: phone }), 204);
  pass('sending the same pending logout twice is harmless');
}).catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
