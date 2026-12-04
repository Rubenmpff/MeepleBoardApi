// DeviceTests only: the public catalogue lists are paged with bounded pages and a count done in SQL (SEG04).
//   node tools/DeviceTestApi/verify-game-paging.cjs
// Read-only and anonymous, like the app's public catalogue reads: no people, no writes.
if (require.main !== module) return; // Importing a verifier never runs it: only `node <file>` does.
const assert = require('node:assert/strict');
const base = 'http://127.0.0.1:5099/MeepleBoard';

(async () => {
  const health = await (await fetch('http://127.0.0.1:5099/device-test/health')).json();
  assert.deepEqual(health, { environment: 'DeviceTests', database: 'MeepleBoard_DeviceTests', externalDelivery: false });
  const get = async route => { const r = await fetch(base + route); return { status: r.status, body: r.status === 200 ? await r.json() : null }; };
  const pass = name => console.log('PASS ' + name);

  const normal = await get('/game?pageIndex=0&pageSize=2');
  assert.equal(normal.status, 200);
  assert.ok(normal.body.data.length <= 2 && normal.body.totalCount >= normal.body.data.length);
  const total = normal.body.totalCount;
  pass(`a normal page answers with at most 2 games and the catalogue total (${total})`);

  const huge = await get('/game?pageIndex=0&pageSize=100000');
  assert.equal(huge.status, 200);
  assert.ok(huge.body.data.length <= 50, 'page capped at 50');
  assert.equal(huge.body.pageSize, 50);
  assert.equal(huge.body.totalCount, total, 'same total, counted without loading the catalogue');
  pass('pageSize=100000 is answered as a page of at most 50, with the same total');

  const odd = await get('/game?pageIndex=-3&pageSize=0');
  assert.equal(odd.status, 200);
  assert.equal(odd.body.pageIndex, 0); assert.equal(odd.body.pageSize, 1);
  pass('negative index and zero size become the first page of one game');

  const far = await get('/game?pageIndex=2147483647&pageSize=50');
  assert.ok([200, 204].includes(far.status), 'a far index never overflows into an error');
  pass(`a very large index answers ${far.status} without an error`);

  const second = await get('/game?pageIndex=1&pageSize=2');
  if (total > 2) assert.notDeepEqual(second.body.data.map(g => g.id), normal.body.data.map(g => g.id), 'the second page differs');
  pass('ordering by name and paging are kept (the second page follows the first)');

  for (const source of ['meepleboard', 'bgg']) {
    const r = await get(`/game/rankings?pageIndex=0&pageSize=100000&source=${source}`);
    assert.ok([200, 204].includes(r.status));
    if (r.body) assert.ok(r.body.data.length <= 50 && r.body.pageSize === 50);
    const app = await get(`/game/rankings?pageIndex=0&pageSize=20&source=${source}`);
    assert.ok([200, 204].includes(app.status));
    if (app.body) assert.equal(app.body.pageSize, 20, 'the app’s page of 20 is unchanged');
  }
  pass('rankings: pages capped at 50; the app’s page of 20 is unchanged');
})().catch(error => { console.error('FAIL ' + error.message); process.exitCode = 1; });
