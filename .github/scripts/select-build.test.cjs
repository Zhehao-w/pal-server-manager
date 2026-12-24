const test = require('node:test')
const assert = require('node:assert/strict')
const select = require('./select-build.cjs')

const run = { id: 42, path: '.github/workflows/ci.yml', event: 'push', head_branch: 'main',
  head_sha: 'abc', status: 'completed', conclusion: 'success' }
const artifact = { name: 'PalServerManager-win-x64', expired: false }
function simulate(runs, asset = artifact) {
  return select({
    listWorkflowRuns: () => ({ data: { workflow_runs: runs.length > 1 ? runs.shift() : runs[0] } }),
    listWorkflowRunArtifacts: ({ run_id }) => {
      assert.equal(run_id, run.id)
      return { data: { artifacts: [asset] } }
    }
  }, {}, 'abc', async () => {})
}

test('wait for the matching main build', async () => {
  assert.equal(await simulate([[], [{ ...run, status: 'queued' }], [run]]), '42')
})
test('rebuild when no usable artifact exists', async () => {
  for (const mismatch of [{ event: 'pull_request' }, { head_sha: 'old' }, { head_branch: 'dev' },
    { path: 'other.yml' }, { conclusion: 'cancelled' }])
    assert.equal(await simulate([[{ ...run, ...mismatch }]]), '')
  assert.equal(await simulate([[run]], { ...artifact, expired: true }), '')
  assert.equal(await simulate([[run]], { ...artifact, name: 'other' }), '')
})
test('never bypass a failed or pending CI', async () => {
  await assert.rejects(simulate([[{ ...run, conclusion: 'failure' }]]), /failure/)
  await assert.rejects(simulate([[{ ...run, status: 'in_progress' }]]), /pending/)
})
