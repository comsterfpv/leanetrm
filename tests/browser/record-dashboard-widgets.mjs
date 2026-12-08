import {withOwnedBrowser} from './owned-browser.mjs';
import {recordWorkflow} from './feature-video.mjs';
import {openDashboard,dashboardWidgets} from './dashboard-widgets-flow.mjs';

await withOwnedBrowser(process.argv[2],process.argv[3],async browser=>{
 await openDashboard(browser,{width:1440,height:1000});
 await recordWorkflow(browser,browser.fixture.frames,mark=>dashboardWidgets(browser,{expectedTrades:0,narrowViewport:false,step:async(text,selector)=>{
  await browser.evaluate(`document.querySelector(${JSON.stringify(selector)}).scrollIntoView({block:'center',behavior:'instant'})`);
  await mark(text);
 }}));
});
