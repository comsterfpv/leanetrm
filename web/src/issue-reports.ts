import {friendly,publicText} from './market-view.js';
import {pageLabel} from './assistant-pages.js';
import {renderRegularTable} from './regular-table.js';
import {userTime} from './user-time-display.js';
import {PendingCommand,actorTransport,type RequestCommand} from './pending-command.js';

type Api=<T>(path:string,body?:unknown)=>Promise<T>;
export type Mode='disabled'|'review_required'|'automatic';
export type Destination='local_database'|'public_repository';
export type SubmittedBy='human'|'assistant_reviewed'|'assistant_automatic';
type Revision={version:number;mode:Mode;destination:Destination|null;dailyLimit:number|null};
type PolicyDirectory={repository:string|null;policy:{current:Revision|null;history:(Revision&{recordedAt:string})[]}};
export type Report={id:string;requestId?:string;kind:string;title:string;destination:Destination;repository:string|null;submittedBy:SubmittedBy;
 agentName?:string|null;agentVersion?:number|null;sourcePage?:string|null;
 state:'stored_locally'|'pending'|'dispatching'|'submitted'|'failed'|'uncertain'|'abandoned';
 attempt:number;issueNumber:number|null;issueUrl:string|null;errorCode:string|null;requestedAt?:string;settledAt?:string|null;decisions:string[]};
export type WorkspaceReport=Report&{body:string;policyVersion:number;actorName:string;publishedByName:string|null;turnId:string|null;turnStep:number|null;adminDecisions:string[]};
type WorkspaceReportsPage={totalCount:number;storedLocallyCount:number;submittedCount:number;uncertainCount:number;failedCount:number;pendingCount:number;dispatchingCount:number;abandonedCount:number;limit:number;offset:number;reports:WorkspaceReport[]};
type WorkspaceReportsDirectory={repository:string|null;reports:WorkspaceReportsPage};
type Mine={repository:string|null;reports:{mode:Mode|null;destination:Destination|null;submissions:Report[]}};
export type Choice='look'|'resend'|'abandon';
export type AdminChoice='publish'|Choice;

const make=<K extends keyof HTMLElementTagNameMap>(tag:K,text?:string)=>{const n=document.createElement(tag);if(text!==undefined)n.textContent=publicText(text);return n;};

const kindLabels:Record<string,string>={bug:'Bug',request:'Request',question:'Question'};
const destinationLabels:Record<Destination,string>={local_database:'Local database',public_repository:'Public repository'};
const sourceLabels:Record<SubmittedBy,string>={human:'Direct',assistant_reviewed:'Assistant (reviewed)',assistant_automatic:'Assistant (automatic)'};
const modeLabels:Record<Mode,string>={disabled:'Off',review_required:'Review required',automatic:'Automatic'};

const kindLabel=(kind:string)=>Object.hasOwn(kindLabels,kind)?kindLabels[kind]:friendly(kind);
const destinationLabel=(destination:Destination|null)=>destination&&Object.hasOwn(destinationLabels,destination)?destinationLabels[destination]:'Not set';
const sourceLabel=(source:SubmittedBy)=>Object.hasOwn(sourceLabels,source)?sourceLabels[source]:friendly(source);

/** The complete policy as entered. Its bounds are the server's to enforce. */
export function policyRequest(mode:string,destination:string,limit:string):{mode:Mode;destination:Destination|null;dailyLimit:number|null}{
 if(mode==='disabled')return{mode,destination:null,dailyLimit:null};
 if(mode!=='review_required'&&mode!=='automatic')throw Error('Choose whether issue reporting is off, review required, or automatic.');
 if(destination!=='local_database'&&destination!=='public_repository')throw Error('Choose a destination: local database or public repository.');
 if(!/^\d+$/.test(limit))throw Error('Supply the daily limit for each person as a whole number.');
 return{mode,destination,dailyLimit:Number(limit)};
}

const labels:Record<Choice,string>={look:'Look for it in the tracker',resend:'Send it again',abandon:'Give it up'};
const adminLabels:Record<AdminChoice,string>={publish:'Publish to public repository',...labels};
/** The decisions the server lists for a report, in its order, that this screen can carry out. */
export function offered(report:Pick<Report,'decisions'>):Choice[]{
 return report.decisions.filter((decision):decision is Choice=>Object.hasOwn(labels,decision));
}
/** The administrator decisions the server lists for a workspace report, in its order. */
export function adminOffered(report:{adminDecisions?:string[]}):AdminChoice[]{
 return (report.adminDecisions??[]).filter((decision):decision is AdminChoice=>Object.hasOwn(adminLabels,decision));
}

/** A refusal the server gives only after finding no retained request under this identity, so nothing was sent. */
export function neverRetained(code:string|undefined):boolean{
 return code==='issue_report_input'||code==='issue_report_limit'||code==='issue_reporting_disabled';
}

const reasons:Record<string,string>={tracker_refused:'the tracker refused it',tracker_rate_limited:'the tracker is limiting requests',
 tracker_unavailable:'the tracker could not be reached',tracker_authentication:'the tracker connection was not accepted',
 tracker_repository_changed:'the configured repository changed',issue_tracker_unconfigured:'this installation has no issue tracker connection'};
export function reportStatus(report:Pick<Report,'state'|'issueNumber'|'errorCode'>):string{
 switch(report.state){
  case 'stored_locally':return 'Stored locally';
  case 'submitted':return `Issue #${report.issueNumber} created`;
  case 'failed':return `Not created: ${reasons[report.errorCode??'']??(report.errorCode?friendly(report.errorCode):'The report could not be created')}`;
  case 'uncertain':return 'Not confirmed. The tracker may or may not have created an issue.';
  case 'dispatching':return 'Being sent';
  case 'abandoned':return 'Given up';
  default:return 'Not sent';
 }
}

/** Why the form is not offered, or null when it is. */
export function unavailable(mode:Mode|null,destination:Destination|null,repository:string|null):string|null{
 if(mode!=='review_required'&&mode!=='automatic')return 'Issue reporting is not enabled for this workspace.';
 if(destination==='local_database')return null;
 if(destination==='public_repository')return repository===null?'This installation has no issue tracker connection.':null;
 return 'Issue reporting is not enabled for this workspace.';
}

function provenanceText(report:Pick<Report,'submittedBy'|'agentName'|'agentVersion'|'sourcePage'>):string|null{
 if(report.submittedBy==='human')return null;
 const parts=[sourceLabel(report.submittedBy)];
 if(report.agentName)parts.push(report.agentVersion?`${report.agentName} (version ${report.agentVersion})`:report.agentName);
 if(report.sourcePage)parts.push(`from ${pageLabel(report.sourcePage)}`);
 return parts.join(' · ');
}

/** The workspace's issue reporting policy and workspace-wide reports table, for an administrator. */
export function setupIssueReportPolicy(root:HTMLElement,o:{api:Api;act:(work:()=>Promise<void>)=>Promise<void>;identity:()=>string;can:()=>boolean;busy:()=>boolean;zone:()=>string}){
 const path='settings/issue-reports';
 const pageSize=50;
 const pending=new PendingCommand(code=>['issue_report_policy_input','issue_report_policy_conflict','issue_report_policy_version_conflict'].includes(code??''));
 const transport=actorTransport<RequestCommand>(()=>`openetrm.issue-report-policy.${o.identity()}`,()=>sessionStorage);
 root.dataset.ownControls='';
 let generation=0,offset=0,selectedId:string|undefined,actionStatus='';
 function sync(){
  root.querySelectorAll<HTMLInputElement|HTMLSelectElement|HTMLButtonElement>('input,select,button').forEach(control=>{
   if(control.dataset.publishSubmit==='true'){
    const checkbox=root.querySelector<HTMLInputElement>('input[data-publish-consent="true"]');
    control.disabled=o.busy()||!checkbox?.checked;
    return;
   }
   control.disabled=o.busy()||(control instanceof HTMLButtonElement&&control.type==='submit'&&!!pending.command)||control.dataset.off==='true';
  });
 }
 async function load(){
  // A reload after a save keeps the card as the person left it, so the new version and reports stay in view.
  const version=++generation,owner=o.identity(),open=root.querySelector('details')?.open===true;root.replaceChildren();root.hidden=!o.can();if(root.hidden)return;
  const detail=make('details'),summary=make('summary','Issue reporting');detail.className='card';detail.open=open;detail.append(summary);root.append(detail);
  const [directory,workspace]=await Promise.all([
   o.api<PolicyDirectory>(path),
   o.api<WorkspaceReportsDirectory>(`${path}/reports?limit=${pageSize}&offset=${offset}`)
  ]);
  if(version!==generation||owner!==o.identity())return;
  const current=directory.policy.current;
  const kept=transport.read();pending.command=kept?.path===path?kept:undefined;
  detail.append(make('p',directory.repository===null
   ?'No public issue tracker connection is configured for this installation. You can store issue reports in this workspace’s local database; publishing to a public repository requires an installation tracker configuration.'
   :`Public issue tracker configured: ${directory.repository} (public). Choose whether reports are stored in this workspace’s local database or published to ${directory.repository}.`));
  const form=make('form'),fields=make('div');fields.className='schedule-fields';
  const modeLabel=make('label','Issue reporting'),mode=make('select');mode.required=true;mode.dataset.issueReportField='mode';
  for(const [value,text] of [
   ['','Choose…'],
   ['disabled','Off'],
   ['review_required','Review required: people review and submit (assistants draft for approval)'],
   ['automatic','Automatic: people can submit and enabled assistants can submit directly']
  ])mode.append(new Option(text,value));
  mode.value=current?.mode??'';modeLabel.append(mode);
  const destLabel=make('label','Destination'),destination=make('select');destination.dataset.issueReportField='destination';
  for(const [value,text] of [
   ['','Choose…'],
   ['local_database','Local database (this workspace only)'],
   ['public_repository',directory.repository?`Public repository (${directory.repository})`:'Public repository (no tracker configured)']
  ])destination.append(new Option(text,value));
  destination.value=current?.destination??'';destLabel.append(destination);
  const limitLabel=make('label','Reports per person in 24 hours'),limit=make('input');limit.type='number';limit.step='1';limit.dataset.issueReportField='dailyLimit';
  limit.value=current?.dailyLimit==null?'':String(current.dailyLimit);limitLabel.append(limit);
  const policyNote=make('p');policyNote.className='field-help';policyNote.dataset.issueReportNote='policy';
  const publicAutoWarning=make('p');publicAutoWarning.className='mode-banner';publicAutoWarning.dataset.issueReportWarning='automatic-public';
  const follow=()=>{
   const active=mode.value==='review_required'||mode.value==='automatic';
   destination.dataset.off=String(!active);destination.required=active;
   limit.dataset.off=String(!active);limit.required=active;
   if(!active){destination.value='';limit.value='';}
   policyNote.textContent=mode.value==='automatic'
    ?'To let an assistant submit directly, also switch on the Submit issue report tool on the agent version in AI settings.'
    :mode.value==='review_required'
     ?'People submit their own reports, and assistants can draft reports for human review and authorization.'
     :'';
   policyNote.hidden=!policyNote.textContent;
   const autoPublic=mode.value==='automatic'&&destination.value==='public_repository';
   publicAutoWarning.textContent=autoPublic
    ?`Automatic mode with the public repository lets assistants holding the Submit issue report tool post directly to ${directory.repository??'the configured repository'} without per-report human review. Enable the tool only on agent versions intended for public reporting.`
    :'';
   publicAutoWarning.hidden=!autoPublic;
   sync();
  };
  mode.onchange=destination.onchange=follow;
  fields.append(modeLabel,destLabel,limitLabel);
  const actions=make('div');actions.className='schedule-actions';const save=make('button','Save policy'),retry=make('button','Retry original request'),reload=make('button','Reload policy');
  save.type='submit';retry.type=reload.type='button';retry.hidden=!pending.command;reload.className=retry.className='secondary';
  const status=make('p',current?`Version ${current.version} · ${modeLabels[current.mode]}${current.destination?` · ${destinationLabel(current.destination)}`:''}${current.dailyLimit?` · ${current.dailyLimit} per person`:''}`:'No policy has been saved, so issue reporting is off.');
  status.setAttribute('role','status');
  actions.append(save,retry,reload);form.append(fields,policyNote,publicAutoWarning,actions,status);detail.append(form);
  const history=make('details');history.append(make('summary','Recent policy revisions'));
  for(const revision of directory.policy.history){
   const row=make('p');
   const suffix=revision.mode==='disabled'?' · Off':` · ${modeLabels[revision.mode]}, ${destinationLabel(revision.destination)}, ${revision.dailyLimit} per person`;
   row.append(userTime(revision.recordedAt,o.zone(),`Version ${revision.version} · `,suffix));
   history.append(row);
  }
  detail.append(history);

  // Workspace-wide reports table for administrators (shared filterable table with paging and row details).
  const reportsSection=make('section');reportsSection.className='workspace-issue-reports';
  reportsSection.append(make('h3','Workspace issue reports'));
  const page=workspace.reports;
  const summaryLine=make('p',page.totalCount===0
   ?'No issue reports have been submitted in this workspace.'
   :`Total: ${page.totalCount} · Stored locally: ${page.storedLocallyCount} · Published: ${page.submittedCount} · Unconfirmed: ${page.uncertainCount} · Failed: ${page.failedCount}`);
  summaryLine.className='field-help';summaryLine.dataset.issueReportSummary='';
  reportsSection.append(summaryLine);
  const reportStatusLine=make('p',actionStatus);reportStatusLine.setAttribute('role','status');reportStatusLine.className='issue-report-status';
  reportsSection.append(reportStatusLine);
  const tableHost=make('div');tableHost.dataset.issueReportTable='';
  const detailsHost=make('div');detailsHost.className='issue-report-detail-panel';detailsHost.dataset.issueReportDetails='';
  const paging=make('div');paging.className='schedule-actions';
  if(page.totalCount>page.limit){
   const prev=make('button','Previous'),next=make('button','Next');
   prev.type=next.type='button';prev.className=next.className='secondary';
   prev.dataset.off=String(offset<=0);next.dataset.off=String(offset+page.reports.length>=page.totalCount);
   const start=offset+1,end=offset+page.reports.length;
   const range=make('span',`Showing ${start}–${end} of ${page.totalCount}`);
   prev.onclick=()=>{if(offset>0){offset=Math.max(0,offset-pageSize);void o.act(load);}};
   next.onclick=()=>{if(offset+page.reports.length<page.totalCount){offset+=pageSize;void o.act(load);}};
   paging.append(prev,range,next);
  }
  const renderSelected=()=>{
   detailsHost.replaceChildren();
   const selected=page.reports.find(r=>r.id===selectedId);
   if(!selected)return;
   const raw=<K extends keyof HTMLElementTagNameMap>(tag:K,text:string)=>{const n=document.createElement(tag);n.textContent=text;return n;};
   const header=make('div');header.className='dialog-heading';
   const heading=raw('h4',selected.title);
   const closeBtn=make('button','Close details');closeBtn.type='button';closeBtn.className='secondary';
   closeBtn.onclick=()=>{selectedId=undefined;renderSelected();};
   header.append(heading,closeBtn);detailsHost.append(header);

   const meta=make('dl');meta.className='perspective-review-meta';
   const addMeta=(label:string,value:string|HTMLElement)=>{
    const dt=make('dt',label),dd=make('dd');
    if(typeof value==='string')dd.textContent=publicText(value);else dd.append(value);
    meta.append(dt,dd);
   };
   addMeta('Kind',kindLabel(selected.kind));
   const statusCell=make('span',reportStatus(selected));
   if(selected.state==='submitted'&&selected.issueUrl){
    const link=make('a','Open issue');link.href=selected.issueUrl;link.target='_blank';link.rel='noopener noreferrer';
    statusCell.append(document.createTextNode(' · '),link);
   }
   addMeta('Status',statusCell);
   addMeta('Destination',destinationLabel(selected.destination));
   addMeta('Submitted by',selected.actorName);
   addMeta('Source',sourceLabel(selected.submittedBy));
   if(selected.requestedAt)addMeta('Reported',userTime(selected.requestedAt,o.zone()));
   if(selected.settledAt)addMeta('Settled',userTime(selected.settledAt,o.zone()));
   if(selected.agentName)addMeta('Assistant',selected.agentVersion?`${selected.agentName} · version ${selected.agentVersion}`:selected.agentName);
   if(selected.sourcePage)addMeta('Page',pageLabel(selected.sourcePage));
   if(selected.publishedByName)addMeta('Published by',selected.publishedByName);
   detailsHost.append(meta);

   const bodyLabel=make('h5','Description');
   const bodyText=raw('pre',selected.body);bodyText.className='issue-report-body';
   detailsHost.append(bodyLabel,bodyText);

   const runAdminAction=async(work:()=>Promise<string>)=>{
    try{
     const summary=await work();
     if(version!==generation||owner!==o.identity())return;
     actionStatus=summary;selectedId=selected.id;await load();
    }catch(error){
     if(version!==generation||owner!==o.identity())return;
     const code=(error as {code?:string}).code;
     if(code==='issue_report_outcome_unknown'||code==='issue_report_fence'||code==='issue_report_transition'){
      actionStatus=error instanceof Error?error.message:'The issue report changed. Reloaded current state.';
      selectedId=selected.id;await load();
     }
     throw error;
    }
   };

   const choices=adminOffered(selected);
   if(choices.includes('publish')){
    const publishBox=make('div');publishBox.className='issue-report-publish-box';
    if(directory.repository===null){
     publishBox.append(make('p','Configure an installation issue tracker connection to publish local reports to a public repository.'));
    }else{
     publishBox.append(make('p',`Publishing posts only the kind, title and description above to ${directory.repository}, where anyone can read it. Local provenance (submitter, assistant, turn and page) is never sent. Check that the text leaves out trades, counterparties, prices and account details.`));
     const consent=make('input');consent.type='checkbox';consent.dataset.publishConsent='true';
     const consentLabel=make('label');consentLabel.append(consent,document.createTextNode(` I have read this report and confirm it can be posted publicly to ${directory.repository}.`));
     const publishBtn=make('button','Publish to public repository');publishBtn.type='button';publishBtn.dataset.publishSubmit='true';publishBtn.disabled=true;
     consent.onchange=sync;
     publishBtn.onclick=()=>void o.act(()=>runAdminAction(async()=>{
      const updated=await o.api<WorkspaceReport>(`${path}/publish`,{id:selected.id,expectedAttempt:selected.attempt});
      return reportStatus(updated);
     }));
     publishBox.append(consentLabel,publishBtn);
    }
    detailsHost.append(publishBox);
   }
   const followUps=choices.filter((c):c is Choice=>c!=='publish');
   if(followUps.length){
    const rowActions=make('div');rowActions.className='schedule-actions';
    for(const choice of followUps){
     const btn=make('button',labels[choice]);btn.type='button';btn.className='secondary';btn.dataset.workspaceIssueReportChoice=choice;
     btn.onclick=()=>void o.act(()=>runAdminAction(async()=>{
      if(choice==='look'){
       const found=await o.api<{report:WorkspaceReport;lookup:'found'|'absent'|'incomplete'|'not_needed'}>(`${path}/reconcile`,{id:selected.id});
       return found.lookup==='found'||found.lookup==='not_needed'?reportStatus(found.report)
        :found.lookup==='absent'?'The tracker has no issue for this report yet. Look again later, send it again or give it up.'
        :'The tracker could not be read to the end, so nothing is known yet. Look again later.';
      }
      const resolved=await o.api<WorkspaceReport>(`${path}/resolve`,{id:selected.id,expectedAttempt:selected.attempt,resolution:choice});
      return reportStatus(resolved);
     }));
     rowActions.append(btn);
    }
    detailsHost.append(rowActions);
   }

   const audit=make('details');audit.className='perspective-tech-details';
   audit.append(make('summary','Audit & technical details'));
   const tech=make('dl');tech.className='perspective-review-meta';
   const addTech=(k:string,v:string)=>{tech.append(make('dt',k),raw('dd',v));};
   addTech('Report ID',selected.id);
   if(selected.requestId)addTech('Request ID',selected.requestId);
   addTech('Policy version',String(selected.policyVersion));
   addTech('Attempt',String(selected.attempt));
   if(selected.repository)addTech('Repository',selected.repository);
   if(selected.turnId)addTech('Turn ID',selected.turnId);
   if(selected.turnStep!=null)addTech('Turn step',String(selected.turnStep));
   if(selected.errorCode)addTech('Error code',selected.errorCode);
   audit.append(tech);detailsHost.append(audit);
   sync();
  };

  if(page.reports.length>0){
   renderRegularTable(
    tableHost,'workspace-issue-reports',o.identity(),
    ['Reported','Kind','Title','Submitted by','Source','Destination','Status'],
    page.reports.map(r=>[
     r.requestedAt?userTime(r.requestedAt,o.zone()):'',
     kindLabel(r.kind),
     r.title,
     r.actorName,
     sourceLabel(r.submittedBy),
     destinationLabel(r.destination),
     reportStatus(r)
    ]),
    [],o.busy,
    {noColumnFilter:[0,2],onRowActivate:index=>{selectedId=page.reports[index]?.id;actionStatus='';reportStatusLine.textContent='';renderSelected();}}
   );
  }
  reportsSection.append(tableHost,paging,detailsHost);
  detail.append(reportsSection);
  renderSelected();
  follow();
  async function send(){
   if(version!==generation||owner!==o.identity())throw Error('The account changed. Reopen its settings.');
   const command=pending.command!;const uncertain=pending.sending();transport.write(pending.command);sync();
   try{
    await o.api(command.path,{...command.body,operationId:command.operationId});
    if(version!==generation||owner!==o.identity())return;
    pending.clear();transport.write(undefined);actionStatus='';await load();
   }catch(error){
    if(version!==generation||owner!==o.identity())throw error;
    pending.failed((error as {code?:string}).code,uncertain);transport.write(pending.command);retry.hidden=!pending.command;sync();
    status.textContent=error instanceof Error?error.message:'The policy save could not be confirmed. Retry the original request.';throw error;
   }
  }
  form.onsubmit=event=>{event.preventDefault();void o.act(async()=>{pending.begin(path,{expectedVersion:current?.version??0,...policyRequest(mode.value,destination.value,limit.value)});await send();});};
  retry.onclick=()=>void o.act(send);reload.onclick=()=>void o.act(load);
 }
 return{load,sync,reset(){generation++;offset=0;selectedId=undefined;actionStatus='';pending.clear();root.replaceChildren();root.hidden=true;},unconfirmed:()=>!!pending.command};
}

/** Report an issue: a dialog any page can open, with the person's own reports and what each still needs. */
export function setupIssueReports(dialog:HTMLDialogElement,open:HTMLButtonElement,o:{api:Api;identity:()=>string;can:()=>boolean;zone:()=>string}){
 const path='issue-reports';
 const pending=new PendingCommand(neverRetained);
 const transport=actorTransport<RequestCommand>(()=>`openetrm.issue-report.${o.identity()}`,()=>sessionStorage);
 // `working` is one exchange with the server at a time. The draft is what the person has typed and not yet sent;
 // it survives every redraw of the dialog.
 let generation=0,working=false,draft={kind:'',title:'',body:''};
 const heading=make('div'),title=make('h2','Report an issue'),close=make('button','×');heading.className='dialog-heading';title.id='issue-report-title';
 close.type='button';close.className='icon-button';close.setAttribute('aria-label','Close');close.onclick=()=>dialog.close();
 const titles=make('div');titles.append(Object.assign(make('div','HELP'),{className:'eyebrow'}),title);heading.append(titles,close);
 // The outcome is shown directly under the heading, where it stays in view however long the form and list are.
 const body=make('div'),status=make('p');status.setAttribute('role','status');status.className='issue-report-status';
 dialog.replaceChildren(heading,status,body);
 const message=(error:unknown)=>error instanceof Error?error.message:'The request could not be confirmed.';

 async function load(){
  const version=++generation,owner=o.identity();if(!body.hasChildNodes())body.replaceChildren(make('p','Loading…'));
  const mine=await o.api<Mine>(path);if(version!==generation||owner!==o.identity())return;
  const kept=transport.read();pending.command=kept?.path===path?kept:undefined;
  const parts:HTMLElement[]=[];const reason=unavailable(mine.reports.mode,mine.reports.destination,mine.repository);
  if(reason!==null)parts.push(make('p',reason));
  else{
   const form=make('form');
   const isLocal=mine.reports.destination==='local_database';
   const notice=make('p',isLocal
    ?'Your report is saved to this workspace’s local database. It is not posted to a public repository unless an administrator reviews and publishes it.'
    :`Your report is posted to ${mine.repository}, which anyone can read. Describe the problem with made-up examples. Leave out trades, counterparties, prices and account details.`);
   notice.className='field-help';
   form.append(notice);
   if(mine.reports.mode==='automatic'){
    const autoNote=make('p',`Automatic mode is enabled for ${isLocal?'the local database':mine.repository}: assistants with the Submit issue report tool may also submit reports directly under your daily limit.`);
    autoNote.className='field-help';
    form.append(autoNote);
   }
   const kindLabel=make('label','What kind of report is it?'),kind=make('select');kind.required=true;kind.name='kind';
   for(const [value,text] of [['','Choose…'],['bug','Something is wrong'],['request','Something is missing'],['question','A question']])kind.append(new Option(text,value));kindLabel.append(kind);
   const titleLabel=make('label','Title'),titleInput=make('input');titleInput.name='title';titleInput.required=true;titleLabel.append(titleInput);
   const textLabel=make('label','What happened, and what did you expect?'),text=make('textarea');text.name='body';text.required=true;text.rows=8;textLabel.append(text);
   const consent=make('input');consent.type='checkbox';consent.required=true;const consentLabel=make('label');
   consentLabel.append(consent,document.createTextNode(isLocal
    ?' I have read this report and want to save it to this workspace’s local database.'
    :' I have read this text and it can be posted publicly.'));
   const actions=make('div');actions.className='schedule-actions';
   const submit=make('button',isLocal?'Save report locally':'Send report'),retry=make('button','Retry original request');
   submit.type='submit';retry.type='button';retry.className='secondary';
   // A kept request shows exactly what was sent; otherwise the form shows what the person had typed.
   const shown=pending.command?pending.command.body as typeof draft:draft;
   kind.value=shown.kind;titleInput.value=shown.title;text.value=shown.body;
   const remember=()=>{if(!pending.command)draft={kind:kind.value,title:titleInput.value,body:text.value};};
   kind.onchange=titleInput.oninput=text.oninput=remember;
   const held=!!pending.command;for(const control of [kind,titleInput,text,consent])control.disabled=held||working;submit.disabled=held||working;retry.hidden=!held;retry.disabled=working;
   form.onsubmit=event=>{event.preventDefault();if(working)return;pending.begin(path,{kind:kind.value,title:titleInput.value,body:text.value});void send();};
   retry.onclick=()=>{if(!working)void send();};
   actions.append(submit,retry);form.append(kindLabel,titleLabel,textLabel,consentLabel,actions);parts.push(form);
  }
  const list=make('section');list.append(make('h3','Your reports'));
  if(mine.reports.submissions.length===0)list.append(make('p','You have not sent a report.'));
  for(const report of mine.reports.submissions){
   const row=make('div');row.className='issue-report';row.dataset.issueReport=report.id;
   const line=make('p');const titleStrong=document.createElement('strong');titleStrong.textContent=report.title;
   line.append(titleStrong,document.createTextNode(' · '+reportStatus(report)));
   if(report.state==='submitted'&&report.issueUrl){
    const link=make('a','Open issue');link.href=report.issueUrl;link.target='_blank';link.rel='noopener noreferrer';link.setAttribute('aria-label',`Open issue ${report.issueNumber}: ${report.title}`);
    line.append(document.createTextNode(' · '),link);
   }
   row.append(line);
   const metaLine=make('p');metaLine.className='field-help';
   const provenance=provenanceText(report);
   if(report.requestedAt)metaLine.append(userTime(report.requestedAt,o.zone(),'',` · ${destinationLabel(report.destination)}${provenance?` · ${provenance}`:''}`));
   else metaLine.textContent=`${destinationLabel(report.destination)}${provenance?` · ${provenance}`:''}`;
   row.append(metaLine);
   const choices=offered(report);
   if(choices.length){
    const buttons=make('div');buttons.className='schedule-actions';
    for(const choice of choices){
     const button=make('button',labels[choice]);button.type='button';button.className='secondary';button.dataset.issueReportChoice=choice;button.disabled=working;
     button.setAttribute('aria-label',`${labels[choice]}: ${report.title}`);button.onclick=()=>void decide(report,choice);buttons.append(button);
    }
    row.append(buttons);
   }
   list.append(row);
  }
  parts.push(list);body.replaceChildren(...parts);
 }
 // One exchange for one account. Whatever the dialog did meanwhile, the exchange ends by settling the kept request
 // and redrawing, so a closed and reopened dialog is never left waiting on an answer that already arrived.
 async function exchange(work:()=>Promise<string>,failed:(error:unknown)=>string){
  if(working)return;const owner=o.identity();working=true;
  body.querySelectorAll<HTMLInputElement|HTMLSelectElement|HTMLTextAreaElement|HTMLButtonElement>('input,select,textarea,button').forEach(control=>control.disabled=true);
  let result:string;
  try{result=await work();}catch(error){if(owner!==o.identity())return;result=failed(error);}
  if(owner!==o.identity())return;
  working=false;await load().catch(()=>undefined);
  if(owner===o.identity())status.textContent=result;
 }
 function send(){
  const sending=pending.command!;const uncertain=pending.sending();transport.write(pending.command);status.textContent='Sending your report…';
  return exchange(async()=>{
   const report=await o.api<Report>(sending.path,{...sending.body,operationId:sending.operationId});
   pending.clear();transport.write(undefined);draft={kind:'',title:'',body:''};return reportStatus(report);
  },error=>{
   const code=(error as {code?:string}).code;
   // An answer that proves the request was never retained releases it even after an uncertain attempt.
   if(neverRetained(code))pending.clear();else pending.failed(code,uncertain);
   transport.write(pending.command);
   return message(error)+(pending.command?' Retry sends the same report under the same request, so it cannot be created twice.':'');
  });
 }
 function decide(report:Report,choice:Choice){
  status.textContent='Asking…';
  return exchange(async()=>{
   if(choice!=='look')return reportStatus(await o.api<Report>(path+'/resolve',{id:report.id,expectedAttempt:report.attempt,resolution:choice}));
   const found=await o.api<{report:Report;lookup:'found'|'absent'|'incomplete'|'not_needed'}>(path+'/reconcile',{id:report.id});
   return found.lookup==='found'||found.lookup==='not_needed'?reportStatus(found.report)
    :found.lookup==='absent'?'The tracker has no issue for this report yet. It may still appear; look again later, send it again or give it up.'
    :'The tracker could not be read to the end, so nothing is known yet. Look again later.';
  },message);
 }
 open.onclick=()=>{if(!working)status.textContent='';dialog.showModal();void load().catch(error=>{body.replaceChildren();status.textContent=message(error);});};
 return{
  sync(){open.hidden=!o.can();},
  // Another account starts clean: nothing typed, kept or in flight for the previous one is shown or acted on.
  reset(){generation++;pending.clear();working=false;draft={kind:'',title:'',body:''};if(dialog.open)dialog.close();body.replaceChildren();status.textContent='';}
 };
}
