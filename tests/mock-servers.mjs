import https from 'node:https'; import fs from 'node:fs'; import crypto from 'node:crypto';
// Simulated Proxmox VE (port 8006), Entra ID, Microsoft Graph and GitHub releases (port 9443), for testing only.
// It enforces the same ticket, CSRF, digest and websocket frame rules as the real pve-http-server.
const pki=process.env.MOCK_PKI+'/', rd=f=>fs.readFileSync(pki+f);
const TID='11111111-1111-1111-1111-111111111111', CID='22222222-2222-2222-2222-222222222222';
// ---------- Proxmox ----------
const uid=()=>crypto.randomUUID();
export const S={perms:{'/':{'Sys.Console':0},'/nodes':{'Sys.Audit':1}},ha:{102:'started'},load:{pve1:[0.6,300],pve2:[0.1,100]},haFails:0,nextid:105,log:[],keys:[],fail:{},slow:0,vms:{},tasks:{},logins:0};
const mk=(id,name,node,status,x={})=>S.vms[id]={vmid:id,name,node,status,type:'qemu',uid:uid(),template:0,snaps:[],pending:{},cfg:{name,sockets:'1',cores:'2',memory:'4096',scsihw:'virtio-scsi-single',ostype:'l26',boot:'order=scsi0;ide2;net0',smbios1:`uuid=${uid()}`,scsi0:`ceph:vm-${id}-disk-0,iothread=1,size=32G`,ide2:'none,media=cdrom',net0:`virtio=BC:24:11:00:00:${String(id%100).padStart(2,'0')},bridge=vmbr0,firewall=1,tag=20`,agent:'1',args:'-secret /opt/pve1/x',description:'Notitie van '+name},...x};
mk(101,'web01','pve1','running');mk(102,'db01','pve2','running');mk(103,'legacy','pve2','stopped',{uid:undefined});mk(104,'test-ci','pve1','stopped');mk(9000,'tmpl-debian','pve1','stopped',{template:1});
for(let i=0;i<14;i++)mk(120+i,`app-${String(i+1).padStart(2,'0')}`,i%2?'pve1':'pve2',i%3?'running':'stopped');
const digest=v=>crypto.createHash('sha1').update(JSON.stringify([v.cfg,v.pending])).digest('hex');
const TICK='PVE:svc-portal@pve:ABC+/=',CSRF='csrf123';
const task=(node,type,id,fn,exit='OK')=>{const u=`UPID:${node}:0000:${Object.keys(S.tasks).length}:${type}:${id}:svc-portal@pve:`;S.tasks[u]={status:'running'};setTimeout(()=>{if(exit==='OK')fn?.();S.tasks[u]={status:'stopped',exitstatus:exit}},S.slow||700);return u};
class E extends Error{constructor(c,m,errors){super(m);this.c=c;this.errors=errors}}
function apply(v,f){const allowed=/^(name|description|sockets|cores|cpu|memory|balloon|bios|machine|ostype|scsihw|vga|agent|onboot|boot|(scsi|virtio|sata|ide|net|unused|hostpci|usb|serial|efidisk|tpmstate|rng)\d+)$/;
 for(const k of (f.delete||'').split(',').filter(Boolean)){const old=v.cfg[k];delete v.cfg[k];if(/^(scsi|virtio|sata)\d/.test(k)&&old&&!old.includes('media=cdrom')){let i=0;while(v.cfg['unused'+i])i++;v.cfg['unused'+i]=old.split(',')[0]}}
 if(f.revert)delete v.pending[f.revert];
 for(const[k,x]of Object.entries(f)){if(['digest','delete','revert'].includes(k))continue;if(!allowed.test(k))throw new E(500,`only root can set '${k}' config`);
  let val=x;const m=/^([a-z]+):(\d+)(,.*)?$/.exec(x);if(m){val=`${m[1]}:vm-${v.vmid}-disk-${Object.keys(v.cfg).filter(z=>/^(scsi|virtio|sata|efi|tpm|unused)/.test(z)).length}${m[3]||''},size=${m[2]}G`}
  if(/^net/.test(k)&&!/=..:/.test(x))val=x.replace(/^(\w+)/,'$1=BC:24:11:AA:BB:CC');
  for(const u of Object.keys(v.cfg))if(/^unused/.test(u)&&v.cfg[u]===x.split(',')[0])delete v.cfg[u];
  if(v.status==='running'&&/^(cores|sockets|memory|cpu)$/.test(k)){if(v.cfg[k]!==val)v.pending[k]=val;}else v.cfg[k]=val;if(k==='name')v.name=val}
 if(!v.uid)v.uid=uid();}
function pve(method,path,q,f,req){
 if(path==='access/ticket'){S.logins++;if(f.username!=='svc-portal@pve'||f.password!==(process.env.MOCK_PVE_PASSWORD??'pw é+&'))throw new E(401,'authentication failure');return{ticket:TICK,CSRFPreventionToken:CSRF}}
 const c=/PVEAuthCookie=([^;]+)/.exec(req.headers.cookie||'')?.[1];if(!c||decodeURIComponent(c)!==TICK||S.fail.auth){S.fail.auth=0;throw new E(401,'No ticket')}
 if(method!=='GET'&&req.headers.csrfpreventiontoken!==CSRF)throw new E(401,'Permission denied - invalid csrf token');
 if(path==='cluster/resources')return[...Object.values(S.vms).map(v=>({type:'qemu',id:'qemu/'+v.vmid,vmid:v.vmid,name:v.name,node:v.node,status:v.status==='paused'?'running':v.status,uid:v.uid,cpu:v.status==='running'?0.23:0,maxcpu:v.cfg.cores*v.cfg.sockets,mem:v.status==='running'?2.1e9:0,maxmem:v.cfg.memory*1048576,maxdisk:34359738368,uptime:v.status==='running'?93784:0,template:v.template,hastate:S.ha[v.vmid],tags:v.vmid<104?'productie':undefined})),{type:'lxc',vmid:200,name:'ct',node:'pve1',status:'running'},...['pve1','pve2'].map(n=>({type:'node',node:n,status:'online',...(S.perms['/nodes']?{cpu:S.load[n][0],mem:S.load[n][1]*2**30,maxmem:512*2**30,maxcpu:64}:{})})),{type:'node',node:'pve3',status:'offline'},{type:'storage',storage:'ceph',node:'pve1'}];
 if(path==='cluster/nextid'){const w=q.get('vmid');if(w){if(S.vms[w])throw new E(400,`VM ${w} already exists`);return w}let n=105;while(S.vms[n])n++;return String(n)}
 if(path==='access/permissions'){const p=q.get('path');return{[p]:S.perms[p]??{}}}
 if(path==='cluster/ha/resources'&&method==='POST'){if(!S.perms['/']?.['Sys.Console']&&S.perms['/']?.['Sys.Console']!==0)throw new E(403,'Permission check failed (/, Sys.Console)');if(S.haFails)throw new E(500,'ha-manager on pve1 failed');const id=f.sid.replace('vm:','');if(S.ha[id])throw new E(500,`resource ID '${f.sid}' already defined`);S.ha[id]=f.state;S.log.push(['ha',+id,f.state]);return null}
 if(path==='cluster/mapping/pci')return[{id:'gpu-h100',description:'NVIDIA H100',map:['node=pve1,path=0000:01:00']}];if(path==='cluster/mapping/usb')return[];
 let m;
 if(m=/^nodes\/(pve\d)\/(storage|network)$/.exec(path)){if(m[2]==='network')return[{iface:'vmbr0'},{iface:'vmbr1',comments:'pve1 uplink'}];return[{storage:'ceph',active:1,content:'images,rootdir',avail:9e12,total:2e13},{storage:'cephfs',active:1,content:'iso,vztmpl',avail:1e12,total:2e12}]}
 if(m=/^nodes\/pve\d\/storage\/cephfs\/content$/.exec(path))return[{volid:'cephfs:iso/debian-13.iso'},{volid:'cephfs:iso/WinServer2025.iso'},{volid:'cephfs:iso/virtio-win-0.1.302.iso'}];
 if(m=/^nodes\/(pve\d)\/tasks\/(.+)\/status$/.exec(path)){const t=S.tasks[decodeURIComponent(m[2])];if(!t)throw new E(500,'no such task');return t}
 if((m=/^nodes\/(pve\d)\/qemu$/.exec(path))&&method==='POST'){const id=+f.vmid;S.log.push(['create',m[1],{...f}]);const n=m[1];if(S.fail.create==='refuse')throw new E(500,'no space on pve1');if(S.vms[id])throw new E(500,`unable to create VM ${id}: config file already exists`);if(f['ha-managed']&&S.perms['/']?.['Sys.Console']===undefined)throw new E(403,'Permission check failed (/, Sys.Console)');return task(n,'qmcreate',id,()=>{const{vmid,start,smbios1,...r}=f;const ha=r['ha-managed'];delete r['ha-managed'];mk(id,f.name,n,'stopped');S.vms[id].cfg={smbios1:smbios1??'uuid='+uid()};apply(S.vms[id],r);if(ha&&!S.haFails)S.ha[id]=start?'started':'stopped';if(start)S.vms[id].status='running'},S.fail.create==='task'?'storage error on pve1':'OK')}
 m=/^nodes\/(pve\d)\/qemu\/(\d+)(?:\/(.*))?$/.exec(path);if(!m)throw new E(501,'not implemented '+path);
 const[,node,id,sub='']=m,v=S.vms[id];if(!v||v.node!==node)throw new E(500,`Configuration file 'nodes/${node}/qemu-server/${id}.conf' does not exist`);
 if(method!=='GET')S.log.push([method,+id,sub,{...f}]);
 if(!sub&&method==='DELETE')return task(node,'qmdestroy',id,()=>{delete S.vms[id];delete S.ha[id]});
 if(sub==='status/current')return{status:v.status==='paused'?'running':v.status,qmpstatus:v.status};
 if(sub.startsWith('status/')){const a=sub.slice(7);if(a==='stop'&&S.ha[v.vmid]&&f['overrule-shutdown'])throw new E(400,'Not applicable for HA resources.');if(S.fail.power)throw new E(500,`unable to connect to VM ${id} qmp socket on pve1 (10.20.30.41:8006) pve1.example.com`);if(S.fail.task)return task(node,'qm'+a,id,null,`start failed on node pve2: storage 'x' at 10.20.30.42 UPID:pve2:00:aa:`);return task(node,'qm'+a,id,()=>v.status={start:'running',resume:'running',reboot:'running',reset:'running',stop:'stopped',shutdown:'stopped',suspend:'paused'}[a])}
 if(sub==='config'&&method==='GET')return{...v.cfg,digest:digest(v)};
 if(sub==='pending')return[...Object.entries(v.cfg).map(([key,value])=>({key,value,...(v.pending[key]!==undefined?{pending:v.pending[key]}:{})})),...Object.entries(v.pending).filter(([k])=>!(k in v.cfg)).map(([key,pending])=>({key,pending}))];
 if(sub==='config'){if(f.digest&&f.digest!==digest(v))throw new E(500,'detected modified configuration - file changed by other user? Try again.');return task(node,'qmconfig',id,()=>apply(v,f))}
 if(sub==='resize'){const[d,rest]=[f.disk,f.size];return task(node,'resize',id,()=>{v.cfg[d]=v.cfg[d].replace(/size=(\d+)G/,(_,n)=>`size=${+n+parseInt(rest.slice(1))}G`)})}
 if(sub==='clone')return task(node,'qmclone',id,()=>mk(+f.newid,f.name,node,'stopped'));
 if(sub==='snapshot'){if(method==='GET')return[...v.snaps,{name:'current',parent:v.snaps.at(-1)?.name,description:'You are here!'}];return task(node,'qmsnapshot',id,()=>v.snaps.push({name:f.snapname,description:f.description,snaptime:Math.floor(Date.now()/1000),vmstate:+f.vmstate}))}
 if(m=/^snapshot\/([\w-]+)(\/\w+)?$/.exec(sub)){const s=v.snaps.find(x=>x.name===m[1]);if(!s)throw new E(500,'no such snapshot');if(method==='DELETE')return task(node,'qmdelsnapshot',id,()=>v.snaps=v.snaps.filter(x=>x!==s));if(m[2]==='/config'){s.description=f.description;return null}if(m[2]==='/rollback')return task(node,'qmrollback',id)}
 if(sub==='vncproxy'){if(f.websocket!=='1')throw new E(400,'websocket');S.vncport=5900+Math.floor(Math.random()*99);S.vncAt=Date.now();return{ticket:'Abc!1234:PVEVNC:tick+/==',password:'Abc!1234',port:S.vncport,upid:'UPID:'+node,user:'svc-portal@pve',cert:'x'}}
 throw new E(501,'not implemented '+sub)}
const body=r=>new Promise(k=>{let b='';r.on('data',d=>b+=d).on('end',()=>k(b))});
const ps=https.createServer({key:rd('pve.key'),cert:rd('pve.pem')},async(req,res)=>{const u=new URL(req.url,'https://x'),b=await body(req);
 try{const f=Object.fromEntries(new URLSearchParams(b));if([...new URLSearchParams(b)].length!==Object.keys(f).length)throw new E(400,'dup');const data=pve(req.method,u.pathname.replace('/api2/json/',''),u.searchParams,f,req);res.writeHead(200,{'content-type':'application/json'}).end(JSON.stringify({data}))}
 catch(e){if(!e.c)console.error(e);res.writeHead(e.c||500,(e.message).replace(/[^\x20-\x7e]/g,' ')).end(JSON.stringify({data:null,message:e.message+'\n',errors:e.errors}))}});
// Same frame rules as pve-http-server: masked, no fragments, no RSV, max 128 KB
ps.on('upgrade',(req,sock)=>{const u=new URL(req.url,'https://x'),c=decodeURIComponent(/PVEAuthCookie=([^;]+)/.exec(req.headers.cookie||'')?.[1]||'');
 if(c!==TICK||u.searchParams.get('vncticket')!=='Abc!1234:PVEVNC:tick+/=='||+u.searchParams.get('port')!==S.vncport||Date.now()-S.vncAt>10000){sock.end('HTTP/1.1 401 No ticket\r\n\r\n');return}
 S.ws='open';sock.write('HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: upgrade\r\nSec-WebSocket-Protocol: binary\r\nSec-WebSocket-Accept: '+crypto.createHash('sha1').update(req.headers['sec-websocket-key']+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64')+'\r\n\r\n');
 const send=b=>{const h=b.length<126?Buffer.from([0x82,b.length]):b.length<65536?Buffer.from([0x82,126,b.length>>8,b.length&255]):(()=>{const x=Buffer.alloc(10);x[0]=0x82;x[1]=127;x.writeBigUInt64BE(BigInt(b.length),2);return x})();sock.write(Buffer.concat([h,b]))};
 let raw=Buffer.alloc(0),rfb=Buffer.alloc(0),st=0;const die=m=>{S.wsError=m;sock.destroy()};
 sock.on('close',()=>S.ws='closed').on('error',()=>{});send(Buffer.from('RFB 003.008\n'));
 const W=800,H=500;
 const eat=()=>{for(;;){if(st===0){if(rfb.length<12)return;rfb=rfb.subarray(12);send(Buffer.from([1,2]));st=1}else if(st===1){if(rfb.length<1)return;rfb=rfb.subarray(1);S.chal=crypto.randomBytes(16);send(S.chal);st=2}
  else if(st===2){if(rfb.length<16)return;S.vncResponse=rfb.subarray(0,16).toString('hex');rfb=rfb.subarray(16);send(Buffer.from([0,0,0,0]));st=3}else if(st===3){if(rfb.length<1)return;rfb=rfb.subarray(1);const n=Buffer.from('web01'),b=Buffer.alloc(24+n.length);b.writeUInt16BE(W,0);b.writeUInt16BE(H,2);Buffer.from([32,24,0,1,0,255,0,255,0,255,16,8,0,0,0,0]).copy(b,4);b.writeUInt32BE(n.length,20);n.copy(b,24);send(b);st=4}
  else{if(!rfb.length)return;const t=rfb[0];const L={0:20,3:10,4:8,5:6}[t]??(t===2?(rfb.length<4?1e9:4+4*rfb.readUInt16BE(2)):t===6?(rfb.length<8?1e9:8+Math.abs(rfb.readInt32BE(4))):-1);if(L<0)return die('rfb '+t);if(rfb.length<L)return;
   if(t===4)S.keys.push([rfb[1],rfb.readUInt32BE(4)]);if(t===3&&!S.drawn){S.drawn=1;const b=Buffer.alloc(16+W*H*4);b[3]=1;b.writeUInt16BE(W,8);b.writeUInt16BE(H,10);for(let i=0;i<W*H;i++){b[16+i*4]=60+((i/W|0)&127);b[17+i*4]=90;b[18+i*4]=(i%W)>>2}for(let o=0;o<b.length;o+=60000)send(b.subarray(o,o+60000))}rfb=rfb.subarray(L)}}};
 S.drawn=0;
 sock.on('data',d=>{raw=Buffer.concat([raw,d]);while(raw.length>=2){if(!(raw[0]&128))return die('fragment');if(raw[0]&0x70)return die('rsv');if(!(raw[1]&128))return die('unmasked');let l=raw[1]&127,o=2;if(l===126){if(raw.length<4)return;l=raw.readUInt16BE(2);o=4}else if(l===127){if(raw.length<10)return;l=Number(raw.readBigUInt64BE(2));o=10}if(l>131072)return die('large');if(raw.length<o+4+l)return;const mk=raw.subarray(o,o+4),p=Buffer.from(raw.subarray(o+4,o+4+l));for(let i=0;i<l;i++)p[i]^=mk[i&3];const op=raw[0]&15;raw=raw.subarray(o+4+l);if(op===8)return sock.end();if(op<3){rfb=Buffer.concat([rfb,p]);eat()}}})});
ps.listen(8006);
// ---------- Entra + Graph ----------
const {publicKey,privateKey}=crypto.generateKeyPairSync('rsa',{modulusLength:2048});const b64=x=>Buffer.from(x).toString('base64url');
const ISS=`https://localhost:9443/${TID}/v2.0`,people={anna:{oid:'aaaaaaaa-0000-0000-0000-000000000001',name:'Anna de Vries',roles:['Portal.User']},bram:{oid:'aaaaaaaa-0000-0000-0000-000000000002',name:'Bram Jansen',roles:['Portal.User']},beheer:{oid:'aaaaaaaa-0000-0000-0000-000000000009',name:'Bea Heer',roles:['Portal.Admin']},niemand:{oid:'aaaaaaaa-0000-0000-0000-000000000099',name:'Niemand',roles:undefined}};
let who='beheer';const codes={},I={tamper:null,last:null};
https.createServer({key:rd('web.key'),cert:rd('web.pem')},async(req,res)=>{const u=new URL(req.url,'https://localhost:9443'),j=(x,c=200)=>res.writeHead(c,{'content-type':'application/json'}).end(JSON.stringify(x)),b=await body(req);
 if(u.pathname==='/_as'){who=u.searchParams.get('u');I.tamper=u.searchParams.get('tamper');return j({})}if(u.pathname==='/_cert'){const f=u.searchParams.get('f').replace(/\W/g,'');ps.setSecureContext({key:rd(f+'.key'),cert:rd(f+'.pem')});return j({})}if(u.pathname==='/_leave'){delete people[u.searchParams.get('u')].roles;return j({})}if(u.pathname==='/_s'){if(b)new Function('S',b)(S);return j({log:S.log,keys:S.keys,ws:S.ws,wsError:S.wsError,vms:S.vms,logins:S.logins,idp:I.last})}
 if(u.pathname===`/${TID}/v2.0/.well-known/openid-configuration`)return j({issuer:ISS,authorization_endpoint:`https://localhost:9443/${TID}/authorize`,token_endpoint:`https://localhost:9443/${TID}/oauth2/v2.0/token`,jwks_uri:'https://localhost:9443/keys',end_session_endpoint:'https://localhost:9443/logout',id_token_signing_alg_values_supported:['RS256']});
 if(u.pathname==='/keys')return j({keys:[{...publicKey.export({format:'jwk'}),kid:'k1',use:'sig',alg:'RS256'}]});
 if(u.pathname==='/logout')return res.writeHead(302,{location:u.searchParams.get('post_logout_redirect_uri')+'?state='+(u.searchParams.get('state')||'')}).end();
 if(u.pathname===`/${TID}/authorize`){const q=Object.fromEntries(u.searchParams),c='1.'+crypto.randomBytes(2600).toString('base64url');/* as long as a real Entra code can be */codes[c]={...q,who};return res.writeHead(302,{location:`${q.redirect_uri}?code=${c}&state=${encodeURIComponent(q.state)}`}).end()}
 if(u.pathname===`/${TID}/oauth2/v2.0/token`){const f=Object.fromEntries(new URLSearchParams(b));let how='secret';
  if(f.client_assertion){how='cert';const[h,p,s]=f.client_assertion.split('.'),H=JSON.parse(Buffer.from(h,'base64url')),P=JSON.parse(Buffer.from(p,'base64url'));const okk=crypto.verify('sha256',Buffer.from(h+'.'+p),rd('client.pem'),Buffer.from(s,'base64url'));if(!okk||!H.x5t||P.iss!==CID||P.sub!==CID||P.aud!==`https://localhost:9443/${TID}/oauth2/v2.0/token`)return j({error:'invalid_client'},401)}else if(f.client_secret!=='s3cret')return j({error:'invalid_client'},401);
  I.last=how;if(f.grant_type==='client_credentials')return j({access_token:'graph-token',token_type:'Bearer',expires_in:3600});
  const c=codes[f.code];delete codes[f.code];if(!c||c.code_challenge!==crypto.createHash('sha256').update(f.code_verifier).digest('base64url'))return j({error:'invalid_grant'},400);
  const t=Math.floor(Date.now()/1000),P=people[c.who];const cl={iss:ISS,aud:I.tamper==='aud'?'other':CID,sub:'s',nonce:I.tamper==='nonce'?'x':c.nonce,iat:t,nbf:t,exp:t+3600,preferred_username:c.who+'@example.com',...P};const d=b64(JSON.stringify({alg:'RS256',kid:'k1',typ:'JWT'}))+'.'+b64(JSON.stringify(cl));let sig=crypto.sign('sha256',Buffer.from(d),privateKey);if(I.tamper==='sig')sig[5]^=1;return j({id_token:d+'.'+sig.toString('base64url'),access_token:'x',token_type:'Bearer',expires_in:3600})}
 if(u.pathname==='/release'){const f=process.env.MOCK_RELEASE;return f&&fs.existsSync(f)?j(JSON.parse(fs.readFileSync(f,'utf8').replace(/^\uFEFF/,''))):j({},404)}
 if(u.pathname.startsWith('/dl/')){const f=process.env.MOCK_DL+'/'+u.pathname.slice(4).replace(/[^\w.-]/g,'');return fs.existsSync(f)?res.writeHead(200,{'content-type':'application/octet-stream'}).end(fs.readFileSync(f)):j({},404)}
 let m;if(m=/^\/v1\.0\/groups\/([\w-]+)\/members/.exec(u.pathname)){if(req.headers.consistencylevel!=='eventual')return j({},400);if(req.headers.authorization!=='Bearer graph-token')return j({},401);return j({value:Object.entries(people).filter(([,p])=>p.roles?.[0]===(m[1].startsWith('a')?'Portal.Admin':'Portal.User')).map(([k,p])=>({id:p.oid,displayName:p.name,userPrincipalName:k+'@example.com',accountEnabled:true}))})}
 res.writeHead(404).end()}).listen(9443,()=>console.log('mock up'));
