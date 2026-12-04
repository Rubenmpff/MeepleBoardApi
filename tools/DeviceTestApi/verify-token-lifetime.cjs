// DeviceTests only: short access tokens, renewal with a rotating refresh token, revocation and simultaneous renewals
// (SEG08) — real SQL, real tokens.
//   node tools/DeviceTestApi/verify-token-lifetime.cjs
// One fresh person (disposable.cjs), removed at the end. Never the iPhone accounts; never prints credentials or tokens.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does.
const assert = require('node:assert/strict');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099/MeepleBoard';

const claims = jwt => JSON.parse(Buffer.from(jwt.split('.')[1], 'base64url').toString('utf8'));
const refresh = async refreshToken => {
  const r = await fetch(base + '/auth/refresh-token', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ refreshToken }) });
  const body = r.status === 200 ? await r.json() : null;
  return { status: r.status, token: body?.token ?? body?.Token, refresh: body?.refreshToken ?? body?.RefreshToken };
};
const me = async token => (await fetch(base + '/users/me', { headers: { Authorization: 'Bearer ' + token } })).status;

run({ label: 'tokens', people: [{ role: 'autor' }] }, async world => {
  const pass = name => console.log('PASS ' + name);

  // 1. The access token lasts 30 minutes.
  const A = await world.login('autor', 'phone-1');
  const c = claims(A.token);
  const lifetime = c.exp - Math.floor(Date.now() / 1000);
  assert.ok(lifetime > 25 * 60 && lifetime <= 30 * 60, `access token lifetime ≈ 30 min (${lifetime}s)`);
  assert.equal(await me(A.token), 200);
  pass(`the access token expires in about 30 minutes (${Math.round(lifetime / 60)} min) and works`);

  // 2. Renewal rotates: the new pair works, the old refresh token never renews again.
  const r1 = await refresh(A.refresh);
  assert.equal(r1.status, 200);
  assert.equal(await me(r1.token), 200);
  assert.notEqual((await refresh(A.refresh)).status, 200, 'old refresh token refused');
  pass('renewal gives a working access token and a new refresh token; the old one is refused');

  // 3. Simultaneous renewals with the same refresh token: exactly one wins.
  const results = await Promise.all(Array.from({ length: 6 }, () => refresh(r1.refresh)));
  const winners = results.filter(r => r.status === 200);
  assert.equal(winners.length, 1, `exactly one of six simultaneous renewals succeeds (${results.map(r => r.status).join(',')})`);
  assert.equal(await me(winners[0].token), 200);
  pass('six simultaneous renewals with the same refresh token: exactly one succeeds, the rest are refused');

  // 4. After logout on this device, its refresh token no longer renews; another device keeps its session.
  const B = await world.login('autor', 'phone-2');
  const logout = await fetch(base + '/auth/logout', { method: 'POST', headers: { Authorization: 'Bearer ' + winners[0].token, 'Content-Type': 'application/json' }, body: JSON.stringify({ refreshToken: winners[0].refresh }) });
  assert.equal(logout.status, 200);
  assert.notEqual((await refresh(winners[0].refresh)).status, 200, 'revoked on logout');
  assert.equal((await refresh(B.refresh)).status, 200, 'the other device still renews');
  pass('after logout the device’s refresh token is refused; another device still renews');
}).catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
