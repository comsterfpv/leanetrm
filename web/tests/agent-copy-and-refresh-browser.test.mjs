import test from 'node:test';
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import {browserAvailable,withBrowserPage,browserTestTimeout} from './browser-page.mjs';

const page=(await readFile(new URL('../src/index.html',import.meta.url),'utf8'))
  .replace('<script type="module" src="/app.js"></script>','');

function setupFixtureScript(){
  return `(async()=>{
    window.calls=[];window.errors=[];window.agentVersionSeq=0;window.agentCounter=0;
    const modelId='72000000-0000-4000-8000-000000000001';
    const baseAgentId='72000000-0000-4000-8000-000000000010';
    const emptyAgentId='72000000-0000-4000-8000-000000000011';
    const retiredAgentId='72000000-0000-4000-8000-000000000012';
    window.ids={modelId,baseAgentId,emptyAgentId,retiredAgentId};
    window.currentModelVersion=2;
    const vendors=[{code:'anthropic',name:'Anthropic'}];
    const roles=[
      {code:'access_administrator',name:'Access administrator',permissions:['UseAgents']},
      {code:'risk_analyst',name:'Risk analyst',permissions:['ReadMarketData','ReadTrades','UseAgents']},
      {code:'trader',name:'Trader',permissions:['ReadMarketData','ReadTrades','UseAgents']}
    ];
    const operatingRoles=[
      {code:'none',name:'No additional operating role',permissions:[]},
      {code:'gas_lifecycle_operator',name:'Gas lifecycle operator',permissions:['ReadGasOwnedHoldings','ReadMarketData','ReadTrades','RecordGasOwnedHoldings']}
    ];
    const tools=[
      {code:'read_current_page',permissions:[]},
      {code:'read_market_data',permissions:['ReadMarketData']},
      {code:'read_trades',permissions:['ReadMarketData','ReadTrades']}
    ];
    const v1={version:1,description:'Answers portfolio questions.',instructions:'Line one.\\nLine two.',
      model:{id:modelId,version:2,vendor:'anthropic',identifier:'synthetic-model',displayName:'Synthetic model',current:true},
      reasoning:'high',caching:true,tools:['read_current_page','read_trades'],allowedRoles:['risk_analyst','trader'],operatingRole:'gas_lifecycle_operator',
      limits:{toolSteps:12,inputTokens:150000,outputTokens:3072,elapsedSeconds:180,readSeconds:20,retries:3,historyTurns:15},
      grantDays:14,savedBy:'Synthetic admin',savedAt:'2026-10-20T12:00:00Z'};
    const retiredV1={...v1,version:3,description:'Retired desk guide.',instructions:'Retired instructions.',
      model:{...v1.model,version:1,current:false},operatingRole:'none',tools:['read_current_page'],allowedRoles:['trader']};
    window.agentsState=[
      {id:baseAgentId,name:'Portfolio guide',version:3,state:'active',publishedVersion:1,newest:v1,published:v1},
      {id:emptyAgentId,name:'Blank agent',version:1,state:'active',publishedVersion:null,newest:null,published:null},
      {id:retiredAgentId,name:'Retired guide',version:5,state:'retired',publishedVersion:3,newest:retiredV1,published:retiredV1}
    ];
    window.directoryResponse=()=>({
      vendors,roles,operatingRoles,tools,
      models:[{id:modelId,version:window.currentModelVersion,vendor:'anthropic',identifier:'synthetic-model',displayName:'Synthetic model',outputLimit:8192,reasoningEfforts:['low','high']}],
      bounds:{instructions:6000,grantDays:90},
      agents:structuredClone(window.agentsState),
      audit:[]
    });
    window.failNextCreate=null;
    window.failNextDirectory=null;
    window.failNextSave=null;
    window.changedCount=0;
    const {setupAgentSettings}=await import('/agent-settings.js');
    document.querySelector('#ai-page').hidden=false;
    document.querySelector('#ai-agents').hidden=false;
    window.agentSettings=setupAgentSettings({
      api:async(path,body)=>{
        window.calls.push({path,body});
        if(path==='settings/ai/agents'){
          if(window.failNextDirectory){const err=window.failNextDirectory;window.failNextDirectory=null;throw err;}
          return window.directoryResponse();
        }
        if(path==='settings/ai/agents/create'){
          if(window.failNextCreate){const err=window.failNextCreate;window.failNextCreate=null;throw err;}
          if(window.agentsState.some(a=>a.name.toLowerCase()===body.name.toLowerCase()))
            throw Object.assign(Error('Taken'),{code:'model_admin_conflict'});
          const id='72000000-0000-4000-8000-'+String(100+(++window.agentCounter)).padStart(12,'0');
          const created={id,name:body.name,version:1,state:'active',publishedVersion:null,newest:null,published:null};
          window.agentsState.push(created);
          return structuredClone(created);
        }
        if(path==='settings/ai/agents/save-operating-role'){
          if(window.failNextSave){const err=window.failNextSave;window.failNextSave=null;throw err;}
          const target=window.agentsState.find(a=>a.id===body.agentId);
          const nextVer=(target.newest?.version??0)+1;
          target.version+=1;
          target.newest={version:nextVer,description:body.description,instructions:body.instructions,
            model:{id:body.modelId,version:body.modelVersion,vendor:'anthropic',identifier:'synthetic-model',displayName:'Synthetic model',current:body.modelVersion===window.currentModelVersion},
            reasoning:body.reasoning,caching:body.caching,tools:[...body.tools],allowedRoles:[...body.allowedRoles],operatingRole:body.operatingRole,
            limits:{...body.limits},grantDays:body.grantDays,savedBy:'Synthetic admin',savedAt:'2026-10-21T12:00:00Z'};
          return structuredClone(target);
        }
        if(path==='settings/ai/agents/publish'){
          const target=window.agentsState.find(a=>a.id===body.agentId);
          target.version+=1;
          target.publishedVersion=target.newest.version;
          target.published=structuredClone(target.newest);
          return structuredClone(target);
        }
        if(path==='settings/ai/agents/retire'){
          const target=window.agentsState.find(a=>a.id===body.agentId);
          target.version+=1;
          target.state='retired';
          return structuredClone(target);
        }
        throw Error('Unexpected path: '+path);
      },
      act:async work=>{try{await work();}catch(error){window.errors.push(error instanceof Error?error.message:String(error));}},
      busy:()=>false,
      zone:()=>'UTC',
      identity:()=>'synthetic-copy-admin',
      onChanged:()=>{window.changedCount++;window.onAgentsChanged?.();}
    });
    await window.agentSettings.load();
  })()`;
}

test('Copy agent creates a named copy, pre-fills every version field into the draft form, and handles retired agents and outdated models',{skip:!browserAvailable,timeout:browserTestTimeout},async()=>{
  await withBrowserPage(page,async evaluate=>{
    await evaluate(setupFixtureScript());

    // An agent with no saved version hides Copy agent.
    await evaluate(`[...document.querySelectorAll('#ai-agent-table tbody tr')].find(r=>r.cells[0].textContent==='Blank agent').cells[0].querySelector('button').click()`);
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy').hidden"),true,'blank agent hides Copy agent');

    // Open active agent with saved version -> Copy agent is visible and reveals inline copy form.
    await evaluate(`[...document.querySelectorAll('#ai-agent-table tbody tr')].find(r=>r.cells[0].textContent==='Portfolio guide').cells[0].querySelector('button').click()`);
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy').hidden"),false,'agent with saved version offers Copy agent');
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-form').hidden"),true,'copy form starts hidden');
    await evaluate("document.querySelector('#ai-agent-copy').click()");
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-form').hidden"),false,'clicking Copy agent reveals the copy form');
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-name').value"),'','new agent name starts blank without inventing a default');
    assert.match(await evaluate("document.querySelector('#ai-agent-copy-help').textContent"),/version 1.*Portfolio guide/);

    // Duplicate name refusal leaves the copy form open so the administrator can pick another name.
    await evaluate("document.querySelector('#ai-agent-copy-name').value='Portfolio guide';document.querySelector('#ai-agent-copy-form').requestSubmit();");
    await evaluate("new Promise(r=>setTimeout(r,30))");
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-form').hidden"),false,'duplicate name keeps copy form open');
    assert.match(await evaluate("window.errors.at(-1)"),/name is taken/);

    // Valid name sends exact create payload {operationId, name}, opens the new agent, and pre-fills every field.
    await evaluate("document.querySelector('#ai-agent-copy-name').value='Desk portfolio guide';document.querySelector('#ai-agent-copy-form').requestSubmit();");
    await evaluate("new Promise(r=>setTimeout(r,40))");
    const createBody=await evaluate("window.calls.filter(c=>c.path==='settings/ai/agents/create').at(-1).body");
    assert.deepEqual(Object.keys(createBody).sort(),['name','operationId']);
    assert.equal(createBody.name,'Desk portfolio guide');
    assert.equal(await evaluate("document.querySelector('#ai-agent-title').textContent"),'Desk portfolio guide');
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-form').hidden"),true);
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-note').hidden"),false);
    assert.match(await evaluate("document.querySelector('#ai-agent-copy-note').textContent"),/Portfolio guide.*version 1/);
    const filled=await evaluate(`({
      description:document.querySelector('#ai-agent-description').value,
      instructions:document.querySelector('#ai-agent-instructions').value,
      model:document.querySelector('#ai-agent-model').value,
      effort:document.querySelector('#ai-agent-effort').value,
      caching:document.querySelector('#ai-agent-caching').value,
      operatingRole:document.querySelector('#ai-agent-operating-role').value,
      tools:[...document.querySelectorAll('#ai-agent-tools input:checked')].map(b=>b.value),
      roles:[...document.querySelectorAll('#ai-agent-roles input:checked')].map(b=>b.value),
      toolSteps:document.querySelector('#ai-agent-tool-steps').value,
      inputTokens:document.querySelector('#ai-agent-input-tokens').value,
      outputTokens:document.querySelector('#ai-agent-output-tokens').value,
      elapsed:document.querySelector('#ai-agent-elapsed').value,
      read:document.querySelector('#ai-agent-read').value,
      retries:document.querySelector('#ai-agent-retries').value,
      history:document.querySelector('#ai-agent-history').value,
      grantDays:document.querySelector('#ai-agent-grant-days').value
    })`);
    assert.deepEqual(filled,{
      description:'Answers portfolio questions.',instructions:'Line one.\nLine two.',
      model:'72000000-0000-4000-8000-000000000001',effort:'high',caching:'on',operatingRole:'gas_lifecycle_operator',
      tools:['read_current_page','read_trades'],roles:['risk_analyst','trader'],
      toolSteps:'12',inputTokens:'150000',outputTokens:'3072',elapsed:'180',read:'20',retries:'3',history:'15',grantDays:'14'
    });

    // Saving the copied form saves version 1 on the new agent and clears the copy note.
    await evaluate("document.querySelector('#ai-agent-form').requestSubmit();");
    await evaluate("new Promise(r=>setTimeout(r,40))");
    const saveBody=await evaluate("window.calls.filter(c=>c.path==='settings/ai/agents/save-operating-role').at(-1).body");
    assert.equal(saveBody.expectedVersion,1);
    assert.equal(saveBody.description,'Answers portfolio questions.');
    assert.equal(saveBody.operatingRole,'gas_lifecycle_operator');
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-note').hidden"),true);
    assert.equal(await evaluate("document.querySelector('#ai-agent-publish').hidden"),false);

    // Copying a retired agent with an outdated model capability version still works and flags the outdated model cleanly.
    await evaluate(`[...document.querySelectorAll('#ai-agent-table tbody tr')].find(r=>r.cells[0].textContent==='Retired guide').cells[0].querySelector('button').click()`);
    assert.equal(await evaluate("document.querySelector('#ai-agent-form').hidden"),true,'retired agent hides edit form');
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy').hidden"),false,'retired agent still offers Copy agent');
    await evaluate("document.querySelector('#ai-agent-copy').click();document.querySelector('#ai-agent-copy-name').value='Reborn guide';document.querySelector('#ai-agent-copy-form').requestSubmit();");
    await evaluate("new Promise(r=>setTimeout(r,40))");
    assert.equal(await evaluate("document.querySelector('#ai-agent-title').textContent"),'Reborn guide');
    assert.equal(await evaluate("document.querySelector('#ai-agent-description').value"),'Retired desk guide.');
    assert.equal(await evaluate("document.querySelector('#ai-agent-model').value"),'','outdated model capability version is left unchosen');
    assert.equal(await evaluate("document.querySelector('#ai-agent-model-pin-note').hidden"),false,'model pin note explains why model is unchosen');

    // Reload failure after create confirmation still applies copied settings on next refresh, and access_denied wipes copy state.
    await evaluate(`[...document.querySelectorAll('#ai-agent-table tbody tr')].find(r=>r.cells[0].textContent==='Portfolio guide').cells[0].querySelector('button').click()`);
    await evaluate("document.querySelector('#ai-agent-copy').click();document.querySelector('#ai-agent-copy-name').value='Reloaded copy';window.failNextDirectory=new TypeError('Synthetic blip');document.querySelector('#ai-agent-copy-form').requestSubmit();");
    await evaluate("new Promise(r=>setTimeout(r,40))");
    assert.equal(await evaluate("document.querySelector('#ai-agent-card').hidden"),true);
    await evaluate("document.querySelector('#ai-agents-refresh').click();");
    await evaluate("new Promise(r=>setTimeout(r,40))");
    assert.equal(await evaluate("document.querySelector('#ai-agent-title').textContent"),'Reloaded copy');
    assert.equal(await evaluate("document.querySelector('#ai-agent-description').value"),'Answers portfolio questions.');
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-note').hidden"),false);

    await evaluate("window.failNextDirectory=Object.assign(Error('Denied'),{code:'access_denied'});document.querySelector('#ai-agents-refresh').click();");
    await evaluate("new Promise(r=>setTimeout(r,40))");
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-note').hidden"),true);
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-note').textContent"),'');
    assert.equal(await evaluate("document.querySelector('#ai-agent-copy-name').value"),'');
  });
});

test('saving and publishing an agent refreshes the open Assistant panel so it never sends a superseded version, and out-of-band agent_not_allowed refreshes the picker',{skip:!browserAvailable,timeout:browserTestTimeout},async()=>{
  await withBrowserPage(page,async evaluate=>{
    await evaluate(`(async()=>{
      ${setupFixtureScript().slice('(async()=>{'.length, -'})()'.length)}
      const {setupAssistant}=await import('/assistant-panel.js');
      window.canUseAgents=true;
      window.assistantCalls=[];
      window.usableResponse=()=>{
        const out=[];
        for(const a of window.agentsState){
          if(a.state!=='active')continue;
          if(a.published)out.push({id:a.id,name:a.name,version:a.published.version,draft:false,model:a.published.model,permissions:[],grantDays:a.published.grantDays,grant:{id:'72000000-0000-4000-8000-000000000999',expiresAt:'2027-01-01T00:00:00Z'}});
          if(a.newest&&a.newest.version>(a.publishedVersion??0))out.push({id:a.id,name:a.name,version:a.newest.version,draft:true,model:a.newest.model,permissions:[],grantDays:a.newest.grantDays,grant:null});
        }
        return {agents:out,vendors:[{code:'anthropic',name:'Anthropic'}]};
      };
      window.EventSource=class extends EventTarget{static CLOSED=2;close(){this.readyState=2;}};
      const conversationId='72000000-0000-4000-8000-000000000501';
      let turnSeq=0;
      window.assistant=setupAssistant({
        root:'/api/',identity:()=>'synthetic-copy-admin',zone:()=>'UTC',
        available:()=>window.canUseAgents,pageBusy:()=>false,
        api:async(path,body)=>{
          window.assistantCalls.push({path,body});
          if(path==='assistant/agents')return window.usableResponse();
          if(path==='assistant/turns/ask'){
            const target=window.agentsState.find(a=>a.id===body.agentId);
            const allowed=target&&target.state==='active'&&(body.version===target.publishedVersion||(target.newest&&body.version===target.newest.version&&body.version>(target.publishedVersion??0)));
            if(!allowed)throw Object.assign(Error('Not allowed'),{code:'agent_not_allowed'});
            if(window.requireGrantNext){window.requireGrantNext=false;throw Object.assign(Error('Grant required'),{code:'grant_required'});}
            const id='72000000-0000-4000-8000-'+String(600+(++turnSeq)).padStart(12,'0');
            return {turn:{id,conversationId,ordinal:turnSeq,agentId:body.agentId,version:body.version,question:body.question,state:'completed',askedAt:'2026-10-21T12:00:00Z',hidden:null}};
          }
          if(path==='assistant/grants/grant'){
            const target=window.agentsState.find(a=>a.id===body.agentId);
            if(!target||body.version!==target.publishedVersion)throw Object.assign(Error('Not allowed'),{code:'agent_not_allowed'});
            return {};
          }
          if(path.includes('/conversations/')&&path.includes('?after=')){
            return {conversation:{id:conversationId,agentId:window.ids.baseAgentId,readThrough:1},turns:[{id:'72000000-0000-4000-8000-000000000601',conversationId,ordinal:1,agentId:window.ids.baseAgentId,version:2,question:'Hello',state:'completed',askedAt:'2026-10-21T12:00:00Z',hidden:null,incomplete:false}],events:[{sequence:1,turnId:'72000000-0000-4000-8000-000000000601',kind:'completed',at:'2026-10-21T12:00:00Z',payload:{}}]};
          }
          if(path==='assistant/conversations/read')return {};
          throw Error('Unexpected assistant path: '+path);
        },
        act:async work=>work(),
        place:()=>({page:'market',report:{panels:[{panelId:'main',kind:'curves',selection:{view:'curves',curve:null}}],focusedPanelId:'main'},context:{mode:'current',frameId:'72000000-0000-4000-8000-000000000099',frameLabel:'Synthetic close'}}),
        names:()=>({curve:String,table:String}),trade:()=>undefined,unsaved:()=>false,open:async()=>{},go:async()=>{},restore:async()=>{}
      });
      window.onAgentsChanged=()=>window.assistant.refreshAgents();
      window.assistant.reset();
      await new Promise(r=>setTimeout(r,40));
    })()`);

    // Open the panel and choose Portfolio guide v1 (no conversation yet).
    await evaluate(`document.querySelector('#assistant-launcher').click();`);
    await evaluate("new Promise(r=>setTimeout(r,30))");
    await evaluate(`(()=>{const p=document.querySelector('#assistant-agent');p.value=window.ids.baseAgentId+':1';p.dispatchEvent(new Event('change'));})()`);
    assert.equal(await evaluate("document.querySelector('#assistant-agent').value"),'72000000-0000-4000-8000-000000000010:1');

    // Edit Portfolio guide, save v2, and publish v2 while the panel stays open.
    await evaluate(`[...document.querySelectorAll('#ai-agent-table tbody tr')].find(r=>r.cells[0].textContent==='Portfolio guide').cells[0].querySelector('button').click()`);
    await evaluate(`document.querySelector('#ai-agent-description').value='Updated portfolio questions.';document.querySelector('#ai-agent-form').requestSubmit();`);
    await evaluate("new Promise(r=>setTimeout(r,40))");
    // After save (draft v2), both v1 and v2 Draft appear in the open picker.
    assert.deepEqual(
      await evaluate("[...document.querySelector('#assistant-agent').options].map(o=>o.value)"),
      ['','72000000-0000-4000-8000-000000000010:1','72000000-0000-4000-8000-000000000010:2']
    );
    await evaluate(`document.querySelector('#ai-agent-publish').click();`);
    await evaluate("new Promise(r=>setTimeout(r,40))");
    // After publish, v1 is gone and v2 is listed; with no conversation, dead v1 is cleared rather than sent.
    assert.deepEqual(
      await evaluate("[...document.querySelector('#assistant-agent').options].map(o=>o.value)"),
      ['','72000000-0000-4000-8000-000000000010:2']
    );
    assert.equal(await evaluate("document.querySelector('#assistant-agent').value"),'');

    // Now start a conversation on v2, then save & publish v3: the active conversation follows to v3.
    await evaluate(`(()=>{const p=document.querySelector('#assistant-agent');p.value=window.ids.baseAgentId+':2';p.dispatchEvent(new Event('change'));document.querySelector('#assistant-question').value='Hello';document.querySelector('#assistant-composer').requestSubmit();})()`);
    await evaluate("new Promise(r=>setTimeout(r,50))");
    await evaluate(`document.querySelector('#ai-agent-description').value='Third version.';document.querySelector('#ai-agent-form').requestSubmit();`);
    await evaluate("new Promise(r=>setTimeout(r,40))");
    await evaluate(`document.querySelector('#ai-agent-publish').click();`);
    await evaluate("new Promise(r=>setTimeout(r,40))");
    assert.equal(await evaluate("document.querySelector('#assistant-agent').value"),'72000000-0000-4000-8000-000000000010:3');

    // Out-of-band publish (another tab): sending stale v3 hits agent_not_allowed, refreshes the picker to v4, and selecting v4 clears the error.
    await evaluate(`(()=>{const target=window.agentsState.find(a=>a.id===window.ids.baseAgentId);target.version+=2;target.newest={...target.newest,version:4};target.publishedVersion=4;target.published=structuredClone(target.newest);})()`);
    await evaluate(`document.querySelector('#assistant-question').value='Follow-up';document.querySelector('#assistant-composer').requestSubmit();`);
    await evaluate("new Promise(r=>setTimeout(r,50))");
    assert.match(await evaluate("document.querySelector('#assistant-error').textContent"),/newer version may have been published/);
    assert.deepEqual(
      await evaluate("[...document.querySelector('#assistant-agent').options].map(o=>o.value)"),
      ['','72000000-0000-4000-8000-000000000010:4']
    );
    assert.equal(await evaluate("document.querySelector('#assistant-agent').value"),'72000000-0000-4000-8000-000000000010:4');
    await evaluate(`document.querySelector('#assistant-agent').dispatchEvent(new Event('change'));`);
    assert.equal(await evaluate("document.querySelector('#assistant-error').hidden"),true);

    // Out-of-band publish while consent banner is open for stale v4 -> Allow hits agent_not_allowed, clears stale consent, and refreshes picker to v5.
    await evaluate(`window.requireGrantNext=true;document.querySelector('#assistant-question').value='Needs grant';document.querySelector('#assistant-composer').requestSubmit();`);
    await evaluate("new Promise(r=>setTimeout(r,50))");
    assert.equal(await evaluate("document.querySelector('#assistant-consent').hidden"),false);
    await evaluate(`(()=>{const target=window.agentsState.find(a=>a.id===window.ids.baseAgentId);target.version+=2;target.newest={...target.newest,version:5};target.publishedVersion=5;target.published=structuredClone(target.newest);})()`);
    await evaluate(`document.querySelector('#assistant-allow').click();`);
    await evaluate("new Promise(r=>setTimeout(r,50))");
    assert.equal(await evaluate("document.querySelector('#assistant-consent').hidden"),true,'stale consent closes on agent_not_allowed');
    assert.deepEqual(
      await evaluate("[...document.querySelector('#assistant-agent').options].map(o=>o.value)"),
      ['','72000000-0000-4000-8000-000000000010:5']
    );

    // If the user cannot use agents (ManageAgents only), saving/publishing makes zero assistant/agents calls.
    await evaluate(`window.canUseAgents=false;window.assistantCalls=[];document.querySelector('#ai-agent-description').value='Admin only save.';document.querySelector('#ai-agent-form').requestSubmit();`);
    await evaluate("new Promise(r=>setTimeout(r,40))");
    assert.equal(await evaluate("window.assistantCalls.filter(c=>c.path==='assistant/agents').length"),0);
  });
});
