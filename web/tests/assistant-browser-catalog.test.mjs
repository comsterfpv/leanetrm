import {test} from 'node:test';
import assert from 'node:assert/strict';
import {pageReport,focusedPanel,reportedPages} from '../dist/assistant-pages.js';
import {assistantPageCases} from '../../tests/browser/assistant-page-states.mjs';

test('owned assistant browser representatives cover each labeled page with its explicit report identity',()=>{
  const cases=assistantPageCases(),expected=cases.map(([page])=>page).sort();
  assert.equal(new Set(expected).size,expected.length,'each admitted page needs one representative');
  for(const [page,state] of cases){
    const report=pageReport(state);
    assert.equal(report.focusedPanelId,'main');
    assert.equal(report.panels.length,1);
    assert.equal(focusedPanel(report).kind,page,JSON.stringify(state));
  }
  assert.deepEqual(expected,reportedPages.toSorted());
});
