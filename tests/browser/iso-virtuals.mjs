export async function run({command,evaluate,wait,click,set,persona,check,shot,idle,url}){
  await command('Runtime.enable');
  await command('Page.enable');
  await command('Emulation.setDeviceMetricsOverride',{width:1440,height:1050,deviceScaleFactor:1,mobile:false});
  await command('Page.navigate',{url:url+'/'});
  await wait("document.querySelector('#nav-futures')&&"+idle,30000);

  // 1. Trader Blotter: verify VIRTUAL pills, ISO virtual DART P&L summary tile, and docked 25h DST detail panel
  await persona('trader');
  const frame=await evaluate("(async()=>{const w=await(await window.workspaceFetch('/api/workspace')).json();return w.frames.find(f=>f.at.startsWith('2020-12-18')&&w.initialFrameIds.includes(f.id)).id;})()");
  await set('#snapshot',frame);
  await wait(idle,20000);
  await click('#nav-futures');
  await wait("!!document.querySelector('#desk-positions .tabulator-row[data-row-key]')&&document.querySelector('#futures-page').dataset.pricingState==='complete'&&"+idle,30000);
  await set('#blotter-row-group','');
  await wait(idle,15000);

  await check('Blotter renders ISO virtual, UTC, and ERCOT DAM PTP rows with VIRTUAL pill and ISO virtual DART P&L tile',
    `(()=>{
      const grid=document.querySelector('#desk-positions')?.textContent||'';
      const strip=document.querySelector('#blotter-strip')?.textContent||'';
      return grid.includes('VIRTUAL')&&grid.includes('NODE_A')&&grid.includes('HB_NORTH')
        &&strip.includes('ISO virtual DART P&L')&&document.querySelector('#error').hidden;
    })()`);

  // Open 25h PJM INC strip in docked details panel
  await evaluate(`(()=>{
    const rows=[...document.querySelectorAll('#desk-positions .tabulator-row[data-row-key]')];
    const row=rows.find(r=>r.textContent.includes('VIRTUAL')&&r.textContent.includes('NODE_A')&&r.textContent.includes('2020-11-01')&&r.textContent.includes('Virtual supply (INC)'));
    if(!row)throw Error('Missing PJM 2020-11-01 25h INC VIRTUAL row in Blotter');
    row.click();
  })()`);
  await wait("!document.querySelector('#blotter-pane-details').hidden&&document.querySelector('#position-details')?.textContent.includes('Operating-day hourly matrix (25 hours)')&&"+idle,20000);

  await check('Docked 25h PJM INC detail displays plain practitioner labels, HB 01 (2nd) DST row, and collapsible audit details without raw wire enums',
    `(()=>{
      const text=document.querySelector('#position-details').textContent||'';
      const hasTerms=text.includes('Virtual supply (INC)')&&text.includes('DA–RT energy LMP spread')
        &&text.includes('Hourly integrated RT LMP (or 12×5m mean)')&&text.includes('25 hours')
        &&text.includes('HB 01 (2nd)')&&text.includes('Settled RT actual');
      const noRaw=!text.includes('energy_da_rt_spread_v1')&&!text.includes('hourly_integrated_rt_lmp_v1')
        &&!text.includes('intraday_rt_forward_mark_v1')&&!text.includes('settled_actual')&&!text.includes('undefined');
      const hasAudit=[...document.querySelectorAll('#position-details details summary')].some(s=>s.textContent.includes('Audit & technical details'));
      return hasTerms&&noRaw&&hasAudit&&document.querySelector('#error').hidden;
    })()`);
  await shot('iso-virtual-blotter-detail');

  // 2. Markets -> ISO LMPs & auctions -> Virtuals & UTC tab
  await click('#nav-iso-auctions');
  await wait("!document.querySelector('#iso-auctions-page').hidden&&!!document.querySelector('[data-iso-tab=\"virtuals\"]')&&"+idle,20000);
  await click('[data-iso-tab="virtuals"]');
  await wait("document.querySelector('#iso-auctions-page').textContent.includes('ISO virtual & UTC positions')&&!!document.querySelector('#iso-virtual-load-hours')&&"+idle,20000);

  await check('Virtuals & UTC tab renders booked positions, detail panel, and hourly matrix with zero raw wire enums',
    `(()=>{
      const text=document.querySelector('#iso-auctions-page').textContent||'';
      const hasPlain=text.includes('ISO virtual & UTC positions')&&text.includes('Operating-day hourly matrix')
        &&text.includes('Virtual supply (INC)')&&text.includes('Up-to-Congestion (UTC)')&&text.includes('DAM PTP Obligation');
      const noRaw=!text.includes('pjm_utc_congestion_only_v1')&&!text.includes('pjm_utc_congestion_plus_loss_v1')
        &&!text.includes('ercot_dam_ptp_spp_v1')&&!text.includes('hourly_mean_15m_spp_v1')&&!text.includes('undefined');
      return hasPlain&&noRaw&&document.querySelector('#error').hidden;
    })()`);

  // Verify backend operating-day DST compiler directly in the UI: PJM spring-forward = 23h, MISO fixed-EST = 24h, PJM fall-back = 25h
  await set('#iso-virtual-book-market','pjm');
  await set('#iso-virtual-book-op-date','2020-03-08');
  await click('#iso-virtual-load-hours');
  await wait("document.querySelector('#iso-auctions-page').textContent.includes('Loaded 23 native operating hours')&&"+idle,15000);

  await set('#iso-virtual-book-market','miso');
  await set('#iso-virtual-book-op-date','2020-03-08');
  await click('#iso-virtual-load-hours');
  await wait("document.querySelector('#iso-auctions-page').textContent.includes('Loaded 24 native operating hours')&&"+idle,15000);

  // Book a 25h PJM fall-back INC live through the manual form and record its immutable DART determination
  await set('#iso-virtual-book-market','pjm');
  await set('#iso-virtual-book-op-date','2020-11-01');
  await click('#iso-virtual-load-hours');
  await wait("document.querySelector('#iso-auctions-page').textContent.includes('Loaded 25 native operating hours')&&"+idle,15000);
  await wait("[...document.querySelector('#iso-virtual-book-source').options].some(o=>o.textContent.includes('NODE_A'))",15000);
  await evaluate(`(()=>{
    const source=document.querySelector('#iso-virtual-book-source');
    source.value=[...source.options].find(o=>o.textContent.includes('NODE_A')).value;
    source.dispatchEvent(new Event('change',{bubbles:true}));
  })()`);
  await set('#iso-virtual-book-rtNodeCurve','none');
  await set('#iso-virtual-book-trade-date','2020-10-31');
  await set('#iso-virtual-book-payment-at','2020-11-08T13:00');
  await set('#iso-virtual-book-mw','1');
  await set('#iso-virtual-book-da-price','41.00');
  await click('#iso-virtual-book-submit');
  await wait("document.querySelector('#iso-auctions-page').textContent.includes('25 operating hours')&&document.querySelector('#iso-auctions-page').textContent.includes('Booked TR-')&&"+idle,20000);

  await click('[data-action="record-virtual-determination"]');
  await wait("document.querySelector('#iso-auctions-page').textContent.includes('DART settlement determination receipt')&&"+idle,20000);
  await shot('iso-virtual-workbench');

  // 3. Virtual award intake tab: stage a JSON 25h DEC strip as editor, then book atomically as trader
  const fallbackHours=await evaluate("(async()=>{const r=await window.workspaceFetch('/api/iso/virtuals/operating-hours?iso=pjm&operatingDate=2020-11-01');return (await r.json()).hours;})()");
  const jsonBatch=JSON.stringify(fallbackHours.map((h,i)=>({
    external_award_id:'UI-JSON-DEC-'+String(i).padStart(2,'0'),
    external_account_id:'PJM-VIRT-01',
    operating_date:'2020-11-01',
    virtual_kind:'virtual_demand',
    source_node_code:'NODE_A',
    sink_node_code:null,
    hour_start_utc:h.hourStartUtc,
    hour_end_utc:h.hourEndUtc,
    hour_beginning:h.hourBeginning,
    dst_occurrence:h.dstOccurrence,
    cleared_mw:'1',
    cleared_da_price:'34.00',
    settlement_policy:'energy_da_rt_spread_v1',
    rt_source_policy:'hourly_integrated_rt_lmp_v1',
    valuation_policy:'intraday_rt_forward_mark_v1',
    currency_code:'usd',
  })));

  await persona('editor');
  await click('#nav-iso-auctions');
  await wait("!document.querySelector('#iso-auctions-page').hidden&&!!document.querySelector('[data-iso-tab=\"virtual-intake\"]')&&"+idle,20000);
  await click('[data-iso-tab="virtual-intake"]');
  await wait("document.querySelector('[data-iso-tab=\"virtual-intake\"]')?.getAttribute('aria-selected')==='true'&&!!document.querySelector('#iso-virtual-import-submit')&&"+idle,20000);
  await set('#iso-virtual-import-market','pjm');
  await set('#iso-virtual-import-format','json');
  await set('#iso-virtual-import-provenance','SyntheticFixture');
  await set('#iso-virtual-import-content',jsonBatch);
  await click('#iso-virtual-import-submit');
  await wait("document.querySelector('#iso-auctions-page').textContent.includes('Staged 25 award rows across 1 strips')&&"+idle,20000);

  await persona('trader');
  await set('#snapshot',frame);
  await wait(idle,20000);
  await click('#nav-iso-auctions');
  await wait("!document.querySelector('#iso-auctions-page').hidden&&!!document.querySelector('[data-iso-tab=\"virtual-intake\"]')&&"+idle,20000);
  await click('[data-iso-tab="virtual-intake"]');
  await wait("document.querySelector('[data-iso-tab=\"virtual-intake\"]')?.getAttribute('aria-selected')==='true'&&!!document.querySelector('#iso-virtual-intake-book-btn')&&!!document.querySelector('[data-strip-key]')&&"+idle,20000);
  await evaluate(`(()=>{
    const cb=document.querySelector('[data-strip-key]');
    if(!cb)throw Error('Missing staged virtual strip checkbox');
    if(!cb.checked)cb.click();
  })()`);
  await set('#iso-virtual-intake-trade-date','2020-10-31');
  await set('#iso-virtual-intake-payment-at','2020-11-08T13:00');
  await evaluate(`(()=>{
    const selected=document.querySelector('[data-strip-key]:checked');
    const pricing=[...document.querySelectorAll('[data-virtual-strip-curves]')].find(p=>p.dataset.virtualStripCurves===selected.dataset.stripKey);
    for(const input of pricing.querySelectorAll('select:not(:disabled)')){
      input.value='none';input.dispatchEvent(new Event('change',{bubbles:true}));
    }
  })()`);
  await click('#iso-virtual-intake-book-btn');
  await wait("document.querySelector('#iso-auctions-page').textContent.includes('Booked 1 staged virtual strip atomically')&&"+idle,20000);
  await shot('iso-virtual-intake');

  // 4. Risk Analyst persona (ReadTrades without BookTrade/AmendTrade): write controls hidden in Blotter and Virtuals workbench, plain Side labels in Audit details
  await persona('risk');
  await set('#snapshot',frame);
  await wait(idle,20000);
  await click('#nav-futures');
  await wait("!!document.querySelector('#desk-positions .tabulator-row[data-row-key]')&&document.querySelector('#futures-page').dataset.pricingState==='complete'&&"+idle,30000);
  await set('#blotter-row-group','');
  await wait(idle,15000);
  await evaluate(`(()=>{
    const rows=[...document.querySelectorAll('#desk-positions .tabulator-row[data-row-key]')];
    const row=rows.find(r=>r.textContent.includes('VIRTUAL')&&r.textContent.includes('NODE_A')&&r.textContent.includes('2020-11-01')&&r.textContent.includes('Virtual supply (INC)'));
    if(!row)throw Error('Missing PJM 2020-11-01 25h INC VIRTUAL row in Risk Analyst Blotter');
    row.click();
  })()`);
  await wait("!document.querySelector('#blotter-pane-details').hidden&&document.querySelector('#position-details')?.textContent.includes('Operating-day hourly matrix (25 hours)')&&"+idle,20000);
  await check('Read-only Risk Analyst Blotter detail hides Record DART determination button and renders plain Side labels inside Audit & technical details',
    `(()=>{
      const details=document.querySelector('#position-details');
      const noDet=!details.querySelector('[data-action="blotter-record-virtual-determination"]');
      const audit=details.querySelector('details');
      if(audit)audit.open=true;
      const text=details.textContent||'';
      const plainSides=text.includes('DA cleared award')&&(text.includes('RT energy floating')||text.includes('RT path floating'));
      const noRawSide=!text.includes('da_award')&&!text.includes('rt_energy')&&!text.includes('rt_path');
      return noDet&&plainSides&&noRawSide&&document.querySelector('#error').hidden;
    })()`);

  await click('#nav-iso-auctions');
  await wait("!document.querySelector('#iso-auctions-page').hidden&&!!document.querySelector('[data-iso-tab=\"virtuals\"]')&&"+idle,20000);
  await click('[data-iso-tab="virtuals"]');
  await wait("document.querySelector('[data-iso-tab=\"virtuals\"]')?.getAttribute('aria-selected')==='true'&&document.querySelector('#iso-auctions-page').textContent.includes('ISO virtual & UTC positions')&&"+idle,20000);
  await check('Risk Analyst sees read-only virtual positions and hourly matrix with booking and determination controls hidden',
    `(()=>{
      const hasPositions=document.querySelector('#iso-auctions-page').textContent.includes('ISO virtual & UTC positions');
      const noBook=!document.querySelector('[data-iso-virtual-book-form]');
      const noDet=!document.querySelector('[data-action="record-virtual-determination"]');
      return hasPositions&&noBook&&noDet&&document.querySelector('#error').hidden;
    })()`);

  // 5. ReadMarketData-only viewer sees no virtual trades or write forms and no uncaught page error
  await persona('viewer');
  await click('#nav-iso-auctions');
  await wait("!document.querySelector('#iso-auctions-page').hidden&&!!document.querySelector('[data-iso-tab=\"virtuals\"]')&&"+idle,20000);
  await click('[data-iso-tab="virtuals"]');
  await wait("document.querySelector('[data-iso-tab=\"virtuals\"]')?.getAttribute('aria-selected')==='true'&&!document.querySelector('[data-iso-virtual-book-form]')&&"+idle,15000);
  await check('ReadMarketData-only viewer cannot view virtual trade rows or booking forms and hits no page error',
    `(()=>{
      const text=document.querySelector('#iso-auctions-page').textContent||'';
      const noPositions=!text.includes('TR-000001');
      const noBook=!document.querySelector('[data-iso-virtual-book-form]');
      const noDet=!document.querySelector('[data-action="record-virtual-determination"]');
      return noPositions&&noBook&&noDet&&document.querySelector('#error').hidden;
    })()`);
}
