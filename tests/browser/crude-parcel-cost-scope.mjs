import assert from 'node:assert/strict';

// Real API commands, native facts and independently specified structural outcomes.
export async function checkCostScope({api, business, ownerId, day, parcel, receipt, plan, reference, tradingBookId, bookCrude, native}) {
  const id=()=>crypto.randomUUID();
  const next=new Date(`${day}T00:00:00Z`);next.setUTCDate(next.getUTCDate()+1);
  const financeDay=next.toISOString().slice(0,10);
  const financeContext={...business,effectiveOn:financeDay};
  const at=`${financeDay}T00:00:00Z`;
  const read=()=>api('crude/parcels/read',{context:business,parcelId:parcel});
  const finance=()=>api('crude/parcels/cost-scope/read',{context:financeContext,parcelId:parcel});
  const send=(command,owner=ownerId,expected=200,operationId=id(),path='record')=>api(`crude/parcels/cost-scope/${path}`,{
    context:financeContext,ownerId:owner,operationId,effectiveAt:command.kind==='enroll'?`${financeDay}T01:00:00Z`:command.kind==='withdraw_book'?`${financeDay}T02:00:00Z`:at,command},expected);
  const original=await read();
  assert.equal(original.costStructure.enrolled,false);
  const proposal={kind:'propose_book',bookId:id(),legalEntityId:reference.legalEntityId,legalEntityRevision:reference.legalEntityRevision,
    tradingBookId,currencyCatalogId:reference.deliveryReferenceCatalogId,currencyRevisionId:reference.deliveryReferenceRevisionId,currencyCode:'usd',
    quantityCatalogId:reference.deliveryReferenceCatalogId,quantityRevisionId:reference.deliveryReferenceRevisionId,quantityCode:reference.quantityCode,
    profile:'crude_parcel_cost_v1',evidence:'Synthetic exact single-book coverage'};
  const proposed=await send(proposal);
  const approval={kind:'accept_book',coverageId:proposed.coverageId,evidence:'Synthetic independent approval'};
  await send(approval,ownerId,403); // An otherwise authorized proposer cannot approve their own policy.
  await api('profile',{profile:'risk'});
  const approver=(await read()).ownerId;
  const review=await api('crude/parcels/cost-scope/coverage',{context:financeContext,coverageId:proposed.coverageId});
  for(const key of ['legalEntityId','legalEntityRevision','tradingBookId','currencyCatalogId','currencyRevisionId','currencyCode','quantityCatalogId','quantityRevisionId','quantityCode','profile'])assert.deepEqual(review[key],proposal[key]);
  assert.equal(review.acceptance,null);
  await send(approval,approver);
  await api('profile',{profile:'trader'});
  const enroll={kind:'enroll',coverageId:proposed.coverageId,parcelId:parcel,receiptId:receipt.eventId,
    planId:plan.id,supplyOrdinal:plan.lines.find(l=>l.role==='supply').ordinal,expectedStateVersion:original.stateVersion,
    evidence:'Synthetic whole owned receipt enrollment'};
  await send(enroll,ownerId,200,id(),'preview');
  assert.equal((await read()).costStructure.enrolled,false,'Preview must not enroll or consume book generation');
  const operation=id();
  const admitted=await send(enroll,ownerId,200,operation);
  assert.deepEqual(await send(enroll,ownerId,200,operation),admitted,'Exact request retains its first outcome');
  assert.deepEqual(await send({...enroll,expectedStateVersion:999999}),admitted,'Equivalent fact under a new request creates no second enrollment');
  const recovery=await api('crude/parcels/cost-scope/status',{context:financeContext,ownerId,operationId:operation});
  assert.deepEqual(recovery.outcome,admitted);
  const structure=(await read()).costStructure;
  assert.equal(structure.enrolled,true);
  assert.equal(structure.activeAtRead,false,'Known future enrollment remains a disclosed constraint on backdated mutations');
  assert.equal((await api('crude/parcels/cost-scope/read',{context:business,parcelId:parcel})).enrolled,false,'Financial enrollment remains exact at business time');
  assert.equal(structure.quantity,'10000');
  assert.equal(structure.tradingBookId,tradingBookId);
  for(const forbidden of ['coverageId','accountingBookId','financialStatus','cost','generation','approved'])assert.equal(Object.hasOwn(structure,forbidden),false);
  const empty=await finance();
  assert.equal(empty.financialStatus,'pending');
  assert.deepEqual(empty.dispatches,[]);
  const stage=original.stages.at(-1);
  const growth={context:business,ownerId,operationId:id(),effectiveAt:`${day}T07:05:00Z`,command:{kind:'stage',parcelId:parcel,
    expectedStateVersion:original.stateVersion,expectedStageRevision:stage.revision,stage:stage.stage,liftingFrom:new Date(stage.liftingFrom).toISOString(),
    liftingTo:new Date(stage.liftingTo).toISOString(),quantity:'11000',carrierReference:stage.carrierReference,discrepancyTolerancePercent:null,evidence:'Synthetic incompatible growth'}};
  assert.equal((await api('crude/parcels/preview',growth,422)).code,'crude_cost_structure');
  assert.equal((await api('crude/parcels/record',growth,422)).code,'crude_cost_structure');
  const otherBook='d1000000-0000-0000-0000-000000000002';
  assert.notEqual(otherBook,tradingBookId);
  const crossBookSale=(await bookCrude(-1,'100',otherBook)).tradeId;
  const replacement=original.allocationPlans.find(p=>p.id===plan.id).lines.map(l=>({role:l.role,custodySide:l.custodySide,
    tradeId:l.tradeId,tradeRevision:l.tradeRevision,quantity:l.role==='owned_inventory'?'5900':l.quantity,...(l.nativeEventId?{nativeEventId:l.nativeEventId}:{})}));
  replacement.push({role:'sale',custodySide:'destination',tradeId:crossBookSale,tradeRevision:1,quantity:'100'});
  const badPlan={context:business,ownerId,operationId:id(),effectiveAt:`${day}T07:05:00Z`,command:{kind:'allocate',parcelId:parcel,
    expectedStateVersion:original.stateVersion,expectedAllocationPlanId:plan.id,lines:replacement,evidence:'Synthetic cross-book plan'}};
  assert.equal((await api('crude/parcels/preview',badPlan,422)).code,'crude_cost_structure');
  assert.equal((await api('crude/parcels/record',badPlan,422)).code,'crude_cost_structure');
  const unlinkedSale=(await bookCrude(-1,'100')).tradeId;
  const purchase=original.allocationPlans.find(p=>p.id===plan.id).lines.find(l=>l.role==='supply').tradeId;
  const unlinked=await native(purchase,'allocation',{receiptId:receipt.eventId,quantity:'100',saleTradeId:unlinkedSale,saleRevision:1},5,422);
  assert.equal(unlinked.code,'crude_cost_reservation');
  assert.deepEqual((await read()).allocationPlans,original.allocationPlans,'Failed previews and writes retain the native plan');
  // Financial policy withdrawal changes no native constraint/revision or physical command outcome.
  await api('profile',{profile:'risk'});
  const withdrawal={kind:'withdraw_book',coverageId:proposed.coverageId,evidence:'Synthetic policy withdrawal'};
  assert.equal((await api('crude/parcels/cost-scope/record',{context:financeContext,ownerId:approver,operationId:id(),
    effectiveAt:`${financeDay}T00:30:00Z`,command:withdrawal},422)).code,'crude_cost_policy','Policy withdrawal cannot precede an admitted enrollment');
  await send(withdrawal,approver);
  await api('profile',{profile:'trader'});
  assert.deepEqual((await read()).costStructure,structure);
  await api('profile',{profile:'editor'});
  assert.deepEqual((await read()).costStructure,structure);
  await api('crude/parcels/cost-scope/read',{context:financeContext,parcelId:parcel},403);
  const verify=async dispatchIds=>{
    await api('profile',{profile:'trader'});
    const scope=await finance();
    assert.deepEqual(scope.dispatches.map(x=>[x.dispatchId,x.ordinal,x.quantity,x.financialStatus]),
      dispatchIds.map((dispatchId,i)=>[dispatchId,i+1,i===0?'1000':'3000','pending']));
    assert.deepEqual((await read()).costStructure,structure,'Native dispatch and pending finance preserve immutable constraints');
    console.log('PASS cost scope: independent coverage approval, preview rollback, enrollment replay, private constraints and dispatch after policy withdrawal');
  };
  verify.proposal=proposal;
  return verify;
}

export async function checkPreexistingDispatch({api,business,ownerId,parcel,receiptId,plan,proposal,dispatch}) {
  const financeContext={...business,effectiveOn:'2021-01-16'};
  const send=(command,owner=ownerId,path='record',expected=200)=>api(`crude/parcels/cost-scope/${path}`,{
    context:financeContext,ownerId:owner,operationId:crypto.randomUUID(),effectiveAt:'2021-01-16T03:00:00Z',command},expected);
  const proposed=await send({...proposal,bookId:crypto.randomUUID(),evidence:'Synthetic dispatch-first coverage'});
  await api('profile',{profile:'risk'});
  const approver=(await api('crude/parcels/read',{context:business,parcelId:parcel})).ownerId;
  await send({kind:'accept_book',coverageId:proposed.coverageId,evidence:'Synthetic independent approval'},approver);
  await api('profile',{profile:'trader'});
  const state=await api('crude/parcels/read',{context:business,parcelId:parcel});
  const enroll={kind:'enroll',coverageId:proposed.coverageId,parcelId:parcel,receiptId,planId:plan.id,
    supplyOrdinal:plan.lines.find(l=>l.role==='supply').ordinal,expectedStateVersion:state.stateVersion,evidence:'Synthetic dispatch-first enrollment'};
  await send(enroll,ownerId,'preview');
  await dispatch();
  for(const path of ['preview','record'])assert.equal((await send(enroll,ownerId,path,422)).code,'crude_cost_scope');
  assert.equal((await api('crude/parcels/cost-scope/read',{context:financeContext,parcelId:parcel})).enrolled,false);
  console.log('PASS dispatch before enrollment: eligible preview, native dispatch, refused enrollment with no cost participation');
}
