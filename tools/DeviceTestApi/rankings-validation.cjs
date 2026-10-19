// Separate disposable people for browser previews or a later native walkthrough. Importing performs no work.
if(require.main!==module)return;
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict'),cp=require('node:child_process');
const {run,keep,remove}=require('./disposable.cjs');
const root=path.resolve(__dirname,'../..'),app=path.resolve(root,'../MeepleBoardApp'),base='http://127.0.0.1:5099';
const manual=path.join(root,'.device-tests/rankings-validation.json');
const spec={label:'rankings',people:[{role:'a'},{role:'b'},{role:'c'},{role:'d'},{role:'alheio'}],friends:[['a','b'],['a','c'],['b','d']]};
async function call(token,method,route,body){const r=await fetch(base+route,{method,headers:{...(token?{Authorization:`Bearer ${token}`}:{ } ),...(body!==undefined?{'Content-Type':'application/json'}:{})},body:body!==undefined?JSON.stringify(body):undefined});assert.ok(r.ok,`${method} ${route}: ${r.status}`);const text=await r.text();return text?JSON.parse(text):null}
async function seed(people,login){
 const fixture=await call(null,'POST','/device-test/disposable/rankings-world',Object.values(people).map(p=>p.id));
 const auth=Object.fromEntries(await Promise.all(Object.keys(people).map(async role=>[role,await login(role)])));
 const api=(role,method,route,body)=>call(auth[role].token,method,'/MeepleBoard/friend-rankings'+route,body);
 for(const [role,visibility] of [['a','Private'],['b','Friends'],['c','Friends'],['d','Off']])await api(role,'PUT','/preferences',{visibility});
 await call(null,'POST','/device-test/disposable/rankings-edit',{matchId:fixture.ids.friendLoss,kind:'result',value:'Win'});
 for(const [role,keys] of [['a',['win','loss','solo','coop','old']],['b',['win','loss','draw','unknown','coop','legacy','old']],['c',['friendWin','friendLoss']]]){
  const items=[];for(const key of keys){const r=await api(role,'GET',`/matches/${fixture.ids[key]}`);items.push({matchId:r.matchId,participationRevision:r.participationRevision,resultRevision:r.resultRevision,confirmParticipation:true,confirmResult:r.ownOutcome!=='Undefined'})}
  await api(role,'POST','/confirmations',{items});
 }
 const game=await call(auth.a.token,'GET','/MeepleBoard/game/'+fixture.gameId);
 for(const role of Object.keys(people))await call(auth[role].token,'POST',`/MeepleBoard/users/${people[role].id}/games`,{gameId:fixture.gameId,gameName:game.name,status:1});
 return {fixture:{...fixture,gameName:game.name},api};
}
async function preview(worldwide=false){await run(spec,async world=>{
 const {fixture,api}=await seed(world.people,role=>world.login(role));
 if(worldwide){for(const role of ['a','b','c','d'])await api(role,'PUT','/preferences',{visibility:'Public',consentVersion:'public-v1'});const items=[];for(const key of ['friendWin','friendLoss']){const r=await api('d','GET',`/matches/${fixture.ids[key]}`);items.push({matchId:r.matchId,participationRevision:r.participationRevision,resultRevision:r.resultRevision,confirmParticipation:true,confirmResult:true})}await api('d','POST','/confirmations',{items});}
 const output=worldwide?'mundial-rankings':'amigos-rankings';
 const stamp='rankings-visual-'+Date.now(),credentials=path.join(root,'.device-tests',stamp+'.json'),scenarios=path.join(root,'.device-tests',stamp+'-scenes.json');
 const data=Object.entries(world.people).map(([Role,p])=>({Role,Id:p.id,Email:p.email,Password:p.password,Ids:{...fixture.ids,gameId:fixture.gameId,gameName:fixture.gameName}}));
 fs.writeFileSync(credentials,JSON.stringify(data),{mode:0o600});
 const source=JSON.parse(fs.readFileSync(path.join(app,`tools/visual-preview/scenarios/${output}.json`),'utf8'));const summaries=[];
 const only=process.argv.find(a=>a.startsWith('--only='))?.slice(7).split(',');
 const priorFile=path.join(app,`tools/visual-preview/out/${output}/summary.json`);
 const prior=only&&fs.existsSync(priorFile)?JSON.parse(fs.readFileSync(priorFile,'utf8')):[];
 try{for(const stage of worldwide?['default','private','blocked','empty']:['default','contested','empty','off']){
   const screens=source.screens.filter(s=>(s.fixtureStage||'default')===stage&&(!only||only.includes(s.id)));if(!screens.length)continue;
   if(stage==='private')await api('a','PUT','/preferences',{visibility:'Private'});
   if(stage==='blocked'){await api('a','PUT','/preferences',{visibility:'Public',consentVersion:'public-v1'});await call((await world.login('a')).token,'POST',`/MeepleBoard/community/blocks/${world.people.b.id}`)}
   if(worldwide&&stage==='empty'){for(const role of ['a','b','c','d'])await api(role,'PUT','/preferences',{visibility:'Private'})}
   if(stage==='contested'){const r=await api('a','GET',`/matches/${fixture.ids.coop}`);await api('a','POST',`/matches/${fixture.ids.coop}/contests`,{resultRevision:r.resultRevision,reason:'Result',detail:'Rever o resultado da equipa.'})}
   if(stage==='empty'){await api('b','PUT','/preferences',{visibility:'Private'});await api('c','PUT','/preferences',{visibility:'Off'})}
   if(stage==='off')await api('a','PUT','/preferences',{visibility:'Off'});
   fs.writeFileSync(scenarios,JSON.stringify({...source,screens}),{mode:0o600});
   cp.execFileSync(process.execPath,[path.join(app,'tools/visual-preview/run.mjs'),scenarios,'--accounts-file',path.basename(credentials)],{cwd:app,stdio:'inherit'});
   const summary=JSON.parse(fs.readFileSync(path.join(app,`tools/visual-preview/out/${output}/summary.json`),'utf8'));assert.equal(summary.length,screens.length,'every requested screen captured');summaries.push(...summary);
  }
  const file=path.join(app,`tools/visual-preview/out/${output}/summary.json`);
  const previous=prior;
  const combined=[...previous.filter(s=>!summaries.some(n=>n.id===s.id)),...summaries].sort((a,b)=>a.id.localeCompare(b.id));
  fs.writeFileSync(file,JSON.stringify(combined,null,2)+'\n');
  const errors=summaries.filter(s=>s.issues.length);assert.deepEqual(errors,[],JSON.stringify(errors));
  console.log(`PASS ${summaries.length} real-screen WebKit previews, no layout errors, undersized controls or blocked writes.`);
 }finally{for(const file of [credentials,scenarios])if(fs.existsSync(file))fs.unlinkSync(file)}
})}
async function setup(){if(fs.existsSync(manual)){console.log('Prepared rankings people already exist; preserved. Private details: .device-tests/rankings-validation.json');return}
 const made=await keep(spec);try{const {fixture}=await seed(made.people,async role=>{const p=made.people[role];return {token:(await call(null,'POST','/MeepleBoard/auth/login',{email:p.email,password:p.password,deviceInfo:'rankings-manual'})).token}});
 fs.writeFileSync(manual,JSON.stringify({...made,...fixture},null,2),{mode:0o600});console.log('Prepared separate rankings people. Credentials and match IDs: .device-tests/rankings-validation.json (private; not printed).');
 }catch(e){await remove(Object.values(made.people).map(p=>p.id));throw e}}
async function teardown(){if(!fs.existsSync(manual))return;const data=JSON.parse(fs.readFileSync(manual,'utf8'));assert.ok(Object.values(data.people).every(p=>p.email.startsWith('desc-rankings-')));await remove(Object.values(data.people).map(p=>p.id));fs.unlinkSync(manual);console.log('Removed only the prepared disposable rankings people.')}
(async()=>{assert.deepEqual(await (await fetch(base+'/device-test/health')).json(),{environment:'DeviceTests',database:'MeepleBoard_DeviceTests',externalDelivery:false});const mode=process.argv[2];if(mode==='preview-world')await preview(true);else if(mode==='preview')await preview();else if(mode==='setup')await setup();else if(mode==='teardown')await teardown();else throw new Error('Usage: rankings-validation.cjs preview|preview-world|setup|teardown')})().catch(e=>{console.error(e.message);process.exitCode=1});
