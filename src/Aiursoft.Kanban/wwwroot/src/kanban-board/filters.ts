// ============================================================
// filters.ts — Client-side card filtering
// ============================================================

import type { BoardData, ColumnStatus, FilterState, Priority } from './types';
import { COLUMN_STATUS_VALUES, PRIORITY_VALUES } from './types';
import { filterBoardData, matchesCardFilters } from './filter-state';
import { dotClass } from './grouping';

export interface FilterInstance {
  /** Get current filter state */
  getState(): FilterState;
  /** Programmatically set filter state and apply */
  setState(state: Partial<FilterState>): void;
  /** Re-run filter on current DOM (call after data refresh) */
  apply(): void;
  /** Destroy filter UI */
  destroy(): void;
}

function createFilterOption(
  filterType: 'assignee' | 'category',
  value: string,
  label: string,
  selected: boolean,
  dotColorClass?: string,
): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'filter-option';
  button.setAttribute('data-filter-type', filterType);
  button.setAttribute('data-filter-value', value);
  button.setAttribute('aria-pressed', String(selected));
  button.classList.toggle('active', selected);

  const main = document.createElement('span');
  main.className = 'filter-option-main';
  if (dotColorClass) {
    const dot = document.createElement('span');
    dot.className = `filter-option-dot ${dotColorClass}`;
    dot.setAttribute('aria-hidden', 'true');
    main.appendChild(dot);
  }
  const text = document.createElement('span');
  text.className = 'filter-option-label';
  text.textContent = label;
  main.appendChild(text);

  const check = document.createElement('span');
  check.className = 'filter-option-check';
  check.setAttribute('aria-hidden', 'true');

  button.append(main, check);
  return button;
}

/**
 * Initialize the client-side filter bar.
 * Reads existing filter bar HTML (already rendered by Razor) and wires up events.
 * Filter state is kept in closure, never on DOM.
 */
export function initFilters(
  container: HTMLElement | null,
  data: BoardData,
  onFilterChange?: (state: FilterState) => void,
): FilterInstance {
  const listeners = new AbortController();
  const state: FilterState = {
    searchText: '',
    priorities: [],
    assigneeIds: [],
    statuses: [],
    categoryIds: [],
  };

  const searchInput = document.getElementById('kanbanFilterSearch') as HTMLInputElement | null;
  const filterBar = document.getElementById('kanbanFilterBar');
  const filterEmpty = document.getElementById('kanbanFilterEmpty');

  const categoryGroup = document.getElementById('categoryFilterGroup');
  function populateCategoryFilterOptions(): void {
    if (!categoryGroup) return;

    const menu = categoryGroup.querySelector<HTMLElement>('.filter-dropdown-menu') ?? categoryGroup;
    const categories = [...(data.categories ?? [])].sort((a, b) => a.order - b.order || a.id - b.id);
    const validIds = new Set(categories.map(c => c.id));
    const selected = new Set(state.categoryIds);

    menu.querySelectorAll('[data-filter-type="category"]').forEach(el => el.remove());
    categories.forEach(category => {
      menu.appendChild(
        createFilterOption('category', String(category.id), category.name, selected.has(category.id), dotClass(category.id)),
      );
    });

    categoryGroup.classList.toggle('d-none', categories.length <= 1);
    state.categoryIds = state.categoryIds.filter(id => validIds.has(id));
  }
  populateCategoryFilterOptions();

  const assigneeGroup = document.getElementById('assigneeFilterGroup');
  function populateAssigneeFilterOptions(): void {
    if (!assigneeGroup) return;

    const menu = assigneeGroup.querySelector<HTMLElement>('.filter-dropdown-menu') ?? assigneeGroup;
    const selected = new Set(state.assigneeIds);
    const assigneeMap = new Map<string, { id: string; name: string }>();

    container?.querySelectorAll<HTMLElement>('.kanban-card').forEach(card => {
      const id = card.getAttribute('data-assigned-user-id') ?? '';
      const name = card.getAttribute('data-assigned-user-name') ?? '';
      const initial = card.getAttribute('data-assigned-user-initial') ?? '';
      if (!id || assigneeMap.has(id)) return;

      assigneeMap.set(id, {
        id,
        name: name || initial || id,
      });
    });

    if (!container) {
      for (const column of data.columns) {
        for (const card of column.cards) {
          if (card.assignee) {
            assigneeMap.set(card.assignee.userId, {
              id: card.assignee.userId,
              name: card.assignee.displayName,
            });
          }
        }
      }
    }

    menu.querySelectorAll('[data-filter-type="assignee"]').forEach(el => el.remove());
    assigneeMap.forEach(user => {
      menu.appendChild(createFilterOption('assignee', user.id, user.name, selected.has(user.id)));
    });

    assigneeGroup.classList.toggle('d-none', assigneeMap.size === 0);
    state.assigneeIds = state.assigneeIds.filter(id => assigneeMap.has(id));
  }
  populateAssigneeFilterOptions();

  function updateDropdownSummaries(): void {
    filterBar?.querySelectorAll<HTMLElement>('.kanban-filter-dropdown').forEach(dropdown => {
      const button = dropdown.querySelector<HTMLButtonElement>('.filter-dropdown-btn');
      const textEl = dropdown.querySelector<HTMLElement>('.filter-dropdown-text');
      const badgeEl = dropdown.querySelector<HTMLElement>('.filter-count-badge');
      if (!button || !textEl) return;

      const baseLabel = button.dataset.baseLabel ?? textEl.textContent?.trim() ?? '';
      const activeOptions = Array.from(dropdown.querySelectorAll<HTMLElement>('[data-filter-type].active'));
      const activeLabels = activeOptions
        .map(option => option.querySelector<HTMLElement>('.filter-option-label')?.textContent?.trim()
          ?? option.textContent?.trim() ?? '')
        .filter(Boolean);

      if (activeOptions.length === 0) {
        textEl.textContent = baseLabel;
        badgeEl?.classList.add('d-none');
        button.classList.remove('has-selection');
        button.removeAttribute('title');
      } else if (activeOptions.length === 1) {
        const summary = `${baseLabel}: ${activeLabels[0] ?? ''}`;
        textEl.textContent = summary;
        badgeEl?.classList.add('d-none');
        button.classList.add('has-selection');
        button.title = summary;
      } else {
        textEl.textContent = baseLabel;
        if (badgeEl) {
          badgeEl.textContent = String(activeOptions.length);
          badgeEl.classList.remove('d-none');
        }
        button.classList.add('has-selection');
        button.title = `${baseLabel}: ${activeLabels.join(', ')}`;
      }
    });
  }

  // ---- Filter logic ----
  function cardMatches(cardEl: HTMLElement): boolean {
    const title = (cardEl.getAttribute('data-title') ?? '').toLowerCase();
    const description = (cardEl.getAttribute('data-description') ?? '').toLowerCase();
    const priorityStr = cardEl.getAttribute('data-priority') ?? '4';
    const priority: Priority = PRIORITY_VALUES[parseInt(priorityStr, 10)] ?? 'None';
    const assigneeId = cardEl.getAttribute('data-assigned-user-id') ?? '';
    const categoryIdAttr = cardEl.getAttribute('data-category-id');
    const categoryId = categoryIdAttr ? parseInt(categoryIdAttr, 10) : undefined;

    const statusValue = container?.dataset.grouping === 'category'
      ? cardEl.dataset.statusValue
      : cardEl.closest<HTMLElement>('.kanban-column')?.dataset.columnStatus;
    const status = statusValue === undefined ? undefined : COLUMN_STATUS_VALUES[Number(statusValue)];
    if (state.statuses.length && (!status || !state.statuses.includes(status))) return false;

    return matchesCardFilters({
      title,
      description,
      priority,
      categoryId: Number.isNaN(categoryId) ? undefined : categoryId,
      assignee: assigneeId ? { userId: assigneeId, displayName: '' } : undefined,
    }, state);
  }

  function apply(): void {
    const hasFilters = !!(
      state.searchText
      || state.priorities.length
      || state.assigneeIds.length
      || state.statuses.length
      || state.categoryIds.length
    );
    document.getElementById('filterClearAll')?.classList.toggle('hidden', !hasFilters);

    filterBar?.querySelectorAll<HTMLElement>('[data-filter-type]').forEach(option => {
      const value = option.dataset.filterValue ?? '';
      let active = false;
      if (option.dataset.filterType === 'priority') {
        active = state.priorities.includes(PRIORITY_VALUES[Number(value)]);
      } else if (option.dataset.filterType === 'status') {
        active = state.statuses.includes(value as ColumnStatus);
      } else if (option.dataset.filterType === 'category') {
        active = state.categoryIds.includes(Number(value));
      } else if (option.dataset.filterType === 'assignee') {
        active = state.assigneeIds.includes(value);
      }
      option.classList.toggle('active', active);
      option.setAttribute('aria-pressed', String(active));
    });

    updateDropdownSummaries();

    if (!container) {
      onFilterChange?.(state);
      return;
    }

    const allCards = container.querySelectorAll<HTMLElement>('.kanban-card');
    let visibleCount = 0;

    allCards.forEach(card => {
      const match = cardMatches(card);
      if (match) {
        card.style.display = '';
        visibleCount++;
      } else {
        card.style.display = 'none';
      }
    });

    // Show/hide empty state
    if (filterEmpty) {
      filterEmpty.style.display = visibleCount === 0 ? '' : 'none';
    }

    // Update column empty placeholders
    container.querySelectorAll<HTMLElement>('.kanban-column').forEach(col => {
      const cardsContainer = col.querySelector<HTMLElement>('.column-cards');
      if (!cardsContainer) return;

      const allColCards = cardsContainer.querySelectorAll<HTMLElement>('.kanban-card');
      let actualVisible = 0;
      allColCards.forEach(c => {
        if (c.style.display !== 'none') actualVisible++;
      });

      const placeholder = cardsContainer.querySelector('.column-empty-placeholder');
      if (actualVisible === 0 && !placeholder) {
        const empty = document.createElement('div');
        empty.className = 'column-empty-placeholder';
        empty.textContent = getFilterEmptyText();
        cardsContainer.appendChild(empty);
      } else if (actualVisible > 0 && placeholder) {
        placeholder.remove();
      }
    });

    onFilterChange?.(state);
  }

  // ---- Event bindings ----
  if (searchInput) {
    searchInput.addEventListener('input', () => {
      state.searchText = searchInput.value.trim();
      apply();
    }, { signal: listeners.signal });
  }

  // Filter options & clear button via delegation
  if (filterBar) {
    filterBar.addEventListener('click', e => {
      const target = (e.target as HTMLElement).closest<HTMLElement>('#filterClearAll, [data-filter-type]');
      if (!target) return;

      // Clear all filter
      if (target.id === 'filterClearAll') {
        state.priorities = [];
        state.assigneeIds = [];
        state.statuses = [];
        state.categoryIds = [];
        if (searchInput) {
          searchInput.value = '';
          state.searchText = '';
        }
        apply();
        return;
      }

      const filterType = target.getAttribute('data-filter-type');
      const filterValue = target.getAttribute('data-filter-value');

      if (filterType === 'priority' && filterValue) {
        const priority: Priority = PRIORITY_VALUES[parseInt(filterValue, 10)] ?? 'None';
        const idx = state.priorities.indexOf(priority);
        if (idx >= 0) state.priorities.splice(idx, 1);
        else state.priorities.push(priority);
      } else if (filterType === 'status' && filterValue
        && Object.values(COLUMN_STATUS_VALUES).includes(filterValue as ColumnStatus)) {
        const status = filterValue as ColumnStatus;
        const idx = state.statuses.indexOf(status);
        if (idx >= 0) state.statuses.splice(idx, 1);
        else state.statuses.push(status);
      } else if (filterType === 'category' && filterValue) {
        const categoryId = parseInt(filterValue, 10);
        if (!Number.isNaN(categoryId) && categoryId > 0) {
          const idx = state.categoryIds.indexOf(categoryId);
          if (idx >= 0) state.categoryIds.splice(idx, 1);
          else state.categoryIds.push(categoryId);
        }
      } else if (filterType === 'assignee' && filterValue) {
        const idx = state.assigneeIds.indexOf(filterValue);
        if (idx >= 0) state.assigneeIds.splice(idx, 1);
        else state.assigneeIds.push(filterValue);
      }

      apply();
    }, { signal: listeners.signal });
  }

  const handleExternalApply = () => {
    populateCategoryFilterOptions();
    populateAssigneeFilterOptions();
    apply();
  };
  document.addEventListener('kanban:filters-apply', handleExternalApply as EventListener);

  return {
    getState: () => ({
      ...state,
      priorities: [...state.priorities],
      assigneeIds: [...state.assigneeIds],
      statuses: [...state.statuses],
      categoryIds: [...state.categoryIds],
    }),
    setState(newState: Partial<FilterState>) {
      if (newState.searchText !== undefined) {
        state.searchText = newState.searchText;
        if (searchInput) searchInput.value = newState.searchText;
      }
      if (newState.priorities !== undefined) state.priorities = [...newState.priorities];
      if (newState.assigneeIds !== undefined) state.assigneeIds = [...newState.assigneeIds];
      if (newState.statuses !== undefined) state.statuses = [...newState.statuses];
      if (newState.categoryIds !== undefined) state.categoryIds = [...newState.categoryIds];
      apply();
    },
    apply,
    destroy() {
      listeners.abort();
      document.removeEventListener('kanban:filters-apply', handleExternalApply as EventListener);
    },
  };
}

function getFilterEmptyText(): string {
  const el = document.querySelector('#loc-data span[data-key="no-cards-match"]');
  return el?.textContent?.trim() ?? 'No cards match the current filters.';
}

/** The same controls and matching rules, applied before rendering a data-driven view. */
export function initDataFilters(data: BoardData, render: (filtered: BoardData) => void): FilterInstance {
  return initFilters(null, data, state => render(filterBoardData(data, state)));
}
