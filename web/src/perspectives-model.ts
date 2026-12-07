import type {DeskId} from './navigation-groups.js';

export type PerspectivePageSpec = {id: string; label: string; group: string};
export type PerspectiveEntry =
  | {kind: 'page'; id: string}
  | {kind: 'blotter_view'; name: string};
export type PerspectiveGroup = {label: string; entries: PerspectiveEntry[]};
export type PerspectiveLanding =
  | {kind: 'page'; target: string}
  | {kind: 'blotter_view'; name: string};
export type PerspectiveDefinition = {
  version: 1;
  name: string;
  basePreset: string | null;
  schedulingDesk: DeskId | null;
  landing: PerspectiveLanding;
  sidebar: {groups: PerspectiveGroup[]};
};
export type PerspectivePreset = {
  code: string;
  name: string;
  schedulingDesk: DeskId | null;
  landing: PerspectiveLanding | null;
  sidebar: {groups: PerspectiveGroup[]};
};
export type UnavailablePerspectiveEntry = {
  kind: 'page' | 'blotter_view';
  id: string | null;
  name: string | null;
  label: string;
  reason: string;
};
export type PersonalPerspective = {
  id: string;
  version: string;
  definition: PerspectiveDefinition;
  unavailableEntries: UnavailablePerspectiveEntry[];
};
export type PerspectiveSelection = {
  version: string | null;
  selectedKind: 'preset' | 'personal';
  presetCode: string | null;
  perspectiveId: string | null;
};
export type PerspectiveLimits = {
  maxPerspectives: number;
  maxGroups: number;
  maxEntriesPerGroup: number;
  maxNameLength: number;
  maxGroupLabelLength: number;
};
export type PerspectiveCatalog = {
  pages: PerspectivePageSpec[];
  blotterViews: string[];
  presets: PerspectivePreset[];
  perspectives: PersonalPerspective[];
  selection: PerspectiveSelection;
  selectionUnavailable: string | null;
  limits: PerspectiveLimits;
};
export type ActivePerspective =
  | {
      kind: 'preset';
      code: string;
      name: string;
      schedulingDesk: DeskId | null;
      landing: PerspectiveLanding | null;
      groups: PerspectiveGroup[];
      unavailableEntries: UnavailablePerspectiveEntry[];
      unavailableNotice: string | null;
    }
  | {
      kind: 'personal';
      id: string;
      version: string;
      name: string;
      schedulingDesk: DeskId | null;
      landing: PerspectiveLanding;
      groups: PerspectiveGroup[];
      unavailableEntries: UnavailablePerspectiveEntry[];
      unavailableNotice: string | null;
    };
export type VisibleSidebarEntry =
  | {kind: 'page'; id: string; label: string}
  | {kind: 'blotter_view'; name: string; label: string};
export type VisibleSidebarGroup = {label: string; entries: VisibleSidebarEntry[]};

export const schedulingDeskLabels: Record<DeskId, string> = {
  gas: 'Gas',
  power: 'Power',
  crude: 'Crude',
  lng: 'LNG',
};

export const presetLabels: Record<string, string> = {
  all: 'All',
  power: 'Power & ISO',
  gas: 'Gas',
  crude: 'Crude',
  lng: 'LNG',
  risk_settlements: 'Risk & Settlements',
};

export function presetLabel(code: string): string {
  return presetLabels[code] ?? 'Custom preset';
}

export function pageLabelForDesk(pageId: string, baseLabel: string, schedulingDesk: DeskId | null): string {
  return pageId === 'physical-operations' && schedulingDesk === 'lng' ? 'Cargoes' : baseLabel;
}

export function perspectiveSelectValue(selection: Pick<PerspectiveSelection, 'selectedKind' | 'presetCode' | 'perspectiveId'>): string {
  return selection.selectedKind === 'personal'
    ? `personal:${selection.perspectiveId ?? ''}`
    : `preset:${selection.presetCode ?? 'all'}`;
}

export function parseSelectValue(value: string): {selectedKind: 'preset' | 'personal'; presetCode: string | null; perspectiveId: string | null} {
  if (value.startsWith('preset:') && value.length > 7) {
    return {selectedKind: 'preset', presetCode: value.slice(7), perspectiveId: null};
  }
  if (value.startsWith('personal:') && value.length > 9) {
    return {selectedKind: 'personal', presetCode: null, perspectiveId: value.slice(9)};
  }
  throw Error('Choose a valid perspective.');
}

export function formatUnavailableReason(reason: string): string {
  switch (reason) {
    case 'permission_unavailable':
      return 'Permission no longer held for this account';
    case 'blotter_view_missing':
      return 'Saved Blotter view no longer exists';
    case 'page_unavailable':
      return 'Page is not available in this installation';
    default:
      return 'Unavailable under current workspace access';
  }
}

export function activePerspective(catalog: PerspectiveCatalog): ActivePerspective {
  const allPreset = catalog.presets.find(p => p.code === 'all') ?? catalog.presets[0];
  if (catalog.selection.selectedKind === 'personal' && catalog.selection.perspectiveId) {
    const found = catalog.perspectives.find(p => p.id === catalog.selection.perspectiveId);
    if (found) {
      const count = found.unavailableEntries.length;
      return {
        kind: 'personal',
        id: found.id,
        version: found.version,
        name: found.definition.name,
        schedulingDesk: found.definition.schedulingDesk,
        landing: found.definition.landing,
        groups: found.definition.sidebar.groups,
        unavailableEntries: found.unavailableEntries,
        unavailableNotice: count > 0
          ? `${count === 1 ? '1 entry is' : `${count} entries are`} unavailable — open Edit for details.`
          : null,
      };
    }
  }
  if (catalog.selection.selectedKind === 'preset' && catalog.selection.presetCode) {
    const preset = catalog.presets.find(p => p.code === catalog.selection.presetCode);
    if (preset) {
      return {
        kind: 'preset',
        code: preset.code,
        name: preset.name,
        schedulingDesk: preset.schedulingDesk,
        landing: preset.landing,
        groups: preset.sidebar.groups,
        unavailableEntries: [],
        unavailableNotice: null,
      };
    }
  }
  return {
    kind: 'preset',
    code: allPreset?.code ?? 'all',
    name: allPreset?.name ?? 'All',
    schedulingDesk: null,
    landing: null,
    groups: allPreset?.sidebar.groups ?? [],
    unavailableEntries: [],
    unavailableNotice: catalog.selectionUnavailable === 'preset_unavailable'
      ? 'Your saved perspective preset is no longer available under your current permissions. Showing All.'
      : null,
  };
}

export function visibleGroupsForPerspective(active: ActivePerspective, catalog: PerspectiveCatalog): VisibleSidebarGroup[] {
  const pagesById = new Map(catalog.pages.map(p => [p.id, p]));
  const blotterViews = new Set(catalog.blotterViews);
  const unavailablePages = new Set(active.unavailableEntries.filter(u => u.kind === 'page' && u.id).map(u => u.id!));
  const unavailableViews = new Set(active.unavailableEntries.filter(u => u.kind === 'blotter_view' && u.name).map(u => u.name!));
  const canBlotter = pagesById.has('futures');
  const groups: VisibleSidebarGroup[] = [];
  for (const group of active.groups) {
    const entries: VisibleSidebarEntry[] = [];
    for (const entry of group.entries) {
      if (entry.kind === 'page') {
        if (unavailablePages.has(entry.id)) continue;
        const page = pagesById.get(entry.id);
        if (!page) continue;
        entries.push({kind: 'page', id: page.id, label: pageLabelForDesk(page.id, page.label, active.schedulingDesk)});
      } else if (entry.kind === 'blotter_view' && canBlotter && blotterViews.has(entry.name) && !unavailableViews.has(entry.name)) {
        entries.push({kind: 'blotter_view', name: entry.name, label: entry.name});
      }
    }
    if (entries.length) groups.push({label: group.label, entries});
  }
  return groups;
}

export function firstAvailableLanding(active: ActivePerspective, catalog: PerspectiveCatalog): PerspectiveLanding | null {
  const groups = visibleGroupsForPerspective(active, catalog);
  const allEntries = groups.flatMap(g => g.entries);
  if (!allEntries.length) return null;
  const landing = active.landing;
  if (landing) {
    if (landing.kind === 'page' && allEntries.some(e => e.kind === 'page' && e.id === landing.target)) {
      return landing;
    }
    if (landing.kind === 'blotter_view' && allEntries.some(e => e.kind === 'blotter_view' && e.name === landing.name)) {
      return landing;
    }
  }
  const first = allEntries[0];
  return first.kind === 'page' ? {kind: 'page', target: first.id} : {kind: 'blotter_view', name: first.name};
}

export function reconcileLanding(current: PerspectiveLanding | null, groups: PerspectiveGroup[]): PerspectiveLanding | null {
  const entries = groups.flatMap(g => g.entries);
  if (!entries.length) return null;
  if (current) {
    if (current.kind === 'page' && entries.some(e => e.kind === 'page' && e.id === current.target)) return current;
    if (current.kind === 'blotter_view' && entries.some(e => e.kind === 'blotter_view' && e.name === current.name)) return current;
  }
  const first = entries[0];
  return first.kind === 'page' ? {kind: 'page', target: first.id} : {kind: 'blotter_view', name: first.name};
}

export function uniqueCopyName(baseName: string, existingNames: readonly string[], maxLength = 60): string {
  const taken = new Set(existingNames.map(n => n.trim().toLowerCase()));
  const base = `${baseName} (custom)`.slice(0, maxLength).trim();
  if (!taken.has(base.toLowerCase())) return base;
  for (let i = 2; i <= 99; i++) {
    const suffix = ` (custom ${i})`;
    const candidate = `${baseName.slice(0, Math.max(1, maxLength - suffix.length)).trim()}${suffix}`;
    if (!taken.has(candidate.toLowerCase())) return candidate;
  }
  return `Custom perspective ${Date.now()}`.slice(0, maxLength);
}

export function clonePresetToDraft(preset: PerspectivePreset, existingNames: readonly string[]): PerspectiveDefinition {
  const groups: PerspectiveGroup[] = preset.sidebar.groups.slice(0, 8).map(g => ({
    label: g.label,
    entries: g.entries.slice(0, 16).map(e => (e.kind === 'page' ? {kind: 'page', id: e.id} : {kind: 'blotter_view', name: e.name})),
  }));
  const landing = reconcileLanding(preset.landing, groups) ?? {kind: 'page', target: groups[0]?.entries[0]?.kind === 'page' ? groups[0].entries[0].id : 'jobs'};
  return {
    version: 1,
    name: uniqueCopyName(preset.name, existingNames),
    basePreset: preset.code,
    schedulingDesk: preset.schedulingDesk,
    landing,
    sidebar: {groups},
  };
}
