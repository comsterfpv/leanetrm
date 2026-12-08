// The registered widget catalog and explicit configuration forms. Financial choices
// come from authorized native reads; the page owns saving the resulting layout.
import {readCurveShapes} from './curve-shapes.js';
import {contractChoices,readableCurves,type DashboardMarket} from './dashboard-levels.js';
import {curveName} from './market-view.js';
import type {setupPositions} from './dashboard-positions.js';
import type {WidgetContent} from './dashboard-layout.js';
import {widgetCatalog,widgetInfo,powerTools,statusTopics} from './dashboard-catalog.js';
import type {StatusTopic,WidgetKind} from './dashboard-layout.js';

// The most curves one Latest levels widget names (the layout's limit).
const maxCurves=12;
type Api=<T>(path:string,body?:unknown)=>Promise<T>;
const el=<K extends keyof HTMLElementTagNameMap>(tag:K,className='',text='')=>{const node=document.createElement(tag);node.className=className;node.textContent=text;return node;};

export function setupAddWidget(host:HTMLElement,options:{market:()=>DashboardMarket;api:Api;add:(content:WidgetContent)=>Promise<void>;available:(page:string)=>boolean;positions:ReturnType<ReturnType<typeof setupPositions>['configurator']>}){
  const details=el('details','dashboard-add'),form=el('form','dashboard-add-form'),status=el('p','field-help');status.setAttribute('role','status');
  const kind=el('select','dashboard-edit'),curves=el('fieldset','dashboard-add-curves'),curve=el('select','dashboard-edit'),contract=el('select','dashboard-edit');
  const submit=el('button','dashboard-edit','Add');submit.type='submit';
  kind.setAttribute('aria-label','Widget kind');curve.setAttribute('aria-label','Curve');contract.setAttribute('aria-label','Contract');
  for(const item of widgetCatalog)kind.add(new Option(item.name,item.kind));
  const catalog=el('div','dashboard-catalog'),description=el('p','dashboard-kind-description');
  for(const item of widgetCatalog){
    const button=el('button','dashboard-catalog-item dashboard-edit');button.type='button';button.dataset.kind=item.kind;
    button.append(el('span','dashboard-catalog-icon',item.icon),el('strong','',item.name),el('span','',item.description));
    button.onclick=()=>{kind.value=item.kind;showKind();};catalog.append(button);
  }
  const desk=el('select','dashboard-edit');desk.setAttribute('aria-label','Scheduling desk');
  desk.add(new Option('Choose a desk…',''));for(const name of ['gas','crude','lng'])desk.add(new Option(name==='lng'?'LNG':name[0].toUpperCase()+name.slice(1),name));
  const choices=(legend:string,items:readonly {id:string;name:string}[])=>{
    const group=el('fieldset','dashboard-add-curves');group.append(el('legend','',legend));
    for(const item of items){const input=el('input','dashboard-edit');input.type='checkbox';input.value=item.id;const row=el('label','dashboard-add-curve');row.append(input,document.createTextNode(item.name));group.append(row);}
    return group;
  };
  const tools=choices('Power workspaces',[]),topics=choices('Updates to show',statusTopics);
  function refreshTools(){
    const selected=new Set([...tools.querySelectorAll<HTMLInputElement>('input:checked')].map(input=>input.value));
    const next=choices('Power workspaces',powerTools.filter(item=>options.available(item.id)));
    for(const input of next.querySelectorAll<HTMLInputElement>('input'))input.checked=selected.has(input.value);
    tools.replaceChildren(...next.childNodes);
  }
  curves.append(el('legend','',`Curves (1 to ${maxCurves})`));
  const label=(text:string,control:HTMLElement)=>{const row=el('label','',text);row.append(control);return row;};
  const chartFields=[label('Curve',curve),label('Contract',contract)];
  const deskField=label('Scheduling desk',desk),curveSearch=el('input','dashboard-edit');curveSearch.type='search';curveSearch.placeholder='Find curves…';curveSearch.setAttribute('aria-label','Find watchlist curves');
  curveSearch.oninput=()=>{for(const row of curves.querySelectorAll<HTMLElement>('.dashboard-add-curve'))row.hidden=!row.textContent?.toLowerCase().includes(curveSearch.value.toLowerCase());};
  form.append(label('Widget',kind),description,curveSearch,curves,...chartFields,deskField,tools,topics,options.positions.element,submit,status);
  details.append(el('summary','','Add widget'),catalog,form);host.replaceChildren(details);

  let reading=0;
  const levels=()=>kind.value==='latest_levels',chart=()=>kind.value==='price_chart';
  const checked=()=>[...curves.querySelectorAll<HTMLInputElement>('input:checked')];
  // The chosen kind's choices are read only while the form is open: a chart's contracts, or Positions' definitions and books.
  function readChoices(){
    if(!details.open)return;
    refreshTools();
    if(chart())void loadContracts();
    else if(kind.value==='positions')void options.positions.refresh();
  }
  function showKind(){reading++;status.textContent='';curves.hidden=curveSearch.hidden=!levels();for(const field of chartFields)field.hidden=!chart();options.positions.element.hidden=kind.value!=='positions';deskField.hidden=kind.value!=='flows';tools.hidden=kind.value!=='power_tools';topics.hidden=kind.value!=='system_status';description.textContent=widgetInfo(kind.value as WidgetKind).description;for(const button of catalog.querySelectorAll('button'))button.setAttribute('aria-pressed',String(button.dataset.kind===kind.value));readChoices();}
  async function loadContracts(){
    const current=++reading;contract.replaceChildren();
    if(!curve.value)return;
    status.textContent='Reading the curve’s contracts…';
    try{
      const market=options.market(),shape=(await readCurveShapes(options.api,{snapshotId:market.snapshotId,context:market.navigation.context??undefined},[curve.value])).get(curve.value);
      if(current!==reading)return;
      if(shape===undefined||typeof shape==='string'){status.textContent=shape??'The curve read did not return this curve.';return;}
      const choices=contractChoices(shape);
      for(const choice of choices)contract.add(new Option(choice.label,choice.contractId));
      status.textContent=choices.length?'':'This close states no contracts for the curve.';
    }catch(error){if(current===reading)status.textContent=error instanceof Error?error.message:'The contracts could not be read.';}
  }
  /** Offers the curves of the navigation now on screen; called when the page loads or the context refreshes. */
  function refresh(){
    refreshTools();
    try{
      const offered=readableCurves(options.market().navigation),kept=new Set(checked().map(c=>c.value)),chosen=curve.value;
      curves.replaceChildren(curves.firstElementChild!,...offered.map(c=>{
        const box=el('input','dashboard-edit');box.type='checkbox';box.value=c.code;box.checked=kept.has(c.code);
        const row=el('label','dashboard-add-curve');row.append(box,document.createTextNode(` ${curveName(c.code)}`));return row;
      }));
      curve.replaceChildren(...offered.map(c=>new Option(curveName(c.code),c.code,false,c.code===chosen)));
      status.textContent='';reading++;contract.replaceChildren();readChoices();
    }catch(error){reading++;curves.replaceChildren(curves.firstElementChild!);curve.replaceChildren();contract.replaceChildren();status.textContent=error instanceof Error?error.message:'The curves could not be listed.';}
  }
  kind.onchange=showKind;curve.onchange=()=>void loadContracts();details.ontoggle=readChoices;
  form.onsubmit=event=>{
    event.preventDefault();
    const finish=(content:WidgetContent)=>void options.add(content).then(()=>{details.open=false;},error=>{status.textContent=error instanceof Error?error.message:'The widget could not be added.';});
    const selected=(group:HTMLElement)=>[...group.querySelectorAll<HTMLInputElement>('input:checked')].map(input=>input.value);
    if(kind.value==='curve_browser'||kind.value==='trades'){finish({kind:kind.value,config:{}});return;}
    if(kind.value==='flows'){if(!['gas','crude','lng'].includes(desk.value)){status.textContent='Choose a scheduling desk.';return;}finish({kind:'flows',config:{desk:desk.value as 'gas'|'crude'|'lng'}});return;}
    if(kind.value==='power_tools'){const items=selected(tools);if(!items.length){status.textContent='Choose at least one power workspace.';return;}finish({kind:'power_tools',config:{items}});return;}
    if(kind.value==='system_status'){const chosen=selected(topics);if(!chosen.length){status.textContent='Choose at least one update source.';return;}finish({kind:'system_status',config:{topics:chosen as StatusTopic[]}});return;}
    if(kind.value==='positions'){
      void options.positions.settle().then(options.add).then(()=>{details.open=false;status.textContent='';},error=>{status.textContent=error instanceof Error?error.message:'The widget could not be added.';});
      return;
    }
    const chosen=checked().map(c=>c.value);
    if(levels()){
      if(!chosen.length||chosen.length>maxCurves){status.textContent=`Choose 1 to ${maxCurves} curves.`;return;}
      finish({kind:'latest_levels',config:{curves:chosen}});
    }else{
      if(!curve.value||!contract.value){status.textContent='Choose a curve and one of its contracts.';return;}
      finish({kind:'price_chart',config:{curve:curve.value,contractId:contract.value}});
    }
  };
  showKind();
  return {refresh,open(){details.open=true;kind.focus();}};
}
