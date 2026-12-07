import test from 'node:test';
import assert from 'node:assert/strict';
import {
  activePerspective,
  clonePresetToDraft,
  formatUnavailableReason,
  pageLabelForDesk,
  perspectiveSelectValue,
  parseSelectValue,
  reconcileLanding,
  visibleGroupsForPerspective,
} from '../dist/perspectives-model.js';

const sampleCatalog = {
  pages: [
    { id: 'dashboard', label: 'Dashboard', group: 'Overview' },
    { id: 'futures', label: 'Blotter', group: 'Trading' },
    { id: 'physical-power', label: 'Operating facilities', group: 'Trading' },
    { id: 'physical-operations', label: 'Trade deliveries', group: 'Scheduling' },
    { id: 'delivery', label: 'Delivery prices', group: 'Markets' },
    { id: 'risk-scenarios', label: 'Scenarios & Greeks', group: 'Risk' },
  ],
  blotterViews: ['Power Positions'],
  presets: [
    {
      code: 'all',
      name: 'All',
      schedulingDesk: null,
      landing: null,
      sidebar: { groups: [{ label: 'Overview', entries: [{ kind: 'page', id: 'dashboard' }] }] },
    },
    {
      code: 'power',
      name: 'Power & ISO',
      schedulingDesk: 'power',
      landing: { kind: 'page', target: 'physical-power' },
      sidebar: {
        groups: [
          { label: 'Trading', entries: [{ kind: 'page', id: 'physical-power' }, { kind: 'page', id: 'futures' }] },
          { label: 'Markets', entries: [{ kind: 'page', id: 'delivery' }] },
        ],
      },
    },
    {
      code: 'lng',
      name: 'LNG',
      schedulingDesk: 'lng',
      landing: { kind: 'page', target: 'physical-operations' },
      sidebar: {
        groups: [{ label: 'Scheduling', entries: [{ kind: 'page', id: 'physical-operations' }] }],
      },
    },
  ],
  perspectives: [
    {
      id: 'p1',
      version: 'v1',
      definition: {
        version: 1,
        name: 'Power Focus',
        basePreset: 'power',
        schedulingDesk: 'power',
        landing: { kind: 'page', target: 'physical-power' },
        sidebar: {
          groups: [
            {
              label: 'Desk',
              entries: [
                { kind: 'page', id: 'physical-power' },
                { kind: 'page', id: 'risk-scenarios' },
                { kind: 'blotter_view', name: 'Power Positions' },
                { kind: 'blotter_view', name: 'Deleted View' },
              ],
            },
          ],
        },
      },
      unavailableEntries: [
        { kind: 'page', id: 'risk-scenarios', label: 'Scenarios & Greeks', reason: 'permission_unavailable' },
        { kind: 'blotter_view', name: 'Deleted View', label: 'Deleted View', reason: 'blotter_view_missing' },
      ],
    },
  ],
  selection: { version: 's1', selectedKind: 'personal', presetCode: null, perspectiveId: 'p1' },
  selectionUnavailable: null,
  limits: { maxPerspectives: 20, maxGroups: 8, maxEntriesPerGroup: 16, maxNameLength: 60, maxGroupLabelLength: 40 },
};

test('perspective select value round-trips presets and personal perspectives', () => {
  assert.equal(perspectiveSelectValue({ selectedKind: 'preset', presetCode: 'power', perspectiveId: null }), 'preset:power');
  assert.equal(perspectiveSelectValue({ selectedKind: 'personal', presetCode: null, perspectiveId: 'p1' }), 'personal:p1');
  assert.deepEqual(parseSelectValue('preset:gas'), { selectedKind: 'preset', presetCode: 'gas', perspectiveId: null });
  assert.deepEqual(parseSelectValue('personal:p1'), { selectedKind: 'personal', presetCode: null, perspectiveId: 'p1' });
  assert.throws(() => parseSelectValue('invalid:foo'));
});

test('activePerspective resolves personal selection and falls back to All only when preset is unavailable', () => {
  const active = activePerspective(sampleCatalog);
  assert.equal(active.kind, 'personal');
  assert.equal(active.name, 'Power Focus');
  assert.equal(active.schedulingDesk, 'power');

  const missingPreset = activePerspective({
    ...sampleCatalog,
    selection: { version: 's2', selectedKind: 'preset', presetCode: 'risk_settlements', perspectiveId: null },
    selectionUnavailable: 'preset_unavailable',
  });
  assert.equal(missingPreset.kind, 'preset');
  assert.equal(missingPreset.code, 'all');
  assert.equal(missingPreset.unavailableNotice, 'Your saved perspective preset is no longer available under your current permissions. Showing All.');
});

test('visibleGroupsForPerspective filters out unavailable pages and missing blotter views without substituting anything', () => {
  const active = activePerspective(sampleCatalog);
  const groups = visibleGroupsForPerspective(active, sampleCatalog);
  assert.equal(groups.length, 1);
  assert.deepEqual(
    groups[0].entries.map(e => (e.kind === 'page' ? `page:${e.id}:${e.label}` : `blotter:${e.name}`)),
    ['page:physical-power:Operating facilities', 'blotter:Power Positions'],
  );
});

test('LNG desk labels physical-operations as Cargoes while other desks label it Trade deliveries', () => {
  assert.equal(pageLabelForDesk('physical-operations', 'Trade deliveries', 'lng'), 'Cargoes');
  assert.equal(pageLabelForDesk('physical-operations', 'Trade deliveries', 'gas'), 'Trade deliveries');
  assert.equal(pageLabelForDesk('physical-operations', 'Trade deliveries', null), 'Trade deliveries');
  assert.equal(pageLabelForDesk('futures', 'Blotter', 'lng'), 'Blotter');
});

test('clonePresetToDraft creates a clean editable copy with a non-reserved name', () => {
  const draft = clonePresetToDraft(sampleCatalog.presets[1], ['Power & ISO (custom)']);
  assert.equal(draft.basePreset, 'power');
  assert.equal(draft.schedulingDesk, 'power');
  assert.notEqual(draft.name.toLowerCase(), 'power & iso');
  assert.notEqual(draft.name, 'Power & ISO (custom)');
  assert.deepEqual(draft.landing, { kind: 'page', target: 'physical-power' });
  assert.equal(draft.sidebar.groups.length, 2);
});

test('reconcileLanding preserves valid landing and moves to first remaining entry when removed', () => {
  const groups = [
    { label: 'Desk', entries: [{ kind: 'blotter_view', name: 'Power Positions' }, { kind: 'page', id: 'delivery' }] },
  ];
  assert.deepEqual(reconcileLanding({ kind: 'page', target: 'delivery' }, groups), { kind: 'page', target: 'delivery' });
  assert.deepEqual(reconcileLanding({ kind: 'page', target: 'physical-power' }, groups), { kind: 'blotter_view', name: 'Power Positions' });
  assert.equal(reconcileLanding({ kind: 'page', target: 'physical-power' }, []), null);
});

test('formatUnavailableReason uses plain domain language without raw wire codes', () => {
  const perm = formatUnavailableReason('permission_unavailable');
  const view = formatUnavailableReason('blotter_view_missing');
  assert.doesNotMatch(perm, /_/);
  assert.doesNotMatch(view, /_/);
  assert.match(perm, /permission/i);
  assert.match(view, /Blotter view/i);
});
