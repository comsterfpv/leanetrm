import test from 'node:test';
import assert from 'node:assert/strict';
import {pointerBox,dashboardDock,saveDock,addWidget,removeWidget,arrange,newWidget,moveOnBoard} from '../dist/dashboard-layout.js';
import {moveArrangement,resize,groupsOf} from '../dist/dock-model.js';

const a={id:'a',kind:'trades',config:{},board:{x:0,y:0,w:6,h:5},morning:{section:'prices_positions',order:0}};
const b={...a,id:'b',kind:'curve_browser',board:{x:6,y:0,w:6,h:5}};
const base={version:1,arrangement:'board',widgets:[a,b]};
test('pointer dragging snaps to grid and clamps to the board bounds',()=>{
 assert.deepEqual(pointerBox(a.board,'move',205,180,100,88),{x:2,y:2,w:6,h:5});
 assert.deepEqual(pointerBox(a.board,'move',-500,-500,100,88),a.board);
 assert.deepEqual(pointerBox(a.board,'move',10000,100000,100,88),{x:6,y:199,w:6,h:5});
});
test('resizing keeps the origin, snaps and limits dimensions',()=>{
 assert.deepEqual(pointerBox(b.board,'resize',1000,90,100,88),{x:6,y:0,w:6,h:6});
 assert.deepEqual(pointerBox(b.board,'resize',-1000,-1000,100,88),{x:6,y:0,w:2,h:2});
});
test('moving or enlarging a card pushes intersecting cards down without changing their sizes',()=>{
 const below={...a,id:'c',board:{x:0,y:5,w:6,h:4}};
 const moved=moveOnBoard({...base,widgets:[a,b,below]},'a',{x:0,y:1,w:6,h:6});
 assert.deepEqual(moved.widgets.map(w=>w.board),[{x:0,y:1,w:6,h:6},b.board,{x:0,y:7,w:6,h:4}]);
 assert.deepEqual(below.board,{x:0,y:5,w:6,h:4});
});
test('docking supports edge splits, tab groups and retained divider sizes',()=>{
 const rules={maxDepth:5,fixed:[],ratioRange:[.15,.85]};
 let dock=moveArrangement(dashboardDock(base),'b',{group:0,edge:'right'},rules);
 dock={...dock,layout:resize(dock.layout,0,.65,rules)};
 const saved=saveDock(base,dock);
 assert.equal(saved.arrangement,'dock');
 assert.deepEqual(dashboardDock(JSON.parse(JSON.stringify(saved))),dock);
 assert.equal(dock.layout.ratio,.65);
 const tabbed=moveArrangement(dock,'b',{group:0,edge:'centre'},rules);
 assert.deepEqual(groupsOf(tabbed.layout).map(g=>g.tabs),[['a','b']]);
 assert.deepEqual(arrange(arrange(saved,'morning'),'dock').dock,dock);
 assert.deepEqual(saved.widgets,base.widgets);
});
test('adding and removing docked widgets preserves unrelated groups and ratios',()=>{
 const dock={layout:{kind:'split',direction:'row',ratio:.6,children:[{kind:'group',tabs:['a'],active:'a'},{kind:'group',tabs:['b'],active:'b'}]},collapsed:[]};
 const saved=saveDock(base,dock),c={...a,id:'c'};
 const added=addWidget(saved,c);
 assert.equal(added.dock.layout.ratio,.6);
 assert.deepEqual(groupsOf(added.dock.layout).flatMap(g=>g.tabs),['a','c','b']);
 assert.deepEqual(removeWidget(added,'a').dock.layout.children[0],{kind:'group',tabs:['c'],active:'c'});
 const last=removeWidget(removeWidget(removeWidget(added,'a'),'b'),'c');
 assert.equal(last.dock,undefined);
});
test('every new operational widget has a valid placement without fetching prices',()=>{
 for(const content of [{kind:'curve_browser',config:{}},{kind:'trades',config:{}},{kind:'flows',config:{desk:'gas'}},{kind:'power_tools',config:{items:['power']}},{kind:'system_status',config:{topics:['headlines']}}]){
  const widget=newWidget(base,'new',content);
  assert.equal(widget.kind,content.kind);
  assert.equal(widget.board.y,5);
  assert.ok(widget.morning.section);
 }
});
