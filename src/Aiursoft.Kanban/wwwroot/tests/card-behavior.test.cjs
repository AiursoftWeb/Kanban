const { test, after } = require('node:test');
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { mkdtempSync, readFileSync, rmSync } = require('node:fs');
const { tmpdir } = require('node:os');
const path = require('node:path');

// Compile the real pure modules; no browser or additional test dependency required.
const output = mkdtempSync(path.join(tmpdir(), 'kanban-card-tests-'));
after(() => rmSync(output, { recursive: true }));
execFileSync(process.execPath, [require.resolve('typescript/bin/tsc'),
  'src/kanban-board/grouping.ts', 'src/kanban-board/card-dates.ts', 'src/kanban-board/filter-state.ts', 'src/gantt-chart/types.ts',
  '--outDir', output, '--rootDir', 'src', '--module', 'commonjs', '--moduleResolution', 'node',
  '--target', 'ES2020', '--strict', '--skipLibCheck',
], { cwd: path.resolve(__dirname, '..'), stdio: 'pipe' });
const { resolveDefaultCardDates, resolveCardDateRows } = require(path.join(output, 'kanban-board/card-dates.js'));
const {
  matchesCardFilters,
  filterBoardData,
  parseAssigneeIdsFromSearch,
  parseStatusesFromSearch,
  parseCategoryIdsFromSearch,
  buildCardDetailUrl,
  updateSearchWithAssignees,
  updateHrefWithAssignees,
  updateSearchWithFilters,
  updateHrefWithFilters,
} = require(path.join(output, 'kanban-board/filter-state.js'));
const { resolveItemDates, parseDate } = require(path.join(output, 'gantt-chart/types.js'));
const cardDetailSource = readFileSync(path.resolve(__dirname, '../src/card-detail-page/index.ts'), 'utf8');
const cardDetailView = readFileSync(path.resolve(__dirname, '../../Views/Cards/Detail.cshtml'), 'utf8');
const planned = { plannedStartDate: '2026-08-01', dueDate: '2026-08-10' };
const actual = { actualStartDate: '2026-08-03T09:00:00Z', actualEndDate: '2026-08-09T12:00:00Z' };

test('all schedule fields auto-save without an actual-times save button', () => {
  assert.doesNotMatch(cardDetailView, /id="saveActualTimes"/);
  assert.match(cardDetailView, /Changes save automatically\./);
  assert.match(cardDetailSource, /input\.addEventListener\('change'/);
  assert.match(cardDetailSource, /saveActualTimes\(\)\.catch/);
  assert.ok(cardDetailSource.includes(
    'updatePriority(parseInt(badge.dataset.priority, 10)).then(() => showSavedToast())'));
  assert.match(cardDetailSource, /plannedStartInput\?\.addEventListener\('change',[\s\S]{0,200}saveCardDetails\(\)\.then\(\(\) => showSavedToast\(\)\)/);
});

for (const [name, card, source, start, end] of [
  ['complete actual dates take priority', { ...planned, ...actual }, 'actual', actual.actualStartDate, actual.actualEndDate],
  ['incomplete actual dates fall back to complete planned dates', { ...planned, actualStartDate: actual.actualStartDate }, 'planned', planned.plannedStartDate, planned.dueDate],
  ['planned dates work without actual dates', planned, 'planned', planned.plannedStartDate, planned.dueDate],
]) {
  test(name, () => {
    assert.deepEqual(resolveDefaultCardDates(card), { source, start, end });
    assert.deepEqual(resolveItemDates(card, 'default'), [parseDate(start), parseDate(end)]);
  });
}

test('incomplete pairs never combine actual start with planned end', () => {
  const card = { actualStartDate: actual.actualStartDate, dueDate: planned.dueDate };
  assert.deepEqual(resolveDefaultCardDates(card), { source: 'actual', start: actual.actualStartDate, end: undefined });
  assert.equal(resolveItemDates(card, 'default'), null);
  assert.deepEqual(resolveDefaultCardDates({ dueDate: planned.dueDate }), { source: 'planned', start: undefined, end: planned.dueDate });
});

test('card date modes show default, planned, actual, and two-row all values', () => {
  const card = { ...planned, ...actual };
  assert.deepEqual(resolveCardDateRows(card, 'default'), [{ source: 'actual', start: actual.actualStartDate, end: actual.actualEndDate }]);
  assert.deepEqual(resolveCardDateRows(card, 'planned'), [{ source: 'planned', start: planned.plannedStartDate, end: planned.dueDate }]);
  assert.deepEqual(resolveCardDateRows(card, 'actual'), [{ source: 'actual', start: actual.actualStartDate, end: actual.actualEndDate }]);
  assert.deepEqual(resolveCardDateRows(card, 'all'), [
    { source: 'planned', start: planned.plannedStartDate, end: planned.dueDate },
    { source: 'actual', start: actual.actualStartDate, end: actual.actualEndDate },
  ]);
});

test('missing or invalid dates remain missing and do not produce fake ranges', () => {
  assert.deepEqual(resolveDefaultCardDates({}), { source: 'planned', start: undefined, end: undefined });
  assert.equal(resolveItemDates({ actualStartDate: 'invalid', actualEndDate: actual.actualEndDate }, 'default'), null);
  assert.equal(resolveDefaultCardDates({ ...planned, actualStartDate: 'invalid', actualEndDate: actual.actualEndDate }).source, 'planned');
});

test('date-only plans keep the same calendar day in western and eastern timezones', () => {
  const previous = process.env.TZ;
  try {
    for (const zone of ['America/Los_Angeles', 'Asia/Shanghai']) {
      process.env.TZ = zone;
      const date = parseDate('2026-08-01');
      assert.deepEqual([date.getFullYear(), date.getMonth(), date.getDate()], [2026, 7, 1]);
      assert.equal(parseDate('2026-08-01T09:00:00').toISOString(), '2026-08-01T09:00:00.000Z');
    }
  } finally {
    if (previous === undefined) delete process.env.TZ; else process.env.TZ = previous;
  }
});

const first = { id: 1, title: 'Client REVIEW', description: 'Contract milestone', priority: 'High', assignee: { userId: 'alice', displayName: 'Alice' }, ...planned };
const second = { id: 2, title: 'Draft', description: 'Client review preparation', priority: 'Low', assignee: { userId: 'bob', displayName: 'Bob' } };
const empty = { searchText: '', priorities: [], assigneeIds: [], statuses: [], categoryIds: [] };

test('search matches title or description, ignoring case and surrounding whitespace', () => {
  for (const card of [first, second]) assert.equal(matchesCardFilters(card, { ...empty, searchText: '  CLIENT review  ' }), true);
  assert.equal(matchesCardFilters(first, { ...empty, searchText: 'missing' }), false);
});

test('filter dimensions intersect and choices within a dimension are alternatives', () => {
  const state = { searchText: 'review', priorities: ['High', 'Medium'], assigneeIds: ['alice', 'bob'] };
  assert.equal(matchesCardFilters(first, state), true);
  assert.equal(matchesCardFilters(second, state), false);
  assert.equal(matchesCardFilters(first, { ...state, assigneeIds: ['bob'] }), false);
  assert.equal(matchesCardFilters({ ...first, assignee: undefined }, state), false);
});

test('Gantt filtering also includes undated matches, is reversible, and leaves source data untouched', () => {
  const data = { id: 1, columns: [{ id: 1, cards: [first, second] }] };
  assert.deepEqual(filterBoardData(data, { ...empty, assigneeIds: ['bob'] }).columns[0].cards, [second]);
  assert.deepEqual(filterBoardData(data, { ...empty, searchText: 'no match' }).columns[0].cards, []);
  assert.deepEqual(filterBoardData(data, empty).columns[0].cards, [first, second]);
  assert.equal(data.columns[0].cards.length, 2);
});

const statusBoard = {
  id: 1,
  columns: ['NotStarted', 'InProgress', 'Completed'].map((status, index) => ({
    id: index + 1, status,
    cards: [{ ...first, id: index * 2 + 1 }, { ...second, id: index * 2 + 2 }],
  })),
};
const visibleIds = data => data.columns.flatMap(column => column.cards.map(card => card.id));

for (const [status, ids] of [
  ['NotStarted', [1, 2]], ['InProgress', [3, 4]], ['Completed', [5, 6]],
]) {
  test(`Gantt status filter selects ${status} using column status, including undated cards`, () => {
    assert.deepEqual(visibleIds(filterBoardData(statusBoard, { ...empty, statuses: [status] })), ids);
  });
}

test('multiple statuses combine as alternatives and intersect with the other filters', () => {
  const statuses = ['NotStarted', 'Completed'];
  assert.deepEqual(visibleIds(filterBoardData(statusBoard, { ...empty, statuses })), [1, 2, 5, 6]);
  const state = { ...empty, statuses, searchText: 'review', priorities: ['High'], assigneeIds: ['alice'] };
  assert.deepEqual(visibleIds(filterBoardData(statusBoard, state)), [1, 5]);
  assert.deepEqual(visibleIds(filterBoardData(statusBoard, { ...state, assigneeIds: ['bob'] })), []);
  assert.deepEqual(visibleIds(filterBoardData(statusBoard, empty)), [1, 2, 3, 4, 5, 6]);
  assert.deepEqual(visibleIds(statusBoard), [1, 2, 3, 4, 5, 6]);
});

const { groupColumns, dotClass } = require(path.join(output, 'kanban-board/grouping.js'));
test('category projection preserves each card and its status data without mutating the board', () => {
  const data = { categories: [{ id: 10, name: 'Default', order: 0 }, { id: 11, name: 'Design', order: 1 }], columns: [
    { id: 1, name: 'Todo', status: 'NotStarted', cards: [{ id: 1, categoryId: 11, categoryOrder: 3 }] },
    { id: 2, name: 'Done', status: 'Completed', cards: [{ id: 2, categoryId: 11, categoryOrder: 0 }, { id: 3, categoryId: 10, categoryOrder: 0 }] },
  ] };
  const before = JSON.stringify(data);
  const groups = groupColumns(data, 'category');
  assert.deepEqual(groups.map(c => c.cards.map(k => k.id)), [[3], [2, 1]]);
  assert.equal(groups[1].cards[0], data.columns[1].cards[0]);
  assert.equal(JSON.stringify(data), before);
  assert.equal(groupColumns(data, 'status'), data.columns);
  assert.equal(groups[1].dotClass, dotClass(11));
  assert.equal(groupColumns({ ...data, categories: [...data.categories].reverse() }, 'category')[1].dotClass, dotClass(11));
});

test('assignee filter querystring parses single, multi, and deduplicated user IDs', () => {
  assert.deepEqual(parseAssigneeIdsFromSearch('?boardId=2&groupBy=status'), []);
  assert.deepEqual(parseAssigneeIdsFromSearch('?boardId=2&assignees=user-a'), ['user-a']);
  assert.deepEqual(
    parseAssigneeIdsFromSearch('?boardId=2&assignees=user-a,user-b,user-a,%20&assignee=user-c'),
    ['user-a', 'user-b', 'user-c'],
  );
});

test('card detail URL and board links preserve active assignee filters', () => {
  assert.equal(
    buildCardDetailUrl(2194, 2, 'status', []),
    '/Cards/2194?returnBoardId=2&returnGroupBy=status',
  );
  assert.equal(
    buildCardDetailUrl(2194, 2, 'category', ['user-a', 'user-b', 'user-a']),
    '/Cards/2194?returnBoardId=2&returnGroupBy=category&returnAssignees=user-a%2Cuser-b',
  );
  assert.equal(
    updateSearchWithAssignees('?boardId=2&groupBy=status', ['user-a', 'user-b']),
    '?boardId=2&groupBy=status&assignees=user-a%2Cuser-b',
  );
  assert.equal(
    updateSearchWithAssignees('?boardId=2&assignees=user-a&assignee=legacy', []),
    '?boardId=2',
  );
  assert.equal(
    updateHrefWithAssignees('/Kanban?boardId=2&groupBy=category', ['user-a']),
    '/Kanban?boardId=2&groupBy=category&assignees=user-a',
  );
  assert.equal(
    updateHrefWithAssignees('/Kanban?boardId=2&groupBy=status&assignees=user-a#top', []),
    '/Kanban?boardId=2&groupBy=status#top',
  );
});

test('status filter querystring parses, canonicalizes, deduplicates, and drops invalid values', () => {
  assert.deepEqual(parseStatusesFromSearch('?boardId=2&groupBy=category'), []);
  assert.deepEqual(parseStatusesFromSearch('?boardId=2&statuses=NotStarted'), ['NotStarted']);
  assert.deepEqual(
    parseStatusesFromSearch('?boardId=2&statuses=notstarted,InProgress,NotStarted,Invalid,99,%20&status=completed'),
    ['NotStarted', 'InProgress', 'Completed'],
  );
});

test('card detail URL and board links preserve active status filters only in category view', () => {
  assert.equal(
    buildCardDetailUrl(2194, 2, 'category', ['user-a'], ['NotStarted', 'InProgress', 'NotStarted']),
    '/Cards/2194?returnBoardId=2&returnGroupBy=category&returnAssignees=user-a&returnStatuses=NotStarted%2CInProgress',
  );
  assert.equal(
    buildCardDetailUrl(2194, 2, 'category', [], ['Completed']),
    '/Cards/2194?returnBoardId=2&returnGroupBy=category&returnStatuses=Completed',
  );
  assert.equal(
    buildCardDetailUrl(2194, 2, 'status', ['user-a'], ['NotStarted', 'InProgress']),
    '/Cards/2194?returnBoardId=2&returnGroupBy=status&returnAssignees=user-a',
  );
  assert.equal(
    updateSearchWithFilters('?boardId=2&groupBy=category', ['user-a'], ['NotStarted', 'InProgress']),
    '?boardId=2&groupBy=category&assignees=user-a&statuses=NotStarted%2CInProgress',
  );
  assert.equal(
    updateSearchWithFilters('?boardId=2&groupBy=category&statuses=Completed&status=NotStarted', [], []),
    '?boardId=2&groupBy=category',
  );
  assert.equal(
    updateHrefWithFilters('/Kanban?boardId=2&groupBy=category#top', ['user-a'], ['InProgress']),
    '/Kanban?boardId=2&groupBy=category&assignees=user-a&statuses=InProgress#top',
  );
  assert.equal(
    updateHrefWithFilters('/Kanban?boardId=2&groupBy=status&statuses=InProgress#top', ['user-a'], []),
    '/Kanban?boardId=2&groupBy=status&assignees=user-a#top',
  );
});

test('category filter querystring parses positive integers, deduplicates, and filters cards symmetrically', () => {
  assert.deepEqual(parseCategoryIdsFromSearch('?boardId=2&groupBy=status'), []);
  assert.deepEqual(
    parseCategoryIdsFromSearch('?boardId=2&categories=10,20,10,0,-3,abc,%20&category=30'),
    [10, 20, 30],
  );
  const categorizedBoard = {
    id: 1,
    columns: [{
      id: 1,
      status: 'NotStarted',
      cards: [
        { ...first, id: 1, categoryId: 10 },
        { ...second, id: 2, categoryId: 20 },
        { ...first, id: 3, categoryId: 30 },
      ],
    }],
  };
  assert.deepEqual(visibleIds(filterBoardData(categorizedBoard, { ...empty, categoryIds: [10, 30] })), [1, 3]);
  assert.deepEqual(visibleIds(filterBoardData(categorizedBoard, empty)), [1, 2, 3]);

  assert.equal(
    buildCardDetailUrl(2194, 2, 'status', ['user-a'], ['NotStarted'], [10, 20, 10]),
    '/Cards/2194?returnBoardId=2&returnGroupBy=status&returnAssignees=user-a&returnCategories=10%2C20',
  );
  assert.equal(
    buildCardDetailUrl(2194, 2, 'category', [], ['InProgress'], [10, 20]),
    '/Cards/2194?returnBoardId=2&returnGroupBy=category&returnStatuses=InProgress',
  );
  assert.equal(
    updateSearchWithFilters('?boardId=2&groupBy=status', ['user-a'], [], [10, 20]),
    '?boardId=2&groupBy=status&assignees=user-a&categories=10%2C20',
  );
  assert.equal(
    updateHrefWithFilters('/Kanban?boardId=2&groupBy=category&categories=10#top', [], ['InProgress'], []),
    '/Kanban?boardId=2&groupBy=category&statuses=InProgress#top',
  );
});
