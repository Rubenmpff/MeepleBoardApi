// DeviceTests only: removing and leaving a session, and correcting the players and result of a saved match, against
// real SQL. Fresh people for this run (disposable.cjs: autor friends with participante, alheio and membro), removed at
// the end, also on failure. Never the iPhone accounts. No external calls.
//   node tools/DeviceTestApi/verify-session-match-players.cjs
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does (see docs/testes-macos-docker.md).
const assert = require('node:assert/strict');
const { run, quartet } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';
async function send(method, route, token, body, expected = 200) {
  const r = await fetch(base + route, { method, headers: { ...(token ? { Authorization: 'Bearer ' + token } : {}), ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) }, body: body !== undefined ? JSON.stringify(body) : undefined });
  const text = await r.text();
  const ok = Array.isArray(expected) ? expected.includes(r.status) : r.status === expected;
  assert.ok(ok, method + ' ' + route.replace(/[0-9a-f-]{36}/g, '…') + ' HTTP ' + r.status + ', expected ' + expected + ' (' + text.slice(0, 160) + ')');
  if (!text) return null;
  try { return JSON.parse(text); } catch { return text; }
}
const status = p => (typeof p.status === 'number' ? ['Pending', 'Accepted', 'Declined', 'Left', 'Removed'][p.status] : p.status);

run({ label: 'sessionplayers', ...quartet() }, async world => {
  const logins = await Promise.all(['autor', 'participante', 'alheio', 'membro'].map(r => world.login(r)));
  const [A, P, H, M] = logins.map(l => l.token);
  const [author, peer, outsider, member] = logins.map(l => l.id);
  const S = '/MeepleBoard/session/';

  // Sessions: a scheduled session with three guests.
  const later = new Date(Date.now() + 3 * 3600e3).toISOString();
  const s1 = await send('POST', '/MeepleBoard/session', A, { name: 'Sair e retirar ' + Date.now(), location: 'Mesa de testes', scheduledStartDate: later, playerIds: [peer, outsider, member] }, 201);
  await send('POST', S + s1.id + '/invites/respond', P, { accept: true });
  await send('POST', S + s1.id + '/invites/respond', M, { accept: true });
  await send('DELETE', S + s1.id + '/players/' + outsider, P, undefined, 403);
  await send('DELETE', S + s1.id + '/players/' + author, A, undefined, [400, 409]);
  await send('DELETE', S + s1.id + '/players/' + outsider, A, undefined, 204);
  await send('POST', S + s1.id + '/invites/respond', H, { accept: true }, [403, 409]);
  console.log('PASS organizer removes a pending invitation; nobody else can; the organizer is never removed; the removed person cannot answer');
  await send('POST', S + s1.id + '/leave', A, undefined, 409);
  await send('POST', S + s1.id + '/leave', P, undefined, 204);
  await send('POST', S + s1.id + '/leave', P, undefined, [403, 409]);
  let read = await send('GET', S + s1.id, A);
  // SESS-COMPAT01: whoever left or was removed comes apart, in formerPlayers; players keeps only statuses 0-2.
  assert.ok(read.players.every(p => [0, 1, 2].includes(p.status)), 'players carry only the statuses an older app knows');
  assert.deepEqual(Object.fromEntries([...read.players, ...(read.formerPlayers ?? [])].map(p => [p.userId, status(p)])), { [author]: 'Accepted', [peer]: 'Left', [outsider]: 'Removed', [member]: 'Accepted' });
  await send('GET', S + s1.id, P);
  console.log('PASS a guest leaves (once); the organizer cannot; who left keeps reading the session as history');
  await send('POST', S + s1.id + '/players', A, { userId: peer });
  read = await send('GET', S + s1.id, A);
  assert.equal(status(read.players.find(p => p.userId === peer)), 'Pending');
  console.log('PASS who left can be invited again (pending)');

  // A running session with one accepted guest: the organizer cannot remove them; their leaving ends the session.
  const s2 = await send('POST', '/MeepleBoard/session', A, { name: 'Último convidado ' + Date.now(), location: 'Mesa de testes', scheduledStartDate: new Date().toISOString(), playerIds: [member] }, 201);
  await send('POST', S + s2.id + '/invites/respond', M, { accept: true });
  assert.equal((await send('GET', S + s2.id, A)).status, 'Active');
  await send('DELETE', S + s2.id + '/players/' + member, A, undefined, 409);
  await send('POST', S + s2.id + '/leave', M, undefined, 204);
  assert.equal((await send('GET', S + s2.id, A)).status, 'Closed');
  console.log('PASS a running session keeps its last guest; when that guest leaves, it ends');

  // Matches: correcting players and result at once, by whoever registered only.
  const game = (await send('GET', '/MeepleBoard/game/suggestions?query=Meeple%20Teste%20Competitivo', A))[0];
  const match = await send('POST', '/MeepleBoard/matches', A, { gameId: game.id, gameName: game.name, matchDate: new Date().toISOString(), isSoloGame: false,
    gameMode: 'COMPETITIVE', result: 'Win', resultPlayerIds: [peer], playerIds: [author, peer], scoresEnabled: true,
    playerScores: [{ userId: author, score: 10 }, { userId: peer, score: 20 }], personalRating: 7 }, 201);
  const M_ = '/MeepleBoard/matches/' + match.id;
  const correction = { playerIds: [author, member], gameMode: 'COMPETITIVE', result: 'Win', resultPlayerIds: [member], sharedVictoryAllowed: false, scoresEnabled: true,
    playerScores: [{ userId: author, score: 12 }, { userId: member, score: 15 }] };
  await send('PUT', M_ + '/players', P, correction, 403);
  await send('PUT', M_ + '/players', A, { ...correction, playerIds: [member, peer], resultPlayerIds: [member] }, [400, 409]);
  await send('PUT', M_ + '/players', A, { ...correction, resultPlayerIds: [peer] }, [400, 409]);
  const three = await send('PUT', M_ + '/players', A, { ...correction, playerIds: [author, outsider, member], playerScores: [...correction.playerScores, { userId: outsider, score: 3 }] });
  assert.ok(three.players.some(p => p.userId === outsider), 'a friend of whoever registered may join');
  const fixed = await send('PUT', M_ + '/players', A, correction);
  assert.deepEqual(fixed.players.map(p => p.userId).sort(), [author, member].sort());
  const detail = await send('GET', M_, A);
  const byId = Object.fromEntries(detail.players.map(p => [p.userId, p]));
  assert.equal(byId[member].outcome, 'Win'); assert.equal(byId[author].outcome, 'Loss');
  assert.equal(byId[member].score, 15); assert.equal(byId[author].score, 12);
  await send('GET', M_, P, undefined, [403, 404]);
  await send('GET', M_, M);
  console.log('PASS whoever registered corrects players and result atomically; refused for others, without the author or with a result for someone absent; the removed player no longer reads it');

  // Legacy single-player routes keep the result valid and never remove the author.
  const refusal = await send('DELETE', M_ + '/players/' + author, A, undefined, 409);
  assert.match(String(refusal), /Quem registou a partida não pode ser removido/);
  console.log('PASS the single-player routes never remove whoever registered');
});
