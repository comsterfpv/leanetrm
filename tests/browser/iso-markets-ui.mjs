// ISO markets & nodes: summary tiles read as label over count, and the pricing-node filter's
// network model choices follow the chosen ISO market and apply without a separate click.
export async function run({evaluate,wait,click,set,persona,check,idle}){
  const page="document.querySelector('#iso-markets-page')";
  const models=`[...${page}.querySelector('[data-iso-filter=model]').options].map(o=>o.textContent)`;
  await persona('editor');
  await click('#nav-iso-markets');
  await wait(`!${page}.hidden&&${page}.querySelectorAll('.facility-tile').length===6&&`+idle,20000);

  await check('ISO summary tiles show each label above its count',
    `(()=>{const tile=${page}.querySelector('.facility-tile');const label=tile.querySelector('.facility-tile-label'),value=tile.querySelector('.facility-tile-value');
      return label.textContent==='ISO markets'&&Number(value.textContent)>=3&&value.getBoundingClientRect().top>=label.getBoundingClientRect().bottom-1;})()`,
    `[...${page}.querySelectorAll('.facility-tile')].map(t=>t.textContent)`);

  await click('[data-iso-tab="nodes"]');
  await wait(`!!${page}.querySelector('[data-iso-filter=iso]')&&`+idle,20000);
  await check('Without a market chosen, every network model is offered with its market name',
    `${models}.some(t=>t.startsWith('PJM'))&&${models}.some(t=>t.startsWith('ERCOT'))`,models);

  await set('#iso-markets-page [data-iso-filter=iso]','pjm');
  await wait(`${page}.querySelector('[data-iso-filter=iso]').value==='pjm'&&!${page}.querySelector('[data-iso-filter-note]').hidden&&`+idle,20000);
  await check('Choosing PJM applies the filter at once and offers only PJM network models',
    `(()=>{const m=${models};return m[0]==='All network models'&&m.includes('PJM_2026_M07')&&!m.some(t=>t.includes('ERCOT'))&&${page}.querySelector('[data-iso-filter-note]').textContent.includes('PJM')&&document.querySelector('#error').hidden;})()`,models);

  await set('#iso-markets-page [data-iso-filter=iso]','ercot');
  await wait(`${page}.querySelector('[data-iso-filter=iso]').value==='ercot'&&${models}.includes('ERCOT_2026_M07')&&`+idle,20000);
  await check('Switching to ERCOT replaces the network model choices',`!${models}.includes('PJM_2026_M07')`,models);

  await set('#iso-markets-page [data-iso-filter=iso]','');
  await wait(`${page}.querySelector('[data-iso-filter-note]').hidden&&${models}.some(t=>t.startsWith('PJM'))&&`+idle,20000);
  await check('Returning to all markets clears the filter note and offers every model again',
    `${models}.some(t=>t.startsWith('ERCOT'))&&document.querySelector('#error').hidden`,models);
}
