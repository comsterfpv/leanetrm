import {pointerBox,type Box} from './dashboard-layout.js';

/** A Board gesture previews a snapped box and commits once on release. Cancel, Escape and disposal discard it. */
export function boardPointer(grid:HTMLElement,card:HTMLElement,handle:HTMLElement,box:Box,action:'move'|'resize',editable:()=>boolean,commit:(next:Box)=>void){
 let cancel:(()=>void)|undefined;
 handle.onpointerdown=event=>{
  if(event.button!==0||!editable()||getComputedStyle(grid).display!=='grid'||event.target instanceof Element&&event.target.closest('button,select,input,summary,a')!==null&&event.target!==handle)return;
  event.preventDefault();cancel?.();
  const startX=event.clientX,startY=event.clientY,style=getComputedStyle(grid),gap=parseFloat(style.columnGap)||0;
  const column=(grid.clientWidth+gap)/12,row=72+(parseFloat(style.rowGap)||0);
  let next=box,moved=false;
  const preview=document.createElement('div');preview.className='dashboard-drop-preview';preview.setAttribute('aria-hidden','true');
  function show(){preview.style.gridColumn=`${next.x+1} / span ${next.w}`;preview.style.gridRow=`${next.y+1} / span ${next.h}`;}
  show();handle.setPointerCapture(event.pointerId);
  const end=()=>{handle.onpointermove=handle.onpointerup=handle.onpointercancel=null;document.removeEventListener('keydown',escape);preview.remove();card.classList.remove('dashboard-moving');if(handle.hasPointerCapture(event.pointerId))handle.releasePointerCapture(event.pointerId);cancel=undefined;};
  const escape=(key:KeyboardEvent)=>{if(key.key==='Escape'){key.preventDefault();end();}};
  cancel=end;document.addEventListener('keydown',escape);
  handle.onpointermove=point=>{
   if(!editable()){end();return;}
   const dx=point.clientX-startX,dy=point.clientY-startY;
   if(!moved&&Math.abs(dx)+Math.abs(dy)<5)return;
   moved=true;card.classList.add('dashboard-moving');if(!preview.isConnected)grid.append(preview);
   next=pointerBox(box,action,dx,dy,column,row);show();
  };
  handle.onpointerup=()=>{const save=moved&&editable()&&JSON.stringify(next)!==JSON.stringify(box);end();if(save)commit(next);};
  handle.onpointercancel=end;
 };
 return ()=>{cancel?.();handle.onpointerdown=null;};
}
