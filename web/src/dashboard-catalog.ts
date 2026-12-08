import type {StatusTopic,WidgetKind} from './dashboard-layout.js';

export const widgetCatalog:readonly {kind:WidgetKind;name:string;category:string;description:string;icon:string}[]=[
 {kind:'curve_browser',name:'Market data',category:'Markets',description:'Browse curves, choose a row and inspect its contracts and prices.',icon:'↗'},
 {kind:'trades',name:'Trades',category:'Trading',description:'Browse booked positions and inspect their terms, without running valuation.',icon:'⇄'},
 {kind:'flows',name:'Delivery schedule',category:'Scheduling',description:'Choose a physical trade to see its native delivery quantities and stages.',icon:'≋'},
 {kind:'power_tools',name:'Power tools',category:'Power',description:'Keep the power workspaces you use together in one place.',icon:'ϟ'},
 {kind:'system_status',name:'News & status',category:'Workspace',description:'Choose market and context updates. External headlines need a collection source.',icon:'☷'},
 {kind:'latest_levels',name:'Latest levels',category:'Markets',description:'A compact watchlist of front prices for your selected curves.',icon:'▤'},
 {kind:'price_chart',name:'Price chart',category:'Markets',description:'Follow the price history of one exact curve contract.',icon:'⌁'},
 {kind:'positions',name:'Positions by month',category:'Risk',description:'Review a saved risk definition’s monthly delta ladder.',icon:'▥'},
];
export const widgetInfo=(kind:WidgetKind)=>widgetCatalog.find(item=>item.kind===kind)!;
export const powerTools=[
 {id:'market',name:'Curves & prices',description:'Power curves in the shared market workspace'},
 {id:'delivery',name:'Delivery prices',description:'Prices for explicit delivery periods'},
 {id:'interval-series',name:'Interval data',description:'Meter and interval observations'},
 {id:'interval-curves',name:'Interval curves',description:'Shapes and interval pricing'},
 {id:'power',name:'Power TOUs',description:'Time-of-use products and calendars'},
 {id:'ppa',name:'PPA bookings',description:'Physical power agreements'},
 {id:'physical-power',name:'Operating facilities',description:'Generation, storage and operating plans'},
 {id:'rec-inventory',name:'REC inventory',description:'Renewable certificate holdings'},
] as const;
export const statusTopics:readonly {id:StatusTopic;name:string}[]=[{id:'market',name:'Market close'},{id:'context',name:'Workspace context'},{id:'headlines',name:'External headlines'}];
