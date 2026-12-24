// Return an empty run ID only when a fresh build is needed.
module.exports = async function selectBuild(actions, repo, sha, delay = ms => new Promise(resolve => setTimeout(resolve, ms))) {
  for (let attempt = 0; attempt <= 30; attempt++) {
    const { data } = await actions.listWorkflowRuns({
      ...repo, workflow_id: 'ci.yml', head_sha: sha, event: 'push', branch: 'main'
    })
    const run = data.workflow_runs.find(r =>
      r.path === '.github/workflows/ci.yml' && r.event === 'push' &&
      r.head_branch === 'main' && r.head_sha === sha)
    if (!run) {
      if (attempt >= 2) return '' // Allow main and tag pushes to arrive together.
    } else if (run.status === 'completed') {
      if (run.conclusion === 'cancelled') return ''
      if (run.conclusion !== 'success') throw new Error(`CI run ${run.id} ended with ${run.conclusion}`)
      const result = await actions.listWorkflowRunArtifacts({ ...repo, run_id: run.id })
      return result.data.artifacts.some(a => !a.expired && a.name === 'PalServerManager-win-x64')
        ? String(run.id) : ''
    }
    if (attempt < 30) await delay(15000)
  }
  throw new Error('CI still pending after 7.5 minutes. Retry Release when CI finishes.')
}
