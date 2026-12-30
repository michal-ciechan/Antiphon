import fs from 'node:fs';
import {cleanup} from './c1008-recycle-cleanup.mjs';
import os from 'node:os';
import path from 'node:path';
import cp from 'node:child_process';
import crypto from 'node:crypto';
import http from 'node:http';
import {materialize,mountSignature} from './c994-production-compose-model.mjs';
import {ownedRoot,ownedObject,ownedDaemon,boundedChild} from './c994-real-custody.mjs';

// CARD-1099. c1008_container_census inspects every id from docker ps. A foreign
// container that is removed between the listing and the inspection makes docker
// inspect fail with no such container, and the census fails closed. An exited
// container stays inspectable. The real-docker shim keeps ps on this fixture's
// label so that churn is not part of the census.
function renderDockerPsFilterValue(label, prefix) {
  if (typeof label !== 'string' || typeof prefix !== 'string' || label.length === 0 || prefix.length === 0 ||
      /['\\\n\r\0]/.test(label) || /['\\\n\r\0]/.test(prefix)) throw Error('CensusPsShimRefused');
  return `label=${label}=${prefix}`;
}
if (process.env.C1008_EMIT_CENSUS_PS === '1') {
  process.stdout.write(renderDockerPsFilterValue(process.env.C1008_SHIM_LABEL ?? '', process.env.C1008_SHIM_PREFIX ?? '') + '\n');
  process.exit(0);
}

const c994=process.env.C994_REAL==='1';
const preparing=process.argv[2]==='--prepare';
const shardArgs=preparing?[]:process.argv.slice(2,4);
const session=process.argv[4]==='--session'?process.argv[5]:null;
const world=process.argv[6]==='--world'?process.argv[7]:null;
if(process.argv.length!==(session?8:preparing?3:shardArgs.length+2))throw Error('FixtureArgumentsInvalid');
if(session && (!/^\/tmp\/c1008-real-[a-zA-Z0-9]+$/.test(session)||fs.realpathSync(session)!==session||!world))throw Error('FixtureSessionInvalid');
const selected=name=>!world||world===name;
if(shardArgs.length && (shardArgs.length!==2||shardArgs[0]!=='--shard'||!/^[1-4]$/.test(shardArgs[1])||c994&&Number(shardArgs[1])>2))throw Error('FixtureShardInvalid');
const shard=shardArgs.length?Number(shardArgs[1]):0;

// Ordinary RD evidence only. This fixture never runs from a SourceLanding snapshot.
const commandTimings = [], startedAt = performance.now();
const docker = (...args) => {
  const start = performance.now();
  try { return cp.execFileSync('docker', args, {encoding:'utf8', timeout:args[0]==='build'?110000:45000}).trim(); }
  catch(error) {
    if(error.code==='ETIMEDOUT')throw Error((world??'prepare')+' docker '+args[0]+' timed out');
    throw error;
  }
  finally { commandTimings.push({args, milliseconds:performance.now()-start}); }
};
const [daemonName,daemon]=docker('info','--format','{{.Name}} {{.ID}}').split(' ');
ownedDaemon(daemonName,os.hostname(),fs.existsSync('/.dockerenv'));
const shared=session?JSON.parse(fs.readFileSync(session+'/session.json')):null;
if(session && (shared.daemon!==daemon || !/^c1008rd[0-9a-f]{16}$/.test(shared.prefix)||!(/^[0-9a-f]{64}$/.test(shared.helper))))throw Error('FixtureSessionMismatch');
const root = fs.mkdtempSync(c994?'/tmp/c994-real-':'/tmp/c1008-real-');
console.log((c994?'C994_REAL_ROOT=':'C1008_REAL_ROOT=') + root);
const prefix = (c994?'c994rd':'c1008rd') + crypto.randomBytes(8).toString('hex');
const label = c994?'io.antiphon.c994-real':'io.antiphon.c1008-real';
const source = shared?.source ?? cp.execFileSync('git',['rev-parse','HEAD'],{encoding:'utf8'}).trim();
const previousSha = 'b'.repeat(40);
fs.writeFileSync(root+'/ownership.json',JSON.stringify({schema:1,prefix,source,daemon}));
if(c994)ownedRoot(root);
const base = c994?'157dd95ad3468cfb641647ccd26504347cb38a92':'c6d5d56b5b4c565d36157e21de9c85029cc45b53';
const scripts = shared?.scripts ?? {D:cp.execFileSync('git',['show','157dd95:scripts/c590-remote.sh'],{encoding:'utf8'}),B:cp.execFileSync('git',['show','c6d5d56b5b4c565d36157e21de9c85029cc45b53:scripts/c590-remote.sh'],{encoding:'utf8'}), C:fs.readFileSync('scripts/c590-remote.sh','utf8')};
const roles = ['work','runner-tmp','dind-data','runner-state'];
const cacheRoles = ['nuget-packages','nuget-scratch','npm-content'];
const mounts = ['/work','/tmp','/var/lib/docker','/state','/home/app/.nuget/packages','/var/cache/antiphon/nuget-scratch','/home/app/.npm/_cacache'];
const objects = {containers:new Set(), volumes:new Set(), networks:new Set(), images:new Set()};
const results = [], commands = [];
const guard = name => {
  if (!name.startsWith(prefix) || name.includes('antiphon-runner') || /[\s;/'"`$]/.test(name)) throw Error('ProductionNameRefused');
  return name;
};
for (const name of ['antiphon-runner','antiphon-runner-temp','antiphon-runner_work','antiphon-runner-temp_work','antiphon-runner-cache-npm-content']) {
  let refused=false; try {guard(name);} catch {refused=true;} if (!refused) throw Error('NameFirewallMissing');
}
const runDocker = (...args) => {commands.push(args); return docker(...args);};
const image = (shared?.prefix ?? prefix) + ':fixture';
const serverImage = (shared?.prefix ?? prefix) + ':server';
const hash = text => crypto.createHash('sha256').update(text).digest('hex');
const allVolumes = () => runDocker('volume','ls','-q').split('\n').filter(n=>n.startsWith(prefix));
const containers = project => runDocker('ps','-aq','--no-trunc','--filter','label=com.docker.compose.project='+guard(project)).split('\n').filter(Boolean);
let helper=shared?.helper, active, failure, realDf=shared?.realDf;
const stages=[];
function measured(step,started) {
  const row={world,step,milliseconds:Math.round(performance.now()-started)};
  stages.push(row);
  if(process.env.ANTIPHON_TEST_PHASE_ROOT)fs.appendFileSync(process.env.ANTIPHON_TEST_PHASE_ROOT+'/recycle.jsonl',JSON.stringify({source,shard,prefix,...row})+'\n');
}
const vectors = JSON.parse(fs.readFileSync('scripts/fixtures/c1008-recycle-cases.json','utf8'));
const endpoint = http.createServer(async (req,res) => {
  const u=new URL(req.url,'http://fixture.invalid'); res.setHeader('Content-Type','application/json');
  let body;
  if(u.pathname==='/fixture/register') {let raw='';for await(const chunk of req)raw+=chunk;Object.assign(active.statuses['server2-temp'],JSON.parse(raw));body={};}
  else if(u.pathname==='/fixture/exit-next'){active.exitNext=true;body={};}
  else if(u.pathname==='/api/projects')body=[{id:'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1',name:'Antiphon',archivedAt:null,localRepositoryPath:null,gitRepositoryUrl:'https://github.com/michal-ciechan/Antiphon.git'}];
  else if (u.pathname === '/api/agent-tasks') {
    // Historical B/D consumers request all rows; C uses the two closures.
    const kind=u.searchParams.get('landPending')==='true'?'land':u.searchParams.get('status')==='Queued,Dispatched,Working,Blocked'?'open':'all';
    active.censusReads??=[];active.censusReads.push({path:req.url,kind});
    body=active.taskScopes?.[u.searchParams.get('projectId')]?.[kind]??{...vectors.emptyTasks,scope:{projectId:u.searchParams.get('projectId'),unscoped:'include'}};
  }
  else if (u.pathname.startsWith('/api/session-runners/')) {
    const runner=u.pathname.split('/')[3];
    if(req.method==='POST') {
      let raw='';for await(const chunk of req)raw+=chunk;
      const command=JSON.parse(raw);active.httpEvents??=[];active.httpEvents.push({runner,path:u.pathname,command});
      if(u.pathname.endsWith('/drain/clear'))Object.assign(active.statuses[runner],{draining:false,retireWhenIdle:false,retiredAt:null,redirectTo:null});
      else Object.assign(active.statuses[runner],{draining:true,retireWhenIdle:command.retireWhenIdle,redirectTo:command.redirectTo});
    }
    if(runner==='server2-temp'&&req.method==='GET'&&active.retirementSequence){
      active.retirementReads=(active.retirementReads||0)+1;
      if(active.retirementReads===2)Object.assign(active.statuses[runner],vectors.tempRetiredAbsent,{buildVersion:previousSha,available:true,dispatchEligible:true,runnerSessions:0});
      if(active.retirementReads>=3)Object.assign(active.statuses[runner],vectors.tempRetiredAbsent,{buildVersion:previousSha});
      if(active.exitNext&&!active.exitedByFixture){
        for(const id of containers(active.temp)) {const c=JSON.parse(docker('inspect',id))[0];ownedObject(ownedRoot(root),c);if(c.State.Running)runDocker('stop','--time','1','--',id);}
        active.exitedByFixture=true;
      }
      active.sequenceEvidence??=[];active.sequenceEvidence.push({available:active.statuses[runner].available,retiredAt:active.statuses[runner].retiredAt,exited:!!active.exitedByFixture});
    }
    body=structuredClone(active.statuses[runner]);
    if (runner === 'server2' && active.mainReplacement) {
      const ids=containers(active.main).filter(id=>JSON.parse(docker('inspect',id))[0].Config.Labels['com.docker.compose.service']==='session-runner');
      const live=ids.some(id=>JSON.parse(docker('inspect',id))[0].State.Running);
      if (!live) Object.assign(body,{runnerSessions:null,available:false,dispatchEligible:false});
      else if (ids[0]!==active.originalRunner) body.buildVersion=source;
    }
  } else {res.statusCode=404; body={};}
  res.end(JSON.stringify(body));
});
await new Promise(resolve=>endpoint.listen(0,'127.0.0.1',resolve));
const originUrl='http://127.0.0.1:'+endpoint.address().port;
const shellRoot = (...args) => runDocker('exec',helper,'nsenter','-t','1','-m','-r','-w','--',...args);

function createVolume(name, labels) {
  runDocker('volume','create','--label',label+'='+prefix,...labels.flatMap(x=>['--label',x]),guard(name)); objects.volumes.add(name);
}
function createContainer(f, service, running, names, project=f.main, overrideName='') {
  const args=['run','-d','--init','--network','none','--name',guard(overrideName||f.prefix+'-'+service+'-'+crypto.randomBytes(3).toString('hex')),
    '--label',label+'='+prefix,'--label','com.docker.compose.project='+guard(project),'--label','com.docker.compose.service='+service];
  if(c994&&['session-runner','state-init'].includes(service)) {
    const model=JSON.parse(fs.readFileSync(f.root+'/'+project+'.json'));
    for(const m of model.services[service].volumes) {
      if(m.type==='volume')args.push('--mount','type=volume,source='+guard(model.volumes[m.source].name)+',target='+m.target+(m.volume?.nocopy?',volume-nocopy':''));
      else args.push('--mount','type=bind,source='+m.source+',target='+m.target+(m.read_only?',readonly':''));
    }
    for(const secret of model.services[service].secrets||[])args.push('--mount','type=bind,source='+model.secrets[secret.source].file+',target='+secret.target+',readonly');
    for(const tmpfs of model.services[service].tmpfs||[])args.push('--tmpfs',tmpfs);
  } else names.forEach((name,i)=>args.push('--mount','type=volume,source='+guard(name)+',target='+mounts[i]));
  const id=runDocker(...args,service==='state-init'?serverImage:image,'sleep','infinity'); objects.containers.add(id);
  if (!running) runDocker('stop','--time','1','--',id);
  return id;
}
function cleanupCase(f) {
  if (!f) return;
  const ids=runDocker('ps','-aq','--no-trunc','--filter','label='+label+'='+prefix,'--filter','name='+f.prefix).split('\n').filter(Boolean);
  if (ids.length) {
    const facts=JSON.parse(runDocker('inspect',...ids));
    if(c994)for(const fact of facts)ownedObject(ownedRoot(root),fact);
    if (facts.length!==ids.length || facts.some(c=>c.Config.Labels[label]!==prefix || !c.Name.startsWith('/'+f.prefix))) throw Error('CleanupOwnershipMismatch');
    facts.forEach(c=>objects.containers.add(c.Id));
    runDocker('rm','-f','--',...facts.map(c=>c.Id));
  }
  const present=new Set(allVolumes());
  const names=[...f.names,f.origin].filter(n=>present.has(n)).map(guard);
  if(names.length) runDocker('volume','rm','--',...names);
  for(const id of runDocker('network','ls','-q','--no-trunc','--filter','label='+label+'='+prefix,'--filter','label=com.docker.compose.project='+f.main).split('\n').filter(Boolean)) {
    const fact=JSON.parse(runDocker('network','inspect',id))[0];
    if(fact.Labels[label]!==prefix || fact.Labels['com.docker.compose.project']!==f.main) throw Error('CleanupOwnershipMismatch');
    objects.networks.add(id);runDocker('network','rm',id);
  }
}
function withoutTokenBind(model) {
  const next = structuredClone(model);
  const volumes = next.services['session-runner'].volumes;
  const filtered = volumes.filter(m => m.target !== '/run/antiphon/github-token');
  if (filtered.length !== volumes.length - 1) throw Error('PreviousBindNotRemoved');
  next.services['session-runner'].volumes = filtered;
  return next;
}
function addForeignBind(f) {
  const current = JSON.parse(docker('inspect', f.originalRunner))[0];
  const args = ['run','-d','--init','--network','none','--name',guard(f.prefix+'-foreign-mount'),
    '--label',label+'='+prefix,'--label','com.docker.compose.project='+f.main,'--label','com.docker.compose.service=session-runner'];
  for (const m of current.Mounts) {
    if (m.Type === 'tmpfs') continue;
    if (m.Type === 'volume') args.push('--mount','type=volume,source='+guard(m.Name)+',target='+m.Destination+(m.RW?'':',readonly'));
    else if (m.Type === 'bind') args.push('--mount','type=bind,source='+m.Source+',target='+m.Destination+(m.RW?'':',readonly'));
    else throw Error('ForeignMountType:'+m.Type);
  }
  for (const [target, options] of Object.entries(current.HostConfig.Tmpfs || {})) args.push('--tmpfs', options ? target+':'+options : target);
  const extra = f.root+'/foreign-extra';
  fs.mkdirSync(extra, {recursive:true});
  args.push('--mount','type=bind,source='+extra+',target=/srv/c1008-foreign-extra,readonly');
  runDocker('rm','-f','--',f.originalRunner);
  const id = runDocker(...args, image, 'sleep', 'infinity');
  objects.containers.add(id);
  f.originalRunner = id;
  f.mainStarted = JSON.parse(docker('inspect', id))[0].State.StartedAt;
  return id;
}
function fixture(mainReplacement=true, previousMain=false) {
  cleanupCase(active);
  const setupStart=performance.now();
  const p=prefix+'c'+crypto.randomBytes(4).toString('hex');
  const f={prefix:p,main:p+'main',temp:p+'temp',root:path.join(root,p),mainReplacement,previousMain,op:'c1008'+crypto.randomBytes(16).toString('hex'),cleanupOp:'c994'+crypto.randomBytes(16).toString('hex')};
  f.caches=cacheRoles.map(r=>p+'cache-'+r);
  f.names=[...roles.map(r=>f.main+'_'+r),...roles.map(r=>f.temp+'_'+r),...f.caches,p+'main_work-extra',p+'schoolrevision-staging',p+'openclaw-state'];
  f.origin=p+'origin'; f.statuses={'server2':structuredClone(vectors[mainReplacement?'mainDrained':'mainAccepting']), 'server2-temp':structuredClone(vectors[mainReplacement?'tempAccepting':'tempRetiredAbsent'])};
  f.statuses.server2.buildVersion=mainReplacement?previousSha:source;
  if (!mainReplacement) f.statuses['server2-temp'].buildVersion=previousSha;
  fs.mkdirSync(f.root+'/server/cache',{recursive:true}); fs.mkdirSync(f.root+'/evidence',{recursive:true});
  fs.writeFileSync(f.root+'/temp.env','RUNNER_GROK_STORE_DIR='+f.root+'/grok\nSOURCE_REVISION='+previousSha+'\n');
  fs.writeFileSync(f.root+'/main.env','SOURCE_REVISION='+previousSha+'\n');
  fs.writeFileSync(f.root+'/server/cache/seed-accepted','schema=2\nkind=cold\nsentinel='+p+'\n');
  for (const project of [f.main,f.temp]) {
    for (const role of roles) createVolume(project+'_'+role,['com.docker.compose.project='+project,'com.docker.compose.volume='+role]);
    const production=materialize(f.root,project,project===f.temp);
    const model=structuredClone(production.model);
    cacheRoles.forEach((r,i)=>model.volumes['runner-'+r].name=f.caches[i]);
    for(const [name,service] of Object.entries(model.services)) {
      for(const key of ['build','healthcheck','environment','depends_on','privileged','stop_grace_period','restart','user','entrypoint'])delete service[key];
      Object.assign(service,{image:name==='state-init'?serverImage:image,init:true,command:name==='state-init'?['true']:['sleep','infinity'],labels:{[label]:prefix},networks:{default:null}});
    }
    model.networks={default:{name:project+'_default',labels:{[label]:prefix}}};
    fs.writeFileSync(f.root+'/'+project+'.json',JSON.stringify(model));
    fs.writeFileSync(f.root+'/'+project+'.previous.json',JSON.stringify(withoutTokenBind(model)));
    const resolved=JSON.parse(runDocker('compose','-p',project,'-f',f.root+'/'+project+'.json','config','--format','json'));
    if(JSON.stringify(mountSignature(resolved))!==JSON.stringify(mountSignature(model)))throw Error('ProductionMountSignatureChanged');
    fs.writeFileSync(f.root+'/'+project+'.mount-proof.json',JSON.stringify({productionSignature:production.signature,transformedSignature:mountSignature(resolved),maps:{caches:f.caches,paths:production.paths}}));
  }
  cacheRoles.forEach((r,i)=>createVolume(f.caches[i],['io.antiphon.owner=server2-runner','io.antiphon.cache-schema=1','io.antiphon.cache-role='+r]));
  f.names.slice(11).forEach(n=>createVolume(n,[])); createVolume(f.origin,[]);
  const args=f.names.flatMap((n,i)=>['--mount','type=volume,source='+guard(n)+',target=/v'+i]);
  runDocker('run','--rm','--network','none','--label',label+'='+prefix,...args,
    '--mount','type=volume,source='+guard(f.origin)+',target=/origin',image,'bash','-ceu',
    'chown 1654:1654 /origin; '+f.names.map((n,i)=>`printf 'sentinel:${n}:old\\n' > /v${i}/sentinel; chown 1654:1654 /v${i}; chmod 0700 /v${i}`).join('; '));
  f.before=Object.fromEntries(JSON.parse(runDocker('volume','inspect',...f.names.map(guard))).map(v=>[v.Name,v]));
  fs.writeFileSync(f.root+'/codex/provider-sentinel','inert-provider');fs.writeFileSync(f.root+'/grok/provider-sentinel','inert-grok');
  f.bindHashes=Object.fromEntries(['deploy-key','phone-home','claude-token','gitconfig','codex/provider-sentinel','grok/provider-sentinel'].map(n=>[n,hash(fs.readFileSync(f.root+'/'+n))]));
  f.marker=fs.readFileSync(f.root+'/server/cache/seed-accepted','utf8');
  runDocker('compose','--profile','broker','-p',f.main,'-f',f.root+'/'+(previousMain?f.main+'.previous.json':f.main+'.json'),'up','-d');
  f.originalRunner=containers(f.main).find(id=>JSON.parse(docker('inspect',id))[0].Config.Labels['com.docker.compose.service']==='session-runner');
  f.broker=runDocker('ps','-q','--no-trunc','--filter','label=com.docker.compose.project='+f.main,'--filter','label=com.docker.compose.service=build-slots');
  f.mainStarted=JSON.parse(docker('inspect',f.originalRunner))[0].State.StartedAt;
  f.imageDigest=shared?.digest ?? docker('image','inspect','--format','{{.Id}}',image);
  fs.writeFileSync(f.root+'/server/audit-current.json',JSON.stringify({image:f.imageDigest,policyVersion:1,protocol:2,schema:1}),{mode:0o600});
  if(c994){f.foreign=createContainer(f,'foreign',true,[f.names[11]],f.temp+'-neighbour');f.foreignStarted=JSON.parse(docker('inspect',f.foreign))[0].State.StartedAt;}
  active=f; measured('setup',setupStart); return f;
}
function payload(f,names,expected=true) {
  const args=['run','--rm','--network','none','--label',label+'='+prefix,'--user','1654:1654',
    ...names.flatMap((name,i)=>['--mount','type=volume,source='+guard(name)+',target=/v'+i+',readonly']),image,'bash','-ceu',
    names.map((_,i)=>expected?'cat /v'+i+'/sentinel':'test ! -e /v'+i+'/sentinel').join('; ')];
  const values=runDocker(...args).split('\n');
  if(expected&&(values.length!==names.length||names.some((n,i)=>values[i]!=='sentinel:'+n+':old')))throw Error('PayloadChanged:'+names);
}
function preservation(f) {
  const retained=[...(c994?roles.map(r=>f.main+'_'+r):[f.main+'_runner-state']),...f.caches,...f.names.slice(11)];
  const observed=JSON.parse(runDocker('volume','inspect',...retained.map(guard)));
  for (const n of retained) {if (JSON.stringify(observed.find(v=>v.Name===n))!==JSON.stringify(f.before[n])) throw Error('GenerationChanged:'+n);}
  payload(f,retained);
  for(const [name,digest] of Object.entries(f.bindHashes))if(hash(fs.readFileSync(f.root+'/'+name))!==digest)throw Error('BindPayloadChanged:'+name);
  if (fs.readFileSync(f.root+'/server/cache/seed-accepted','utf8')!==f.marker) throw Error('MarkerChanged');
  if (!JSON.parse(runDocker('inspect',f.broker))[0].State.Running) throw Error('BrokerStopped');
  if(c994){
    const main=JSON.parse(runDocker('inspect',f.originalRunner))[0],foreign=JSON.parse(runDocker('inspect',f.foreign))[0];
    if(!main.State.Running||main.State.StartedAt!==f.mainStarted)throw Error('MainChanged');
    if(!foreign.State.Running||foreign.State.StartedAt!==f.foreignStarted)throw Error('ForeignNeighbourChanged');
    if(docker('image','inspect','--format','{{.Id}}',image)!==f.imageDigest)throw Error('AuditImageChanged');
  }
}
async function host(f,name,version='C',options={}) {
  active=f;
  const hostCase=options.hostCase||(f.mainReplacement?'deploy-parent':'retire-temp-runner');
  if(version==='C'&&!f.mainReplacement&&hostCase==='retire-temp-runner'&&!options.resume&&!options.dryRun&&!options.prepareOnly){
    const preview=await host(f,name+'-preview',version,{...options,dryRun:true});
    if(!preview.accepted)return {...preview,name};
  }
  const dest=f.root+'/evidence/'+hostCase; fs.mkdirSync(dest,{recursive:true});
  const transformed=scripts[version].replaceAll('antiphon-runner-temp',f.temp).replaceAll('antiphon-runner-cache-',f.prefix+'cache-').replaceAll('antiphon-runner',f.main);
  for(const file of ['c1008-retirement.sh','c1008-content-audit.sh','c1008-volume-metadata.sh']){
    const module=fs.readFileSync('scripts/'+file,'utf8').replaceAll('antiphon-runner-temp',f.temp).replaceAll('antiphon-runner-cache-',f.prefix+'cache-').replaceAll('antiphon-runner',f.main);
    fs.writeFileSync(f.root+'/'+file,module,{mode:0o600});
  }
  const compose = (project, file) => `if [ -n "\${C1008_COMPOSE_DIR:-}" ]; then command docker compose -p '${project}' -f "\$C1008_COMPOSE_DIR/${file}" "\$@"; else command docker compose -p '${project}' -f '${f.root}/${project}.json' "\$@"; fi`;
  const injected=`
SERVER2_ROOT='${f.root}/server'; ROOT='${f.root}'; EVIDENCE_ROOT='${f.root}/evidence'; CASE_DIR="$EVIDENCE_ROOT/$CASE"
SERVER2_ENV='${f.root}/main.env'; SERVER2_TEMP_ENV='${f.root}/temp.env'; C849_READY="$SERVER2_ROOT/cache/seed-accepted"
C1008_CONTEXT=${hostCase==='retire-temp-containers'?"''":'default'}; C1008_OPERATION="\${C1008_OPERATION:-${f.op}}"; C1008_PROJECT_ID=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1; C1008_RESUME=${options.resume?1:0}; C1008_DRY_RUN="\${C1008_DRY_RUN:-${options.dryRun&&hostCase!=='retire-temp-containers'?1:0}}"; C1008_CLEANUP_OPERATION='${options.cleanupOperation||''}'
export ANTIPHON_VOLUME_RETIREMENT_APPLY="enabled-\${C1008_OPERATION}"
C1609_RETIREMENT_FILE='${f.root}/c1008-retirement.sh'; C1609_CONTENT_AUDIT_FILE='${f.root}/c1008-content-audit.sh'; C1609_VOLUME_METADATA_FILE='${f.root}/c1008-volume-metadata.sh'
C994_VERSION=1; C994_OPERATION="\${C994_OPERATION:-${f.cleanupOp}}"; C994_PROJECT='${f.temp}'; C994_PROJECT_ID=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1; C994_RETIRED_AT=2026-10-03T09:30:00Z; C994_DRY_RUN=${options.dryRun?1:0}
DEPLOY_KEY='${f.root}/deploy-key'; PHONE_HOME_SECRET='${f.root}/phone-home'; CLAUDE_OAUTH_TOKEN_PATH='${f.root}/claude-token'; GIT_IDENTITY_PATH='${f.root}/gitconfig'; CODEX_HOME_PATH='${f.root}/codex'; RUNNER_GROK_STORE_DIR='${f.root}/grok'
GITHUB_TOKEN_DIR_PATH='${f.root}/github-token'
C590_TEMP_RETIRED_AT=2026-10-03T09:30:00Z; RUNNER_GIT_USER_NAME=Fixture; RUNNER_GIT_USER_EMAIL=fixture@example.invalid
mkdir -p "$CASE_DIR"
exec 3>'${f.root}/${name}.trace'; export BASH_XTRACEFD=3; set -x
detect_lane() { LANE=host; }
ensure_dirs() { mkdir -p "$CASE_DIR"; }
ensure_checkout() { :; }; ensure_runner_boot_files() { :; }; retire_c590_leftovers() { :; }; broker_sha12() { echo aaaaaaaaaaaa; }
SERVER2_COMPOSE='${f.root}/server2-compose.yml'; SERVER2_TEMP_COMPOSE='${f.root}/server2-compose.temp.yml'
cp -f -- '${f.root}/${f.main}.json' "\$SERVER2_COMPOSE"
cp -f -- '${f.root}/${f.temp}.json' "\$SERVER2_TEMP_COMPOSE"
c1008_compose_source() { mkdir -p -- "\$2" || return 2; if [ "\$1" = '${previousSha}' ] && [ '${f.previousMain?1:0}' = 1 ]; then cp -f -- '${f.root}/${f.main}.previous.json' "\$2/docker-compose.server2-runner.yml" && cp -f -- '${f.root}/${f.temp}.previous.json' "\$2/docker-compose.server2-runner.temp.yml"; else cp -f -- "\$SERVER2_COMPOSE" "\$2/docker-compose.server2-runner.yml" && cp -f -- "\$SERVER2_TEMP_COMPOSE" "\$2/docker-compose.server2-runner.temp.yml"; fi; }
compose_host() { ${compose(f.main,'docker-compose.server2-runner.yml')}; }; compose_temp() { ${compose(f.temp,'docker-compose.server2-runner.temp.yml')}; }
c849_lock() { :; }; c849_prepare() { :; }; c849_require_ready() { :; }
sudo() { [ "$1" = -n ] && shift; if [ "$1" = install ]; then mkdir -p "\${@: -1}"; elif [ "$1" = readlink ] && [[ "\${@: -1}" = '${f.root}/'* ]]; then command "$@"; elif [ "$1" = df ] && [ '${options.lowDisk?1:0}' = 1 ]; then printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\\nfixture 10000000 1 1000 99%% /fixture\\n'; else command docker exec '${helper}' nsenter -t 1 -m -r -w -- "$@"; fi; }
df() { if [ '${options.lowDisk?1:0}' = 1 ]; then printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\\nfixture 10000000 1 1000 99%% /fixture\\n'; else command docker exec '${helper}' nsenter -t 1 -m -r -w -- df "$@"; fi; }
# The preview's timeout invokes Docker directly. Keep its real timeout, name
# and nonce, and mark it for recovery if the driver dies.
timeout() {
  if [ "\${3:-}" = docker ] && [ "\${4:-}" = run ]; then
    command timeout "\${@:1:4}" --label '${label}=${prefix}' "\${@:5}"
  else command timeout "$@"; fi
}
docker() {
  for argument in "$@"; do if [[ "$argument" == *antiphon-runner* ]]; then return 97; fi; done
  if [ "$1:$2" = image:inspect ]; then
    case "$*" in *antiphon-server2/session-testing:*) printf '%s\n' '${f.imageDigest}' ;; *) command docker "$@" ;; esac
  elif [ "$1" = ps ] && [ '${options.censusError?1:0}' = 1 ]; then return 77
  elif [ "$1" = ps ]; then command docker "$@" --filter '${renderDockerPsFilterValue(label, prefix)}'
  elif [ "$1:$2" = volume:rm ]; then
    n=0; [ ! -f '${f.root}/rm-count' ] || n="$(cat '${f.root}/rm-count')"
    if [ '${options.failAt||0}' -gt 0 ] && [ "$n" = '${(options.failAt||0)-1}' ]; then return 77; fi
    command docker "$@" || return $?
    printf '%s\\n' "$((n+1))" > '${f.root}/rm-count'
  elif [ "$1" = rm ] && [ "${options.containerFailAt||0}" -gt 0 ]; then
    n=0; [ ! -f '${f.root}/container-rm-count' ] || n="$(cat '${f.root}/container-rm-count')"
    if [ "$n" = '${(options.containerFailAt||0)-1}' ]; then return 77; fi
    command docker "$@" || return $?; printf '%s\n' "$((n+1))" > '${f.root}/container-rm-count'
  elif [ "$1" = rm ] && [ '${options.replaceAfterRm?1:0}' = 1 ]; then
    command docker "$@" || return $?
    command docker compose -p '${f.temp}' -f '${f.root}/${f.temp}.json' up -d >> "$CASE_DIR/command.log" 2>&1
  elif [ "$1" = create ]; then
    shift
    if [ '${options.rootAudit?1:0}' = 1 ]; then arguments=(); for a in "$@"; do if [ "$a" = 1654:1654 ]; then a=0:0; fi; arguments+=("$a"); done; set -- "\${arguments[@]}"; fi
    command docker create --label '${label}=${prefix}' --network none --mount 'type=volume,source=${f.origin},target=/origin,readonly' "$@"
  else command docker "$@"; fi
}
build_server2_images() {
  compose_host up -d --no-build >> "$CASE_DIR/command.log" 2>&1 || write_result false FixtureComposeFailed 2
  if declare -F c1008_record_recreated >/dev/null; then
    c1008_record_recreated
    container="$(command docker ps -q --filter 'label=com.docker.compose.project=${f.main}' --filter label=com.docker.compose.service=session-runner)"
    c1008_verify_tmp "$container"
  fi
  write_result ${options.partialUp?'false FixtureVerificationInterrupted 2':"true '' 0"}
}
`;
  // Only the top-level trap saves ec here. Preserve its body, including seed cleanup on newer scripts.
  const anchor="\ntrap 'ec=$?;";
  const hits=transformed.split(anchor).length-1;
  if(hits!==1)throw Error('RecycleTrapAnchorMissing:'+hits);
  const script=f.root+'/'+name+'.sh'; fs.writeFileSync(script,transformed.replace(anchor,injected+'\n'+anchor));
  if(options.prepareOnly)return script;
  const env={...process.env,C590_CASE:hostCase,C590_SHA:source,C590_RUN:'c1008real',C590_REEXEC:'1',C604_SERVER_ORIGIN:originUrl};
  const start=performance.now();
  const outcome=await boundedChild('bash',[script],{env},90000,name);
  measured(name,start);
  fs.writeFileSync(f.root+'/'+name+'.log',(outcome.stdout||'')+(outcome.stderr||''));
  const result=JSON.parse(fs.readFileSync(dest+'/c590-result.json','utf8'));
  const journalPath=f.root+'/server/recycle/'+f.op+'.json';
  const journal=fs.existsSync(journalPath)?JSON.parse(fs.readFileSync(journalPath)):null;
  const cleanupPath=dest+'/temp-containers.json';const cleanup=fs.existsSync(cleanupPath)?JSON.parse(fs.readFileSync(cleanupPath)):null;
  return {cleanup,name,version,exit:outcome.code,diagnosis:result.diagnosis,accepted:result.accepted,journal,output:outcome.stdout||'',f};
}
function record(result,check) {
  check(result); preservation(result.f);
  const fact={name:result.name,version:result.version,exit:result.exit,diagnosis:result.diagnosis,accepted:result.accepted,operation:result.f.op,journal:result.journal};
  results.push(fact); console.log('C1008_REAL '+JSON.stringify({...fact,journal:undefined,elapsedMilliseconds:performance.now()-startedAt}));
}
const refused = r => {if(r.exit!==2||r.accepted!==false)throw Error('ExpectedRefusal:'+r.name); payload(r.f,roles.slice(0,3).map(x=>(r.f.mainReplacement?r.f.main:r.f.temp)+'_'+x));};
// c1008_audit_checked refuses as "<code> audit check=..."; the leading code is the verdict.
function gitRefusal(r) {
  refused(r);
  const text=String(r.diagnosis||'');
  const code=text.split(' ')[0];
  if(!['RecycleUnpublishedWork','RecycleWorktreeDirty','RecycleGitAuditUnknown'].includes(code)||!text.startsWith(code+' audit check='))throw Error('GitVerdictWrong:'+text);
}
const reclaimed = r => {if(r.exit!==0||!r.accepted)throw Error('ExpectedSuccess:'+r.name+':'+r.diagnosis);};
function assertRemovals(r,count) {if(Object.values(r.journal.volumes).filter(v=>v.outcome==='removed').length!==count)throw Error('RemovalCount:'+r.name);}
function gitGraph(f,variant,project=f.main) {
  const work=project+'_work';
  const args=['run','--rm','--network','none','--user','1654:1654','--label',label+'='+prefix,
    '--mount','type=volume,source='+work+',target=/work','--mount','type=volume,source='+f.origin+',target=/origin',
    '--mount','type=bind,source='+(session??root)+'/git,target=/seed,readonly',image,'bash','-c'];

  let fault='';
  if (['linked','detached','branch','bare','tag'].includes(variant)) {
    fault='git -C /work/repo commit --allow-empty -qm B; ';
    if (variant==='branch') fault+='git -C /work/repo branch unpublished; git -C /work/repo checkout -q --detach HEAD~1; ';
    if (variant==='tag') fault+='git -C /work/repo tag unpublished; git -C /work/repo reset -q --hard HEAD~1; ';
    if (variant==='linked'||variant==='detached') fault+=`git -C /work/repo worktree add -q ${variant==='detached'?'--detach':'-b unpublished-linked'} '/work/linked space' HEAD; git -C /work/repo reset -q --hard HEAD~1; `;
    if (variant==='bare') fault+='git clone -q --mirror /work/repo /work/bare.git; git -C /work/bare.git remote set-url origin /origin; git -C /work/bare.git branch unpublished HEAD; git -C /work/bare.git update-ref refs/heads/master HEAD~1; git -C /work/repo reset -q --hard HEAD~1; ';
  } else if (variant==='dirty') fault='echo dirty >> /work/repo/file; ';
  else fault="git -C /work/repo worktree add -q --detach '/work/linked clean' HEAD; git clone -q /origin /work/standalone; git clone -q --mirror /origin /work/bare.git; ";
  runDocker(...args,'set -e; export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null; cp -a /seed/work/repo /work/; cp -a /seed/origin/. /origin/; '+fault);
}
async function c994Wrapper(f,phase) {
  const cleanupScript=await host(f,phase+'-cleanup-template','C',{hostCase:'retire-temp-containers',prepareOnly:true});
  const recycleScript=await host(f,phase+'-recycle-template','C',{prepareOnly:true});
  // Unit 65: the rolling deploy is the deploy-server2 command (scripts/antiphon deploy-server2); it keeps the script's C727_TEST_*
  // fixture seams. It names the production projects; the bridge below maps this fixture's temp project back in the cleanup
  // receipt it copies (the deleted script copy was text-transformed instead).
  fs.writeFileSync(f.root+'/operator-token','inert-fixture-operator');
  // The wrapper's offline prerequisite seam requires both a verifier and owned state.
  const wrapperState=f.root+'/wrapper-state.json';fs.writeFileSync(wrapperState,'{}');
  // Unit 68: the deploy-server2 command's verifier seam starts this adapter directly (--case <case> [--manifest <path>]; it was
  // wrapper-bridge.ps1 under pwsh), with the same steps, outputs, files and exit codes. Not run on server2.
  const bridge=f.root+'/wrapper-bridge.mjs';
  const cfg={temp:f.temp,source,originUrl,root:f.root,cleanupScript,recycleScript,cwd:process.cwd(),prefix:f.prefix,main:f.main};
  fs.writeFileSync(bridge,`#!/usr/bin/env node
import fs from 'node:fs';
import path from 'node:path';
import cp from 'node:child_process';
import crypto from 'node:crypto';
const cfg=${JSON.stringify(cfg)};
const argv=process.argv.slice(2);
const flag=name=>{const i=argv.indexOf(name);return i>=0?argv[i+1]:undefined;};
const kase=flag('--case'),manifest=flag('--manifest');
const eq=(a,b)=>String(a??'').toLowerCase()===String(b).toLowerCase();
const inherit=(file,args,env)=>{const r=cp.spawnSync(file,args,{stdio:'inherit',env:env??process.env});if(r.error)throw r.error;return r.status??1;};
const lines=text=>{const l=text.replace(/\\r\\n/g,'\\n').split('\\n');if(l.length&&l[l.length-1]==='')l.pop();return l;};
const post=async(url,body)=>{const r=await fetch(url,{method:'POST',...(body===undefined?{}:{headers:{'Content-Type':'application/json'},body})});if(!r.ok)throw Error('POST '+url+' '+r.status);};
async function main(){
  if(kase==='rollout-lock'){
    process.stdout.write('C1008_LOCKED\\n');
    await new Promise(done=>{process.stdin.once('data',done);process.stdin.once('end',done);});
    return 0;
  }
  if(kase==='temp-project-absent')return inherit('docker',['ps','-aq','--no-trunc','--filter','label=com.docker.compose.project='+cfg.temp]);
  const m=JSON.parse(fs.readFileSync(manifest,'utf8'));
  if(kase==='host-jq-prerequisite'){
    if(String(m.sourceSha)!==cfg.source||!/^c727[0-9a-f]{12}$/i.test(String(m.runId??''))||String(m.mode)!=='check'
      ||!['drain-temp','retire-temp','deploy-temp'].some(p=>eq(m.phase,p)))return 2;
    process.stdout.write(JSON.stringify({schema:1,lane:'host',mode:m.mode,lookupPath:'/usr/local/bin/jq',path:'/usr/local/bin/jq',
      version:'jq-1.7.1',digest:'5942c9b0934e510ee61eb3e30273f1b3fe2590df93933a93d7c58b81d19c8ff5',
      uid:0,gid:0,permissions:'755',trueExit:0,falseExit:1,installed:false,outcome:'existing'})+'\\n');
    return 0;
  }
  const env={...process.env,C590_CASE:kase,C590_SHA:String(m.sourceSha??''),C590_RUN:String(m.runId??''),C590_REEXEC:'1',C604_SERVER_ORIGIN:cfg.originUrl};
  let code;
  if(kase==='retire-temp-containers'){
    env.C994_OPERATION=String(m.tempContainerCleanup?.operationId??'');
    code=inherit('bash',[cfg.cleanupScript],env);
    if(code===2){
      const r=JSON.parse(fs.readFileSync(cfg.root+'/evidence/retire-temp-containers/c590-result.json','utf8'));
      if(eq(r.diagnosis,'TempContainerStillRunning'))await post(cfg.originUrl+'/fixture/exit-next');
    }
  }else if(kase==='retire-temp-runner'){
    env.C1008_OPERATION=String(m.recycle?.operationId??'');
    env.C1008_DRY_RUN=m.recycle?.dryRun?'1':'0';
    let text=fs.readFileSync(cfg.recycleScript,'utf8');
    text=text.split("C1008_CLEANUP_OPERATION=''").join("C1008_CLEANUP_OPERATION='"+String(m.recycle?.cleanupOperationId??'')+"'");
    const file=cfg.root+'/wrapper-recycle.sh';fs.writeFileSync(file,text.replace(/[^\\x00-\\x7f]/g,'?'));
    // The real preview receipt gates apply. A stalled preview cannot borrow
    // the apply budget.
    const preview=m.recycle?.dryRun,seconds=preview?45:100,start=performance.now();
    code=inherit('timeout',['--foreground','--kill-after=5s',seconds+'s','bash',file],env);
    const step=preview?'preview':'apply';
    fs.appendFileSync(cfg.root+'/retire-steps.jsonl',JSON.stringify({step,code,milliseconds:Math.round(performance.now()-start)})+'\\n');
    if(code===124||code===137)throw Error('RD-3 retire-temp '+step+' exceeded '+seconds+'s');
  }else if(kase==='retirement-proof-read'||kase==='temp-retirement-clearable'){
    // Unit 67: the c1609-read-packet command prints the packet scripts/c1609-read-packet.ps1 built. Not run on server2.
    const readArgs=['--operation',String(m.operationId??'')];if(kase==='temp-retirement-clearable')readArgs.push('--clearable');
    const read=cp.spawnSync(cfg.cwd+'/scripts/antiphon',['c1609-read-packet',...readArgs],{stdio:['inherit','pipe','inherit'],encoding:'utf8',env});
    if(read.error)throw read.error;
    let packet=lines(read.stdout).join('\\n')+'\\n';
    if(read.status!==0)throw Error('Fixture read packet refused');
    const encoded=packet.match(/[A-Za-z0-9+\\/]{512,}={0,2}/g)??[];
    if(encoded.length!==1)throw Error('Fixture read packet changed');
    let payload=Buffer.from(encoded[0],'base64').toString('utf8');
    payload=payload.split('antiphon-runner-temp').join(cfg.temp).split('antiphon-runner-cache-').join(cfg.prefix+'cache-').split('antiphon-runner').join(cfg.main);
    packet=packet.split(encoded[0]).join(Buffer.from(payload,'utf8').toString('base64'));
    packet=packet.split('/home/mc/antiphon-server2').join(cfg.root+'/server').split('C1008_PROJECT=antiphon-runner-temp').join('C1008_PROJECT='+cfg.temp);
    const census=cp.spawnSync('bash',[],{input:packet,stdio:['pipe','pipe','inherit'],encoding:'utf8',env});
    if(census.error)throw census.error;
    code=census.status??1;
    for(const line of lines(census.stdout))process.stdout.write(line.split('"'+cfg.temp+'_').join('"antiphon-runner-temp_')+'\\n');
    // Read manifests carry no evidenceRoot. Propagate the real census and its exit.
    return code;
  }else if(kase==='deploy-temp-runner-settings'){
    // The unmodified case dispatcher selects the read-only settings check via C590_CASE.
    code=inherit('bash',[cfg.cleanupScript],env);
  }else if(kase==='deploy-temp-runner'){
    code=inherit('docker',['compose','-p',cfg.temp,'-f',cfg.root+'/'+cfg.temp+'.json','up','-d'],env);
    await post(cfg.originUrl+'/fixture/register',JSON.stringify({available:true,dispatchEligible:true,acceptingNewWork:true,buildVersion:cfg.source}));
  }else if(kase==='runner-cache-seed'||kase==='verify-runner-caches')return 0;
  else return 2;
  if(m.evidenceRoot===undefined||m.evidenceRoot===null||m.evidenceRoot===''){process.stderr.write("Cannot bind argument to parameter 'Path' because it is null.\\n");return 1;}
  const dest=path.join(String(m.evidenceRoot),kase);fs.mkdirSync(dest,{recursive:true});
  if(fs.existsSync(cfg.root+'/evidence/'+kase))fs.cpSync(cfg.root+'/evidence/'+kase,dest,{recursive:true,force:true});
  const receipt=path.join(dest,'temp-containers.json');
  if(kase==='retire-temp-containers'&&fs.existsSync(receipt)){
    const temp=cfg.temp.replace(/[.*+?^\${}()|[\\]\\\\]/g,'\\\\$&');
    const text=fs.readFileSync(receipt,'utf8').replace(new RegExp('"project"(\\\\s*):(\\\\s*)"'+temp+'"','gi'),'"project"$1:$2"antiphon-runner-temp"');
    fs.writeFileSync(receipt,text);
    fs.writeFileSync(path.join(dest,'temp-containers.sha256'),crypto.createHash('sha256').update(fs.readFileSync(receipt)).digest('hex').toUpperCase());
  }
  return code;
}
main().then(code=>process.exit(code),e=>{process.stderr.write(String(e?.stack??e)+'\\n');process.exit(1);});
`,{mode:0o755});
  const env={...process.env,ANTIPHON_API:originUrl,ANTIPHON_TASK_TOKEN:'',ANTIPHON_OPERATOR_TOKEN_FILE:f.root+'/operator-token',
    C727_TEST_VERIFY_STUB:bridge,C727_TEST_STATE:wrapperState,C727_TEST_POLL_MS:'5'};
  delete env.C727_TEST_HTTP_STUB;delete env.C727_TEST_WAIT_MS;
  // CARD-2788 provisional server2 maxima: RD-3 66s, individual retirement
  // preview 21s, apply 50s. Keep the overall bound even if the bridge stalls.
  const step={'drain-temp':'RD-2','retire-temp':'RD-3','deploy-temp':'RD-4'}[phase]+' '+phase;
  const start=performance.now();
  const result=await boundedChild(process.cwd()+'/scripts/antiphon',['deploy-server2','--rolling','--sha',source,'--phase',phase,'--wait-idle-minutes','1'],{env},phase==='retire-temp'?130000:phase==='drain-temp'?45000:30000,step);
  measured(step,start);
  if(phase==='retire-temp' && result.code===0){
    const calls=fs.readFileSync(f.root+'/retire-steps.jsonl','utf8').trim().split('\n').map(JSON.parse);
    if(process.env.ANTIPHON_TEST_PHASE_ROOT)fs.appendFileSync(process.env.ANTIPHON_TEST_PHASE_ROOT+'/rd3.jsonl',JSON.stringify({source,prefix,calls})+'\n');
    if(calls.map(c=>c.step).join(',')!=='preview,apply')throw Error('RD-3 missing preview or apply');
  }
  fs.writeFileSync(f.root+'/wrapper-'+phase+'.log',result.stdout+result.stderr);
  if(result.code!==0)throw Error('WrapperFailed:'+phase+':'+result.stdout+result.stderr);
  return result;
}
async function c994Cases() {
  function capture(name,r,check){check(r);preservation(r.f);results.push({name,version:name==='RD-1'?'B':'C',exit:r.exit,diagnosis:r.diagnosis,accepted:r.accepted,cleanup:r.cleanup,journal:r.journal,cleanupAttempts:r.cleanupAttempts,retirementSequence:r.retirementSequence});}
  const tempPrivate=f=>roles.map(role=>f.temp+'_'+role);
  const absent=f=>{if(containers(f.temp).length)throw Error('TempContainersRemain');};
  const stillVolumes=f=>payload(f,tempPrivate(f));
  const sameMain=f=>{const c=JSON.parse(docker('inspect',f.originalRunner))[0];if(c.State.StartedAt!==f.mainStarted)throw Error('MainRestarted');};
  function exitedFixture() {
    const f=fixture(false);f.mainStarted=JSON.parse(docker('inspect',f.originalRunner))[0].State.StartedAt;
    createContainer(f,'session-runner',false,[],f.temp);createContainer(f,'state-init',false,[],f.temp);
    return f;
  }
  if(shard===0||shard===1){
  if(selected('RD-1')){
    const f=exitedFixture();const r=await host(f,'RD-1','D');
    capture('RD-1',r,r=>{refused(r);if(r.diagnosis!=='RecycleComposeMismatch')throw Error('BaselineFirstRefusal:'+r.diagnosis);if(containers(f.temp).length!==2)throw Error('BaselineContainerEffect');stillVolumes(f);sameMain(f);});
  }
  if(selected('RD-2')){
    const f=fixture(false);createContainer(f,'session-runner',true,[],f.temp);createContainer(f,'state-init',false,[],f.temp);
    f.statuses['server2-temp']={...structuredClone(vectors.tempAccepting),buildVersion:previousSha};f.retirementSequence=true;
    await c994Wrapper(f,'drain-temp');absent(f);stillVolumes(f);sameMain(f);
    if(!f.sequenceEvidence.some(s=>s.retiredAt&&s.available&&!s.exited)||!f.sequenceEvidence.some(s=>s.retiredAt&&!s.available&&!s.exited)||!f.exitedByFixture)throw Error('RetirementExitSequenceMissing');
    f.retirementSequence=false;
    const receipts=fs.readdirSync(f.root+'/server/temp-container-retirement').filter(n=>n.endsWith('.json')).map(n=>JSON.parse(fs.readFileSync(f.root+'/server/temp-container-retirement/'+n)));
    const completed=receipts.filter(r=>r.outcome==='completed');
    const refusedAttempts=receipts.filter(r=>r.outcome==='refused'&&r.refusal==='TempContainerStillRunning');
    if(completed.length!==1||refusedAttempts.length!==1||receipts.length!==2)throw Error('DrainReceiptMissing');
    const completedCleanup=completed[0];
    capture('RD-2',{f,exit:0,accepted:true,cleanup:completedCleanup,cleanupAttempts:receipts,retirementSequence:f.sequenceEvidence},()=>{});
    await c994Wrapper(f,'retire-temp');absent(f);sameMain(f);
    const present=new Set(allVolumes());if(tempPrivate(f).some(n=>present.has(n)))throw Error('PrivateVolumesRetained');
    const journals=fs.readdirSync(f.root+'/server/recycle').filter(n=>n.endsWith('.json')).map(n=>JSON.parse(fs.readFileSync(f.root+'/server/recycle/'+n)));
    if(journals.length!==1||!journals[0].cleanupOperationId||journals[0].image!==completedCleanup.image)throw Error('CrossRunImageBindingMissing');
    capture('RD-3',{f,exit:0,accepted:true,journal:journals[0]},()=>{});
    await c994Wrapper(f,'deploy-temp');sameMain(f);
    if(!containers(f.temp).length||f.statuses['server2-temp'].retiredAt!==null||!f.httpEvents.some(e=>e.path.endsWith('/drain/clear')))throw Error('NextDeployAdmissionMissing');
    capture('RD-4',{f,exit:0,accepted:true},()=>{});
  }
  }
  if(shard===0||shard===2){
  if(selected('RD-5')){
    const f=fixture(false);f.mainStarted=JSON.parse(docker('inspect',f.originalRunner))[0].State.StartedAt;
    const r=await host(f,'RD-5');capture('RD-5',r,r=>{reclaimed(r);assertRemovals(r,4);absent(f);sameMain(f);});
  }
  if(selected('RD-6')){
    const f=fixture(false),id=createContainer(f,'session-runner',true,[],f.temp);const before=JSON.parse(docker('inspect',id))[0];
    const r=await host(f,'RD-6','C',{hostCase:'retire-temp-containers'});
    capture('RD-6',r,r=>{refused(r);if(r.diagnosis!=='TempContainerStillRunning')throw Error('LiveContainerAdmitted');const after=JSON.parse(docker('inspect',id))[0];if(!after.State.Running||after.State.StartedAt!==before.State.StartedAt)throw Error('LiveContainerEffect');});
  }
  if(selected('RD-7')){
    const f=exitedFixture();gitGraph(f,'dirty',f.temp);
    reclaimed(await host(f,'RD-7-cleanup','C',{hostCase:'retire-temp-containers'}));
    const r=await host(f,'RD-7','C',{cleanupOperation:f.cleanupOp});
    capture('RD-7',r,r=>{gitRefusal(r);if(!r.diagnosis.startsWith('RecycleWorktreeDirty audit check='))throw Error('DirtyAuditBypassed');absent(f);stillVolumes(f);});
  }
  if(selected('RD-8')){
    const f=exitedFixture();const first=await host(f,'RD-8-partial','C',{hostCase:'retire-temp-containers',containerFailAt:2});
    if(first.exit!==2||first.cleanup.removals.filter(r=>r.outcome==='removed').length!==1||containers(f.temp).length!==1)throw Error('PartialProgressDishonest');
    const remaining=containers(f.temp);f.cleanupOp='c994'+crypto.randomBytes(16).toString('hex');
    const r=await host(f,'RD-8','C',{hostCase:'retire-temp-containers'});
    capture('RD-8',r,r=>{reclaimed(r);if(r.cleanup.removals.map(r=>r.id).join(',')!==remaining.join(','))throw Error('RetrySweptGeneration');absent(f);stillVolumes(f);});
  }
  if(selected('RD-9')){
    const f=exitedFixture();const first=await host(f,'RD-9-replacement','C',{hostCase:'retire-temp-containers',replaceAfterRm:true});
    if(first.exit!==2||!containers(f.temp).length)throw Error('ReplacementNotRefused');
    const before=containers(f.temp).join(',');const r=await host(f,'RD-9','C',{resume:true});
    capture('RD-9',r,r=>{refused(r);if(containers(f.temp).join(',')!==before)throw Error('ResumeRemovedReplacement');stillVolumes(f);});
  }
  if(selected('RD-10')){
    const f=exitedFixture();const before=containers(f.temp).join(',');const r=await host(f,'RD-10','C',{hostCase:'retire-temp-containers',dryRun:true});
    capture('RD-10',r,r=>{reclaimed(r);if(r.cleanup.outcome!=='preview'||containers(f.temp).join(',')!==before)throw Error('PreviewEffect');stillVolumes(f);sameMain(f);});
  }
  }
  const first=world?Number(world.slice(3)):shard===2?5:1,count=world?(world==='RD-2'?3:1):shard===1?4:shard===2?6:10;
  if(results.map(r=>r.name).join(',')!==Array.from({length:count},(_,i)=>'RD-'+(i+first)).join(','))throw Error('C994OutcomeCensusWrong');
}

try {
  if(!shared){
    fs.writeFileSync(root+'/Dockerfile','FROM debian:trixie-slim\nRUN apt-get update && apt-get install -y --no-install-recommends bash git coreutils findutils util-linux ca-certificates jq && rm -r /var/lib/apt/lists/* && mkdir -p /tmp/antiphon-pty-hosts && chmod 1777 /tmp && printf image-asset > /tmp/antiphon-pty-hosts/fixture\nLABEL '+label+'='+prefix+'\n');
    objects.images.add(serverImage); objects.images.add(image); runDocker('build','-t',image,root);
    fs.writeFileSync(root+'/Dockerfile.server','FROM '+image+'\nLABEL '+label+'='+prefix+'\nLABEL io.antiphon.role=server\n');
    runDocker('build','-f',root+'/Dockerfile.server','-t',serverImage,root);
    helper=runDocker('run','-d','--privileged','--pid','host','--network','none','--name',guard(prefix+'-root'),'--label',label+'='+prefix,image,'sleep','infinity'); objects.containers.add(helper);
    shellRoot('test','-d',root);
    realDf=shellRoot('df','-Pk',docker('info','--format','{{.DockerRootDir}}'));
    const graph=`set -e; export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null; git init -q --bare /origin; git init -q -b master /work/repo; git -C /work/repo config user.name Fixture; git -C /work/repo config user.email fixture@example.invalid; git -C /work/repo remote add origin /origin; echo A > /work/repo/file; git -C /work/repo add file; git -C /work/repo commit -qm A; git -C /work/repo push -q origin master; `;
    for(const dir of ['work','origin'])fs.mkdirSync(root+'/git/'+dir,{recursive:true});
    runDocker('run','--rm','--network','none','--label',label+'='+prefix,'--user','1654:1654',
      ...['work','origin'].flatMap(dir=>['--mount','type=bind,source='+root+'/git/'+dir+',target=/'+dir]),image,'bash','-c',graph);
    if(preparing){
      const digest=docker('image','inspect','--format','{{.Id}}',image);
      fs.writeFileSync(root+'/session.json',JSON.stringify({prefix,source,daemon,helper,realDf,scripts,digest}));
      measured('prepare',startedAt);
      await new Promise(resolve=>endpoint.close(resolve));
      process.exit(0);
    }
  }
  if(c994) {await c994Cases();} else {
  if(shard===0||shard===1){
  for (const version of ['B','C']) {
    if(!selected(version+'-default'))continue;
    const f=fixture(); const r=await host(f,version+'-default',version);
    record(r,r=>{reclaimed(r); if(version==='B'){payload(f,roles.slice(0,3).map(x=>f.main+'_'+x));}else{assertRemovals(r,3);payload(f,roles.slice(0,3).map(x=>f.main+'_'+x),false); const runner=containers(f.main).find(id=>JSON.parse(docker('inspect',id))[0].Config.Labels['com.docker.compose.service']==='session-runner'); if(runDocker('exec','-u','1654:1654',runner,'cat','/tmp/antiphon-pty-hosts/fixture')!=='image-asset')throw Error('TmpCopyupMissing'); if(runDocker('exec',runner,'stat','-c','%a','/tmp')!=='1777')throw Error('TmpModeWrong');}});
  }
  for(const service of ['session-runner','state-init']) for(const version of ['B','C']) {
    if(!selected(version+'-null-'+service))continue;
    const f=fixture(false); createContainer(f,service,service==='session-runner',[f.temp+'_work'],f.temp);
    record(await host(f,version+'-null-'+service,version),refused);
  }
  for(const version of ['B','C']) {
    if(!selected(version+'-absent-null'))continue;
    const f=fixture(false); const r=await host(f,version+'-absent-null',version);
    record(r,version==='B'?refused:r=>{reclaimed(r);assertRemovals(r,4);if(roles.some(x=>allVolumes().includes(f.temp+'_'+x)))throw Error('TempVolumeRetained');});
  }
  if(selected('C-four-alreadyAbsent')){
    const f=fixture(false); for(const r of roles)runDocker('volume','rm','--',f.temp+'_'+r);
    record(await host(f,'C-four-alreadyAbsent'),r=>{reclaimed(r);if(Object.values(r.journal.volumes).filter(v=>v.outcome==='alreadyAbsent').length!==4||roles.some(x=>allVolumes().includes(f.temp+'_'+x)))throw Error('AlreadyAbsentWrong');});
  }
  for(const running of [true,false]) {
    if(!selected('C-foreign-'+(running?'running':'stopped')))continue;
    const f=fixture();createContainer(f,'foreign',running,[f.main+'_work'],f.prefix+'foreign');
    record(await host(f,'C-foreign-'+(running?'running':'stopped')),refused);
  }
  if(selected('C-prefix-neighbours')){const f=fixture();record(await host(f,'C-prefix-neighbours'),reclaimed);}
  }
  if(shard===0||shard===2){
  for(const variant of ['linked','detached','branch','bare','tag','dirty','uid0','published']) {
    if(!selected('C-git-'+variant))continue;
    const f=fixture();gitGraph(f,variant);
    record(await host(f,'C-git-'+variant,'C',{rootAudit:variant==='uid0'}),variant==='published'?reclaimed:gitRefusal);
  }
  }
  if(shard===0||shard===3){
  for(const failAt of [2,3]) {
    if(!selected('C-partial-'+(failAt-1)))continue;
    const f=fixture();
    record(await host(f,'C-partial-'+(failAt-1),'C',{failAt}),r=>{if(r.exit!==2||!r.journal)throw Error('PartialMissing');assertRemovals(r,failAt-1);if(r.journal.outcome!=='partial')throw Error('PartialDishonest');});
    const before=Number(fs.readFileSync(f.root+'/rm-count','utf8'));
    record(await host(f,'C-resume-'+(failAt-1),'C',{resume:true}),r=>{reclaimed(r);assertRemovals(r,3);if(Number(fs.readFileSync(f.root+'/rm-count','utf8'))-before!==4-failAt)throw Error('ResumeRedelDeleted');});
  }
  if(selected('C-recreated-volume-intrusion')){
    const f=fixture();await host(f,'prepare-intrusion','C',{failAt:2});createVolume(f.main+'_work',['com.docker.compose.project='+f.main,'com.docker.compose.volume=work']);
    record(await host(f,'C-recreated-volume-intrusion','C',{resume:true}),r=>{if(r.exit!==2||r.diagnosis!=='RecycleResumeMismatch'||Number(fs.readFileSync(f.root+'/rm-count'))!==1)throw Error('GenerationIntrusionAdmitted');});
  }
  for(const foreign of [false,true]) {
    if(!selected(foreign?'C-foreign-recreated-container':'C-recorded-partial-up'))continue;
    const f=fixture();const partial=await host(f,'prepare-partial-up','C',{partialUp:true});if(partial.exit!==2||partial.journal.phase!=='recreating')throw Error('PartialUpNotRecorded');
    if(foreign) {
      const runner=containers(f.main).find(id=>JSON.parse(docker('inspect',id))[0].Config.Labels['com.docker.compose.service']==='session-runner');
      runDocker('stop','--time','1','--',runner);runDocker('rm','--',runner);createContainer(f,'session-runner',true,[...roles.map(r=>f.main+'_'+r),...f.caches]);
    }
    record(await host(f,foreign?'C-foreign-recreated-container':'C-recorded-partial-up','C',{resume:true}),r=>{if(foreign){if(r.exit!==2||r.diagnosis!=='RecycleResumeMismatch')throw Error('UnrecordedContainerAdmitted');}else reclaimed(r);if(Number(fs.readFileSync(f.root+'/rm-count'))!==3)throw Error('PartialUpRedelDeleted');});
  }
  }
  if(shard===0||shard===4){
  if(selected('C-wrapper-absent-host-present')){const f=fixture(false);if(containers(f.temp).length!==0)throw Error('WrapperCensusNotAbsent');fs.writeFileSync(f.root+'/wrapper-absence.json',JSON.stringify({containers:[],retiredAt:f.statuses['server2-temp'].retiredAt}));createContainer(f,'session-runner',true,[f.temp+'_work'],f.temp);record(await host(f,'C-wrapper-absent-host-present'),refused);}
  if(selected('C-census-error-empty')){const f=fixture(false);record(await host(f,'C-census-error-empty','C',{censusError:true}),refused);}
  for(const version of ['B','C']) {
    if(!selected(version+'-low-disk-retire'))continue;
    const f=fixture(false);f.statuses['server2-temp'].runnerSessions=0;
    record(await host(f,version+'-low-disk-retire',version,{lowDisk:true}),version==='B'?refused:r=>{reclaimed(r);assertRemovals(r,4);});
  }
  if(selected('C-main-reclaim-low-budget')){const f=fixture();record(await host(f,'C-main-reclaim-low-budget','C',{lowDisk:true}),r=>{if(r.exit!==2||r.diagnosis!=='CacheDiskLow')throw Error('AllocationGateOrderWrong');assertRemovals(r,3);if(containers(f.main).some(id=>JSON.parse(docker('inspect',id))[0].Config.Labels['com.docker.compose.service']==='session-runner'))throw Error('AllocatedAfterLowBudget');});}
  if(selected('C-previous-generation-main')){
    const f=fixture(true,true);
    record(await host(f,'C-previous-generation-main'),r=>{
      reclaimed(r);assertRemovals(r,3);
      const line='C1008_GENERATION project='+f.main+' previous='+previousSha+' target='+source+' previousMounts=10 targetMounts=11';
      if(!r.output.includes(line))throw Error('GenerationLine:'+r.name);
      const runners=containers(f.main).filter(id=>JSON.parse(docker('inspect',id))[0].Config.Labels['com.docker.compose.service']==='session-runner');
      if(runners.length!==1)throw Error('ReplacementRunnerCount:'+runners.length);
      const token=JSON.parse(docker('inspect',runners[0]))[0].Mounts.find(m=>m.Destination==='/run/antiphon/github-token');
      if(!token||token.Type!=='bind'||token.RW!==false)throw Error('TokenBindMissing');
    });
  }
  if(selected('C-previous-generation-foreign-mount')){
    const f=fixture(true,true);
    const id=addForeignBind(f);
    record(await host(f,'C-previous-generation-foreign-mount'),r=>{
      refused(r);
      if(r.diagnosis!=='RecycleContainerStateUnknown'||r.journal!==null)throw Error('ForeignMountJournal:'+r.diagnosis);
      const generationLine='C1008_GENERATION project='+f.main+' previous='+previousSha+' target='+source+' previousMounts=10 targetMounts=11';
      if(!r.output.includes(generationLine))throw Error('GenerationLine:'+r.name);
      const trace=fs.readFileSync(f.root+'/C-previous-generation-foreign-mount.trace','utf8');
      if(trace.split('\n').some(line=>line.includes(id)&&/(^|[^A-Za-z])stop([^A-Za-z]|$)/.test(line)))throw Error('ForeignMountStopped');
      if(trace.split('\n').some(line=>/\bvolume\b/.test(line)&&/\brm\b/.test(line)&&roles.slice(0,3).some(role=>line.includes(f.main+'_'+role))))throw Error('ForeignMountVolumeRemoved');
      const inspected=JSON.parse(docker('inspect',id))[0];
      if(!inspected.State.Running||inspected.State.StartedAt!==f.mainStarted)throw Error('ForeignMountInspect');
    });
  }
  }
  const expected=world?[world.startsWith('C-partial-')?2:1,world.startsWith('B-')?1:0]:shard?[[0,0],[12,4],[8,0],[7,0],[7,1]][shard]:[34,5];
  if(results.length!==expected[0]||results.filter(r=>r.version==='B').length!==expected[1]||results.filter(r=>r.version==='C').length!==expected[0]-expected[1]||new Set(results.map(r=>r.name)).size!==expected[0])throw Error('OutcomeCensusWrong');
  }
} catch(e) {failure=e;console.error(e.stack);}
finally {
  const cleanupStart=performance.now();
  const removed=cleanup(root,runDocker);
  for(const [kind,values] of Object.entries(removed))for(const value of values)objects[kind].add(value);
  await new Promise(resolve=>endpoint.close(resolve));
  measured('cleanup',cleanupStart);
  if(process.env.ANTIPHON_TEST_PHASE_ROOT)fs.appendFileSync(process.env.ANTIPHON_TEST_PHASE_ROOT+'/recycle-commands.jsonl',
    JSON.stringify({source,shard,prefix,world,commands:commandTimings.map(({args,milliseconds})=>({verb:args[0],milliseconds}))})+'\n');
  fs.writeFileSync(root+'/evidence.json',JSON.stringify({source,base,shard,world,stages,scriptDigests:{base:hash(c994?scripts.D:scripts.B),changed:hash(scripts.C)},docker:docker('version','--format','{{.Server.Version}}'),compose:docker('compose','version','--short'),prefix,results,failure:failure?.message||null,cleanup:'all recorded containers, volumes, networks and fixture image absent',objects:Object.fromEntries(Object.entries(objects).map(([k,v])=>[k,[...v]])),commands,commandTimings,elapsedMilliseconds:performance.now()-startedAt,shims:['lane/root relocation','private HTTP status/task endpoint','sudo through owned nested-root namespace helper','fixture deployment tag relocation; digest image inspection remains real; origin fixture mount','expensive build/provider startup boundary with real Compose up','controlled rm/ps faults','df capacity only for RD-12'],realDf},null,2));
  console.log((c994?'C994_REAL cases=':'C1008_REAL cases=')+results.length+' base='+results.filter(r=>r.version==='B').length+' changed='+results.filter(r=>r.version==='C').length+' failures='+(failure?1:0)+' cleanup=absent evidence='+root+'/evidence.json');
}
if(failure)process.exit(1);
