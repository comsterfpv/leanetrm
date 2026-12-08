import test from 'node:test';
import assert from 'node:assert/strict';
import {browserAvailable,browserTestTimeout,withBrowserPage} from './browser-page.mjs';
import {fxPathChoices} from '../dist/fx-trade-view.js';
import {positionRows} from '../dist/desk-model.js';

const browser={skip:!browserAvailable,timeout:browserTestTimeout};
const refRev={catalogId:'10000000-0000-4000-8000-000000000001',revisionId:'10000000-0000-4000-8000-000000000002'};

test('fxPathChoices enumerates direct, inverse and 2-leg cross paths explicitly',()=>{
 const labels=new Map([['eur','EUR'],['usd','USD'],['cad','CAD']]);
 const pairs=[{baseCurrency:'eur',quoteCurrency:'usd'},{baseCurrency:'usd',quoteCurrency:'cad'}];
 const direct=fxPathChoices(pairs,'eur','usd',labels);
 assert.equal(direct.length,1);
 assert.equal(direct[0].label,'EUR/USD (direct)');
 assert.deepEqual(JSON.parse(direct[0].value),[{baseCurrency:'eur',quoteCurrency:'usd',inverse:false}]);

 const cross=fxPathChoices(pairs,'eur','cad',labels);
 assert.equal(cross.length,1);
 assert.equal(cross[0].label,'EUR/USD (direct) → USD/CAD (direct)');
 assert.deepEqual(JSON.parse(cross[0].value),[
  {baseCurrency:'eur',quoteCurrency:'usd',inverse:false},
  {baseCurrency:'usd',quoteCurrency:'cad',inverse:false},
 ]);
});

test('desk-model positionRows supports fx_forward and fx_swap valued and unvalued',()=>{
 const baseHolding={
  booking:{tradeDate:'2026-11-05',legalEntityId:'e1',legalEntityRevision:1,legalEntity:'Synthetic Entity',counterpartyId:'c1',counterpartyRevision:1,counterparty:'Synthetic Counterparty'},
  traderId:'t1',trader:'Trader',traderCode:'trader',memo:null,
  tradeId:'71000000-0000-4000-8000-000000000101',bindingId:'72000000-0000-4000-8000-000000000101',
  instrumentId:'73000000-0000-4000-8000-000000000101',revision:'1',
  tradeReference:'TR-000101',instrumentReference:'IN-000101',
  bookId:'b1',book:'FX Book',portfolioId:'p1',portfolio:'Main',
  instrumentType:'fx_forward',contractIdentityKind:'fx_forward',contractId:'73000000-0000-4000-8000-000000000101',
  definitionRevisionId:null,curve:'EUR/USD',projectionCurves:[],marketKey:'EUR/USD',
  marketLabel:'EUR/USD FX Forward · 2027-02-05',commodity:{code:'fx',name:'Foreign exchange'},
  deliveryFrom:'2027-02-05',deliveryTo:'2027-02-06',lots:null,quantity:'1000000',unit:'EUR',
  quantitySpecification:{revision:refRev,code:'eur'},currency:'USD',currencyReference:{revision:refRev,code:'usd'},
  priceNavigation:false,quoteMultiplier:'1',direction:'buy',executedAt:'2026-11-05T16:00:00Z',
  executionPrice:null,fixedPrice:null,mark:null,markMinusPrice:null,executionPnl:null,
  settlement:'unprocessed',measure:'fx_forward_present_value',measureLabel:'FX forward PV',
  presentValue:'25000',unavailableReason:null,
 };
 const unvaluedSwap={
  ...baseHolding,
  tradeId:'71000000-0000-4000-8000-000000000102',bindingId:'72000000-0000-4000-8000-000000000102',
  tradeReference:'TR-000102',instrumentType:'fx_swap',contractIdentityKind:'fx_swap',
  marketLabel:'EUR/USD FX Swap · 2027-02-05 / 2027-08-05',deliveryTo:'2027-08-06',
  direction:'sell',quantity:'-500000',measure:'fx_swap_present_value',measureLabel:'FX swap PV',
  presentValue:null,unavailableReason:'fx_table_not_selected',
 };
 const rows=positionRows([baseHolding,unvaluedSwap]);
 assert.equal(rows.length,2);
 assert.equal(rows[0].pill,'FX');
 assert.equal(rows[0].side,'Buy base');
 assert.equal(rows[0].delivery,'Feb 5, 2027');
 assert.equal(rows[0].value,'25000');
 assert.equal(rows[0].markNote,'FX table');
 assert.equal(rows[1].pill,'FX');
 assert.equal(rows[1].side,'Sell/Buy base');
 assert.equal(rows[1].delivery,'Feb 5, 2027 – Aug 5, 2027');
 assert.equal(rows[1].value,null);
 assert.equal(rows[1].unavailable,'No FX valuation table selected');
});

test('setupFxTradeTicket enforces explicit choices, previews FX swap, recovers D238 booking and hides UUIDs in details',browser,()=>withBrowserPage('<div id="host"></div>',async evaluate=>{
 const result=await evaluate(`(async()=>{
  const {setupFxTradeTicket}=await import('/fx-trade-view.js');
  const host=document.getElementById('host');
  const calls=[];
  let last=Promise.resolve(),unknown=true,receipt;
  const catalog={
   ownerId:'owner-fx',snapshotId:'snap-1',contextId:'ctx-1',knownAt:'2026-11-05T18:00:00Z',convention:'fx_trade_v1',
   referenceCatalogId:'10000000-0000-4000-8000-000000000001',referenceRevisionId:'10000000-0000-4000-8000-000000000002',
   currencies:[{code:'eur',displayCode:'EUR',name:'Euro'},{code:'usd',displayCode:'USD',name:'US Dollar'}],
   fxTables:[{id:'tbl-rev-1',tableId:'50000000-0000-4000-8000-000000000001',code:'fx_eod',name:'EOD FX Table',revision:1,spotDate:'2026-11-05',interpolationPolicy:'linear',extrapolationPolicy:'flat',pairs:[{baseCurrency:'eur',quoteCurrency:'usd'}]}],
   valuationPolicies:[{id:'fx_two_curve_spot_pv_v1',label:'Two-curve spot PV'},{id:'fx_observed_forward_pv_v1',label:'Observed forward PV'}],
   books:[{id:'b-1',name:'FX Hedge Book'}],
   legalEntities:[{id:'e-1',revision:2,name:'Synthetic Entity'}],
   counterparties:[{id:'c-1',revision:3,name:'Synthetic Bank'}],
   canBook:true
  };
  const api=async(path,body)=>{
   calls.push({path,body:structuredClone(body)});
   if(path==='fx/trades/catalog')return catalog;
   if(path==='fx/trades/preview')return {
    snapshotId:'snap-1',contextId:'ctx-1',knownAt:'2026-11-05T18:00:00Z',convention:'fx_trade_v1',
    instrumentKind:body.terms.instrumentKind,baseCurrency:'eur',baseCurrencyLabel:'EUR',quoteCurrency:'usd',quoteCurrencyLabel:'USD',
    valuationCurrency:'usd',valuationCurrencyLabel:'USD',valuationPolicy:body.terms.valuationPolicy,direction:body.terms.direction,
    baseNotional:body.terms.baseNotional,nearValueDate:body.terms.nearValueDate,nearRate:body.terms.nearRate,
    farValueDate:body.terms.farValueDate,farRate:body.terms.farRate,farBaseNotional:body.terms.farBaseNotional,discounting:body.terms.discounting,
    valuation:{
     measure:'fx_swap_present_value',measureLabel:'FX swap PV',valuationPolicy:body.terms.valuationPolicy,
     valuationCurrency:{code:'usd'},valuationCurrencyLabel:'USD',presentValue:'12450.5',presentValueDisplay:'12450.5',
     numericalPolicy:'exact_rational',fxTableId:'50000000-0000-4000-8000-000000000001',fxTableRevision:1,fxTableCode:'fx_eod',
     legs:[
      {slot:0,sideId:'s-0',role:'Near base leg',valueDate:'2027-02-05',currency:'eur',currencyLabel:'EUR',coefficient:'1',nativeAmount:'1000000',nativePresentValue:'995000',discountFactor:'0.995',fxFactor:'1.1',valuationCurrency:'usd',valuationCurrencyLabel:'USD',valuationContribution:'1094500'},
      {slot:1,sideId:'s-1',role:'Near quote leg',valueDate:'2027-02-05',currency:'usd',currencyLabel:'USD',coefficient:'-1.08',nativeAmount:'-1080000',nativePresentValue:'-1070000',discountFactor:'0.99074',fxFactor:'1',valuationCurrency:'usd',valuationCurrencyLabel:'USD',valuationContribution:'-1070000'},
      {slot:2,sideId:'s-2',role:'Far base leg',valueDate:'2027-08-05',currency:'eur',currencyLabel:'EUR',coefficient:'-1.5',nativeAmount:'-1500000',nativePresentValue:'-1480000',discountFactor:'0.98667',fxFactor:'1.1',valuationCurrency:'usd',valuationCurrencyLabel:'USD',valuationContribution:'-1628000'},
      {slot:3,sideId:'s-3',role:'Far quote leg',valueDate:'2027-08-05',currency:'usd',currencyLabel:'USD',coefficient:'1.65',nativeAmount:'1650000',nativePresentValue:'1615950.5',discountFactor:'0.97936',fxFactor:'1',valuationCurrency:'usd',valuationCurrencyLabel:'USD',valuationContribution:'1615950.5'},
     ]
    },
    limitations:['Valued under the explicitly selected FX table.']
   };
   if(path==='fx/trades/book'){
    receipt={operationId:body.operationId,tradeId:body.tradeId,revision:1,instrumentId:'inst-fx-1',bindingId:'bind-fx-1',tradeReference:'TR-000777',instrumentReference:'IN-000777',changed:true};
    if(unknown){unknown=false;throw Object.assign(Error('Reply unknown'),{code:'response_unknown'});}
    return receipt;
   }
   if(path==='fx/trades/status')return receipt??null;
   if(path==='fx/trades/get')return {
    tradeId:receipt.tradeId,bindingId:'bind-fx-1',instrumentId:'inst-fx-1',revision:1,
    tradeReference:'TR-000777',instrumentReference:'IN-000777',bookId:'b-1',book:'FX Hedge Book',portfolio:'Main',
    instrumentKind:'fx_swap',referenceCatalogId:catalog.referenceCatalogId,referenceRevisionId:catalog.referenceRevisionId,
    baseCurrency:'eur',baseCurrencyLabel:'EUR',quoteCurrency:'usd',quoteCurrencyLabel:'USD',
    valuationCurrency:'usd',valuationCurrencyLabel:'USD',valuationPolicy:'fx_two_curve_spot_pv_v1',
    direction:'buy_base',signedBaseNotional:'1000000',farBaseNotional:'1500000',
    nearValueDate:'2027-02-05',nearRate:'1.08',farValueDate:'2027-08-05',farRate:'1.1',
    discounting:true,tradeDate:'2026-11-05',legalEntity:'Synthetic Entity',counterparty:'Synthetic Bank',
    trader:'Trader',executedAt:'2026-11-05T18:05:00Z',
    sides:[
     {slot:0,sideId:'s-0',currency:'eur',valueDate:'2027-02-05',coefficient:'1',nativeDiscounted:true},
     {slot:1,sideId:'s-1',currency:'usd',valueDate:'2027-02-05',coefficient:'-1.08',nativeDiscounted:true},
     {slot:2,sideId:'s-2',currency:'eur',valueDate:'2027-08-05',coefficient:'-1.5',nativeDiscounted:true},
     {slot:3,sideId:'s-3',currency:'usd',valueDate:'2027-08-05',coefficient:'1.65',nativeDiscounted:true},
    ]
   };
   throw Error('Unexpected path: '+path);
  };
  const editor=setupFxTradeTicket(host,{api,act:work=>last=(async()=>{try{await work();}catch{}})(),busy:()=>false,identity:()=>'alpha',context:()=>({snapshotId:'snap-1',convention:'fx_trade_v1',knowledgeMode:'current'}),zone:()=>'America/New_York',changed:()=>{}});
  await editor.begin();
  const field=t=>[...host.querySelectorAll('label')].find(n=>n.firstChild.textContent===t).querySelector('input,select');
  const set=(t,v)=>{const n=field(t);n.value=v;n.dispatchEvent(new Event('change',{bubbles:true}));n.dispatchEvent(new Event('input',{bubbles:true}));};
  const click=async t=>{[...host.querySelectorAll('button')].find(n=>n.textContent===t).click();await last;};
  const blankInitial=field('Instrument type').value===''&&field('FX table').value===''&&field('FX conversion path').value==='';
  set('Instrument type','fx_swap');
  set('Base currency','eur');
  set('Quote currency','usd');
  set('Valuation currency','usd');
  set('Direction','buy_base');
  set('Base notional','1000000');
  set('Near value date','2027-02-05');
  set('Near contractual rate (quote per base)','1.08');
  set('Far value date','2027-08-05');
  set('Far contractual rate (quote per base)','1.1');
  set('Far base notional','1500000');
  set('Valuation policy','fx_two_curve_spot_pv_v1');
  set('Discounting','true');
  set('Book','b-1');
  set('Legal entity',JSON.stringify(['e-1',2]));
  set('Counterparty',JSON.stringify(['c-1',3]));
  set('Trade date','2026-11-05');
  set('FX table','50000000-0000-4000-8000-000000000001:1');
  const pathNotAutoSelected=field('FX conversion path').value==='';
  const pathOptions=[...field('FX conversion path').options].map(o=>o.label);
  set('FX conversion path',JSON.stringify([{baseCurrency:'eur',quoteCurrency:'usd',inverse:false}]));
  await click('Review FX trade');
  const previewShown=host.textContent.includes('FX swap PV')&&host.textContent.includes('Two-curve spot PV');
  await click('Book FX trade');
  const pendingAfterUnknown=editor.pending();
  await click('Check FX trade command');
  const recovered=!editor.pending()&&host.textContent.includes('TR-000777');
  const auditSummaries=[...host.querySelectorAll('details.audit-details summary')].map(s=>s.textContent);
  const visibleClone=host.cloneNode(true);
  visibleClone.querySelectorAll('details.audit-details').forEach(d=>d.remove());
  const rawUuidOutsideDetails=visibleClone.textContent.includes('inst-fx-1')||visibleClone.textContent.includes('bind-fx-1');
  return {blankInitial,pathNotAutoSelected,pathOptions,previewShown,pendingAfterUnknown,recovered,auditSummaries,rawUuidOutsideDetails,
   previewBody:calls.find(c=>c.path==='fx/trades/preview')?.body,bookBody:calls.find(c=>c.path==='fx/trades/book')?.body};
 })()`);
 assert.equal(result.blankInitial,true);
 assert.equal(result.pathNotAutoSelected,true);
 assert.ok(result.pathOptions.includes('EUR/USD (direct)'));
 assert.equal(result.previewShown,true);
 assert.equal(result.pendingAfterUnknown,true);
 assert.equal(result.recovered,true);
 assert.ok(result.auditSummaries.includes('Audit & technical details'));
 assert.equal(result.rawUuidOutsideDetails,false);
 assert.equal(result.previewBody.fxValuation.tableId,'50000000-0000-4000-8000-000000000001');
 assert.equal(result.bookBody.terms.instrumentKind,'fx_swap');
}));

test('setupRiskResults renders FX-only sensitivity report with native fxRisk and reportingCurrencyRisk',browser,()=>withBrowserPage('<div id="host"></div>',async evaluate=>{
 const result=await evaluate(`(async()=>{
  const {setupRiskResults}=await import('/risk-results-view.js');
  const host=document.getElementById('host');
  const view=setupRiskResults(host,()=>'America/New_York');
  const report={
   context:{contextId:'ctx-1',effectiveOn:'2026-11-05',knownAt:'2026-11-05T18:00:00Z'},
   snapshotId:'snap-1',scenario:{stress:[],volatilityStress:[]},
   work:{positionCount:1,uniqueValuations:1,uniqueMarketContracts:0,scenarioCount:1,unitPricerCalls:1,rebuiltCurveNodes:0,reusedCurveNodes:0},
   connectedScenarios:[],excludedPositions:[],factors:[],volatilityFactors:[],
   fxRisk:[{
    baseCurrency:'eur',quoteCurrency:'usd',pair:'EUR/USD',bump:'0.01',convention:'symmetric_absolute_fx_rate_bump_v1',
    unavailableReason:null,
    totals:[{unassessedDays:0,incomplete:false,measure:'fx_forward_present_value',measureLabel:'FX forward PV',
     bookId:'b-1',book:'FX Book',currency:'USD',currencyReference:{code:'usd',revision:{catalogId:'c1',revisionId:'r1'}},
     values:{base:'20000',up:'30000',down:'10000',upPnl:'10000',downPnl:'-10000',delta:'1000000',gamma:'0',
      display:{base:'20000',up:'30000',down:'10000',upPnl:'10000',downPnl:'-10000',delta:'1000000',gamma:'0'}}}]
   }],
   reportingCurrencyRisk:{
    currency:{code:'cad',revision:{catalogId:'c1',revisionId:'r1'}},currencyLabel:'CAD',
    tableId:'tbl-1',tableRevision:1,tableCode:'fx_eod',tableName:'EOD FX Table',numericalPolicy:'fx_reporting_leaf_half_even_18_v1',
    measures:[{measure:'fx_forward_present_value',measureLabel:'FX forward PV',portfolioTotal:'27000',portfolioTotalDisplay:'27000',portfolioUnavailableReason:null,
     books:[{bookId:'b-1',book:'FX Book',total:'27000',display:'27000',unavailableReason:null}],
     fxSensitivities:[{baseCurrency:'eur',quoteCurrency:'usd',pair:'EUR/USD',bump:'0.01',convention:'symmetric_absolute_fx_rate_bump_v1',
      portfolio:{base:'27000',up:'40500',down:'13500',upPnl:'13500',downPnl:'-13500',delta:'1350000',gamma:'0',
       display:{base:'27000',up:'40500',down:'13500',upPnl:'13500',downPnl:'-13500',delta:'1350000',gamma:'0'}},
      books:[],unavailableReason:null}]}]
   }
  };
  view.show({
   key:'fx-only-1',asOf:'2026-11-05T18:00:00Z',context:report.context,setupText:'FX-only sensitivity run',
   scope:{bookIds:['b-1'],portfolioIds:[],tradeIds:null},running:false,
   parts:[{report}]
  });
  return {
   hasNativeFx:!!host.querySelector('.risk-native-fx'),
   hasReportingFx:!!host.querySelector('.risk-reporting-fx'),
   text:host.textContent
  };
 })()`);
 assert.equal(result.hasNativeFx,true);
 assert.equal(result.hasReportingFx,true);
 assert.ok(result.text.includes('1 FX shock'));
 assert.ok(result.text.includes('FX rate sensitivity (native currency)'));
 assert.ok(result.text.includes('Reporting currency risk (CAD)'));
 assert.ok(result.text.includes('EUR/USD'));
 assert.ok(result.text.includes('1000000'));
}));
