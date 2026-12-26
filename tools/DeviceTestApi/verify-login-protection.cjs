// DeviceTests only: failed sign-ins are limited per address and client, the same with or without an account (SEG03) —
// real SQL, real Identity.
//   node tools/DeviceTestApi/verify-login-protection.cjs
// One fresh person (disposable.cjs), removed at the end, and an address that belongs to nobody. Everything here comes
// from one client (this Mac); protecting other clients and the person's usual connection is covered by
// tests/LoginProtection.Tests. The counters are in memory: restart the API to clear them. Never the iPhone accounts;
// never prints credentials or tokens.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does.
const assert = require('node:assert/strict');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';

const login = async (email, password) => {
  const r = await fetch(base + '/MeepleBoard/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ email, password, deviceInfo: 'verify-login-protection' }) });
  const text = await r.text();
  let body = null; try { body = JSON.parse(text); } catch { body = text; }
  return { status: r.status, code: body?.code ?? null, message: body?.message ?? null };
};

run({ label: 'login-guard', people: [{ role: 'autor' }] }, async world => {
  const pass = name => console.log('PASS ' + name);
  const person = world.people.autor;
  const nobody = `ninguem-login-${world.stamp}@meepleboard.test`;

  // 1. Wrong passwords: the same answer as an unknown address, five times.
  for (let i = 0; i < 5; i++) {
    const wrong = await login(person.email, 'Wrong-Pass1!');
    const unknown = await login(nobody, 'Wrong-Pass1!');
    assert.equal(wrong.status, 400);
    assert.deepEqual(unknown, wrong, 'unknown address and wrong password identical');
  }
  pass('5 wrong passwords answer exactly like an unknown address');

  // 2. The sixth attempt from this client is refused for both, even with the right password.
  const blocked = await login(person.email, person.password);
  const blockedUnknown = await login(nobody, 'Wrong-Pass1!');
  assert.equal(blocked.status, 429);
  assert.equal(blocked.code, 'too_many_attempts');
  assert.deepEqual(blockedUnknown, blocked, 'the block looks the same without an account');
  pass('6th attempt from this client: 429 too_many_attempts, also with the right password and for an unknown address');

  // 3. Another address from the same client is not affected.
  const other = await login(`outro-${world.stamp}@meepleboard.test`, 'Wrong-Pass1!');
  assert.equal(other.status, 400);
  pass('another address from the same client is not blocked');
}).catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
