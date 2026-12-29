// Signs in through the simulated Entra ID and checks the running portal. Usage: node e2e-client.mjs basic | login | certs <kind> <thumbprint> | update <version> <ok|failed>
import https from 'node:https';
process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0'; // test certificates only
const BASE = process.env.E2E_URL, IDP = 'https://localhost:9443';
const assert = (ok, what, extra) => { console.log((ok ? '  ok   ' : '  FAIL ') + what, ok ? '' : JSON.stringify(extra)?.slice(0, 500)); if (!ok) process.exit(1); };

async function login(user) {
  await fetch(`${IDP}/_as?u=${user}`);
  const jar = {};
  let url = BASE + '/';
  for (let i = 0; i < 12; i++) {
    const own = url.startsWith(BASE);
    const r = await fetch(url, { redirect: 'manual', headers: own ? { cookie: Object.entries(jar).map(([k, v]) => `${k}=${v}`).join('; ') } : {} });
    if (own) for (const c of r.headers.getSetCookie()) { const [kv] = c.split(';'), p = kv.indexOf('='); jar[kv.slice(0, p)] = kv.slice(p + 1); }
    await r.arrayBuffer();
    if (r.status < 300 || r.status >= 400) break;
    url = new URL(r.headers.get('location'), url).href;
  }
  const cookie = `__Host-VmPortal=${jar['__Host-VmPortal']}`;
  const call = async (method, path, body) => {
    const r = await fetch(BASE + '/api' + path, { method, redirect: 'manual', headers: { cookie, origin: BASE, 'content-type': 'application/json' }, body: body && JSON.stringify(body) });
    const t = await r.text(); let j; try { j = JSON.parse(t); } catch { j = t; }
    return { status: r.status, body: j };
  };
  return { cookie, call };
}
const sleep = ms => new Promise(r => setTimeout(r, ms));
const console101 = (cookie, id) => new Promise(done => {
  const u = new URL(`${BASE}/ws/console/${id}`);
  const q = https.request({ host: u.hostname, port: 443, path: u.pathname, headers: { cookie, origin: BASE, connection: 'Upgrade', upgrade: 'websocket', 'sec-websocket-version': '13', 'sec-websocket-key': 'dGhlIHNhbXBsZSBub25jZQ==', 'sec-websocket-protocol': 'binary' } });
  q.on('upgrade', (r, s, head) => { let b = head; const see = () => { if (b.includes('RFB 003.008')) { done('RFB'); s.destroy(); } }; see(); s.on('data', d => { b = Buffer.concat([b, d]); see(); }); });
  q.on('response', r => done('HTTP ' + r.statusCode)); q.on('error', e => done(e.message)); setTimeout(() => done('timeout'), 10000).unref(); q.end();
});

const [mode, version, expected] = process.argv.slice(2);
const admin = await login('beheer');
const me = await admin.call('GET', '/me');
assert(me.status === 200 && me.body.isAdmin, 'administrator signs in through Entra ID', me);
if (mode === 'login') process.exit(0);
if (mode === 'certs') { // certs <kind> <thumbprint>: the portal must notice a renewed certificate by itself
  const c = await admin.call('GET', '/admin/certificates?refresh=true');
  const found = c.body.items.filter(i => i.kind === version);
  assert(found.length === 1 && found[0].thumbprint === expected && found[0].state !== 'error', `${version} certificate in use is detected`, c.body);
  assert(!/pve\d|localhost/.test(JSON.stringify(c.body.items.filter(i => i.kind === 'hosts'))), 'hosts are not named');
  process.exit(0);
}
if (mode === 'basic') {
  const vms = await admin.call('GET', '/vms');
  assert(vms.status === 200 && vms.body.length > 10, 'VMs are listed over TLS with the cluster CA', vms);
  assert(!/pve\d/.test(JSON.stringify(vms.body)), 'no host names in the answer');
  const anna = await login('anna');
  assert((await anna.call('GET', '/vms')).body.length === 0, 'user without rights sees nothing');
  const id = (await admin.call('GET', '/admin/users')).body.users.find(u => u.upn.startsWith('anna')).oid;
  const save = await admin.call('PUT', `/admin/users/${id}/vms`, { vmids: [101], version: 0 });
  assert(save.status === 200, 'rights are saved', save);
  assert((await anna.call('GET', '/vms')).body.map(v => v.vmid).join() === '101', 'user sees only the ticked VM');
  assert((await anna.call('GET', '/vms/102')).status === 404, 'another VM does not exist for the user');
  const c = await anna.call('POST', '/vms/101/console');
  assert(c.status === 200, 'console is prepared', c);
  const ws = await console101(anna.cookie, c.body.id);
  assert(ws === 'RFB', 'console works through IIS websockets', ws);
  assert((await anna.call('GET', '/create-choices')).status === 403, 'user without permission cannot create VMs');
  const fixed = await admin.call('PUT', '/admin/policy', { isoStorage: 'cephfs', diskStorage: 'ceph', bridge: 'vmbr1', vlans: [50] });
  assert(fixed.status === 200, 'fixed values are saved', fixed);
  assert((await admin.call('PUT', `/admin/users/${id}/create`, { allowed: true })).status === 200, 'user may create VMs');
  const made = await anna.call('POST', '/vms', { name: 'e2e-new', osType: 'l26', iso: 'cephfs:iso/debian-13.iso', machine: 'pc', bios: 'seabios', scsiController: 'virtio-scsi-single', disks: [{ sizeGb: 32, discard: true, ioThread: true, backup: true }], sockets: 1, cores: 2, cpuType: 'x86-64-v2-AES', memoryMb: 4096, vlan: 50, start: true });
  assert(made.status === 200, 'user creates a VM', made);
  let job; for (let t = 0; t < 20 && job?.state !== 'ok'; t++) { await sleep(500); job = (await anna.call('GET', '/tasks')).body.find(x => x.id === made.body.id); }
  assert(job?.state === 'ok' && !job.message, 'VM is created and added to HA', job);
  assert((await anna.call('GET', '/vms')).body.some(v => v.name === 'e2e-new' && v.status === 'running'), 'maker sees the new VM right away');
  const i = await admin.call('GET', '/admin/update?refresh=true');
  assert(i.body.canInstall && i.body.status === null, 'update helper is found and readable', i);
} else {
  const before = await admin.call('GET', '/admin/update?refresh=true');
  assert(before.body.available && before.body.latest === version, `version ${version} is offered`, before);
  const start = await admin.call('POST', '/admin/update', { version });
  assert(start.status === 200, 'app pool may place the request', start);
  let s;
  const steps = new Set();
  for (let t = Date.now(); Date.now() - t < 420000;) {
    await sleep(500);
    try { s = await admin.call('GET', '/admin/update'); } catch { continue; }
    if (s.status !== 200) continue;
    if (s.body.status?.state === 'running') steps.add(s.body.status.step);
    if (!s.body.waiting && s.body.status && s.body.status.time !== before.body.status?.time && s.body.status.state !== 'running') break;
  }
  console.log('       steps seen:', [...steps].join(', '), '| message:', s.body.status?.message);
  assert(s.body.status?.state === expected && s.body.status.to === version, `update to ${version} ends as "${expected}"`, s.body);
  assert(s.body.current === (expected === 'ok' ? version : before.body.current), `running version is now ${s.body.current}`, s.body);
  const again = await admin.call('GET', '/me');
  assert(again.status === 200, 'administrator is still signed in', again);
  const log = await admin.call('GET', '/admin/audit?search=Portal');
  assert(log.body.some(l => l.action === 'Portal bijwerken' && l.detail.endsWith(version)), 'update is in the activity log');
}
process.exit(0);
