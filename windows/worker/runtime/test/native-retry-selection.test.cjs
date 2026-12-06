const test = require('node:test');
const assert = require('node:assert/strict');
const { NativeRetrySelection, pageSize } = require('../native-retry-selection');

const failures = () => Array.from({ length: pageSize + 2 }, (_, index) => ({ id: String(2 * index), errorCode: 'PEER_ERROR' }));

test('a frozen retry selection accepts each bounded page once and commits in original playlist order', async () => {
  const rows = failures();
  const selection = new NativeRetrySelection(rows, new AbortController().signal);
  rows[0].errorCode = 'NOT_FOUND';
  assert.equal(selection.snapshot().failures[0].code, 'PEER_ERROR');
  assert.equal(selection.snapshot().failures.length, pageSize);
  assert.equal(selection.apply({ from: pageSize, indices: [] }), false, 'A later page cannot commit before the first.');
  assert.equal(selection.apply({ from: 0, indices: [2 * pageSize] }), false);
  assert.equal(selection.apply({ from: 0, indices: [4, 0] }), false);
  assert.equal(selection.apply({ from: 0, indices: [4, 4] }), false);
  assert.equal(selection.apply({ from: 0, indices: [0, 4] }), true);
  assert.equal(selection.apply({ from: 0, indices: [0, 4] }), false, 'A lost response cannot replay the claim.');
  assert.equal(selection.apply({ from: 0, indices: [2] }), false, 'A changed replay also cannot replace the claim.');

  const { from, failures: remaining } = selection.snapshot();
  assert.equal(from, pageSize);
  assert.deepEqual(remaining.map(failure => failure.index), [2 * pageSize, 2 * (pageSize + 1)]);
  assert.equal(selection.apply({ from, indices: [remaining[1].index] }), true);
  assert.deepEqual((await selection.result).map(row => row.id), ['0', '4', String(2 * (pageSize + 1))]);
  assert.equal(selection.apply({ from, indices: [remaining[1].index] }), false);
});

test('cancellation during paging discards the earlier claims without releasing retry rows', async () => {
  const controller = new AbortController();
  const selection = new NativeRetrySelection(failures(), controller.signal);
  assert.equal(selection.apply({ from: 0, indices: [0] }), true);
  controller.abort();
  assert.deepEqual(await selection.result, []);
  assert.equal(selection.apply({ from: pageSize, indices: [2 * pageSize] }), false);
});
