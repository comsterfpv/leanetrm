import {writeFile} from 'node:fs/promises';
import {join} from 'node:path';
import {setTimeout as delay} from 'node:timers/promises';

// Only called inside withOwnedBrowser. Sample its real viewport; the timestamps
// preserve time spent waiting for the API as well as the deliberate reading pauses.
export async function recordWorkflow({command},directory,workflow,{holdMs=5000,intervalMs=200,maxSeconds=90}={}){
 const frames=[],captions=[],start=performance.now(),stopped=Promise.withResolvers();
 let running=true,failure,bytes=0;
 const seconds=()=>(performance.now()-start)/1000;
 async function capture(){
  if(seconds()>maxSeconds)throw Error('Feature video duration limit exceeded');
  const {data}=await command('Page.captureScreenshot',{format:'jpeg',quality:90,captureBeyondViewport:false});
  const image=Buffer.from(data,'base64');bytes+=image.length;
  if(bytes>128*1024*1024||frames.length>=1000)throw Error('Feature video capture size limit exceeded');
  const file=`frame-${String(frames.length).padStart(4,'0')}.jpg`,at=seconds();
  await writeFile(join(directory,file),image,{flag:'wx'});frames.push({file,at});
 }
 await capture();
 const loop=(async()=>{
  while(running){
   await Promise.race([delay(intervalMs),stopped.promise]);
   if(running)await capture();
  }
 })().catch(error=>{failure=error;});
 try{
  await workflow(async text=>{
   if(failure)throw failure;
   if(typeof text!=='string'||!text.trim()||/[\r\n<>]/.test(text))throw Error('A plain single-line caption is required');
   captions.push({at:seconds(),text});await delay(holdMs);
   if(failure)throw failure;
  });
 }finally{running=false;stopped.resolve();await loop;}
 if(failure)throw failure;
 await capture();
 const duration=seconds();
 if(duration>maxSeconds)throw Error('Feature video duration limit exceeded');
 if(!captions.length)throw Error('Feature video requires captions');
 // The first captured view represents the start; avoid an artificial blank lead-in.
 frames[0].at=0;captions[0].at=0;
 await writeFile(join(directory,'timeline.json'),JSON.stringify({duration,frames,captions},null,2),{flag:'wx'});
}
