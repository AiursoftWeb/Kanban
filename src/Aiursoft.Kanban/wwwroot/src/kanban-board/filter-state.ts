import type { BoardData, CardSummary, ColumnStatus, FilterState } from './types';

const CANONICAL_STATUSES: Record<string, ColumnStatus> = {
  notstarted: 'NotStarted',
  inprogress: 'InProgress',
  completed: 'Completed',
};

export type FilterCard = Pick<CardSummary, 'title' | 'description' | 'priority' | 'assignee'>;

export function matchesCardFilters(card: FilterCard, state: FilterState): boolean {
  const query = state.searchText.trim().toLowerCase();
  return (!query || card.title.toLowerCase().includes(query) || (card.description ?? '').toLowerCase().includes(query))
    && (!state.priorities.length || state.priorities.includes(card.priority))
    && (!state.assigneeIds.length || state.assigneeIds.includes(card.assignee?.userId ?? ''));
}

export function filterBoardData(data: BoardData, state: FilterState): BoardData {
  return { ...data, columns: data.columns.map(column => ({
    ...column, cards: !state.statuses.length || state.statuses.includes(column.status)
      ? column.cards.filter(card => matchesCardFilters(card, state)) : [],
  })) };
}

export function normalizeAssigneeIds(assigneeIds: readonly string[]): string[] {
  const seen = new Set<string>();
  const normalized: string[] = [];
  for (const raw of assigneeIds) {
    const trimmed = raw.trim();
    if (!trimmed || seen.has(trimmed)) continue;
    seen.add(trimmed);
    normalized.push(trimmed);
  }
  return normalized;
}

export function parseAssigneeIdsFromSearch(search: string): string[] {
  const params = new URLSearchParams(search);
  const rawValues: string[] = [];
  for (const value of params.getAll('assignees')) {
    rawValues.push(...value.split(','));
  }
  for (const value of params.getAll('assignee')) {
    rawValues.push(...value.split(','));
  }
  return normalizeAssigneeIds(rawValues);
}

export function serializeAssigneeIds(assigneeIds: readonly string[]): string {
  return normalizeAssigneeIds(assigneeIds).join(',');
}

export function normalizeStatuses(statuses: readonly string[]): ColumnStatus[] {
  const seen = new Set<ColumnStatus>();
  const normalized: ColumnStatus[] = [];
  for (const raw of statuses) {
    const canonical = CANONICAL_STATUSES[raw.trim().toLowerCase()];
    if (!canonical || seen.has(canonical)) continue;
    seen.add(canonical);
    normalized.push(canonical);
  }
  return normalized;
}

export function parseStatusesFromSearch(search: string): ColumnStatus[] {
  const params = new URLSearchParams(search);
  const rawValues: string[] = [];
  for (const value of params.getAll('statuses')) {
    rawValues.push(...value.split(','));
  }
  for (const value of params.getAll('status')) {
    rawValues.push(...value.split(','));
  }
  return normalizeStatuses(rawValues);
}

export function serializeStatuses(statuses: readonly ColumnStatus[]): string {
  return normalizeStatuses(statuses).join(',');
}

export function buildCardDetailUrl(
  cardId: number,
  boardId: number,
  groupBy: 'status' | 'category',
  assigneeIds: readonly string[],
  statuses: readonly ColumnStatus[] = [],
): string {
  const params = new URLSearchParams({
    returnBoardId: String(boardId),
    returnGroupBy: groupBy,
  });
  const serializedAssignees = serializeAssigneeIds(assigneeIds);
  if (serializedAssignees) {
    params.set('returnAssignees', serializedAssignees);
  }
  if (groupBy === 'category') {
    const serializedStatuses = serializeStatuses(statuses);
    if (serializedStatuses) {
      params.set('returnStatuses', serializedStatuses);
    }
  }
  return `/Cards/${cardId}?${params.toString()}`;
}

export function updateSearchWithFilters(
  search: string,
  assigneeIds: readonly string[],
  statuses: readonly ColumnStatus[] = [],
): string {
  const params = new URLSearchParams(search);
  params.delete('assignee');
  const serializedAssignees = serializeAssigneeIds(assigneeIds);
  if (serializedAssignees) {
    params.set('assignees', serializedAssignees);
  } else {
    params.delete('assignees');
  }
  params.delete('status');
  const serializedStatuses = serializeStatuses(statuses);
  if (serializedStatuses) {
    params.set('statuses', serializedStatuses);
  } else {
    params.delete('statuses');
  }
  const query = params.toString();
  return query ? `?${query}` : '';
}

export function updateHrefWithFilters(
  href: string,
  assigneeIds: readonly string[],
  statuses: readonly ColumnStatus[] = [],
): string {
  const hashIndex = href.indexOf('#');
  const hash = hashIndex >= 0 ? href.slice(hashIndex) : '';
  const withoutHash = hashIndex >= 0 ? href.slice(0, hashIndex) : href;
  const queryIndex = withoutHash.indexOf('?');
  const path = queryIndex >= 0 ? withoutHash.slice(0, queryIndex) : withoutHash;
  const search = queryIndex >= 0 ? withoutHash.slice(queryIndex) : '';
  return `${path}${updateSearchWithFilters(search, assigneeIds, statuses)}${hash}`;
}

export function updateSearchWithAssignees(search: string, assigneeIds: readonly string[]): string {
  const params = new URLSearchParams(search);
  params.delete('assignee');
  const serialized = serializeAssigneeIds(assigneeIds);
  if (serialized) {
    params.set('assignees', serialized);
  } else {
    params.delete('assignees');
  }
  const query = params.toString();
  return query ? `?${query}` : '';
}

export function updateHrefWithAssignees(href: string, assigneeIds: readonly string[]): string {
  const hashIndex = href.indexOf('#');
  const hash = hashIndex >= 0 ? href.slice(hashIndex) : '';
  const withoutHash = hashIndex >= 0 ? href.slice(0, hashIndex) : href;
  const queryIndex = withoutHash.indexOf('?');
  const path = queryIndex >= 0 ? withoutHash.slice(0, queryIndex) : withoutHash;
  const search = queryIndex >= 0 ? withoutHash.slice(queryIndex) : '';
  return `${path}${updateSearchWithAssignees(search, assigneeIds)}${hash}`;
}
