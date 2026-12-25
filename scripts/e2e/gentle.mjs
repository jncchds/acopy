// End-to-end check of stopping, pacing and verifying, against the same stack as e2e.mjs (run that one first or not):
//  1. a cancelled dump is stopped inside the database container, also when ACopy is stopped or killed meanwhile
//  2. the speed limit holds, and progress is reported while a dump runs
//  3. every engine's backup restores in a throwaway container, a damaged file does not, and nothing is left behind
//  4. scheduled backups are checked automatically, and one missed while ACopy was down is caught up
// Usage: node scripts/e2e/gentle.mjs [baseUrl] [--only=schedule]   — exit code 1 on any failure
import { execFileSync } from 'node:child_process'

const base = process.argv.slice(2).find(a => !a.startsWith('--')) ?? 'http://localhost:5006'
const scheduleOnly = process.argv.includes('--only=schedule')
const project = 'acopy-e2e'
let cookie = ''
let failures = 0

async function call(method, path, body) {
  const res = await fetch(base + path, {
    method,
    headers: { ...(body ? { 'Content-Type': 'application/json' } : {}), cookie },
    body: body ? JSON.stringify(body) : undefined,
  })
  const set = res.headers.get('set-cookie')
  if (set) cookie = set.split(';')[0]
  if (!res.ok) throw new Error(`${method} ${path}: ${res.status} ${await res.text()}`)
  return res.status === 204 ? null : res.json()
}
const sleep = ms => new Promise(r => setTimeout(r, ms))
const check = (ok, label, detail = '') => {
  console.log(`${ok ? '✓' : '✗'} ${label}${detail ? ' — ' + detail : ''}`)
  if (!ok) failures++
}
const docker = (...args) => execFileSync('docker', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()
const sh = (service, cmd) => docker('exec', `${project}-${service}-1`, 'sh', '-c', cmd)
async function until(what, seconds = 60) {
  for (let i = 0; i < seconds * 2; i++) {
    const v = await Promise.resolve().then(what).catch(() => null)
    if (v) return v
    await sleep(500)
  }
  return null
}
const targets = async () => Object.fromEntries((await call('GET', '/api/targets')).map(t => [t.name, t]))
const finished = id => until(async () => {
  const r = await call('GET', `/api/runs/${id}`)
  return r.finishedAt ? r : null
}, 240)
const start = async (t, action = 'run') => {
  for (let i = 0; i < 60; i++) {
    try { return (await call('POST', action === 'run' ? `/api/targets/${t.id}/run` : `/api/runs/${t}/verify`, action === 'run' ? undefined : {})).runId }
    catch (e) { if (!e.message.includes('409')) throw e; await sleep(1000) } // its schedule got there first
  }
}
const login = () => until(() => call('POST', '/api/auth/login', { password: 'e2e-password' }).then(() => true), 60)

check(await login(), 'login')

let t, id, r
if (!scheduleOnly) {
// ── 1. endless dump: cancel, stop, kill ──
const input = {
  name: 'endless', engine: 'Custom', mode: 'DockerExec', containerName: `${project}-postgres-1`,
  extraArgs: 'while :; do head -c 1048576 /dev/zero; done', schedule: '0 3 1 1 *', enabled: true, keep: 1,
  naming: 'Timestamp', compression: 'Gzip',
}
t = (await targets()).endless
if (t) await call('PUT', `/api/targets/${t.id}`, { ...input, maxMbPerSecond: 20 })
else t = await call('POST', '/api/targets', { ...input, maxMbPerSecond: 20 })
// Only this target's processes: the labelled jobs run their own dumps in the same container
const dumping = () => Number(sh('postgres', 'grep -lsF ACOPY_NAME=endless /proc/[0-9]*/environ | wc -l'))
const running = () => until(async () => { const x = (await targets()).endless; return x.progress?.phase === 'Dumping' && x.progress.bytes > 0 && dumping() > 0 ? x : null })

for (let i = 1; i <= 4; i++) {
  id = await start(t)
  check(await running(), 'dump runs inside the container', `${dumping()} processes`)
  // Another job of the same container waits for its turn and starts right after the cancel
  if (i === 1) await call('POST', `/api/targets/${(await targets())['acopy-e2e-postgres-1-all'].id}/run`).catch(() => {})
  await call('POST', `/api/targets/${t.id}/cancel`)
  r = await finished(id)
  const left = dumping()
  check(r?.status === 'Cancelled' && left === 0, `cancel ${i} stops the dump inside the container`, `${r?.status}, ${left} processes left`)
  if (left) console.log(r?.log)
}
check(r?.log?.includes('host at start'), 'run log records the host', r?.log?.split('\n').find(l => l.startsWith('host at start')))

// ── 2. speed limit ──
await call('PUT', `/api/targets/${t.id}`, { ...input, maxMbPerSecond: 3 })
id = await start(t)
await running()
const b0 = (await targets()).endless.progress.bytes
const at = Date.now()
await sleep(8000)
const p = (await targets()).endless.progress
const rate = (p.bytes - b0) / 1048576 / ((Date.now() - at) / 1000)
check(p.note || (rate > 2.6 && rate < 3.4), 'speed limit of 3 MB/s holds', `${rate.toFixed(2)} MB/s${p.note ? `, ${p.note}` : ''}`)

docker('restart', `${project}-acopy-1`)
await login()
check(dumping() === 0, 'stopping ACopy stops the dump inside the container', `${dumping()} processes left`)
r = await finished(id)
check(r?.status === 'Failed' && r.error.includes('ACopy was stopped'), '  … and the run says so', `${r?.status}: ${r?.error}`)

id = await start(t)
await running()
docker('kill', `${project}-acopy-1`)
const orphans = dumping()
docker('start', `${project}-acopy-1`)
await login()
check(orphans > 0 && await until(() => dumping() === 0, 20), 'a dump that outlived a crash is stopped at the next start', `${orphans} → ${dumping()} processes`)
r = await finished(id)
check(r?.status === 'Failed' && r.error.includes('restart'), '  … and its run is marked interrupted', r?.error)
await call('DELETE', `/api/targets/${t.id}?deleteFiles=true`)

// ── 3. verification ──
const wanted = ['acopy-e2e-postgres-1-app', 'acopy-e2e-postgres-1-all', 'acopy-e2e-mariadb-1', 'mysql-net', 'acopy-e2e-mongo-1', 'acopy-e2e-valkey-1', 'sqlite-file']
const all = await targets()
sh('postgres', 'psql -q -U postgres -d appdb -c "create table if not exists v(x int); do \\$\\$ begin create role reader; exception when duplicate_object then null; end \\$\\$; grant select on v to reader"')
sh('mongo', `mongosh --quiet -u root -p mongo-secret --eval 'db.getSiblingDB("shop").items.updateOne({_id:1},{$set:{x:1}},{upsert:true})'`)
const temporary = () => docker('ps', '-aq', '--filter', 'label=acopy-temporary').split('\n').filter(Boolean).length
const good = {}
for (const name of wanted) {
  if (!all[name]) { console.log(`- ${name}: not set up (run e2e.mjs first)`); continue }
  const backup = await finished(await start(all[name]))
  if (backup?.status !== 'Succeeded') { check(false, `backup ${name}`, backup?.error); continue }
  good[name] = backup
  const v = await finished(await start(backup.id, 'verify'))
  check(v?.status === 'Succeeded', `verify ${name}`, v?.error ?? v?.log?.split('\n').filter(l => /found|passed|OK/.test(l)).join('; '))
  if (v?.status !== 'Succeeded') console.log(v?.log)
}
check(temporary() === 0, 'throwaway containers are removed', `${temporary()} left`)

const damaged = good['acopy-e2e-mongo-1']
sh('acopy', `F="/backups/${damaged.filePath}"; head -c 500 "$F" > /tmp/cut && cat /tmp/cut > "$F"`)
r = await finished(await start(damaged.id, 'verify'))
check(r?.status === 'Failed', 'a damaged file fails the check', r?.error)

if (good['mysql-net']) {
  id = await start(good['mysql-net'].id, 'verify')
  await until(() => temporary() > 0)
  docker('kill', `${project}-acopy-1`)
  const left = temporary()
  docker('start', `${project}-acopy-1`)
  await login()
  check(left === 1 && await until(() => temporary() === 0, 30), 'a throwaway container left by a crash is removed at the next start', `${left} → ${temporary()}`)
}
}

// ── 4. schedule: automatic checks, missed backups ──
const every2 = (await targets())['acopy-e2e-postgres-1-all']
const history = () => call('GET', `/api/runs?targetId=${every2.id}&limit=200`)
r = await until(async () => (await history()).find(x => x.kind === 'Verify' && x.trigger === 'Schedule' && x.finishedAt), 200)
check(r?.status === 'Succeeded', 'a scheduled backup is checked automatically (verify_days)', r?.error ?? `run ${r?.id}`)

docker('stop', `${project}-acopy-1`)
await sleep(120_000 - Date.now() % 120_000 + 1000) // its schedule (every 2 minutes) comes around while ACopy is down
const back = Date.now()
docker('start', `${project}-acopy-1`)
await login()
r = await until(async () => (await history()).find(x => x.kind === 'Backup' && x.trigger === 'Schedule' && Date.parse(x.startedAt) > back), 90)
const after = r ? Math.round((Date.parse(r.startedAt) - back) / 1000) : null
check(r && after < 100, 'a backup missed while ACopy was down is caught up', `${after} s after the start`)

const advice = await call('GET', `/api/targets/${(await targets())['acopy-e2e-mongo-1'].id}/advice`)
check(advice.memory?.includes('wiredTigerCacheSizeGB'), 'advice for a MongoDB container without a memory limit')
const dash = await call('GET', '/api/dashboard')
check(dash.host?.memTotal > 0 && dash.overdue.length === 0, 'dashboard shows the host', JSON.stringify(dash.host))

console.log(failures ? `\n${failures} check(s) failed` : '\nall checks passed')
process.exit(failures ? 1 : 0)
