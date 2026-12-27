import fs from 'node:fs';
import cp from 'node:child_process';
import os from 'node:os';
import {fileURLToPath} from 'node:url';
import {ownedDaemon} from './c994-real-custody.mjs';

// The same census recovers an interrupted world. Compose can recreate a volume
// without our label. Accept only its exact recorded project/role pair in that case.
export function cleanup(root,d) {
  if(!/^\/tmp\/(?:c1008|c994)-real-[A-Za-z0-9]+$/.test(root||'')||fs.realpathSync(root)!==root)throw Error('FixtureRootRefused');
  const ledger=JSON.parse(fs.readFileSync(root+'/ownership.json','utf8'));
  const prefix=ledger.prefix,label=prefix.startsWith('c994rd')?'io.antiphon.c994-real':'io.antiphon.c1008-real';
  if(ledger.schema!==1||!/^(?:c1008|c994)rd[0-9a-f]{16}$/.test(prefix)||! /^[0-9a-f]{40}$/.test(ledger.source))throw Error('FixtureLedgerRefused');
  if(!d) {
    d=(...args)=>cp.execFileSync('docker',args,{encoding:'utf8',timeout:30000}).trim();
    const [name,id]=d('info','--format','{{.Name}} {{.ID}}').split(' ');
    ownedDaemon(name,os.hostname(),fs.existsSync('/.dockerenv'));
    if(id!==ledger.daemon)throw Error('FixtureDaemonMismatch');
  }
  const projects=new Set(fs.readdirSync(root).filter(n=>n.startsWith(prefix)&&/^(?:c1008|c994)rd[0-9a-f]{16}c[0-9a-f]{8}$/.test(n)).flatMap(n=>[n+'main',n+'temp']));
  const mark=['--filter','label='+label+'='+prefix];
  const list=(...args)=>d(...args).split('\n').filter(Boolean);
  const containers=()=>list('ps','-aq','--no-trunc',...mark);
  const volumes=()=>list('volume','ls','-q').filter(name=>name.startsWith(prefix));
  const networks=()=>list('network','ls','-q','--no-trunc',...mark);
  const images=()=>list('image','ls','--format','{{.Repository}}:{{.Tag}}',...mark).filter(tag=>tag===prefix+':server'||tag===prefix+':fixture');
  const ids=containers(),names=volumes(),nets=networks(),tags=images();
  if(names.length)for(const v of JSON.parse(d('volume','inspect',...names))) {
    if(v.Labels?.[label]===prefix)continue;
    const project=v.Labels?.['com.docker.compose.project'],role=v.Labels?.['com.docker.compose.volume'];
    if(!projects.has(project)||!['work','runner-tmp','dind-data','runner-state'].includes(role)||v.Name!==project+'_'+role)throw Error('VolumeOwnership');
  }
  if(nets.length)for(const net of JSON.parse(d('network','inspect',...nets))) {
    if(!projects.has(net.Labels['com.docker.compose.project']))throw Error('NetworkOwnership');
  }
  if(ids.length)d('rm','-f','--',...ids);
  if(names.length)d('volume','rm','--',...names);
  if(nets.length)d('network','rm',...nets);
  if(tags.length)d('image','rm',...tags.sort().reverse());
  if(containers().length||volumes().length||networks().length||images().length)throw Error('FixtureResidue');
  return {containers:ids,volumes:names,networks:nets,images:tags};
}

if(process.argv[1]===fileURLToPath(import.meta.url)) {
  const removed=cleanup(process.argv[2]);
  console.log('C1008_RECOVERY '+JSON.stringify(removed)+' absent');
}
