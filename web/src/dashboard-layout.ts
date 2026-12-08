// The dashboard's layout as the server stores it (DashboardLayouts.cs validates it): which widgets, their configuration and where each sits on the
// Board and in the Morning sections. Pure edits only; references to curves and definitions live in `config`, never prices or dates.
import {type Arrangement as DockArrangement,type DockLayout,type DockRules,groupsOf} from './dock-model.js';
export type Arrangement='board'|'morning'|'dock';
export type Section='weather_events'|'inventories'|'prices_positions'|'missed';
export type Box={x:number;y:number;w:number;h:number};
type Placement={board:Box;morning:{section:Section;order:number}};
export type WidgetContent=
  {kind:'latest_levels';config:{curves:string[]}}|{kind:'price_chart';config:{curve:string;contractId:string}}|{kind:'positions';config:{definitionId:string}}|
  {kind:'curve_browser';config:Record<string,never>}|{kind:'trades';config:Record<string,never>}|
  {kind:'flows';config:{desk:'gas'|'crude'|'lng'}}|{kind:'power_tools';config:{items:string[]}}|{kind:'system_status';config:{topics:StatusTopic[]}};
export type StatusTopic='market'|'context'|'headlines';
export type DashboardWidget={id:string}&Placement&WidgetContent;
export type WidgetKind=DashboardWidget['kind'];
export type DashboardLayout={version:1;arrangement:Arrangement;widgets:DashboardWidget[];dock?:DockArrangement};
export const dashboardDockRules:DockRules={maxDepth:5,fixed:[],ratioRange:[.15,.85]};

// The Morning sections in the trader's order.
const sections:readonly {section:Section;label:string}[]=[
 {section:'weather_events',label:'Weather & events'},{section:'inventories',label:'Inventories'},
 {section:'prices_positions',label:'Prices & positions'},{section:'missed',label:'Might have missed'}];

// Where a new widget of a kind first appears in Morning; the person can move it.
const homeSections:Record<WidgetKind,Section>={latest_levels:'prices_positions',price_chart:'prices_positions',positions:'prices_positions',curve_browser:'prices_positions',trades:'prices_positions',flows:'inventories',power_tools:'weather_events',system_status:'missed'};
export const homeSection=(kind:WidgetKind):Section=>homeSections[kind];

// How large a new widget first is on the Board; the person can resize it.
const boardSizes:Record<WidgetKind,Pick<Box,'w'|'h'>>={latest_levels:{w:6,h:5},price_chart:{w:6,h:6},positions:{w:6,h:5},curve_browser:{w:6,h:6},trades:{w:6,h:6},flows:{w:6,h:6},power_tools:{w:6,h:5},system_status:{w:6,h:5}};

const absent=()=>Error('This widget is not on the dashboard. Reload the dashboard.');
function change(layout:DashboardLayout,id:string,edit:(widget:DashboardWidget)=>DashboardWidget):DashboardLayout{
 if(!layout.widgets.some(w=>w.id===id))throw absent();
 return {...layout,widgets:layout.widgets.map(w=>w.id===id?edit(w):w)};
}

const overlap=(a:Box,b:Box)=>a.x<b.x+b.w&&b.x<a.x+a.w&&a.y<b.y+b.h&&b.y<a.y+a.h;
// The first place on the Board where a box of this size overlaps no widget, reading across each row and then down; below the lowest widget is always free.
function freePlace(layout:DashboardLayout,size:Pick<Box,'w'|'h'>):Box{
 for(let y=0;y<rows;y++)for(let x=0;x+size.w<=columns;x++){const box={x,y,...size};if(!layout.widgets.some(w=>overlap(w.board,box)))return box;}
 throw Error('There is no free space on the Board. Resize or remove a widget first.');
}
// A widget of this content in the first free place on the Board and at the end of its Morning section.
export function newWidget(layout:DashboardLayout,id:string,content:WidgetContent):DashboardWidget{
 const section=homeSection(content.kind);
 return {id,...content,board:freePlace(layout,boardSizes[content.kind]),morning:{section,order:endOfSection(layout,section)}};
}
export function addWidget(layout:DashboardLayout,widget:DashboardWidget):DashboardLayout{
 if(layout.widgets.some(w=>w.id===widget.id))throw Error('This widget is already on the dashboard.');
  const next={...layout,widgets:[...layout.widgets,widget]};
  if(layout.dock){
    const first=groupsOf(layout.dock.layout)[0];
    const append=(node:DockLayout):DockLayout=>node.kind==='group'?(node===first?{...node,tabs:[...node.tabs,widget.id],active:widget.id}:node):{...node,children:[append(node.children[0]),append(node.children[1])]};
    next.dock={...layout.dock,layout:append(layout.dock.layout)};
  }
  return next;
}
export function removeWidget(layout:DashboardLayout,id:string):DashboardLayout{
 if(!layout.widgets.some(w=>w.id===id))throw absent();
  const next={...layout,widgets:layout.widgets.filter(w=>w.id!==id)};
  if(layout.dock){
    const remove=(node:DockLayout):DockLayout|null=>{
      if(node.kind==='group'){const tabs=node.tabs.filter(t=>t!==id);return tabs.length?{...node,tabs,active:node.active===id?tabs[0]:node.active}:null;}
      const [a,b]=node.children.map(remove);return a&&b?{...node,children:[a,b]}:a??b;
    };
    const dock=remove(layout.dock.layout);
    if(dock)next.dock={layout:dock,collapsed:layout.dock.collapsed.filter(t=>t!==id)};else delete next.dock;
  }
  return next;
}
export function moveOnBoard(layout:DashboardLayout,id:string,board:Box):DashboardLayout{
 const changed=change(layout,id,w=>({...w,board})),placed=new Map<string,Box>([[id,board]]);
 // Keep the chosen box and let each obstructed card move down, retaining its width and height.
 for(const widget of changed.widgets.filter(w=>w.id!==id).sort((a,b)=>a.board.y-b.board.y||a.board.x-b.board.x)){
  const next={...widget.board};
  while([...placed.values()].some(box=>overlap(box,next))){if(++next.y>=rows)throw Error('There is no room below this widget. Move it higher or make it smaller.');}
  placed.set(widget.id,next);
 }
 return {...changed,widgets:changed.widgets.map(w=>({...w,board:placed.get(w.id)!}))};
}

// One step of moving or resizing a widget on the Board.
export type Nudge='left'|'right'|'up'|'down'|'narrower'|'wider'|'shorter'|'taller';
const steps:Record<Nudge,Box>={left:{x:-1,y:0,w:0,h:0},right:{x:1,y:0,w:0,h:0},up:{x:0,y:-1,w:0,h:0},down:{x:0,y:1,w:0,h:0},
 narrower:{x:0,y:0,w:-1,h:0},wider:{x:0,y:0,w:1,h:0},shorter:{x:0,y:0,w:0,h:-1},taller:{x:0,y:0,w:0,h:1}};
// The Board's twelve columns, and the rows and height a stored box may take (DashboardLayouts.cs).
const columns=12,rows=200,tallest=12;
/** The box one step on, or null where the step would leave the grid or the stored bounds. */
export function nudged(box:Box,nudge:Nudge):Box|null{
 const step=steps[nudge],next={x:box.x+step.x,y:box.y+step.y,w:box.w+step.w,h:box.h+step.h};
 return next.x>=0&&next.w>=1&&next.x+next.w<=columns&&next.y>=0&&next.y<rows&&next.h>=1&&next.h<=tallest?next:null;
}
export const moveToSection=(layout:DashboardLayout,id:string,section:Section,order:number)=>change(layout,id,w=>({...w,morning:{section,order}}));
export const arrange=(layout:DashboardLayout,arrangement:Arrangement):DashboardLayout=>({...layout,arrangement});

/** Pointer distances affect presentation geometry only. A cancelled gesture never calls this edit's save. */
export function pointerBox(box:Box,action:'move'|'resize',dx:number,dy:number,column:number,row:number):Box{
 const x=Math.round(dx/column),y=Math.round(dy/row),clamp=(value:number,min:number,max:number)=>Math.max(min,Math.min(max,value));
 return action==='move'?{...box,x:clamp(box.x+x,0,12-box.w),y:clamp(box.y+y,0,199)}:
  {...box,w:clamp(box.w+x,Math.min(2,box.w),12-box.x),h:clamp(box.h+y,Math.min(2,box.h),12)};
}
export function dashboardDock(layout:DashboardLayout):DockArrangement{
 if(layout.dock)return layout.dock;
 if(!layout.widgets.length)throw Error('Add a widget before docking.');
 return {layout:{kind:'group',tabs:layout.widgets.map(w=>w.id),active:layout.widgets[0].id},collapsed:[]};
}
export const saveDock=(layout:DashboardLayout,dock:DockArrangement):DashboardLayout=>({...layout,arrangement:'dock',dock});

/** The curves the layout's Latest levels and Price chart widgets read, once each, in widget order: one shared curve-shapes read takes them all. */
export const configuredCurves=(widgets:readonly DashboardWidget[])=>
 [...new Set(widgets.flatMap(w=>w.kind==='latest_levels'?w.config.curves:w.kind==='price_chart'?[w.config.curve]:[]))];

export function morningSections(layout:DashboardLayout){
 return sections.map(({section,label})=>({section,label,widgets:layout.widgets.filter(w=>w.morning.section===section).sort((a,b)=>a.morning.order-b.morning.order)}));
}

// The order that puts a widget after every widget already in a section.
export const endOfSection=(layout:DashboardLayout,section:Section)=>Math.max(-1,...layout.widgets.filter(w=>w.morning.section===section).map(w=>w.morning.order))+1;
