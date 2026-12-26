// DeviceTests only: automatic disposable checks, or separate people for a manual iPhone export.
// node tools/DeviceTestApi/share-card-validation.cjs verify|setup|teardown
if (require.main !== module) return;
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { run, keep, remove } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099', root = path.resolve(__dirname, '../..');
const file = path.join(root, '.device-tests/share-card-validation.json');
const captures = path.join(root, '.device-tests/share-card-captures.json');
const spec = { label: 'sharecard', people: [{ role: 'autor' }, { role: 'participante' }, { role: 'alheio' }], friends: [['autor', 'participante']] };
async function health() {
  assert.deepEqual(await (await fetch(base + '/device-test/health')).json(), { environment: 'DeviceTests', database: 'MeepleBoard_DeviceTests', externalDelivery: false });
}
async function scenarios(author, participant) {
  const response = await fetch(base + '/device-test/disposable/share-card-scenarios', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ author, participant }) });
  assert.equal(response.status, 200, 'create isolated scenarios'); return response.json();
}
async function verify() {
  await run({ ...spec, label: 'carddenied' }, async world => {
    const response = await fetch(base + '/device-test/disposable/share-card-scenarios', { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ author: world.people.autor.id, participant: world.people.participante.id }) });
    assert.equal(response.status, 400, 'card scenarios must refuse even disposable people belonging to another validation set');
    console.log('PASS card fixture refuses people from another validation set');
  });
  await run(spec, async world => {
    const [a, p, o] = await Promise.all(['autor', 'participante', 'alheio'].map(role => world.login(role)));
    const fixture = await scenarios(a.id, p.id);
    const get = async (key, token = a.token, ordinal = false, status = 200) => {
      const r = await fetch(`${base}/MeepleBoard/matches/${fixture.ids[key]}/share-card?includeOrdinal=${ordinal}`, { headers: token ? { Authorization: `Bearer ${token}` } : {} });
      assert.equal(r.status, status, key); return status === 200 ? r.json() : null;
    };
    const allowed = ['gameName', 'matchDate', 'gameMode', 'outcome', 'ownScore', 'durationInMinutes', 'durationMethod', 'ordinal'].sort();
    for (const key of Object.keys(fixture.ids)) {
      const card = await get(key); assert.deepEqual(Object.keys(card).sort(), allowed);
      assert.equal(card.ordinal, null); assert.doesNotMatch(JSON.stringify(card), /PRIVATE|10000/);
      await get(key, o.token, false, 403); await get(key, null, false, 401);
    }
    assert.equal((await get('normal', a.token, true)).ordinal, 3);
    assert.equal((await get('normal', p.token)).ownScore, 10000);
    assert.equal((await get('normal', p.token)).outcome, 'Loss');
    assert.equal((await get('zero')).ownScore, 0);
    assert.equal((await get('unknown')).outcome, 'Undefined');
    assert.equal((await get('legacy')).outcome, 'Undefined');
    assert.equal((await get('draw')).outcome, 'Draw');
    const cooperative = await get('cooperative'); assert.equal(cooperative.gameMode, 'COOPERATIVE'); assert.equal(cooperative.outcome, 'Win');
    const missing = await get('noDuration'); assert.equal(missing.durationInMinutes, null); assert.equal(missing.ownScore, null);
    assert.equal((await get('estimated')).durationMethod, 'Estimated');
    assert.match((await get('longTitle')).gameName, /^A Grande Expedição: Os Guardiões do Reino das Nuvens/);
    console.log('PASS real SQL/HTTP: 12 cases, exact export fields, own data only, zero, unknown, legacy, draw, cooperative, missing/estimated duration, full title, ordinal 3 and access denials');
  });
}
async function setup() {
  await health();
  if (fs.existsSync(file)) { console.log('Manual card validation already exists; preserved. Credentials and case IDs remain in .device-tests/share-card-validation.json.'); return; }
  const made = await keep(spec); const ids = Object.values(made.people).map(p => p.id);
  try {
    const fixtures = await scenarios(made.people.autor.id, made.people.participante.id);
    const data = { createdAt: new Date().toISOString(), people: made.people, ...fixtures };
    fs.writeFileSync(file, JSON.stringify(data, null, 2), { mode: 0o600 });
    fs.writeFileSync(captures, JSON.stringify(Object.entries(made.people).map(([role, p]) => ({ Role: role, Email: p.email, Password: p.password, Id: p.id, Ids: fixtures.ids })), null, 2), { mode: 0o600 });
    console.log('Prepared separate disposable people and 12 matches for the iPhone; no walkthrough account used. Credentials/IDs: .device-tests/share-card-validation.json (private, not printed).');
  } catch (error) { await remove(ids); throw error; }
}
async function teardown() {
  await health(); if (!fs.existsSync(file)) return;
  const data = JSON.parse(fs.readFileSync(file, 'utf8')); const ids = Object.values(data.people).map(p => p.id);
  assert.ok(Object.values(data.people).every(p => p.email.startsWith('desc-sharecard-')), 'Refusing a different validation set');
  assert.equal((await remove(ids)).removed, ids.length);
  fs.unlinkSync(file); if (fs.existsSync(captures)) fs.unlinkSync(captures);
  console.log('Removed only the manual card validation people, their matches and dedicated games.');
}
(async () => {
  if (process.argv[2] === 'verify') await verify();
  else if (process.argv[2] === 'setup') await setup();
  else if (process.argv[2] === 'teardown') await teardown();
  else throw new Error('Usage: share-card-validation.cjs verify|setup|teardown');
})().catch(error => { console.error(error.message); process.exitCode = 1; });
