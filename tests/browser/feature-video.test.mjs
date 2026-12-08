import assert from 'node:assert/strict';
import {mkdtemp, readFile, readdir, rm} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import test from 'node:test';
import {recordWorkflow} from './feature-video.mjs';

async function directory(t){
 const path=await mkdtemp(join(tmpdir(),'feature-video-'));
 t.after(()=>rm(path,{recursive:true,force:true}));return path;
}
const options={holdMs:12,intervalMs:3,maxSeconds:1};
test('records real browser frames, ordered captions and the final saved view',async t=>{
 const path=await directory(t);let view='initial',calls=0;
 const command=async method=>{assert.equal(method,'Page.captureScreenshot');calls++;return {data:Buffer.from(view).toString('base64')};};
 await recordWorkflow({command},path,async mark=>{
  await mark('Create an entity.');view='saved';await mark('Revision 1 saved.');
 },options);
 const timeline=JSON.parse(await readFile(join(path,'timeline.json'),'utf8'));
 assert.equal(timeline.captions[0].text,'Create an entity.');
 assert.equal(timeline.captions[1].text,'Revision 1 saved.');
 assert(timeline.captions[1].at>timeline.captions[0].at);
 assert(timeline.duration>timeline.captions[1].at&&timeline.duration<1);
 assert.equal(await readFile(join(path,timeline.frames.at(-1).file),'utf8'),'saved');
 assert(calls>=3);const stopped=calls;
 await new Promise(resolve=>setTimeout(resolve,15));assert.equal(calls,stopped);
});
test('a failed business assertion never produces a completed timeline',async t=>{
 const path=await directory(t);
 await assert.rejects(recordWorkflow({command:async()=>({data:'eA=='})},path,async()=>{throw Error('saved result missing');},options),/saved result missing/);
 assert(!(await readdir(path)).includes('timeline.json'));
});
test('capture errors are surfaced and recording stops instead of certifying a flow',async t=>{
 const path=await directory(t);let calls=0;
 await assert.rejects(recordWorkflow({command:async()=>{if(++calls>1)throw Error('camera lost');return {data:'eA=='};}},path,async mark=>{await mark('Save.');},options),/camera lost/);
 assert(!(await readdir(path)).includes('timeline.json'));
});
test('an overlong flow fails closed',async t=>{
 const path=await directory(t);
 await assert.rejects(recordWorkflow({command:async()=>({data:'eA=='})},path,async mark=>{await mark('Wait.');},{...options,maxSeconds:0.005}),/duration limit/);
 assert(!(await readdir(path)).includes('timeline.json'));
});
