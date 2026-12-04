// DeviceTests only: password recovery and confirmation resend answer the same with or without an account (S1) — real SQL,
// real email outbox.
//   node tools/DeviceTestApi/verify-auth-recovery.cjs
// One fresh confirmed person (disposable.cjs), removed at the end, and addresses that belong to nobody. The unconfirmed
// case is covered by tests/AuthRecovery.Tests. Never the iPhone accounts; never prints credentials, tokens or links.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';
const outbox = path.join(__dirname, '../../.device-tests/outbox');

const mailsTo = email => fs.readdirSync(outbox).filter(f => f.endsWith('.json'))
  .filter(f => JSON.parse(fs.readFileSync(path.join(outbox, f), 'utf8')).recipient?.toLowerCase() === email.toLowerCase()).length;

const post = async (route, email) => {
  const r = await fetch(base + '/MeepleBoard/auth/' + route, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ email }) });
  const text = await r.text();
  return { status: r.status, body: r.headers.get('content-type')?.includes('json') ? JSON.parse(text) : text };
};

run({ label: 's1', people: [{ role: 'autor' }] }, async world => {
  const pass = name => console.log('PASS ' + name);
  const person = world.people.autor.email;
  const nobody = `ninguem-s1-${world.stamp}@meepleboard.test`;
  const nobody2 = `ninguem-s1b-${world.stamp}@meepleboard.test`;

  // 1. Recovery: an existing confirmed account and an unknown address get the same status and body; only the account gets mail.
  const before = mailsTo(person);
  const known = await post('forgot-password', person);
  const unknown = await post('forgot-password', nobody);
  assert.equal(known.status, 200);
  assert.deepEqual(unknown, known, 'same answer with and without an account');
  assert.equal(known.body.code, 'email_request_accepted');
  assert.equal(mailsTo(person), before + 1, 'the account received the recovery email');
  assert.equal(mailsTo(nobody), 0, 'nothing sent to an address without an account');
  pass('recovery: 200 email_request_accepted for both; email only to the real account');

  // 2. Repeating within 60 s: the same 429 for both.
  const known2 = await post('forgot-password', person);
  const unknown2 = await post('forgot-password', nobody);
  assert.equal(known2.status, 429);
  assert.deepEqual(unknown2, known2, 'same limit answer with and without an account');
  assert.equal(known2.body.code, 'too_many_requests');
  assert.equal(mailsTo(person), before + 1, 'no second email');
  pass('recovery repeated within 60 s: the same 429 too_many_requests for both, no extra email');

  // 3. Resend confirmation: an already confirmed account answers like an unknown address, and gets no mail.
  const confirmed = await post('resend-confirmation', person);
  const unknown3 = await post('resend-confirmation', nobody2);
  assert.deepEqual(unknown3, confirmed, 'same answer for a confirmed account and an unknown address');
  assert.ok([200, 429].includes(confirmed.status));
  assert.equal(mailsTo(person), before + 1, 'a confirmed account gets no confirmation email');
  pass(`resend confirmation: confirmed account and unknown address both ${confirmed.status} ${confirmed.body.code}; no email`);

  // 4. An empty address is refused the same for everyone.
  assert.equal((await post('forgot-password', '')).status, 400);
  assert.equal((await post('resend-confirmation', '   ')).status, 400);
  pass('empty address refused with 400');

  // 5. Login keeps its protection: unknown account and wrong password answer the same.
  const login = async (email, password) => {
    const r = await fetch(base + '/MeepleBoard/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ email, password, deviceInfo: 'verify-s1' }) });
    return { status: r.status, body: await r.text() };
  };
  assert.deepEqual(await login(nobody, 'Wrong-Pass1!'), await login(person, 'Wrong-Pass1!'), 'login: unknown account and wrong password identical');
  pass('login unchanged: unknown account and wrong password get the identical answer');
}).catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
