import {
 auditDetails,
 isoAccountRoleLabel,
 isoFtrAcquisitionKindLabel,
 isoFtrBillingPolicyLabel,
 isoFtrExcessKindLabel,
 isoFtrFundingAttributionLabel,
 isoFtrValuationPolicyLabel,
 isoPriceUnitBasisLabel,
 isoProvenanceLabel,
} from './display-labels.js';
import {
 MAX_ISO_UPLOAD_BYTES,
 formatCurrencyAmount,
 formatDateRange,
 marketName,
 type IsoTopologyResponse,
} from './iso-markets-model.js';
import {displayExactInstant,displayName,publicText} from './market-view.js';
import {zonedField} from './user-time.js';

type Api=<T>(path:string,body?:unknown)=>Promise<T>;

export interface IsoAccountRow{
 id:string;
 isoMarketCode:string;
 legalEntityId:string|null;
 legalEntityRevision:number|null;
 legalEntityName:string|null;
 externalAccountId:string;
 displayName:string;
 accountRole:string;
 effectiveFrom:string;
 effectiveTo:string|null;
}

export interface IsoAccountMappingRow{
 id:string;
 isoAccountId:string;
 externalAccountId:string;
 isoMarketCode:string;
 bookId:string;
 bookName:string;
 counterpartyId:string;
 counterpartyRevision:number;
 counterpartyName:string;
}

export interface IsoFtrCapabilities{
 canReadTrades:boolean;
 canSaveAccounts:boolean;
 canManageMappings:boolean;
 canStageAwards:boolean;
 canBookAwards:boolean;
 canRecordFundingFactors:boolean;
 canDetermineFunding:boolean;
 canRecordExcess:boolean;
 canRecordPayment:boolean;
}

export interface IsoFtrCatalogState{
 definitionRevisionId:string|null;
 referenceCatalogId:string;
 referenceRevisionId:string;
 accounts:IsoAccountRow[];
 mappings:IsoAccountMappingRow[];
 books:{id:string;name:string;portfolio:string}[];
 legalEntities:{id:string;revision:number;code:string;name:string}[];
 counterparties:{id:string;revision:number;code:string;name:string}[];
 capabilities?:IsoFtrCapabilities;
}

export interface IsoFtrAwardBatchRow{
 id:string;
 isoMarketCode:string;
 auctionId:string;
 auctionCode:string;
 roundNumber:number;
 provenanceKind:string;
 documentSha256:string;
 rowCount:number;
 publicationOrder:number;
}

export interface IsoFtrStagedAwardRow{
 id:string;
 batchId:string;
 isoMarketCode:string;
 isoAccountId:string;
 externalAccountId:string;
 accountDisplayName:string;
 auctionId:string;
 auctionCode:string;
 externalAwardId:string;
 sourceNodeCode:string;
 sinkNodeCode:string;
 touClassCode:string;
 touClassDisplayName?:string;
 deliveryFrom:string;
 deliveryTo:string;
 mwQuantity:string;
 clearingPrice:string;
 priceUnitBasis:string;
 billingSchedulePolicy:string;
 valuationPolicy:string;
 acquisitionKind:string;
 currencyCode:string;
 bookedTradeId:string|null;
 bookedTradeReference:string|null;
}

export interface IsoFtrAwardsState{
 batches:IsoFtrAwardBatchRow[];
 rows:IsoFtrStagedAwardRow[];
}

export interface IsoFtrFundingFactorRow{
 id:string;
 isoMarketCode:string;
 hourStartUtc:string;
 hourEndUtc:string;
 fundingNumerator:number;
 fundingDenominator:number;
 revisionNumber:number;
 provenanceKind:string;
 documentSha256:string;
}

export interface IsoFtrAccountHourDetRow{
 id:string;
 isLatestRevision?:boolean;
 isoAccountId:string;
 externalAccountId:string;
 isoMarketCode:string;
 hourStartUtc:string;
 hourEndUtc:string;
 fundingRatio:string;
 currencyCode:string;
 grossPositiveTargets:string;
 grossNegativeTargets:string;
 netTarget:string;
 fundedAmount:string;
 fundingShortfall:string;
 attributionPolicy:string|null;
}

export interface IsoFtrExcessAllocationRow{
 id:string;
 isLatestRevision?:boolean;
 isoAccountId:string;
 externalAccountId:string;
 isoMarketCode:string;
 periodFrom:string;
 periodTo:string;
 allocationKind:string;
 amount:string;
 currencyCode:string;
 revisionNumber:number;
 provenanceKind:string;
 documentSha256:string;
}

export interface IsoFtrFundingSummaryRow{
 isoAccountId:string;
 isoMarketCode:string;
 currencyCode:string;
 settledHoursCount:number;
 totalNetTargets:string;
 totalHourlyShortfalls:string;
 totalHourlyFunded:string;
 totalPeriodExcessAllocations:string;
 netPeriodFundedCash:string;
}

export interface IsoFtrFundingState{
 accounts:IsoAccountRow[];
 fundingFactors:IsoFtrFundingFactorRow[];
 accountHourDeterminations:IsoFtrAccountHourDetRow[];
 excessAllocations:IsoFtrExcessAllocationRow[];
 summaries:IsoFtrFundingSummaryRow[];
}

export interface IsoFtrOpsHost{
 api:Api;
 zone:()=>string;
 snapshotId:()=>string;
 isDisabled:()=>boolean;
 setBusy:(on:boolean)=>void;
 setMessage:(text:string)=>void;
 reload:()=>Promise<void>;
 redraw:()=>void;
 drawTable:(
  name:string,parent:HTMLElement,title:string,headers:string[],keys:string[],
  buildRows:(zone:string)=>string[][],rowKeys:string[],numeric:number[],
  open?:(index:number)=>boolean,hasZoneTimestamps?:boolean
 )=>void;
}

const SHA256_RE=/^[0-9a-f]{64}$/;

function el<K extends keyof HTMLElementTagNameMap>(tag:K,text?:string,className?:string):HTMLElementTagNameMap[K]{
 const n=document.createElement(tag);
 if(text!==undefined)n.textContent=text;
 if(className)n.className=className;
 return n;
}

function wrap(label:string,control:HTMLElement){
 const x=el('label',label);x.append(control);return x;
}

function newReqId():string{
 return typeof crypto!=='undefined'&&typeof crypto.randomUUID==='function'
  ?crypto.randomUUID()
  :'00000000-0000-4000-8000-'+String(Date.now()).padStart(12,'0').slice(-12);
}

function createPending(){
 let sig='';let reqId:string|null=null;
 return {
  forPayload(payload:unknown):string{
   const next=JSON.stringify(payload);
   if(reqId&&sig===next)return reqId;
   sig=next;reqId=newReqId();return reqId;
  },
  clear(){sig='';reqId=null;},
 };
}

function errText(e:unknown):string{
 const raw=e instanceof Error?e.message:String(e);
 return publicText(raw)||'The ISO FTR/CRR operation could not be completed.';
}

async function computeFileSha256Hex(file:File):Promise<string>{
 const buf=await file.arrayBuffer();
 const digest=await crypto.subtle.digest('SHA-256',buf);
 return [...new Uint8Array(digest)].map(b=>b.toString(16).padStart(2,'0')).join('');
}

function capabilitiesOf(cat:IsoFtrCatalogState):IsoFtrCapabilities{
 return cat.capabilities??{
  canReadTrades:false,canSaveAccounts:false,canManageMappings:false,
  canStageAwards:false,canBookAwards:false,canRecordFundingFactors:false,
  canDetermineFunding:false,canRecordExcess:false,canRecordPayment:false,
 };
}

export function createIsoFtrOpsTabs(host:IsoFtrOpsHost){
 let catalog:IsoFtrCatalogState|null=null;
 let awards:IsoFtrAwardsState|null=null;
 let funding:IsoFtrFundingState|null=null;
 let accessError:string|null=null;
 const selectedStagedIds=new Set<string>();

 const pendingAcct=createPending();
 const pendingMap=createPending();
 const pendingImport=createPending();
 const pendingBook=createPending();
 const pendingFactor=createPending();
 const pendingDet=createPending();
 const pendingExcess=createPending();

 async function loadAll(){
  accessError=null;
  const sid=host.snapshotId();
  const q=sid?`?snapshotId=${encodeURIComponent(sid)}`:'';
  try{
   const cat=await host.api<IsoFtrCatalogState>(`iso/ftr/catalog${q}`);
   catalog=cat;
   const caps=capabilitiesOf(cat);
   if(caps.canReadTrades){
    const [awd,fnd]=await Promise.all([
     host.api<IsoFtrAwardsState>(`iso/ftr/awards${q}`),
     host.api<IsoFtrFundingState>(`iso/ftr/funding${q}`),
    ]);
    awards=awd;funding=fnd;
    const openIds=new Set(awd.rows.filter(r=>!r.bookedTradeId).map(r=>r.id));
    for(const id of [...selectedStagedIds])if(!openIds.has(id))selectedStagedIds.delete(id);
   }else{
    awards=null;funding=null;selectedStagedIds.clear();
   }
  }catch(e){
   catalog=null;awards=null;funding=null;
   accessError=errText(e);
  }
 }

 function renderAwardsTab(body:HTMLElement,topology:IsoTopologyResponse){
  if(accessError){
   body.append(el('p',accessError,'exchange-intake-empty'));
   return;
  }
  if(!catalog){
   body.append(el('p','Loading ISO participant accounts and award intake…','exchange-intake-empty'));
   return;
  }
  const caps=capabilitiesOf(catalog);

  // 1. ISO Participant Accounts
  if(catalog.accounts.length){
   const accts=catalog.accounts;
   const showLe=caps.canReadTrades;
   host.drawTable(
    'ftr-accounts',body,'ISO participant accounts',
    showLe
     ?['ISO market','Account ID','Display name','Role','Legal entity','Effective window']
     :['ISO market','Account ID','Display name','Role','Effective window'],
    showLe?['iso','ext','name','role','le','window']:['iso','ext','name','role','window'],
    ()=>accts.map(a=>showLe
     ?[
      marketName(topology.markets,a.isoMarketCode),
      a.externalAccountId,
      a.displayName,
      isoAccountRoleLabel(a.accountRole),
      a.legalEntityName?displayName(a.legalEntityName):'—',
      formatDateRange(a.effectiveFrom,a.effectiveTo),
     ]
     :[
      marketName(topology.markets,a.isoMarketCode),
      a.externalAccountId,
      a.displayName,
      isoAccountRoleLabel(a.accountRole),
      formatDateRange(a.effectiveFrom,a.effectiveTo),
     ]),
    accts.map(a=>a.id),[],
   );
  }else{
   body.append(el('p','No ISO participant accounts have been registered in this context yet.','exchange-intake-empty'));
  }

  if(caps.canSaveAccounts&&topology.markets.length&&catalog.legalEntities.length){
   const f=el('form',undefined,'exchange-intake-form');f.noValidate=true;
   f.append(el('h4','Register ISO participant account'));
   const box=el('div',undefined,'exchange-intake-fields');
   const isoSel=el('select');for(const m of topology.markets)isoSel.append(new Option(m.name,m.code));
   const leSel=el('select');for(const le of catalog.legalEntities)leSel.append(new Option(`${le.name} (${le.code})`,le.id));
   const extIn=el('input');extIn.required=true;extIn.placeholder='e.g. PJM-FTR-001';
   const nameIn=el('input');nameIn.required=true;nameIn.placeholder='Account display name';
   const roleSel=el('select');
   for(const r of ['ftr_participant','virtual_trader','generator','lse','qse','scheduling_coordinator'])
    roleSel.append(new Option(isoAccountRoleLabel(r),r));
   const fromIn=el('input');fromIn.type='date';fromIn.required=true;
   const toIn=el('input');toIn.type='date';
   box.append(
    wrap('ISO market',isoSel),wrap('Legal entity',leSel),wrap('External account ID',extIn),
    wrap('Display name',nameIn),wrap('Account role',roleSel),
    wrap('Effective start',fromIn),wrap('Effective end (optional)',toIn),
   );
   const btn=el('button','Save ISO account','primary');btn.type='submit';
   const act=el('div',undefined,'exchange-intake-action-box');act.append(btn);
   f.append(box,act);
   f.onsubmit=async ev=>{
    ev.preventDefault();if(host.isDisabled())return;
    const le=catalog!.legalEntities.find(x=>x.id===leSel.value);
    if(!le||!extIn.value.trim()||!nameIn.value.trim()||!fromIn.value){
     host.setMessage('Enter external account ID, display name, legal entity, and effective start date.');return;
    }
    host.setBusy(true);host.setMessage('');
    try{
     const payload={
      isoReferenceCatalogId:catalog!.referenceCatalogId,
      isoReferenceRevisionId:catalog!.referenceRevisionId,
      isoMarketCode:isoSel.value,
      legalEntityId:le.id,legalEntityRevision:le.revision,
      externalAccountId:extIn.value.trim(),displayName:nameIn.value.trim(),
      accountRole:roleSel.value,effectiveFrom:fromIn.value,effectiveTo:toIn.value||null,
     };
     const requestId=pendingAcct.forPayload(payload);
     await host.api('iso/ftr/accounts/save',{requestId,...payload});
     pendingAcct.clear();
     host.setMessage('ISO participant account saved.');
     await host.reload();
    }catch(e){host.setMessage(errText(e));}finally{host.setBusy(false);}
   };
   body.append(f);
  }

  // 2. Account-to-Book Mappings (trade-read authority)
  if(caps.canReadTrades&&catalog.mappings.length){
   const maps=catalog.mappings;
   host.drawTable(
    'ftr-mappings',body,'Account-to-book booking mappings',
    ['ISO market','ISO account','Book','Counterparty'],
    ['iso','acct','book','cp'],
    ()=>maps.map(m=>[
     marketName(topology.markets,m.isoMarketCode),
     m.externalAccountId,
     displayName(m.bookName),
     displayName(m.counterpartyName),
    ]),
    maps.map(m=>m.id),[],
   );
  }

  if(caps.canManageMappings&&catalog.accounts.length&&catalog.books.length&&catalog.counterparties.length){
   const mf=el('form',undefined,'exchange-intake-form');mf.noValidate=true;
   mf.append(el('h4','Map ISO account to booking book'));
   const box=el('div',undefined,'exchange-intake-fields');
   const acctSel=el('select');
   for(const a of catalog.accounts)acctSel.append(new Option(`${marketName(topology.markets,a.isoMarketCode)} · ${a.externalAccountId} (${a.displayName})`,a.id));
   const bookSel=el('select');
   for(const b of catalog.books)bookSel.append(new Option(`${displayName(b.portfolio)} · ${displayName(b.name)}`,b.id));
   const cpSel=el('select');
   for(const c of catalog.counterparties)cpSel.append(new Option(`${c.name} (${c.code})`,c.id));
   box.append(wrap('ISO participant account',acctSel),wrap('Target book',bookSel),wrap('ISO clearing counterparty',cpSel));
   const btn=el('button','Save account mapping','primary');btn.type='submit';
   const act=el('div',undefined,'exchange-intake-action-box');act.append(btn);
   mf.append(box,act);
   mf.onsubmit=async ev=>{
    ev.preventDefault();if(host.isDisabled())return;
    const cp=catalog!.counterparties.find(x=>x.id===cpSel.value);
    if(!cp){host.setMessage('Select a valid counterparty.');return;}
    host.setBusy(true);host.setMessage('');
    try{
     const payload={
      isoAccountId:acctSel.value,bookId:bookSel.value,
      counterpartyId:cp.id,counterpartyRevision:cp.revision,
     };
     const requestId=pendingMap.forPayload(payload);
     await host.api('iso/ftr/account-mappings/save',{requestId,...payload});
     pendingMap.clear();
     host.setMessage('Account-to-book mapping saved.');
     await host.reload();
    }catch(e){host.setMessage(errText(e));}finally{host.setBusy(false);}
   };
   body.append(mf);
  }

  // 3. Stage Bulk Auction Awards (1 MB CSV/JSON)
  const clearedAuctions=topology.auctions.filter(a=>a.status==='cleared'||a.status==='finalized');
  if(caps.canStageAwards&&clearedAuctions.length){
   const imp=el('form',undefined,'exchange-intake-form');imp.noValidate=true;
   imp.append(el('h4','Stage ISO auction award file (CSV or JSON, up to 1 MB)'));
   const box=el('div',undefined,'exchange-intake-fields');
   const aucSel=el('select');
   for(const a of clearedAuctions)
    aucSel.append(new Option(`${marketName(topology.markets,a.isoMarketCode)} · ${a.auctionCode} (R${a.roundNumber})`,a.id));
   const nmSel=el('select');nmSel.append(new Option('All models (unique node codes)',''));
   for(const nm of topology.networkModels)nmSel.append(new Option(`${marketName(topology.markets,nm.isoMarketCode)} · ${nm.modelCode}`,nm.id));
   const fmtSel=el('select');fmtSel.append(new Option('CSV','csv'),new Option('JSON','json'));
   const provSel=el('select');
   for(const p of ['OperatorRetainedFile','OfficialIsoApi','SyntheticFixture'])provSel.append(new Option(isoProvenanceLabel(p),p));
   const fileIn=el('input');fileIn.type='file';fileIn.accept='.csv,.json,text/csv,application/json';
   const txt=el('textarea');txt.rows=4;txt.placeholder='Paste 14-column award CSV or JSON rows, or upload a local file above.';
   fileIn.onchange=async()=>{
    const f=fileIn.files?.[0];if(!f)return;
    if(f.size>MAX_ISO_UPLOAD_BYTES){
     fileIn.value='';host.setMessage('Selected file exceeds the 1 MB (1,048,576 byte) upload limit.');return;
    }
    txt.value=await f.text();
   };
   box.append(wrap('Cleared auction',aucSel),wrap('Network model (optional)',nmSel),wrap('Format',fmtSel),wrap('Provenance',provSel),wrap('Upload file',fileIn));
   const btn=el('button','Stage award batch','primary');btn.type='submit';
   const act=el('div',undefined,'exchange-intake-action-box');act.append(btn);
   imp.append(box,wrap('Award file contents',txt),act);
   imp.onsubmit=async ev=>{
    ev.preventDefault();if(host.isDisabled())return;
    const auc=clearedAuctions.find(a=>a.id===aucSel.value);
    if(!auc||!txt.value.trim()){host.setMessage('Choose a cleared auction and supply award rows.');return;}
    if(new TextEncoder().encode(txt.value).length>MAX_ISO_UPLOAD_BYTES){
     host.setMessage('Award payload exceeds the 1 MB (1,048,576 byte) upload limit.');return;
    }
    host.setBusy(true);host.setMessage('');
    try{
     const payload={
      isoMarketCode:auc.isoMarketCode,auctionId:auc.id,
      networkModelId:nmSel.value||null,provenanceKind:provSel.value,
      format:fmtSel.value,contentText:txt.value,documentSha256:null,
     };
     const requestId=pendingImport.forPayload(payload);
     const res=await host.api<{insertedRows:number;duplicateRows:number;replayed?:boolean}>('iso/ftr/awards/import',{requestId,...payload});
     pendingImport.clear();
     const total=res.insertedRows+res.duplicateRows;
     host.setMessage(`Staged ${total} award rows (${res.insertedRows} new, ${res.duplicateRows} unchanged${res.replayed?', already recorded':''}).`);
     await host.reload();
    }catch(e){host.setMessage(errText(e));}finally{host.setBusy(false);}
   };
   body.append(imp);
  }

  // 4. Staged Award Rows Table & Reviewed Atomic Booking
  if(!caps.canReadTrades){
   body.append(el('p','Viewing staged award bookings and trade references requires trade-read authority.','exchange-intake-empty'));
   return;
  }
  if(awards&&awards.rows.length){
   const rowsRef=awards.rows;
   host.drawTable(
    'ftr-staged-awards',body,`Staged auction awards (${rowsRef.length} total)`,
    ['Select','Award ID','ISO','Account','Path','TOU','Window','MW','Clearing price','Unit basis','Valuation','Status'],
    ['sel','award','iso','acct','path','tou','win','mw','price','basis','val','status'],
    ()=>rowsRef.map(r=>[
     r.bookedTradeId?'Booked':selectedStagedIds.has(r.id)?'Selected':'Unselected',
     r.externalAwardId,
     marketName(topology.markets,r.isoMarketCode),
     r.externalAccountId,
     `${r.sourceNodeCode} → ${r.sinkNodeCode}`,
     r.touClassDisplayName??r.touClassCode,
     formatDateRange(r.deliveryFrom,r.deliveryTo),
     r.mwQuantity,
     formatCurrencyAmount(r.clearingPrice,r.currencyCode),
     isoPriceUnitBasisLabel(r.priceUnitBasis),
     isoFtrValuationPolicyLabel(r.valuationPolicy),
     r.bookedTradeReference??'Staged',
    ]),
    rowsRef.map(r=>r.id),[7,8],
    idx=>{
     const picked=rowsRef[idx];
     if(!picked||picked.bookedTradeId)return false;
     if(selectedStagedIds.has(picked.id))selectedStagedIds.delete(picked.id);
     else selectedStagedIds.add(picked.id);
     host.redraw();
     return true;
    },
   );

   const unbooked=rowsRef.filter(r=>!r.bookedTradeId);
   if(caps.canBookAwards&&unbooked.length&&catalog.mappings.length){
    const bf=el('form',undefined,'exchange-intake-form');bf.noValidate=true;
    bf.append(el('h4',`Book reviewed staged awards (${selectedStagedIds.size} selected)`));
    const box=el('div',undefined,'exchange-intake-fields');
    const mapSel=el('select');
    for(const m of catalog.mappings)
     mapSel.append(new Option(`${marketName(topology.markets,m.isoMarketCode)} · ${m.externalAccountId} → ${displayName(m.bookName)}`,m.id));
    const ruleSel=el('select');
    const refillRule=()=>{
     const mapping=catalog!.mappings.find(m=>m.id===mapSel.value);
     ruleSel.replaceChildren(new Option('Due interval actuals','interval_actual_due_v1'));
     if(mapping?.isoMarketCode==='pjm')ruleSel.append(new Option('PJM day-ahead normal release replay','pjm_da_normal_release_replay_v1'));
    };
    refillRule();
    mapSel.onchange=refillRule;
    const tdIn=el('input');tdIn.type='date';tdIn.required=true;
    const upIn=el('input');const upLbl=wrap('Upfront payment time (required for upfront billing)',upIn);
    const upCtrl=zonedField(upIn,host.zone,host.api,{allowNow:true});
    const lagIn=el('input');lagIn.type='number';lagIn.min='0';lagIn.max='90';lagIn.placeholder='0–90 days';
    box.append(wrap('Account-to-book mapping',mapSel),wrap('Actual LMP release rule',ruleSel),wrap('Trade date',tdIn),upLbl,wrap('Payment lag days (0–90)',lagIn));
    const selAll=el('button','Select all unbooked for mapping','secondary');selAll.type='button';
    selAll.onclick=()=>{
     const mapping=catalog!.mappings.find(m=>m.id===mapSel.value);
     if(!mapping)return;
     selectedStagedIds.clear();
     for(const r of unbooked)if(r.isoAccountId===mapping.isoAccountId)selectedStagedIds.add(r.id);
     host.redraw();
    };
    const bookBtn=el('button','Book selected staged awards','primary');bookBtn.type='submit';
    const act=el('div',undefined,'exchange-intake-action-box');act.append(selAll,bookBtn);
    bf.append(box,act);
    bf.onsubmit=async ev=>{
     ev.preventDefault();if(host.isDisabled())return;
     if(!selectedStagedIds.size){host.setMessage('Select one or more unbooked staged award rows first.');return;}
     if(!tdIn.value){host.setMessage('Enter an explicit trade date.');return;}
     if(!catalog!.definitionRevisionId){host.setMessage('No sealed market-data definition revision is available for this reference revision.');return;}
     host.setBusy(true);host.setMessage('');
     try{
      const upfrontPaymentAtUtc=upIn.value.trim()?await upCtrl.instant():null;
      const payload={
       snapshotId:host.snapshotId()||null,
       accountMappingId:mapSel.value,
       definitionRevisionId:catalog!.definitionRevisionId,
       tradeDate:tdIn.value,
       stagedRowIds:[...selectedStagedIds],
       actualRuleVersion:ruleSel.value,
       upfrontPaymentAtUtc,
       paymentLagDays:lagIn.value.trim()?Number(lagIn.value):null,
       periods:null,
       memo:'Booked from reviewed staged ISO auction awards',
      };
      const requestId=pendingBook.forPayload(payload);
      const res=await host.api<{bookedCount:number}>('iso/ftr/awards/book',{requestId,...payload});
      pendingBook.clear();
      selectedStagedIds.clear();
      host.setMessage(`Booked ${res.bookedCount} ISO FTR/CRR obligations atomically.`);
      await host.reload();
     }catch(e){host.setMessage(errText(e));}finally{host.setBusy(false);}
    };
    body.append(bf);
   }
  }else{
   body.append(el('p','No auction award rows have been staged yet.','exchange-intake-empty'));
  }

  if(awards&&awards.batches.length){
   const b=awards.batches[0];
   body.append(auditDetails('Audit & technical details (latest award intake batch)',[
    ['Batch ID',b.id],
    ['Auction',`${b.auctionCode} (Round ${b.roundNumber})`],
    ['Provenance',isoProvenanceLabel(b.provenanceKind)],
    ['Document SHA-256',b.documentSha256],
    ['Rows staged',String(b.rowCount)],
   ]));
  }
 }

 function renderFundingTab(body:HTMLElement,topology:IsoTopologyResponse){
  if(accessError){
   body.append(el('p',accessError,'exchange-intake-empty'));
   return;
  }
  if(!catalog){
   body.append(el('p','Loading ISO participant account funding and excess allocations…','exchange-intake-empty'));
   return;
  }
  const caps=capabilitiesOf(catalog);

  // 1-4: Funding read tables (trade-read authority)
  if(caps.canReadTrades&&funding){
   if(funding.summaries.length){
    const sums=funding.summaries;
    const acctMap=new Map(funding.accounts.map(a=>[a.id,`${a.externalAccountId} · ${a.displayName}`]));
    host.drawTable(
     'ftr-funding-summaries',body,'Participant account funding summary',
     ['ISO market','ISO account','Settled hours','Total net targets','Hourly shortfalls','Hourly funded','Period excess','Net funded cash'],
     ['iso','acct','hrs','target','shortfall','funded','excess','net'],
     ()=>sums.map(s=>[
      marketName(topology.markets,s.isoMarketCode),
      acctMap.get(s.isoAccountId)??s.isoAccountId,
      String(s.settledHoursCount),
      formatCurrencyAmount(s.totalNetTargets,s.currencyCode),
      formatCurrencyAmount(s.totalHourlyShortfalls,s.currencyCode),
      formatCurrencyAmount(s.totalHourlyFunded,s.currencyCode),
      formatCurrencyAmount(s.totalPeriodExcessAllocations,s.currencyCode),
      formatCurrencyAmount(s.netPeriodFundedCash,s.currencyCode),
     ]),
     sums.map(s=>`${s.isoAccountId}:${s.currencyCode}`),[2,3,4,5,6,7],
    );
   }

   if(funding.accountHourDeterminations.length){
    const dets=funding.accountHourDeterminations;
    host.drawTable(
     'ftr-account-hour-dets',body,'Participant-hour netted funding determinations',
     ['ISO','Account','Operating hour','Gross positive','Gross negative','Net target','Funding ratio','Funded amount','Shortfall','Attribution','Revision status'],
     ['iso','acct','hr','pos','neg','net','ratio','funded','shortfall','attr','revstat'],
     z=>dets.map(d=>[
      marketName(topology.markets,d.isoMarketCode),
      d.externalAccountId,
      displayExactInstant(d.hourStartUtc,z),
      formatCurrencyAmount(d.grossPositiveTargets,d.currencyCode),
      formatCurrencyAmount(d.grossNegativeTargets,d.currencyCode),
      formatCurrencyAmount(d.netTarget,d.currencyCode),
      d.fundingRatio,
      formatCurrencyAmount(d.fundedAmount,d.currencyCode),
      formatCurrencyAmount(d.fundingShortfall,d.currencyCode),
      d.attributionPolicy?isoFtrFundingAttributionLabel(d.attributionPolicy):'Account-level only',
      d.isLatestRevision===false?'Superseded':'Latest',
     ]),
     dets.map(d=>d.id),[3,4,5,7,8],undefined,true,
    );
   }else{
    body.append(el('p','No participant-hour funding determinations have been recorded yet.','exchange-intake-empty'));
   }

   if(funding.excessAllocations.length){
    const ex=funding.excessAllocations;
    host.drawTable(
     'ftr-excess-allocations',body,'Period excess congestion allocations (separate from hourly funding)',
     ['ISO','Account','Period','Allocation kind','Amount','Revision','Revision status','Provenance'],
     ['iso','acct','period','kind','amt','rev','revstat','prov'],
     ()=>ex.map(e=>[
      marketName(topology.markets,e.isoMarketCode),
      e.externalAccountId,
      formatDateRange(e.periodFrom,e.periodTo),
      isoFtrExcessKindLabel(e.allocationKind),
      formatCurrencyAmount(e.amount,e.currencyCode),
      String(e.revisionNumber),
      e.isLatestRevision===false?'Superseded':'Latest',
      isoProvenanceLabel(e.provenanceKind),
     ]),
     ex.map(e=>e.id),[4,5],
    );
   }

   if(funding.fundingFactors.length){
    const facs=funding.fundingFactors;
    host.drawTable(
     'ftr-funding-factors',body,'Hourly ISO funding factors',
     ['ISO market','Hour start','Hour end','Funding ratio','Revision','Provenance'],
     ['iso','start','end','ratio','rev','prov'],
     z=>facs.map(f=>[
      marketName(topology.markets,f.isoMarketCode),
      displayExactInstant(f.hourStartUtc,z),
      displayExactInstant(f.hourEndUtc,z),
      `${f.fundingNumerator}/${f.fundingDenominator}`,
      String(f.revisionNumber),
      isoProvenanceLabel(f.provenanceKind),
     ]),
     facs.map(f=>f.id),[4],undefined,true,
    );
   }
  }else if(!caps.canReadTrades){
   body.append(el('p','Viewing participant-account funding determinations requires trade-read authority.','exchange-intake-empty'));
  }

  // 5. Record Hourly Funding Factor Form (ImportObservations)
  if(caps.canRecordFundingFactors&&topology.markets.length){
   const ff=el('form',undefined,'exchange-intake-form');ff.noValidate=true;
   ff.append(el('h4','Record hourly ISO funding factor'));
   const box=el('div',undefined,'exchange-intake-fields');
   const isoSel=el('select');for(const m of topology.markets)isoSel.append(new Option(m.name,m.code));
   const startIn=el('input');const startLbl=wrap('Operating hour start',startIn);
   const startCtrl=zonedField(startIn,host.zone,host.api,{allowNow:true});
   const endIn=el('input');const endLbl=wrap('Operating hour end',endIn);
   const endCtrl=zonedField(endIn,host.zone,host.api,{allowNow:true});
   const numIn=el('input');numIn.type='number';numIn.min='0';numIn.required=true;numIn.placeholder='e.g. 85';
   const denIn=el('input');denIn.type='number';denIn.min='1';denIn.required=true;denIn.placeholder='e.g. 100';
   const revIn=el('input');revIn.type='number';revIn.min='1';revIn.value='1';revIn.required=true;
   const provSel=el('select');
   for(const p of ['OperatorRetainedFile','OfficialIsoApi','SyntheticFixture'])provSel.append(new Option(isoProvenanceLabel(p),p));
   const shaIn=el('input');shaIn.required=true;shaIn.placeholder='64-char hex SHA-256 or upload file below';
   const evFile=el('input');evFile.type='file';
   evFile.onchange=async()=>{
    const f=evFile.files?.[0];if(!f)return;
    shaIn.value=await computeFileSha256Hex(f);
   };
   box.append(
    wrap('ISO market',isoSel),startLbl,endLbl,
    wrap('Funding numerator',numIn),wrap('Funding denominator',denIn),
    wrap('Provider revision',revIn),wrap('Provenance',provSel),
    wrap('Source document SHA-256',shaIn),wrap('Hash retained evidence file (optional)',evFile),
   );
   const btn=el('button','Record funding factor','primary');btn.type='submit';
   const act=el('div',undefined,'exchange-intake-action-box');act.append(btn);
   ff.append(box,act);
   ff.onsubmit=async ev=>{
    ev.preventDefault();if(host.isDisabled())return;
    const sha=shaIn.value.trim().toLowerCase();
    if(!SHA256_RE.test(sha)){
     host.setMessage('Supply a 64-character lowercase SHA-256 digest of the retained ISO evidence file.');return;
    }
    host.setBusy(true);host.setMessage('');
    try{
     const hStart=await startCtrl.instant();
     const hEnd=await endCtrl.instant();
     const factorRow={
      hourStartUtc:hStart,hourEndUtc:hEnd,
      fundingNumerator:Number(numIn.value),fundingDenominator:Number(denIn.value),
      revisionNumber:Number(revIn.value),
     };
     const payload={
      isoReferenceCatalogId:topology.referenceCatalogId,
      isoReferenceRevisionId:topology.referenceRevisionId,
      isoMarketCode:isoSel.value,provenanceKind:provSel.value,documentSha256:sha,
      factors:[factorRow],
     };
     const requestId=pendingFactor.forPayload(payload);
     await host.api('iso/ftr/funding-factors/record',{requestId,...payload});
     pendingFactor.clear();
     host.setMessage('Hourly ISO funding factor recorded.');
     await host.reload();
    }catch(e){host.setMessage(errText(e));}finally{host.setBusy(false);}
   };
   body.append(ff);
  }

  // 6. Determine Participant-Account Operating-Hour Funding Form (AmendTrade)
  if(caps.canDetermineFunding&&funding&&funding.accounts.length){
   const df=el('form',undefined,'exchange-intake-form');df.noValidate=true;
   df.append(el('h4','Determine participant-account operating-hour funding'));
   const box=el('div',undefined,'exchange-intake-fields');
   const acctSel=el('select');
   for(const a of funding.accounts)acctSel.append(new Option(`${marketName(topology.markets,a.isoMarketCode)} · ${a.externalAccountId} (${a.displayName})`,a.id));
   const hrIn=el('input');const hrLbl=wrap('Operating hour start',hrIn);
   const hrCtrl=zonedField(hrIn,host.zone,host.api,{allowNow:true});
   const attrSel=el('select');
   attrSel.append(new Option('Account-level only (no per-trade shortfall attribution)',''));
   attrSel.append(new Option(isoFtrFundingAttributionLabel('pro_rata_positive_targets_v1'),'pro_rata_positive_targets_v1'));
   box.append(wrap('ISO participant account',acctSel),hrLbl,wrap('Shortfall attribution policy',attrSel));
   const btn=el('button','Determine account-hour funding','primary');btn.type='submit';
   const act=el('div',undefined,'exchange-intake-action-box');act.append(btn);
   df.append(box,act);
   df.onsubmit=async ev=>{
    ev.preventDefault();if(host.isDisabled())return;
    host.setBusy(true);host.setMessage('');
    try{
     const hrUtc=await hrCtrl.instant();
     const payload={
      isoAccountId:acctSel.value,
      hourStartUtc:hrUtc,
      attributionPolicy:attrSel.value||null,
     };
     const requestId=pendingDet.forPayload(payload);
     const res=await host.api<{netTarget:string;fundedAmount:string;fundingShortfall:string}>('iso/ftr/funding/determine',{requestId,...payload});
     pendingDet.clear();
     host.setMessage(`Account-hour determined: net target ${res.netTarget}, funded ${res.fundedAmount}, shortfall ${res.fundingShortfall}.`);
     await host.reload();
    }catch(e){host.setMessage(errText(e));}finally{host.setBusy(false);}
   };
   body.append(df);
  }

  // 7. Record Separate Period Excess Allocation Form (AmendTrade)
  if(caps.canRecordExcess&&funding&&funding.accounts.length){
   const ef=el('form',undefined,'exchange-intake-form');ef.noValidate=true;
   ef.append(el('h4','Record period excess congestion allocation'));
   const ebox=el('div',undefined,'exchange-intake-fields');
   const eAcct=el('select');
   for(const a of funding.accounts)eAcct.append(new Option(`${marketName(topology.markets,a.isoMarketCode)} · ${a.externalAccountId}`,a.id));
   const pFrom=el('input');pFrom.type='date';pFrom.required=true;
   const pTo=el('input');pTo.type='date';pTo.required=true;
   const kSel=el('select');
   for(const k of ['monthly_excess_allocation','annual_surplus_true_up','crr_balancing_account_distribution'])
    kSel.append(new Option(isoFtrExcessKindLabel(k),k));
   const amtIn=el('input');amtIn.inputMode='decimal';amtIn.required=true;amtIn.placeholder='e.g. 420.50';
   const ccySel=el('select');
   const syncExcessCcy=()=>{
    const a=funding!.accounts.find(x=>x.id===eAcct.value);
    const mkt=a?topology.markets.find(m=>m.code===a.isoMarketCode):undefined;
    ccySel.replaceChildren();
    if(mkt)ccySel.append(new Option(mkt.currencyCode.toUpperCase(),mkt.currencyCode));
    else ccySel.append(new Option('Choose account first…',''));
   };
   syncExcessCcy();
   eAcct.onchange=syncExcessCcy;
   const eRev=el('input');eRev.type='number';eRev.min='1';eRev.value='1';
   const eProv=el('select');
   for(const p of ['OperatorRetainedFile','OfficialIsoApi','SyntheticFixture'])eProv.append(new Option(isoProvenanceLabel(p),p));
   const eShaIn=el('input');eShaIn.required=true;eShaIn.placeholder='64-char hex SHA-256 or upload file below';
   const eEvFile=el('input');eEvFile.type='file';
   eEvFile.onchange=async()=>{
    const f=eEvFile.files?.[0];if(!f)return;
    eShaIn.value=await computeFileSha256Hex(f);
   };
   ebox.append(
    wrap('ISO account',eAcct),wrap('Period start',pFrom),wrap('Period end (exclusive)',pTo),
    wrap('Allocation kind',kSel),wrap('Amount',amtIn),wrap('Currency',ccySel),
    wrap('Revision',eRev),wrap('Provenance',eProv),
    wrap('Source document SHA-256',eShaIn),wrap('Hash retained evidence file (optional)',eEvFile),
   );
   const eBtn=el('button','Record excess allocation','primary');eBtn.type='submit';
   const eAct=el('div',undefined,'exchange-intake-action-box');eAct.append(eBtn);
   ef.append(ebox,eAct);
   ef.onsubmit=async ev=>{
    ev.preventDefault();if(host.isDisabled())return;
    const sha=eShaIn.value.trim().toLowerCase();
    if(!SHA256_RE.test(sha)){
     host.setMessage('Supply a 64-character lowercase SHA-256 digest of the retained ISO statement.');return;
    }
    if(!ccySel.value){host.setMessage('Select an ISO account with a defined market currency.');return;}
    host.setBusy(true);host.setMessage('');
    try{
     const payload={
      isoAccountId:eAcct.value,periodFrom:pFrom.value,periodTo:pTo.value,
      allocationKind:kSel.value,amount:amtIn.value.trim(),
      currencyCode:ccySel.value,revisionNumber:Number(eRev.value),
      provenanceKind:eProv.value,documentSha256:sha,
     };
     const requestId=pendingExcess.forPayload(payload);
     await host.api('iso/ftr/excess-allocations/record',{requestId,...payload});
     pendingExcess.clear();
     host.setMessage('Period excess congestion allocation recorded.');
     await host.reload();
    }catch(e){host.setMessage(errText(e));}finally{host.setBusy(false);}
   };
   body.append(ef);
  }
 }

 return {
  load:loadAll,
  renderAwardsTab,
  renderFundingTab,
  stagedCount:()=>awards?.rows.length??0,
  determinationsCount:()=>funding?.accountHourDeterminations.length??0,
  reset(){
   catalog=null;awards=null;funding=null;accessError=null;selectedStagedIds.clear();
   pendingAcct.clear();pendingMap.clear();pendingImport.clear();pendingBook.clear();
   pendingFactor.clear();pendingDet.clear();pendingExcess.clear();
  },
 };
}
