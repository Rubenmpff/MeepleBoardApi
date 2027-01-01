// DeviceTests only: phase 3–4 BGG community data against real SQL (test API, port 5099), read only.
//   node tools/DeviceTestApi/verify-bgg-community.cjs
// Needs the local BGG sample (.device-tests/bgg-sample-*.xml, fetch-bgg-sample.sh): the DeviceTests start applies it
// to Wingspan with the API's own reader. Fresh person (disposable.cjs) owning Wingspan; removed at the end.
// Never prints credentials or tokens.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does (see docs/testes-macos-docker.md).
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { run } = require('./disposable.cjs');
const base = 'http://127.0.0.1:5099';
const samples = path.join(__dirname, '..', '..', '.device-tests');
if (!fs.existsSync(samples) || !fs.readdirSync(samples).some(f => /^bgg-sample-.*\.xml$/.test(f))) {
  console.log('SKIP no BGG sample in .device-tests: run fetch-bgg-sample.sh first'); process.exit(0);
}
run({ label: 'bggcommunity', people: [{ role: 'participante', library: [{ game: 'Wingspan', status: 'Owned' }] }] }, async world => {
  const call = async (u, route) => { const r = await fetch(base + '/MeepleBoard' + route, { headers: { Authorization: `Bearer ${u.token}` } }); const t = await r.text(); return { status: r.status, data: t ? JSON.parse(t) : null }; };
  const pass = name => console.log('PASS ' + name);
  const viewer = await world.login('participante');
  const find = async name => (await call(viewer, '/game/search?name=' + encodeURIComponent(name))).data;

  const wingspan = (await call(viewer, `/game/${(await find('Wingspan')).id}`)).data;
  assert.deepEqual([wingspan.bestPlayers, wingspan.recommendedPlayers], [['3'], ['1', '2', '3', '4']], 'same as BGG: «Best with 3», «Recommended with 1–4»');
  assert.ok(wingspan.playerPollVotes >= 10, 'poll votes');
  assert.ok(wingspan.playerVotes.length >= 5 && wingspan.playerVotes.some(v => v.players.endsWith('+')), 'raw rows, «N+» kept');
  const three = wingspan.playerVotes.find(v => v.players === '3');
  assert.ok(three.best > three.recommended && three.best > three.notRecommended, '3: Best wins');
  assert.ok(wingspan.categories.includes('Animals') && wingspan.mechanics.includes('Hand Management'), 'original English names');
  assert.ok(wingspan.designers.length >= 1 && wingspan.publishers.length >= 1, 'designers and publishers');
  assert.ok(!('bggLinks' in wingspan) && !('bggOtherPolls' in wingspan), 'internal data not sent');
  pass('game page data: conclusions, raw votes and BGG terms for Wingspan');

  const solo = (await call(viewer, `/game/${(await find('Meeple Teste Solo')).id}`)).data;
  assert.deepEqual([solo.playerPollVotes, solo.bestPlayers, solo.recommendedPlayers, solo.categories, solo.playerVotes], [null, [], [], [], []]);
  pass('a game never read from BGG has no community data (null votes, empty lists): nothing invented');

  const library = (await call(viewer, `/users/${viewer.id}/games`)).data;
  const entry = (library.items ?? library).find(e => e.gameId === wingspan.id);
  assert.ok(entry, 'Wingspan in the library');
  assert.deepEqual([entry.bestPlayers, entry.recommendedPlayers, entry.playerPollVotes], [['3'], ['1', '2', '3', '4'], wingspan.playerPollVotes]);
  assert.ok(entry.categories.includes('Animals') && entry.mechanics.includes('Hand Management'));
  assert.ok('averageWeight' in entry, 'the weight now reaches the library (the weight filter and the chooser need it)');
  pass('library entry: weight field, conclusions, categories and mechanics');
}).catch(error => { console.error('FAIL', error.message); process.exit(1); });
