import test from 'node:test';
import assert from 'node:assert/strict';
import {adminOffered,neverRetained,offered,policyRequest,reportStatus,unavailable} from '../dist/issue-reports.js';
import {publicationNotice} from '../dist/assistant-actions.js';
import {pageLabel} from '../dist/assistant-pages.js';

const report=(state,extra={})=>({id:'r',kind:'bug',title:'Synthetic title',destination:'public_repository',repository:'synthetic-owner/synthetic-tracker',submittedBy:'human',state,attempt:1,issueNumber:null,issueUrl:null,errorCode:null,decisions:[],adminDecisions:[],...extra});

test('a policy is sent complete: off with no destination or limit, or review/automatic with an explicit destination and limit',()=>{
 assert.deepEqual(policyRequest('disabled','',''),{mode:'disabled',destination:null,dailyLimit:null});
 assert.deepEqual(policyRequest('disabled','local_database','7'),{mode:'disabled',destination:null,dailyLimit:null});
 assert.deepEqual(policyRequest('review_required','local_database','7'),{mode:'review_required',destination:'local_database',dailyLimit:7});
 assert.deepEqual(policyRequest('review_required','public_repository','700'),{mode:'review_required',destination:'public_repository',dailyLimit:700},'the bound is the server\'s to refuse');
 assert.deepEqual(policyRequest('automatic','local_database','12'),{mode:'automatic',destination:'local_database',dailyLimit:12});
 assert.deepEqual(policyRequest('automatic','public_repository','5'),{mode:'automatic',destination:'public_repository',dailyLimit:5});
 for(const limit of ['','2.5','seven',' 7','-1'])assert.throws(()=>policyRequest('review_required','local_database',limit),/daily limit/);
 for(const destination of ['','elsewhere'])assert.throws(()=>policyRequest('automatic',destination,'7'),/destination/i);
 for(const mode of ['','manual'])assert.throws(()=>policyRequest(mode,'local_database','7'),/Choose/);
});

test('a report offers the decisions the server lists for it, and no others',()=>{
 assert.deepEqual(offered(report('uncertain',{decisions:['look','resend','abandon']})),['look','resend','abandon']);
 assert.deepEqual(offered(report('pending',{decisions:['abandon']})),['abandon']);
 assert.deepEqual(offered(report('uncertain',{decisions:[]})),[],'a state alone offers nothing');
 assert.deepEqual(offered(report('uncertain',{decisions:['abandon','escalate']})),['abandon'],'a decision this screen does not know is not offered');
 assert.deepEqual(offered(report('submitted')),[]);
 assert.deepEqual(adminOffered(report('stored_locally',{destination:'local_database',repository:null,attempt:0,adminDecisions:['publish']})),['publish']);
 assert.deepEqual(adminOffered(report('uncertain',{adminDecisions:['look','resend','abandon','unknown']})),['look','resend','abandon']);
});

test('a report says plainly what happened to it, and never claims an issue it does not have',()=>{
 assert.equal(reportStatus(report('stored_locally',{destination:'local_database',repository:null,attempt:0})),'Stored locally');
 assert.equal(reportStatus(report('submitted',{issueNumber:7,issueUrl:'https://github.com/synthetic-owner/synthetic-tracker/issues/7'})),'Issue #7 created');
 assert.equal(reportStatus(report('pending',{attempt:0})),'Not sent');
 assert.equal(reportStatus(report('dispatching')),'Being sent');
 assert.equal(reportStatus(report('abandoned')),'Given up');
 assert.match(reportStatus(report('uncertain',{errorCode:'outcome_unknown'})),/^Not confirmed/);
 assert.equal(reportStatus(report('failed',{errorCode:'tracker_refused'})),'Not created: the tracker refused it');
 assert.equal(reportStatus(report('failed',{errorCode:'tracker_unavailable'})),'Not created: the tracker could not be reached');
 assert.equal(reportStatus(report('failed',{errorCode:'issue_tracker_unconfigured'})),'Not created: this installation has no issue tracker connection');
 assert.equal(reportStatus(report('failed',{errorCode:'synthetic_new_code'})),'Not created: Synthetic New Code');
});

test('the form is offered for local database without a tracker, and for public repository only with a tracker',()=>{
 assert.equal(unavailable('review_required','local_database',null),null);
 assert.equal(unavailable('automatic','local_database',null),null);
 assert.equal(unavailable('review_required','public_repository','synthetic-owner/synthetic-tracker'),null);
 assert.equal(unavailable('automatic','public_repository','synthetic-owner/synthetic-tracker'),null);
 assert.match(unavailable('review_required','public_repository',null),/no issue tracker connection/);
 assert.match(unavailable('automatic','public_repository',null),/no issue tracker connection/);
 assert.match(unavailable('disabled',null,'synthetic-owner/synthetic-tracker'),/not enabled/);
 assert.match(unavailable(null,null,'synthetic-owner/synthetic-tracker'),/not enabled/);
});

test('a kept request is released only by an answer that proves the server never retained it',()=>{
 for(const code of ['issue_report_input','issue_report_limit','issue_reporting_disabled'])assert.equal(neverRetained(code),true,code);
 for(const code of [undefined,'issue_report_outcome_unknown','issue_report_conflict','issue_tracker_unconfigured','access_denied','request_cancelled'])assert.equal(neverRetained(code),false,String(code));
});

test('authorizing a drafted issue report states its exact destination; other reviewed commands say nothing',()=>{
 assert.equal(publicationNotice({}),null);
 assert.match(publicationNotice({publishesTo:'synthetic-owner/synthetic-tracker'}),/posts this report to synthetic-owner\/synthetic-tracker, where anyone can read it/);
 assert.match(publicationNotice({publishesTo:null}),/no issue tracker connection/);
 assert.match(publicationNotice({issueReportDestination:'local_database'}),/local database.*not posted to a public repository/i);
 assert.match(publicationNotice({issueReportDestination:'no_permission'}),/permission to submit issue reports/i);
 assert.match(publicationNotice({issueReportDestination:'disabled'}),/not enabled/i);
});

test('pageLabel turns single-word and multi-word wire page identifiers into domain names',()=>{
 assert.equal(pageLabel('jobs'),'Jobs');
 assert.equal(pageLabel('blotter'),'Blotter');
 assert.equal(pageLabel('ppa'),'PPA bookings');
 assert.equal(pageLabel('users_access'),'Users & access');
 assert.equal(pageLabel('power_tous'),'Power TOUs');
 assert.equal(pageLabel('vol_surfaces'),'Vol surfaces');
});
