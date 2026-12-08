import {delivery} from './physical-interval-fixture.mjs';
import test from 'node:test';
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import {browserAvailable,withBrowserPage} from './browser-page.mjs';

const page=(await readFile(new URL('../src/index.html',import.meta.url),'utf8')).replace('<script type="module" src="/app.js"></script>','');
async function fixture(work){
 await withBrowserPage(page,async evaluate=>{
  await evaluate(`(async()=>{
   const {setupDashboard}=await import('/dashboard-view.js');
   document.getElementById('dashboard-page').hidden=false;
   window.state={version:'one',layout:{version:1,arrangement:'board',widgets:[{id:'first',kind:'power_tools',config:{items:['power']},board:{x:0,y:0,w:6,h:5},morning:{section:'weather_events',order:0}}]}};
   window.calls=[];window.errors=[];window.handler=async(path,body)=>{calls.push({path,body});return structuredClone(state);};
   window.last=Promise.resolve();window.readOnly=false;
   window.dashboard=setupDashboard({api:(...args)=>handler(...args),act:work=>(last=work().catch(e=>errors.push(e.message)).finally(()=>dashboard.sync())),busy:()=>false,historical:()=>readOnly,
    market:()=>({navigation:{curves:[]},snapshotId:'snapshot',historical:false}),available:()=>true,open:()=>{},curve:()=>{}});
   await dashboard.load();
  })()`);
  await work(evaluate);
 });
}

test('an uncertain layout save retries the same command and then unlocks editing',{skip:!browserAvailable},async()=>{
 await fixture(async evaluate=>{
  await evaluate(`(async()=>{handler=async(path,body)=>{calls.push({path,body});if(calls.filter(c=>c.body).length===1)throw Error('Reply lost');return {version:'two',layout:body.layout};};document.getElementById('dashboard-morning').click();await last;})()`);
  assert.equal(await evaluate("document.getElementById('dashboard-recovery').hidden"),false);
  assert.equal(await evaluate("document.getElementById('dashboard-board').disabled"),true);
  await evaluate("(async()=>{document.getElementById('dashboard-retry').click();await last;})()");
  const writes=await evaluate('calls.filter(c=>c.body)');
  assert.deepEqual(writes[0],writes[1]);
  assert.equal(await evaluate("document.getElementById('dashboard-recovery').hidden"),true);
  assert.equal(await evaluate("document.getElementById('dashboard-morning').getAttribute('aria-pressed')"),'true');
  assert.equal(await evaluate("document.getElementById('dashboard-board').disabled"),false);
 });
});

test('a late layout read cannot replace a reset account dashboard',{skip:!browserAvailable},async()=>{
 await fixture(async evaluate=>{
  await evaluate(`(async()=>{handler=()=>new Promise(resolve=>window.finishRead=resolve);window.oldRead=dashboard.load();dashboard.reset();state.layout.widgets[0].id='second';handler=async()=>structuredClone(state);await dashboard.load();finishRead({version:'old',layout:{version:1,arrangement:'morning',widgets:[]}});await oldRead;})()`);
  assert.equal(await evaluate("document.querySelector('.dashboard-widget').dataset.widgetId"),'second');
 });
});

test('a late layout save cannot replace a reset account dashboard',{skip:!browserAvailable},async()=>{
 await fixture(async evaluate=>{
  await evaluate(`(async()=>{handler=()=>new Promise(resolve=>window.finishSave=resolve);document.getElementById('dashboard-morning').click();window.oldSave=last;dashboard.reset();state.layout.widgets[0].id='third';handler=async()=>structuredClone(state);await dashboard.load();finishSave({version:'old',layout:{version:1,arrangement:'morning',widgets:[]}});await oldSave;})()`);
  assert.equal(await evaluate("document.querySelector('.dashboard-widget')?.dataset.widgetId"),'third');
  assert.equal(await evaluate("document.getElementById('dashboard-board').getAttribute('aria-pressed')"),'true');
 });
});

test('read-only docking permits tab inspection without saving layout changes',{skip:!browserAvailable},async()=>{
 await fixture(async evaluate=>{
  await evaluate(`(async()=>{state.layout.arrangement='dock';state.layout.widgets.push({...structuredClone(state.layout.widgets[0]),id:'second'});readOnly=true;await dashboard.load();calls=[];document.querySelectorAll('.dashboard-dock .dock-tab')[1].click();})()`);
  assert.equal(await evaluate("document.querySelectorAll('.dashboard-dock .dock-tab')[1].getAttribute('aria-selected')"),'true');
  assert.equal(await evaluate('calls.length'),0);
  assert.equal(await evaluate("document.getElementById('dashboard-board').disabled"),true);
 });
});


test('trade widget timestamps refresh in the selected profile zone without rereading facts',{skip:!browserAvailable},async()=>{
 await withBrowserPage('<main></main>',async evaluate=>{
  const result=await evaluate(`(async()=>{
   const {tradesBody}=await import('/dashboard-records.js'),{refreshUserTimes}=await import('/user-time-display.js');
   let reads=0;
   const widget=tradesBody('time-test',{snapshotId:'close',navigation:{context:null},zone:'UTC'},async()=>{reads++;return {context:{contextId:'c1000000-0000-4000-8000-000000000001',effectiveOn:'2020-12-18',knownAt:'2020-12-19T00:00:00Z'},asOf:'2020-12-18T16:00:00Z',positions:[],total:0,nextOffset:null};},{open:()=>{},available:()=>true,curve:()=>{},zone:()=>'UTC'});
   document.querySelector('main').append(widget.body);await new Promise(requestAnimationFrame);
   const before=widget.body.querySelector('.fine-print').textContent;
   refreshUserTimes(document,'America/Chicago');
   const after=widget.body.querySelector('.fine-print').textContent;
   return {before,after,reads,instants:[...widget.body.querySelectorAll('time')].map(t=>t.dateTime)};
  })()`);
  assert.equal(result.reads,1);assert.deepEqual(result.instants,['2020-12-18T16:00:00Z','2020-12-19T00:00:00Z']);
  assert.notEqual(result.before,result.after);assert.match(result.after,/10:00/);assert.match(result.after,/Chicago|CST/);
 });
});


test('delivery times and later pages follow profile zone changes while facts keep domain labels',{skip:!browserAvailable},async()=>{
 await withBrowserPage('<main></main>',async evaluate=>{
  const result=await evaluate(`(async()=>{
   const {tradesBody}=await import('/dashboard-records.js'),{refreshUserTimes}=await import('/user-time-display.js');
   let zone='UTC',reads=0;
   const source=${JSON.stringify(delivery)};
   source.rows=Array.from({length:13},(_,i)=>({...source.rows[0],key:String(i)}));
   const position={tradeId:'trade',bindingId:'binding',revision:1,tradeReference:'TR-000001',bookId:'book',book:'Synthetic',instrumentType:'physical_gas',marketLabel:'Gas',deliveryFrom:'2021-01-01',deliveryTo:'2021-01-02',bookedQuantity:'1',bookedUnit:'MWh'};
   const widget=tradesBody('delivery-time',{snapshotId:'close',navigation:{context:null},zone:'UTC'},async path=>{reads++;return path==='gas/quantities/read'?{delivery:source}:{context:{contextId:'c1000000-0000-4000-8000-000000000001',effectiveOn:'2020-12-18',knownAt:'2020-12-19T00:00:00Z'},asOf:'2020-12-18T16:00:00Z',positions:[position],total:1,nextOffset:null};},{open:()=>{},available:()=>true,curve:()=>{},zone:()=>zone},'gas');
   document.querySelector('main').append(widget.body);await new Promise(requestAnimationFrame);widget.body.querySelector('tbody tr').click();await new Promise(requestAnimationFrame);
   const before=widget.body.querySelector('.dashboard-detail tbody').textContent;
   zone='America/Chicago';refreshUserTimes(document,zone);
   const after=widget.body.querySelector('.dashboard-detail tbody').textContent;
   [...widget.body.querySelectorAll('.dashboard-detail button')].find(b=>b.textContent==='Next').click();
   const next=widget.body.querySelector('.dashboard-detail tbody').textContent;
   widget.body.querySelector('.dashboard-detail tbody tr').click();const facts=widget.body.querySelector('.dashboard-detail .dashboard-facts').textContent;
   widget.body.querySelector('tbody tr').click();await new Promise(requestAnimationFrame);
   return {before,after,next,facts,reads,selected:widget.body.querySelector('.dashboard-detail tbody').textContent};
  })()`);
  assert.notEqual(result.before,result.after);assert.match(result.after,/6:00 PM/);assert.match(result.next,/6:00 PM/);assert.match(result.selected,/6:00 PM/);
  assert.match(result.facts,/Deliver/);assert.equal(result.reads,3);
 });
});
