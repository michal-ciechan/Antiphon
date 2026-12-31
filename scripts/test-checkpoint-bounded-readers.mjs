import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import cp from 'node:child_process';
import { randomBytes } from 'node:crypto';
const [repo,dll,mode,shape,delayArgument]=process.argv.slice(2);
const preReadDelayMs=delayArgument===undefined?0:Number(delayArgument);
if(mode!=='project') throw new Error('the only probe mode is project');
if(!Number.isInteger(preReadDelayMs)||preReadDelayMs<0||preReadDelayMs>10000)
 throw new Error('pre-read delay must be an integer from 0 to 10000 ms');
const held=shape==='held';
const nonce=randomBytes(16).toString('hex');
const fixture=fs.mkdtempSync(path.join(os.tmpdir(),'antiphon-c1199-reader-'));
fs.mkdirSync(path.join(fixture,'bin'));
if(held) cp.execFileSync('mkfifo',[path.join(fixture,'fixture.csproj')]);
else fs.writeFileSync(path.join(fixture,'fixture.csproj'),'<Project><ItemGroup><ProjectReference Include="child.csproj" /></ItemGroup></Project>');
// The probe is the script harness host in its own build output (checkpoint-bounded-reader); test-helpers.txt beside the
// tool build says where (tests/Shared/TestHelpers.targets). Unit 20 deleted the pwsh probe and run-checkpoint.ps1's own
// readers with it.
const record=path.join(path.dirname(dll),'test-helpers.txt');
const helper=fs.readFileSync(record,'utf8').split(/\r?\n/).find(line=>/[\\/]Antiphon\.ScriptHarnessHost\.csproj\|/.test(line));
if(!helper) throw new Error('Antiphon.ScriptHarnessHost is not a helper of the build at '+record);
const host=helper.slice(helper.indexOf('|')+1);
if(!fs.existsSync(host)) throw new Error('Antiphon.ScriptHarnessHost is not built: '+host+' is missing');
const args=['exec',host,'checkpoint-bounded-reader',dll,mode,fixture,held?'held':'ordinary',String(preReadDelayMs),nonce];
const child=cp.spawn('dotnet',args,{detached:true,stdio:['ignore','pipe','pipe']});
let stdout='',stderr='',expired=false;
child.stdout.on('data',d=>stdout+=d); child.stderr.on('data',d=>stderr+=d);
const bound=4000;
// Project acceptance times only the real read; this separate ceiling rescues a stuck child.
const watchdogMs=30000;
const start=Date.now();
const timer=setTimeout(()=>{expired=true;try{process.kill(-child.pid,'SIGKILL')}catch(e){if(e.code!=='ESRCH')throw e}},watchdogMs);
const result=await new Promise((resolve,reject)=>{child.on('error',reject);child.on('close',(code,signal)=>resolve({code,signal}))});
clearTimeout(timer);
const survivor=false;
try{process.kill(-child.pid,'SIGKILL')}catch(e){if(e.code!=='ESRCH')throw e}
let readElapsedMs=null,delayElapsedMs=null,timingValid=false,timingError=null;
const records=stderr.split(/\r?\n/).filter(line=>line.startsWith('C1381_READ'));
if(records.length!==1) timingError='expected exactly one project timing record';
else {
 const match=/^C1381_READ ([0-9a-f]{32}) (project) (ordinary|held) (0|[1-9][0-9]*) (0|[1-9][0-9]*)$/.exec(records[0]);
 if(!match||match[1]!==nonce||match[2]!==mode||match[3]!==shape) timingError='invalid project timing binding';
 else {
  const read=Number(match[4]),delay=Number(match[5]);
  if(!Number.isSafeInteger(read)||!Number.isSafeInteger(delay)) timingError='invalid project timing duration';
  else {readElapsedMs=read;delayElapsedMs=delay;timingValid=true;}
 }
}
console.log(JSON.stringify({mode,held,bound,watchdogMs,elapsed:Date.now()-start,nonce,preReadDelayMs,
 readElapsedMs,delayElapsedMs,timingValid,timingError,expired,survivor,...result,stdout,stderr}));
// Neither a valid timing receipt nor an expected refusal can excuse watchdog rescue or a survivor.
// Thread.Sleep and the probe Stopwatch are different clocks; one 15.6 ms Windows tick can land early.
const projectTimingFailed=!timingValid||readElapsedMs>=bound||delayElapsedMs<preReadDelayMs-16;
process.exitCode=expired||survivor||result.code!==0||projectTimingFailed?1:0;
fs.rmSync(fixture,{recursive:true});
