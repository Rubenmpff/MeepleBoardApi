// DeviceTests only: the online indicator is seen only between accepted friends (SEG10) — real SQL, real tokens.
//   node tools/DeviceTestApi/verify-online-visibility.cjs
// Fresh people (disposable.cjs), removed at the end: a friend, a pending request, a stranger and someone blocked, all
// marked active now. Never the iPhone accounts; never prints credentials or tokens.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does.
const assert = require('node:assert/strict');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';

run({ label: 'online', people: [{ role: 'autor' }, { role: 'amigo' }, { role: 'pendente' }, { role: 'estranho' }, { role: 'bloqueado' }],
  friends: [['autor', 'amigo'], ['autor', 'bloqueado']], pending: [['pendente', 'autor']] }, async world => {
  const pass = name => console.log('PASS ' + name);
  const p = world.people;
  const A = await world.login('autor');
  const call = async (u, route) => { const r = await fetch(base + '/MeepleBoard' + route, { headers: { Authorization: 'Bearer ' + u.token } }); return { status: r.status, json: r.status === 200 ? await r.json() : null }; };
  const post = (u, route) => fetch(base + '/MeepleBoard' + route, { method: 'POST', headers: { Authorization: 'Bearer ' + u.token } });
  const markActive = async () => assert.equal((await fetch(base + '/device-test/disposable/active', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(Object.values(p).map(x => x.id)) })).status, 200);
  const online = x => x?.isOnline ?? x?.IsOnline;

  const B = await world.login('bloqueado');
  assert.ok([200, 204].includes((await post(B, `/community/blocks/${p.autor.id}`)).status), 'bloqueado blocks autor');
  await markActive();

  // 1. Friends list: the accepted friend is online.
  const friends = (await call(A, '/friendships')).json;
  assert.equal(online(friends.find(f => (f.userId ?? f.id) === p.amigo.id)), true);
  pass('the accepted friend appears online in the friends list');

  // 2. Search: online only for the accepted friend; never for a pending request or a stranger; the blocked person is absent.
  const search = async who => ((await call(A, `/friendships/search?query=${encodeURIComponent(p[who].userName)}`)).json || [])
    .find(x => (x.userId ?? x.id) === p[who].id);
  assert.equal(online(await search('amigo')), true);
  assert.equal(online(await search('pendente')), false, 'pending request not online');
  assert.equal(online(await search('estranho')), false, 'stranger not online');
  assert.equal(await search('bloqueado'), undefined, 'blocked person not found');
  pass('search: online only for the accepted friend; false for pending and stranger; the blocked person is not found');

  // 3. Profiles: the same rule; the blocked person's profile is not found.
  const profile = async who => call(A, `/friendships/profile/${p[who].id}`);
  assert.equal(online((await profile('amigo')).json), true);
  assert.equal(online((await profile('pendente')).json), false);
  assert.equal(online((await profile('estranho')).json), false);
  assert.equal((await profile('bloqueado')).status, 404);
  pass('profiles: online for the accepted friend only; the blocked person answers 404');

  // 4. The other way round: the stranger and the pending person cannot see the author online either.
  for (const who of ['estranho', 'pendente']) {
    const U = await world.login(who);
    await markActive();
    assert.equal(online((await call(U, `/friendships/profile/${p.autor.id}`)).json), false);
  }
  pass('strangers and pending requests cannot see the author online');
}).catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
