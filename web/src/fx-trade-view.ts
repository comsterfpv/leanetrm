import {displayName,distinctChoices,displayExactInstant} from './market-view.js';
import {userTime} from './user-time-display.js';
import {displayPaymentDate} from './payment-date.js';
import {actorTransport,PendingCommand,type RequestCommand} from './pending-command.js';
import {amountText} from './amount-display.js';
import {auditDetails,fxInstrumentKindLabel,fxMeasureLabel,fxValuationPolicyLabel} from './display-labels.js';
import {valuationReason,type ValuationReason} from './valuation-status.js';
import type {Holding} from './desk-model.js';
import type {DetailRead} from './position-panel.js';
import type {ProductEditor,ProductSelection} from './product-tickets.js';

type Api=<T>(path:string,body?:unknown,signal?:AbortSignal)=>Promise<T>;
type Party={id:string;revision:number;name:string};
type Context={snapshotId:string;convention:string;knowledgeMode:string;contextId?:string};
type CurrencyRow={code:string;displayCode:string;name:string};
type FxTablePair={baseCurrency:string;quoteCurrency:string};
type FxTableChoice={id:string;tableId:string;code:string;name:string;revision:number;spotDate:string;interpolationPolicy:string;extrapolationPolicy:string;pairs:FxTablePair[]};
type FxLegSelection={baseCurrency:string;quoteCurrency:string;inverse:boolean};
type FxValuationSelection={tableId:string;revision:number;paths:{fromCurrency:string;toCurrency:string;legs:FxLegSelection[]}[]};
type FxCatalog={
 ownerId:string;snapshotId:string;contextId:string;knownAt:string;convention:string;
 referenceCatalogId:string;referenceRevisionId:string;
 currencies:CurrencyRow[];fxTables:FxTableChoice[];
 valuationPolicies:{id:string;label:string}[];
 books:{id:string;name:string}[];legalEntities:Party[];counterparties:Party[];canBook:boolean;
};
type FxLegValuation={
 slot:number;sideId:string;role:string;valueDate:string;currency:string;currencyLabel:string;
 coefficient:string;nativeAmount:string;nativePresentValue:string;discountFactor:string|null;
 fxFactor:string|null;valuationCurrency:string;valuationCurrencyLabel:string;valuationContribution:string;
};
type FxTradeValuation={
 measure:string;measureLabel:string;valuationPolicy:string;
 valuationCurrency:{code:string};valuationCurrencyLabel:string;
 presentValue:string;presentValueDisplay:string;numericalPolicy:string;
 fxTableId:string;fxTableRevision:number;fxTableCode:string;fxTableName?:string;legs:FxLegValuation[];
};
type FxTradePreview={
 snapshotId:string;contextId:string|null;knownAt:string;convention:string;
 instrumentKind:string;baseCurrency:string;baseCurrencyLabel:string;
 quoteCurrency:string;quoteCurrencyLabel:string;valuationCurrency:string;valuationCurrencyLabel:string;
 valuationPolicy:string;direction:string;baseNotional:string;nearValueDate:string;nearRate:string;
 farValueDate:string|null;farRate:string|null;farBaseNotional:string|null;discounting:boolean;
 valuation:FxTradeValuation;limitations:string[];
};
type FxBookingReceipt={
 operationId:string;tradeId:string;revision:number;instrumentId:string;bindingId:string;
 tradeReference:string;instrumentReference:string;changed:boolean;
};
type FxSavedTrade={
 tradeId:string;bindingId:string;instrumentId:string;revision:number;
 tradeReference:string;instrumentReference:string;
 bookId:string;book:string;portfolio:string;instrumentKind:string;
 referenceCatalogId:string;referenceRevisionId:string;
 baseCurrency:string;baseCurrencyLabel:string;quoteCurrency:string;quoteCurrencyLabel:string;
 valuationCurrency:string;valuationCurrencyLabel:string;valuationPolicy:string;
 direction:string;signedBaseNotional:string;farBaseNotional:string|null;
 nearValueDate:string;nearRate:string;farValueDate:string|null;farRate:string|null;
 discounting:boolean;tradeDate:string;legalEntity:string;counterparty:string;
 trader:string;executedAt:string;
 sides:{slot:number;sideId:string;currency:string;currencyLabel?:string;valueDate:string;coefficient:string;nativeDiscounted:boolean}[];
};

export type FxTradeTicketOptions={
 api:Api;
 act:(work:()=>Promise<void>)=>Promise<void>;
 busy:()=>boolean;
 identity:()=>string;
 context:()=>Context;
 zone:()=>string;
 changed:()=>void;
 booked?:(tradeId:string)=>Promise<void>;
};

const el=<K extends keyof HTMLElementTagNameMap>(tag:K,text?:string,cls?:string)=>{
 const n=document.createElement(tag);if(text!==undefined)n.textContent=text;if(cls)n.className=cls;return n;
};
const makeTable=(headers:string[],rows:(string|HTMLElement)[][])=>{
 const wrap=el('div',undefined,'table-wrap'),t=el('table'),thead=el('thead'),hr=el('tr'),tbody=el('tbody');
 for(const h of headers)hr.append(el('th',h));thead.append(hr);
 for(const row of rows){const tr=el('tr');for(const cell of row){const td=el('td');td.append(cell);tr.append(td);}tbody.append(tr);}
 t.append(thead,tbody);wrap.append(t);return wrap;
};

/** Enumerates explicit 1-leg and 2-leg conversion paths available in a table's quoted pairs without selecting one automatically. */
export function fxPathChoices(
 pairs:readonly FxTablePair[],
 fromCurrency:string,
 toCurrency:string,
 labels:ReadonlyMap<string,string>,
):{value:string;label:string}[]{
 if(!fromCurrency||!toCurrency||fromCurrency===toCurrency)return [];
 const lbl=(c:string)=>labels.get(c)??c.toUpperCase();
 type Edge={to:string;leg:FxLegSelection;text:string};
 const edges=new Map<string,Edge[]>();
 const push=(from:string,edge:Edge)=>{const list=edges.get(from)??[];list.push(edge);edges.set(from,list);};
 for(const p of pairs){
  const pairText=`${lbl(p.baseCurrency)}/${lbl(p.quoteCurrency)}`;
  push(p.baseCurrency,{to:p.quoteCurrency,leg:{baseCurrency:p.baseCurrency,quoteCurrency:p.quoteCurrency,inverse:false},text:`${pairText} (direct)`});
  push(p.quoteCurrency,{to:p.baseCurrency,leg:{baseCurrency:p.baseCurrency,quoteCurrency:p.quoteCurrency,inverse:true},text:`${pairText} (inverse)`});
 }
 const seen=new Set<string>(),out:{value:string;label:string}[]=[];
 const add=(legs:FxLegSelection[],text:string)=>{
  const value=JSON.stringify(legs);
  if(seen.has(value))return;seen.add(value);out.push({value,label:text});
 };
 for(const e1 of edges.get(fromCurrency)??[]){
  if(e1.to===toCurrency){add([e1.leg],e1.text);continue;}
  for(const e2 of edges.get(e1.to)??[]){
   if(e2.to===toCurrency&&!(e1.leg.baseCurrency===e2.leg.baseCurrency&&e1.leg.quoteCurrency===e2.leg.quoteCurrency)){
    add([e1.leg,e2.leg],`${e1.text} → ${e2.text}`);
   }
  }
 }
 return out;
}

function renderValuationOutput(host:HTMLElement,val:FxTradeValuation,limitations:readonly string[],knownAt?:string,zone?:string){
 host.replaceChildren(
  el('h4',`${val.measureLabel||fxMeasureLabel(val.measure)} · ${amountText(val.presentValue,'money')} ${val.valuationCurrencyLabel}`),
 );
 const summary=el('p',undefined,'field-help');
 const tableLabel=displayName(val.fxTableName||val.fxTableCode);
 const detailsText=`Policy: ${fxValuationPolicyLabel(val.valuationPolicy)} · FX table ${tableLabel} (revision ${val.fxTableRevision})`;
 if(knownAt&&zone)summary.append(userTime(knownAt,zone,detailsText+' · known at ','.'));
 else summary.textContent=detailsText+'.';
 host.append(summary);
 host.append(makeTable(
  ['Leg','Value date','Currency','Sign','Native cash','Native PV','Discount factor','FX factor',`Contribution (${val.valuationCurrencyLabel})`],
  val.legs.map(leg=>[
   leg.role,
   displayPaymentDate(leg.valueDate),
   leg.currencyLabel,
   leg.coefficient,
   `${amountText(leg.nativeAmount,'money')} ${leg.currencyLabel}`,
   `${amountText(leg.nativePresentValue,'money')} ${leg.currencyLabel}`,
   leg.discountFactor??'1',
   leg.fxFactor??'1',
   `${amountText(leg.valuationContribution,'money')} ${leg.valuationCurrencyLabel}`,
  ]),
 ));
 for(const note of limitations)host.append(el('p',note,'field-help'));
 host.append(auditDetails('Audit & technical details',[
  ['Valuation policy code',val.valuationPolicy],
  ['Numerical policy',val.numericalPolicy],
  ['FX table ID',val.fxTableId],
  ['FX table revision',String(val.fxTableRevision)],
  ['Exact present value',`${val.presentValue} ${val.valuationCurrencyLabel}`],
  ...val.legs.map(l=>[`${l.role} side ID`,l.sideId] as const),
 ]));
}

/**
 * FX forward and FX swap deal ticket and inspector.
 * All valuation, currency leg composition and canonical deduplication remain in the managed backend.
 */
export function setupFxTradeTicket(host:HTMLElement,o:FxTradeTicketOptions):ProductEditor{
 const field=(parent:HTMLElement,title:string,n:HTMLElement)=>{const label=el('label',title);label.append(n);parent.append(label);return n;};
 const select=(parent:HTMLElement,title:string)=>{const n=field(parent,title,el('select')) as HTMLSelectElement;n.required=true;return n;};
 const input=(parent:HTMLElement,title:string,type='text')=>{const n=field(parent,title,el('input')) as HTMLInputElement;n.type=type;n.required=true;n.autocomplete='off';return n;};
 const choices=(n:HTMLSelectElement,rows:{value:string;label:string}[],selected='')=>{
  n.replaceChildren(new Option('Choose…',''),...distinctChoices(rows).map(row=>new Option(row.label,row.value)));
  n.value=rows.some(row=>row.value===selected)?selected:'';
 };
 const button=(parent:HTMLElement,title:string,run:()=>Promise<void>)=>{const n=el('button',title);n.type='button';n.onclick=()=>void o.act(run);parent.append(n);return n;};

 host.classList.add('fx-trade-ticket');
 host.setAttribute('data-own-controls','');
 host.replaceChildren(
  el('h3','FX forward / swap'),
  el('p','Enter explicit currency pair, value dates, contractual rates and valuation policy. Select an FX table and path explicitly to preview valuation; booking records immutable cross-currency cash legs.', 'field-help'),
 );

 const form=el('form'),fields=el('div',undefined,'schedule-fields');
 form.append(fields);
 host.append(form);

 const kind=select(fields,'Instrument type');
 choices(kind,[{value:'fx_forward',label:'FX forward'},{value:'fx_swap',label:'FX swap'}]);
 const baseCcy=select(fields,'Base currency');
 const quoteCcy=select(fields,'Quote currency');
 const valCcy=select(fields,'Valuation currency');
 const direction=select(fields,'Direction');
 choices(direction,[{value:'buy_base',label:'Buy base currency'},{value:'sell_base',label:'Sell base currency'}]);
 const baseNotional=input(fields,'Base notional');
 baseNotional.inputMode='decimal';
 const nearDate=input(fields,'Near value date','date');
 const nearRate=input(fields,'Near contractual rate (quote per base)');
 nearRate.inputMode='decimal';
 const farDate=input(fields,'Far value date','date');
 const farRate=input(fields,'Far contractual rate (quote per base)');
 farRate.inputMode='decimal';
 const farNotional=input(fields,'Far base notional');
 farNotional.inputMode='decimal';
 const policy=select(fields,'Valuation policy');
 const discounting=select(fields,'Discounting');
 choices(discounting,[{value:'true',label:'Discount legs using currency curves'},{value:'false',label:'Undiscounted'}]);
 const book=select(fields,'Book');
 const entity=select(fields,'Legal entity');
 const counterparty=select(fields,'Counterparty');
 const tradeDate=input(fields,'Trade date','date');

 const valSection=el('fieldset'),valLegend=el('legend','FX valuation table (required for preview)');
 const valFields=el('div',undefined,'schedule-fields');
 valSection.append(valLegend,valFields);
 const fxTable=select(valFields,'FX table');
 fxTable.required=false;
 const fxPath=select(valFields,'FX conversion path');
 fxPath.required=false;
 form.append(valSection);

 const actions=el('div',undefined,'schedule-actions');
 form.append(actions);
 const reviewButton=button(actions,'Review FX trade',async()=>reviewTrade());
 const bookButton=button(actions,'Book FX trade',async()=>bookTrade());
 const newButton=button(actions,'New FX trade',async()=>{
  if(bank().pending.command)throw Error('Resolve the pending FX booking command before starting another draft.');
  newDraft();
 });
 const status=el('p','Loading FX trade choices…','field-help');
 status.setAttribute('role','status');
 host.append(status);
 const output=el('div');host.append(output);
 const recovery=el('div');host.append(recovery);
 const savedOutput=el('div');host.append(savedOutput);

 let catalog:FxCatalog|undefined;
 let reviewed:{body:Record<string,unknown>;scope:string}|undefined;
 let saved:FxSavedTrade|undefined;
 let generation=0,edited=false,completed=false;
 let ids={operationId:crypto.randomUUID(),tradeId:crypto.randomUUID()};

 type Bank={pending:PendingCommand;transport:ReturnType<typeof actorTransport<RequestCommand>>};
 const banks=new Map<string,Bank>();
 function bank(){
  const identity=o.identity();
  let result=banks.get(identity);
  if(!result){
   const transport=actorTransport<RequestCommand>(()=>`openetrm.fx-trade.${identity}`,()=>sessionStorage);
   const pending=new PendingCommand(code=>!!code&&!['request_failed','response_unknown'].includes(code)&&!code.endsWith('_outcome_unknown'));
   const previous=transport.read();
   if(previous?.path==='fx/trades/book'&&previous.operationId&&previous.body)pending.command=previous;
   result={pending,transport};
   banks.set(identity,result);
  }
  return result;
 }

 const fxContext=():Context=>({...o.context(),convention:'fx_trade_v1'});
 const scopeKey=()=>JSON.stringify([o.identity(),fxContext()]);
 const currencyMap=()=>new Map((catalog?.currencies??[]).map(c=>[c.code,c.displayCode]));

 function syncSwapFields(){
  const isSwap=kind.value==='fx_swap';
  for(const n of [farDate,farRate,farNotional]){
   n.parentElement!.hidden=!isSwap;
   n.disabled=!isSwap;
   n.required=isSwap;
  }
 }

 function syncValuationCurrencyChoices(){
  const labels=currencyMap();
  const opts=[baseCcy.value,quoteCcy.value].filter((v,i,a)=>v&&a.indexOf(v)===i)
   .map(c=>({value:c,label:labels.get(c)??c.toUpperCase()}));
  choices(valCcy,opts,valCcy.value);
 }

 function syncPathChoices(){
  const tableKey=fxTable.value;
  const table=catalog?.fxTables.find(t=>`${t.tableId}:${t.revision}`===tableKey);
  const b=baseCcy.value,q=quoteCcy.value,v=valCcy.value;
  if(!table||!b||!q||b===q||!v||(v!==b&&v!==q)){
   choices(fxPath,[]);
   return;
  }
  const other=v===b?q:b;
  choices(fxPath,fxPathChoices(table.pairs,other,v,currencyMap()),fxPath.value);
 }

 function invalidate(){generation++;reviewed=undefined;output.replaceChildren();sync();}

 function selectedFxValuation():FxValuationSelection|null{
  if(!fxTable.value)return null;
  const table=catalog?.fxTables.find(t=>`${t.tableId}:${t.revision}`===fxTable.value);
  if(!table)throw Error('Choose a visible FX table explicitly.');
  const b=baseCcy.value,q=quoteCcy.value,v=valCcy.value;
  const other=v===b?q:b;
  if(!fxPath.value)throw Error(`Select an explicit FX conversion path from ${currencyMap().get(other)??other.toUpperCase()} to ${currencyMap().get(v)??v.toUpperCase()}.`);
  const legs=JSON.parse(fxPath.value) as FxLegSelection[];
  return {tableId:table.tableId,revision:table.revision,paths:[{fromCurrency:other,toCurrency:v,legs}]};
 }

 function buildTerms(){
  if(!catalog)throw Error('Load FX trade choices first.');
  const isSwap=kind.value==='fx_swap';
  return {
   instrumentKind:kind.value,
   referenceCatalogId:catalog.referenceCatalogId,
   referenceRevisionId:catalog.referenceRevisionId,
   baseCurrency:baseCcy.value,
   quoteCurrency:quoteCcy.value,
   valuationCurrency:valCcy.value,
   valuationPolicy:policy.value,
   direction:direction.value,
   baseNotional:baseNotional.value.trim(),
   nearValueDate:nearDate.value,
   nearRate:nearRate.value.trim(),
   farValueDate:isSwap?farDate.value:null,
   farRate:isSwap?farRate.value.trim():null,
   farBaseNotional:isSwap?farNotional.value.trim():null,
   farBaseRatioNum:null,
   farBaseRatioDen:null,
   discounting:discounting.value==='true',
  };
 }

 function buildBookRequest(){
  if(!form.reportValidity())throw Error('Complete every required FX trade term and booking party.');
  if(!catalog)throw Error('Load FX trade choices first.');
  if(baseCcy.value===quoteCcy.value)throw Error('Base and quote currencies must be distinct.');
  const e=catalog.legalEntities.find(p=>JSON.stringify([p.id,p.revision])===entity.value);
  const c=catalog.counterparties.find(p=>JSON.stringify([p.id,p.revision])===counterparty.value);
  if(!e||!c)throw Error('Select exact legal entity and counterparty revisions.');
  return {
   context:fxContext(),
   ...ids,
   ownerId:catalog.ownerId,
   bookId:book.value,
   tradeDate:tradeDate.value,
   legalEntityId:e.id,
   legalEntityRevision:e.revision,
   counterpartyId:c.id,
   counterpartyRevision:c.revision,
   terms:buildTerms(),
  };
 }

 async function reviewTrade(){
  if(completed)throw Error('Start a new FX trade draft before booking another.');
  const body=buildBookRequest();
  const fxVal=selectedFxValuation();
  if(!fxVal)throw Error('Select an FX table and conversion path explicitly before reviewing valuation.');
  const scope=scopeKey(),token=++generation;
  const result=await o.api<FxTradePreview>('fx/trades/preview',{context:body.context,terms:body.terms,fxValuation:fxVal});
  if(token!==generation||scope!==scopeKey())return;
  renderValuationOutput(output,result.valuation,result.limitations,result.knownAt,o.zone());
  reviewed={body,scope};
  status.textContent='FX pricing review complete. Book records these exact immutable cross-currency terms.';
  sync();
 }

 async function bookTrade(){
  if(!catalog?.canBook||!reviewed)throw Error('Review an authorized FX trade first.');
  const body=buildBookRequest();
  if(JSON.stringify(body)!==JSON.stringify(reviewed.body)||reviewed.scope!==scopeKey()){
   invalidate();
   throw Error('FX terms, parties or context changed. Review the trade again.');
  }
  const holder=bank();
  holder.pending.begin('fx/trades/book',body,()=>ids.operationId);
  holder.transport.write(holder.pending.command);
  await send(holder);
 }

 async function send(holder:Bank){
  const command=holder.pending.command;
  if(!command)return;
  const owner=o.identity(),body=command.body as {context:Context},previous=holder.pending.sending();
  holder.transport.write(holder.pending.command);
  sync();
  try{
   const receipt=await o.api<FxBookingReceipt>(command.path,command.body);
   holder.pending.clear();holder.transport.write(undefined);
   if(owner!==o.identity())return;
   completed=true;edited=false;reviewed=undefined;
   await showSaved(receipt.tradeId,body.context);
   await o.booked?.(receipt.tradeId);
   status.textContent=receipt.changed?`${receipt.tradeReference} saved.`:`${receipt.tradeReference} was already saved with this operation identity.`;
  }catch(error){
   holder.pending.failed((error as {code?:string}).code,previous);
   holder.transport.write(holder.pending.command);
   throw error;
  }finally{sync();o.changed();}
 }

 button(recovery,'Check FX trade command',async()=>{
  const holder=bank(),command=holder.pending.command;
  if(!command)return;
  const owner=o.identity(),body=command.body as {ownerId:string;context:Context};
  const receipt=await o.api<FxBookingReceipt|null>('fx/trades/status',{context:body.context,ownerId:body.ownerId,operationId:command.operationId});
  if(receipt){
   holder.pending.clear();holder.transport.write(undefined);
   if(owner!==o.identity())return;
   completed=true;edited=false;reviewed=undefined;
   await showSaved(receipt.tradeId,body.context);
  }else{
   status.textContent='No committed FX booking receipt is visible. Retry the original FX trade command.';
  }
  sync();o.changed();
 });
 button(recovery,'Retry FX trade command',async()=>send(bank()));

 async function showSaved(tradeId:string,ctx=fxContext()){
  const token=++generation;
  const result=await o.api<FxSavedTrade>('fx/trades/get',{context:ctx,tradeId});
  if(token!==generation)return;
  saved=result;
  savedOutput.replaceChildren(
   el('h4',`${result.tradeReference} · ${fxInstrumentKindLabel(result.instrumentKind)} · ${result.baseCurrencyLabel}/${result.quoteCurrencyLabel}`),
   makeTable(['Term','Value'],[
    ['Book',displayName(result.book)],
    ['Instrument',result.instrumentReference],
    ['Direction',result.direction==='buy_base'?'Buy base currency':'Sell base currency'],
    ['Base notional',`${amountText(result.signedBaseNotional,'quantity')} ${result.baseCurrencyLabel}`],
    ['Near value date',displayPaymentDate(result.nearValueDate)],
    ['Near rate',`${result.nearRate} ${result.quoteCurrencyLabel}/${result.baseCurrencyLabel}`],
    ...(result.farValueDate?[['Far value date',displayPaymentDate(result.farValueDate)]]:[]),
    ...(result.farRate?[['Far rate',`${result.farRate} ${result.quoteCurrencyLabel}/${result.baseCurrencyLabel}`]]:[]),
    ...(result.farBaseNotional?[['Far base notional',`${amountText(result.farBaseNotional,'quantity')} ${result.baseCurrencyLabel}`]]:[]),
    ['Valuation currency',result.valuationCurrencyLabel],
    ['Valuation policy',fxValuationPolicyLabel(result.valuationPolicy)],
    ['Discounting',result.discounting?'Currency discount curves':'Undiscounted'],
    ['Trade date',displayPaymentDate(result.tradeDate)],
    ['Legal entity',displayName(result.legalEntity)],
    ['Counterparty',displayName(result.counterparty)],
    ['Booked at',userTime(result.executedAt,o.zone())],
   ]),
   makeTable(['Leg slot','Currency','Value date','Sign','Discounted'],
    result.sides.map(s=>[String(s.slot+1),s.currencyLabel??s.currency.toUpperCase(),displayPaymentDate(s.valueDate),s.coefficient,s.nativeDiscounted?'Yes':'No'])),
   auditDetails('Audit & technical details',[
    ['Trade ID',result.tradeId],
    ['Instrument ID',result.instrumentId],
    ['Binding ID',result.bindingId],
    ['Revision',String(result.revision)],
    ...result.sides.map(s=>[`Side ${s.slot+1} ID`,s.sideId] as const),
   ]),
  );
  sync();
 }

 async function loadCatalog(){
  const selected=fxContext(),scope=scopeKey(),token=++generation;
  const result=await o.api<FxCatalog>('fx/trades/catalog',{context:selected});
  if(token!==generation||scope!==scopeKey())return;
  if(result.snapshotId!==selected.snapshotId||result.convention!=='fx_trade_v1')
   throw Error('The FX trade catalog does not match the selected financial close.');
  catalog=result;
  choices(baseCcy,result.currencies.map(c=>({value:c.code,label:`${c.displayCode} — ${c.name}`})),baseCcy.value);
  choices(quoteCcy,result.currencies.map(c=>({value:c.code,label:`${c.displayCode} — ${c.name}`})),quoteCcy.value);
  choices(policy,result.valuationPolicies.map(p=>({value:p.id,label:p.label})),policy.value);
  choices(book,result.books.map(b=>({value:b.id,label:displayName(b.name)})),book.value);
  choices(entity,result.legalEntities.map(p=>({value:JSON.stringify([p.id,p.revision]),label:`${displayName(p.name)} · revision ${p.revision}`})),entity.value);
  choices(counterparty,result.counterparties.map(p=>({value:JSON.stringify([p.id,p.revision]),label:`${displayName(p.name)} · revision ${p.revision}`})),counterparty.value);
  choices(fxTable,result.fxTables.map(t=>({value:`${t.tableId}:${t.revision}`,label:`${displayName(t.name)} (Rev ${t.revision} · spot ${displayPaymentDate(t.spotDate)})`})),fxTable.value);
  syncValuationCurrencyChoices();
  syncPathChoices();
  syncSwapFields();
  invalidate();
  status.replaceChildren(userTime(result.knownAt,o.zone(),'FX trade choices loaded · catalog known at ','.'));
  sync();
 }

 function newDraft(){
  form.hidden=false;generation++;
  ids={operationId:crypto.randomUUID(),tradeId:crypto.randomUUID()};
  completed=false;edited=false;reviewed=undefined;saved=undefined;
  form.reset();
  syncSwapFields();syncValuationCurrencyChoices();syncPathChoices();
  output.replaceChildren();savedOutput.replaceChildren();
  status.textContent='New FX trade: choose currencies, value dates, contractual rates and explicit valuation policy.';
  sync();o.changed();
 }

 kind.onchange=()=>{syncSwapFields();edited=true;invalidate();o.changed();};
 baseCcy.onchange=()=>{syncValuationCurrencyChoices();syncPathChoices();edited=true;invalidate();o.changed();};
 quoteCcy.onchange=()=>{syncValuationCurrencyChoices();syncPathChoices();edited=true;invalidate();o.changed();};
 valCcy.onchange=()=>{syncPathChoices();edited=true;invalidate();o.changed();};
 fxTable.onchange=()=>{syncPathChoices();invalidate();};
 form.oninput=()=>{edited=true;invalidate();o.changed();};
 form.onsubmit=e=>e.preventDefault();

 function sync(){
  host.inert=o.busy();
  const pending=!!bank().pending.command;
  recovery.hidden=!pending;
  reviewButton.disabled=!catalog||pending||completed;
  bookButton.disabled=!catalog?.canBook||!reviewed||pending||completed;
  newButton.disabled=pending;
 }

 function reset(){
  form.hidden=false;generation++;catalog=undefined;reviewed=undefined;saved=undefined;
  edited=false;completed=false;ids={operationId:crypto.randomUUID(),tradeId:crypto.randomUUID()};
  form.reset();
  for(const n of [baseCcy,quoteCcy,valCcy,policy,book,entity,counterparty,fxTable,fxPath])n.replaceChildren(new Option('Choose…',''));
  syncSwapFields();output.replaceChildren();savedOutput.replaceChildren();
  status.textContent='Load FX trade choices to enter an FX forward or FX swap.';
  sync();
 }

 syncSwapFields();sync();
 return {
  root:host,
  begin:async()=>{reset();await loadCatalog();},
  inspect:async(tradeId:string,_selection?:ProductSelection)=>{reset();completed=true;form.hidden=true;await showSaved(tradeId);},
  reset,
  unsaved:()=>edited||!!bank().pending.command,
  pending:()=>!!bank().pending.command,
  sync,
 };
}

/** Blotter Details pane reader for booked FX forward and FX swap positions. */
export async function readFxTradeView(api:Api,context:Record<string,unknown>,holding:Holding):Promise<DetailRead>{
 if(holding.instrumentType!=='fx_forward'&&holding.instrumentType!=='fx_swap')
  throw Error('Select an exact FX forward or FX swap position.');
 const fxContext={...context,convention:'fx_trade_v1'};
 const saved=await api<FxSavedTrade>('fx/trades/get',{context:fxContext,tradeId:holding.tradeId});
 if(saved.tradeId!==holding.tradeId||saved.bindingId!==holding.bindingId||saved.instrumentId!==(holding.instrumentId??holding.contractId))
  throw Error('The FX trade details do not match the selected holding.');
 return {
  amend:{allowed:false,reason:'FX forward and swap economics are immutable once booked.'},
  view:zone=>({
   termsLabel:fxInstrumentKindLabel(saved.instrumentKind),
   terms:[{
    title:`${saved.baseCurrencyLabel}/${saved.quoteCurrencyLabel} · ${fxInstrumentKindLabel(saved.instrumentKind)}`,
    rows:[
     ['Trade',saved.tradeReference],
     ['Instrument',saved.instrumentReference],
     ['Book',displayName(saved.book)],
     ['Direction',saved.direction==='buy_base'?'Buy base currency':'Sell base currency'],
     ['Base notional',`${amountText(saved.signedBaseNotional,'quantity')} ${saved.baseCurrencyLabel}`],
     ['Near value date',displayPaymentDate(saved.nearValueDate)],
     ['Near contractual rate',`${saved.nearRate} ${saved.quoteCurrencyLabel}/${saved.baseCurrencyLabel}`],
     ...(saved.farValueDate?[['Far value date',displayPaymentDate(saved.farValueDate)] as const]:[]),
     ...(saved.farRate?[['Far contractual rate',`${saved.farRate} ${saved.quoteCurrencyLabel}/${saved.baseCurrencyLabel}`] as const]:[]),
     ...(saved.farBaseNotional?[['Far base notional',`${amountText(saved.farBaseNotional,'quantity')} ${saved.baseCurrencyLabel}`] as const]:[]),
     ['Valuation currency',saved.valuationCurrencyLabel],
     ['Valuation policy',fxValuationPolicyLabel(saved.valuationPolicy)],
     ['Discounting',saved.discounting?'Currency discount curves':'Undiscounted'],
     ...(holding.unavailableReason?[['Valuation status',valuationReason(holding.unavailableReason as ValuationReason,holding.instrumentType)] as const]:[]),
    ],
   }],
   termsContent:host=>{
    const wrap=el('div',undefined,'fx-trade-detail');
    wrap.append(
     el('h4','Currency cash legs'),
     makeTable(['Slot','Currency','Value date','Sign','Discounted'],
      saved.sides.map(s=>[String(s.slot+1),s.currencyLabel??s.currency.toUpperCase(),displayPaymentDate(s.valueDate),s.coefficient,s.nativeDiscounted?'Yes':'No'])),
     auditDetails('Audit & technical details',[
      ['Trade ID',saved.tradeId],
      ['Instrument ID',saved.instrumentId],
      ['Binding ID',saved.bindingId],
      ['Revision',String(saved.revision)],
      ...saved.sides.map(s=>[`Side ${s.slot+1} ID`,s.sideId] as const),
     ]),
    );
    host.append(wrap);
    return ()=>wrap.remove();
   },
   history:[{
    title:`Revision ${saved.revision}`,
    rows:[
     ['Trade date',displayPaymentDate(saved.tradeDate)],
     ['Legal entity',displayName(saved.legalEntity)],
     ['Counterparty',displayName(saved.counterparty)],
     ['Booked by',saved.trader],
     ['Booked at',displayExactInstant(saved.executedAt,zone)],
    ],
   }],
  }),
 };
}
