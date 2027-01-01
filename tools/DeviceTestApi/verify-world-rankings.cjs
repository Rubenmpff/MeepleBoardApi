// Real endpoints and SQL fixtures, exclusively disposable people labelled rankings.
if(require.main!==module)return;
const assert=require('node:assert/strict');const {run}=require('./disposable.cjs');
const host='http://127.0.0.1:5099',base='/MeepleBoard',prefix='/friend-rankings';let count=0;
const pass=s=>{count++;console.log('PASS '+s)};
async function request(token,method,path,body,status=200){const r=await fetch(host+path,{method,headers:{...(token?{Authorization:`Bearer ${token}`} :{}),...(body===undefined?{}:{'Content-Type':'application/json'})},body:body===undefined?undefined:JSON.stringify(body)});const text=await r.text();assert.equal(r.status,status,`${method} ${path.split('?')[0]} → ${r.status}: ${text.slice(0,300)}`);return text&&r.headers.get('content-type')?.includes('json')?JSON.parse(text):null}
run({label:'rankings',people:[{role:'a'},{role:'b'},{role:'c'},{role:'d',privacy:'Private'},{role:'admin',admin:true}],friends:[['a','b'],['a','c']],pending:[['a','d']]},async world=>{
 const [a,b,c,d,admin]=await Promise.all(['a','b','c','d','admin'].map(x=>world.login(x)));const people=[a,b,c,d,admin].map(x=>x.id);
 const fx=(path,body)=>request(null,'POST','/device-test/disposable'+path,body);
 const call=(u,m,p,body,status)=>request(u?.token,m,base+p,body,status);
 const api=(u,m,p,body,status)=>call(u,m,prefix+p,body,status);
 const f=await fx('/rankings-world',people);
 const profileBefore=await call(a,'GET',`/friendships/profile/${d.id}`);
 const pref=(u,v,version='public-v1')=>api(u,'PUT','/preferences',{visibility:v,...(v==='Public'?{consentVersion:version}:{})});
 const list=(u,scope='world',metric='matches',extra='',status=200)=>api(u,'GET',`/games/${f.gameId}?scope=${scope}&metric=${metric}&period=all&timeZone=UTC${extra}`,undefined,status);
 const confirm=async(u,keys)=>{const reviews=await Promise.all(keys.map(k=>api(u,'GET',`/matches/${f.ids[k]}`)));await api(u,'POST','/confirmations',{items:reviews.map(r=>({matchId:r.matchId,participationRevision:r.participationRevision,resultRevision:r.resultRevision,confirmParticipation:true,confirmResult:r.ownOutcome!=='Undefined'}))})};
 for(const u of [a,b,c,d])assert.equal((await api(u,'GET','/preferences')).visibility,'Off');
 assert.equal((await list(a,'friends')).myRow,null);
 assert.equal((await list(a)).myRow,null);await list(null,'world','matches','',401);
 await api(a,'PUT','/preferences',{visibility:'Public'},400);await api(a,'PUT','/preferences',{visibility:'Public',consentVersion:'old'},400);
 await pref(a,'Private');await pref(b,'Public');await pref(c,'Friends');await pref(d,'Public');
 assert.equal((await list(a)).items.length,0,'opt-in never confirms old participation');
 const keys=['win','loss','draw','unknown','solo','coop','legacy','old'];await confirm(a,keys);await confirm(b,keys.filter(k=>k!=='solo'));await confirm(c,['friendWin','friendLoss']);await confirm(d,['friendWin','friendLoss']);
 let r=await list(a);assert.deepEqual(r.items.map(x=>x.userId).sort(),[b.id,d.id].sort());assert.equal(r.myRow.matches,8);assert.equal(r.myRow.position,null);assert.equal(r.total,null);assert.equal(r.scope,'world');
 let audit=await fx('/rankings-audit',people);const journals=JSON.stringify(audit.journals);const cons=audit.preferences.find(x=>x.userId===b.id);assert.ok(cons.publicConsentAt);assert.equal(cons.publicConsentVersion,'public-v1');
 pass('Off unchanged, no automatic historical declarations; explicit consent required and recorded; only public people visible to strangers; private own summary has no world position');
 assert.ok((await list(a,'friends')).items.some(x=>x.userId===b.id),'Public is visible to accepted friends');assert.ok(!(await list(a,'friends')).items.some(x=>x.userId===d.id),'pending friendship does not include Public strangers among friends');
 await pref(c,'Public');const x=await list(a),y=await list(b);for(const row of x.items)assert.equal(row.position,y.items.find(z=>z.userId===row.userId).position);
 const wins=await list(a,'world','wins');assert.ok(wins.items.every(x=>x.wins===1));assert.ok(wins.items.every(x=>x.position===1));assert.equal(wins.items.find(x=>x.userId===b.id).matches,5);assert.equal(wins.items.find(x=>x.userId===b.id).results,4);
 const allowed=['userId','name','matches','results','wins','position','isMe'].sort();for(const row of x.items)assert.deepEqual(Object.keys(row).sort(),allowed);assert.doesNotMatch(JSON.stringify(x),/PRIVATE RANKING|"email"|"matchId"|"profilePictureUrl"|"photoUrls"|"journal"/i);
 await api(admin,'GET',`/matches/${f.ids.win}`,undefined,403);await api(admin,'POST',`/matches/${f.ids.win}/contests`,{resultRevision:1,reason:'Result'},403);
 assert.deepEqual(await call(a,'GET',`/friendships/profile/${d.id}`),profileBefore,'public ranking consent never expands existing profile permissions');
 await call(a,'GET',`/users/${d.id}/games`,undefined,403);await call(a,'GET',`/users/${d.id}`,undefined,403);await call(a,'GET',`/friendships/${d.id}/matches`,undefined,403);
 pass('Public included among accepted friends only; stable global ranks and ties across observers; competitive wins separated from quantity; minimal projection and no private match/contest access for strangers');
 let first=await list(a,'world','matches','&limit=1');assert.equal(first.items.length,1);assert.ok(first.nextCursor);assert.equal(first.total,null);
 const gathered=[...first.items];let cursor=first.nextCursor;while(cursor){const next=await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(cursor));gathered.push(...next.items);cursor=next.nextCursor;}assert.equal(gathered.length,3);assert.equal(new Set(gathered.map(x=>x.userId)).size,3);
 await list(b,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor),409);await list(a,'world','wins','&limit=1&cursor='+encodeURIComponent(first.nextCursor),409);await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor.slice(0,-3)+'abc'),409);await list(a,'world','matches','&offset=1',400);
 pass('encrypted actor/filter-bound cursors paginate without duplicates or global counts; tampering and arbitrary world offsets denied');
 await fx('/rankings-edit',{matchId:f.ids.old,kind:'date-exact',value:new Date(Date.UTC(new Date().getUTCFullYear(),0,1,0,30)).toISOString()});await confirm(a,['old']);await confirm(b,['old']);
 const year=(zone)=>api(a,'GET',`/games/${f.gameId}?scope=world&metric=matches&period=year&timeZone=${encodeURIComponent(zone)}`);
 const utc=await year('UTC'),west=await year('America/Los_Angeles');assert.deepEqual(utc.items,west.items);// The fixture's matches are 3 days old: early in January they are last year's and only 'old' (1 January) counts.
 const utcYear=t=>new Date(t).getUTCFullYear();assert.equal(utc.items.find(x=>x.userId===b.id).matches,utcYear(Date.now()-3*864e5)===utcYear(Date.now())?7:1);assert.equal(west.timeZone,'UTC');
 pass('world calendar uses UTC across observers: a January 1 boundary match cannot change totals or position with the viewer timezone');
 const globalBefore=await list(c);await call(a,'POST',`/community/blocks/${b.id}`,undefined,204);r=await list(a);assert.ok(!r.items.some(x=>x.userId===b.id));assert.doesNotMatch(JSON.stringify(r),new RegExp(b.id));for(const row of r.items)assert.equal(row.position,globalBefore.items.find(x=>x.userId===row.userId).position);
 let hiddenPage=await list(a,'world','matches','&limit=1'),hiddenRows=[];while(true){assert.ok(hiddenPage.items.length>0);hiddenRows.push(...hiddenPage.items);if(!hiddenPage.nextCursor)break;hiddenPage=await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(hiddenPage.nextCursor));}assert.ok(!hiddenRows.some(x=>x.userId===b.id));assert.equal(hiddenRows.length,2);
 await pref(a,'Public');assert.ok(!(await list(b)).items.some(x=>x.userId===a.id));assert.equal((await list(a)).myRow.position,1);assert.ok((await list(a)).items.every(x=>x.position!==2));
 await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor),409);
 await call(a,'DELETE',`/community/blocks/${b.id}`,undefined,204);
 first=await list(a,'world','matches','&limit=1');await pref(b,'Friends');await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor),409);assert.ok(!(await list(a)).items.some(x=>x.userId===b.id));assert.ok(!(await list(a,'friends')).items.some(x=>x.userId===b.id),'unblock does not reaccept removed friendship');await pref(b,'Public');
 first=await list(a,'world','matches','&limit=1');await pref(a,'Private');await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor),409);assert.equal((await list(a)).myRow.position,null);
 pass('both block directions omit identity/totals while preserving global positions and gaps; block and visibility changes invalidate continuation; private own summary stays unranked');
 // No accepted friendship between c and d, but both participated in friendWin.
 const cr=await api(c,'GET',`/matches/${f.ids.friendWin}`);const contest=await api(d,'POST',`/matches/${f.ids.friendWin}/contests`,{resultRevision:cr.resultRevision,reason:'Result'});
 assert.equal((await list(a,'world','matches')).items.find(x=>x.userId===c.id).matches,2);assert.equal((await list(a,'world','wins')).items.find(x=>x.userId===c.id).wins,0);
 await api(c,'POST',`/contests/${contest.id}/close`,{resultRevision:cr.resultRevision+1,action:'Withdraw'},403);
 const current=await api(d,'GET',`/matches/${f.ids.friendWin}`);await api(d,'POST',`/contests/${contest.id}/close`,{resultRevision:current.resultRevision,action:'Withdraw'});await confirm(c,['friendWin']);await confirm(d,['friendWin']);
 pass('non-friend participant can contest privately; participation remains, wins excluded until explicit closure and renewed individual declaration; outsider cannot withdraw');
 // A concurrent revocation may serialize before or after a page. A subsequent read must never use its old cursor.
 first=await list(a,'world','matches','&limit=1');const rr=await Promise.allSettled([list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor)),pref(c,'Private')]);assert.equal(rr[1].status,'fulfilled');if(rr[0].status==='rejected')assert.match(String(rr[0].reason),/409/);
 await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor),409);assert.ok(!(await list(a)).items.some(x=>x.userId===c.id));await pref(c,'Public');
 first=await list(a,'world','matches','&limit=1');await call(admin,'POST',`/admin/moderation/people/${c.id}/suspend`,{days:7,reason:'Synthetic public ranking'},204);await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor),409);assert.ok(!(await list(a)).items.some(x=>x.userId===c.id));
 first=await list(a,'world','matches','&limit=1');
 await call(d,'DELETE','/users/me',{password:world.people.d.password},204);await list(a,'world','matches','&limit=1&cursor='+encodeURIComponent(first.nextCursor),409);assert.ok(!(await list(a)).items.some(x=>x.userId===d.id));assert.equal(JSON.stringify((await fx('/rankings-audit',people)).journals),journals);
 await list(a,'invalid','matches','',400);await pref(a,'Off');assert.equal((await list(a)).myRow,null);
 pass('concurrent page/revocation serializes safely; old cursors rejected afterwards; suspended/deleted people excluded; journals preserved; invalid scope rejected');
 const statuses=await Promise.all(Array.from({length:125},async()=>{const response=await fetch(host+base+prefix+`/games/${f.gameId}?scope=world`,{headers:{Authorization:`Bearer ${a.token}`}});await response.arrayBuffer();return response.status}));assert.ok(statuses.every(x=>x===200||x===429));assert.ok(statuses.includes(429));await list(b,'world','matches');await list(a,'friends');await api(a,'GET','/preferences');
 pass('world query frequency is bounded per authenticated person; excess requests return 429 without affecting another viewer, Friends or preference reads');
 console.log(`Completed ${count} world ranking HTTP/SQL groups.`);
}).catch(e=>{console.error(e.stack||e);process.exitCode=1});
