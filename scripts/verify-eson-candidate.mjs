import assert from 'node:assert/strict';
import fs from 'node:fs';
import {ComToolLocalRuntime,unwrapProtocolValue} from '../sdk/node/index.mjs';
const pin=JSON.parse(fs.readFileSync(new URL('../src/ComTool.Hosts.Illustrator/Assets/eson-runtime.provenance.json',import.meta.url)));
const runtime=await ComToolLocalRuntime.start({selfHeal:false});
let session;
try {
  console.log('candidate layout',runtime.layout);
  session=await runtime.openSession({launch:false,leaseWaitMs:5000,requiredCapabilities:['script.eval','script.codec.status']});
  const read=async()=>{
    const s=await session.scriptCodecStatus();
    assert.equal(s.ok,true,JSON.stringify(s));
    const v=unwrapProtocolValue(s.result);
    assert.equal(v.expectedSha256,pin.sha256);
    assert.equal(v.embeddedVerified,true);
    return v;
  };
  const run=async(source)=>{
    const r=await session.runEval({kind:'code',source,effects:'unknown',watchdogMs:30000});
    assert.equal(r.classification,'completed',JSON.stringify(r.operation?.error));
    assert.equal(r.exitCode,0);
    return r.value;
  };
  // Invalidate only the COMTool-owned cache under the target lease.
  // No document or application-owned global is modified.
  assert.equal(await run('var g=$.global;delete g.__comtool_v2_eson;delete g.__comtool_v2_eson_sha256;return true;'),true);
  const before=await read();
  assert.equal(before.installed,false);
  assert.equal(before.bootstrapRequired,true);
  const probe='var x=ESON.parse("{\\"a\\":[1,2]}");x.a.push(3);var y=ESON.parse("{\\"a\\":[1,2]}");var strict=false;try{ESON.parse("[01]");}catch(e){strict=true;}return {host:app.version,independent:y.a.length===2,strict:strict,unicode:String.fromCharCode(0x4e2d,0x6587,0xd83d,0xde00)};';
  const value=await run(probe);
  assert.equal(value.independent,true);
  assert.equal(value.strict,true);
  assert.equal(value.unicode,'\u4e2d\u6587\u{1f600}');
  const after=await read();
  assert.equal(after.installed,true);
  assert.equal(after.installedSha256Matches,true);
  assert.equal(after.bootstrapRequired,false);
  assert.deepEqual(await run(probe),value);
  console.log('candidate worker cold bootstrap, warm reuse and embedded release PASS',JSON.stringify({before,after,value}));
} finally {
  try {if(session)await session.releaseLease();}
  finally {await runtime.close();}
}
