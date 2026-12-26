// DeviceTests only: stage 5.1 against real SQL — expansions used in a match (create, read, correct), «Avaliar depois»
// (por avaliar) and «por indicar» duration, older matches and older clients, permissions and atomic writes.
//   node tools/DeviceTestApi/verify-match-records.cjs
// Fresh people (disposable.cjs): autor, participante (friends) and alheio (outsider), with new games made for this run;
// everything is removed at the end, also on failure. Never the iPhone accounts; never prints credentials or tokens.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does (see docs/testes-macos-docker.md).
const assert = require('node:assert/strict');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';

run({ label: 'match-records', people: [{ role: 'autor' }, { role: 'participante' }, { role: 'alheio' }], friends: [['autor', 'participante']] }, async world => {
  const pass = name => console.log('PASS ' + name);
  const call = async (u, method, route, body, expected) => {
    const r = await fetch(base + '/MeepleBoard' + route, { method, headers: { Authorization: `Bearer ${u.token}`, 'Content-Type': 'application/json' }, body: body ? JSON.stringify(body) : undefined });
    if (expected) assert.equal(r.status, expected, `${method} ${route} → ${r.status} ${await r.clone().text()}`);
    return r.status === 204 ? null : r.headers.get('content-type')?.includes('json') ? r.json() : r.text();
  };
  const fixture = async (route, body) => { const r = await fetch(`${base}/device-test/disposable${route}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }); assert.equal(r.status, 200, route); return r.json(); };
  const [A, P, X] = await Promise.all(['autor', 'participante', 'alheio'].map(r => world.login(r)));
  const g = await fixture('/match-records-games', { author: A.id });
  const match = (extra = {}) => ({ gameId: g.game.id, gameName: g.game.name, matchDate: new Date(Date.now() - 3600e3).toISOString(), isSoloGame: false,
    playerIds: [A.id, P.id], gameMode: 'COMPETITIVE', result: 'Win', resultPlayerIds: [A.id], scoresEnabled: false, personalRating: 7, ...extra });
  const detail = (u, id, status = 200) => call(u, 'GET', `/matches/${id}`, null, status);
  const history = async () => (await call(A, 'GET', `/matches/history/game/${g.game.id}`)) || [];
  const names = m => m.expansions.map(e => e.name);

  // 1. Expansions are stored with the match and read back by everyone who played it, in name order.
  const m1 = await call(A, 'POST', '/matches', match({ expansionIds: [g.second, g.first], durationInMinutes: 50, durationMethod: 'Measured' }), 201);
  assert.deepEqual(m1.expansions.map(e => e.id), [g.first, g.second]);
  for (const u of [A, P]) assert.deepEqual(names(await detail(u, m1.id)), names(m1));
  assert.ok(names(m1)[0].includes('Primeira') && names(m1)[1].includes('Segunda'));
  pass('expansions are stored when registering and read back by every participant, in name order');

  // 2. Only expansions of the match's game, each once; refused requests leave nothing behind (atomic).
  const before = (await history()).length;
  for (const [ids, why] of [[[g.foreign], 'another game'], [[g.first, g.first], 'repeat'], [[g.other.id], 'a base game'], [['00000000-0000-0000-0000-00000000abcd'], 'unknown']])
    await call(A, 'POST', '/matches', match({ expansionIds: ids }), 400).catch(e => { throw new Error(`${why}: ${e.message}`); });
  assert.equal((await history()).length, before, 'no match created by a refused request');
  pass('an expansion of another game, a repeat, a base game or an unknown id is refused and nothing is stored');

  // 3. Corrected later by the creator only (PATCH and PUT); an empty list removes them; nobody else can.
  await call(P, 'PATCH', `/matches/${m1.id}/expansions`, { expansionIds: [g.second] }, 403);
  await call(X, 'PATCH', `/matches/${m1.id}/expansions`, { expansionIds: [g.second] }, 403);
  await call(X, 'GET', `/matches/${m1.id}`, null, 403);
  await call(A, 'PATCH', `/matches/${m1.id}/expansions`, { expansionIds: [g.second] }, 204);
  assert.deepEqual((await detail(P, m1.id)).expansions.map(e => e.id), [g.second]);
  await call(A, 'PATCH', `/matches/${m1.id}/expansions`, { expansionIds: [g.foreign] }, 400);
  assert.deepEqual((await detail(A, m1.id)).expansions.map(e => e.id), [g.second], 'a refused correction changes nothing');
  const current = await detail(A, m1.id);
  await call(A, 'PUT', `/matches/${m1.id}`, { ...current, expansionIds: [g.first, g.second] }, 204);
  assert.equal((await detail(A, m1.id)).expansions.length, 2);
  await call(A, 'PUT', `/matches/${m1.id}`, { ...current }, 204); // no expansionIds: kept as they are
  assert.equal((await detail(A, m1.id)).expansions.length, 2);
  await call(A, 'PATCH', `/matches/${m1.id}/expansions`, { expansionIds: [] }, 204);
  assert.equal((await detail(A, m1.id)).expansions.length, 0);
  pass('only the creator corrects them later (PATCH or PUT); an empty list removes them; others get 403');

  // 4. «Avaliar depois»: no rating now; waits in the pending ratings, also after the diary closes; rated once later.
  await call(A, 'POST', '/matches', match({ personalRating: 7, ratingDeferred: true }), 400);
  const old = match(); delete old.personalRating;
  await call(A, 'POST', '/matches', old, 400); // older clients must still send a rating
  const m2 = await call(A, 'POST', '/matches', match({ personalRating: null, ratingDeferred: true, notes: 'Avaliar depois' }), 201);
  assert.equal(m2.ratingDeferred, true); assert.equal(m2.personalRating, null);
  const pending = async u => ((await call(u, 'GET', '/matches/pending-journal')) || []).map(m => m.id);
  assert.ok((await pending(A)).includes(m2.id));
  await call(A, 'POST', `/matches/${m2.id}/close-journal`, null, 204);
  assert.equal((await detail(A, m2.id)).journalStatus, 'Closed');
  assert.ok((await pending(A)).includes(m2.id), 'a deferred rating stays pending after the diary closes');
  assert.ok(!(await pending(P)).includes(m2.id), 'the other player, who did not defer, follows the diary: closed');
  await call(A, 'PUT', `/campaigns/matches/${m2.id}/journal`, { personalRating: 0, notes: 'Avaliar depois' }, 200);
  const rated = await detail(A, m2.id);
  assert.equal(rated.personalRating, 0); assert.equal(rated.ratingDeferred, false);
  assert.ok(!(await pending(A)).includes(m2.id));
  await call(A, 'PUT', `/campaigns/matches/${m2.id}/journal`, { personalRating: 8 }, 409);
  pass('«Avaliar depois» waits in the pending ratings (also once the diary closes); zero is a rating; it is saved once');

  // 5. «Por indicar»: no minutes, filled in later; distinct from «Não sei».
  await call(A, 'POST', '/matches', match({ durationInMinutes: 30, durationMethod: 'Pending' }), 400);
  const m3 = await call(A, 'POST', '/matches', match({ durationMethod: 'Pending' }), 201);
  assert.equal(m3.durationMethod, 'Pending'); assert.equal(m3.durationInMinutes, null);
  await call(P, 'PATCH', `/matches/${m3.id}/duration`, { durationInMinutes: 40, durationMethod: 'Measured' }, 403);
  await call(A, 'PATCH', `/matches/${m3.id}/duration`, { durationInMinutes: 40, durationMethod: 'Measured' }, 204);
  const filled = await detail(A, m3.id);
  assert.equal(filled.durationMethod, 'Measured'); assert.equal(filled.durationInMinutes, 40);
  pass('«por indicar» has no minutes and is filled in later by the creator');

  // 6. Older matches and older clients: nothing invented.
  const legacy = await fixture('/legacy-match', { game: g.game.name, players: [A.id, P.id], creator: A.id, rating: 6, tags: null });
  const l = await detail(A, legacy.id);
  assert.deepEqual(l.expansions, []); assert.equal(l.ratingDeferred, false); assert.equal(l.durationMethod, null); assert.equal(l.personalRating, 6);
  const oldClient = await call(A, 'POST', '/matches', match(), 201); // the request of today's app: no new fields
  assert.deepEqual(oldClient.expansions, []); assert.equal(oldClient.ratingDeferred, false); assert.equal(oldClient.durationMethod, null);
  pass('older matches and the current app read and write as before: no expansions, no deferral, no duration method invented');

  // 7. Deleting a match removes its expansions with it; the games stay.
  const m4 = await call(A, 'POST', '/matches', match({ expansionIds: [g.first] }), 201);
  await call(A, 'DELETE', `/matches/${m4.id}`, null, 204);
  await call(A, 'PATCH', `/matches/${m4.id}/expansions`, { expansionIds: [g.first] }, 404);
  const m5 = await call(A, 'POST', '/matches', match({ expansionIds: [g.first] }), 201);
  assert.deepEqual(m5.expansions.map(e => e.id), [g.first], 'the expansion game is still there');
  pass('deleting a match takes its expansion links with it and keeps the games');
}).catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
