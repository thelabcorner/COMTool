import assert from 'node:assert/strict';import fs from 'node:fs';import vm from 'node:vm';import {createHash} from 'node:crypto';import {dirname,join,resolve} from 'node:path';import {fileURLToPath,pathToFileURL} from 'node:url';
const root=dirname(dirname(fileURLToPath(import.meta.url))),base=join(root,'src/ComTool.Hosts.Illustrator'),asset=fs.readFileSync(join(base,'Assets/eson-runtime.js'),'utf8'),pin=JSON.parse(fs.readFileSync(join(base,'Assets/eson-runtime.provenance.json')));
assert.equal(createHash('sha256').update(asset).digest('hex'),pin.sha256);
const src=fs.readFileSync(join(base,'IllustratorScriptEval.cs'),'utf8');
const template=src.slice(src.indexOf('internal static string BuildEsonInstallerSource()'),src.indexOf('internal static ScriptWrapper BuildWrapper('));
const pieces=[...template.matchAll(/"""([\s\S]*?)"""/g)].map(m=>m[1]);assert.equal(pieces.length,2);
const installer=(pieces[0]+asset+pieces[1]).replaceAll('__CT_ESON_GLOBAL__','__audit_comtool_eson').replaceAll('__CT_ESON_HASH_GLOBAL__','__audit_comtool_eson_hash').replaceAll('__CT_ESON_SHA__',pin.sha256);
const code=[
'(function(){var g=$.global,names=["ESON","__audit_comtool_eson","__audit_comtool_eson_hash"],saved=[],i;for(i=0;i<names.length;i++)saved[i]=[Object.prototype.hasOwnProperty.call(g,names[i]),g[names[i]]];',
'var json=g.JSON,jp=json&&json.parse,js=json&&json.stringify;try{var prior={marker:42};g.ESON=prior;g.__audit_comtool_eson=void 0;g.__audit_comtool_eson_hash=void 0;',
'var status='+installer+';var codec=g.__audit_comtool_eson;var a=codec.parse("{\\"x\\":[1,2]}");a.x.push(3);var b=codec.parse("{\\"x\\":[1,2]}");var strict=false;try{codec.parse("[01]");}catch(e){strict=true;}',
'var repeat='+installer+';var preserves=g.ESON===prior;var same=codec===g.__audit_comtool_eson;var stableJson=g.JSON===json&&(!json||(json.parse===jp&&json.stringify===js));',
'delete g.ESON;delete g.__audit_comtool_eson;delete g.__audit_comtool_eson_hash;var fresh='+installer+';var absent=!Object.prototype.hasOwnProperty.call(g,"ESON");',
'return {ready:status==="comtool-eson-ready"&&repeat==="comtool-eson-ready"&&fresh==="comtool-eson-ready",preserves:preserves,identity:same,globalJson:stableJson,independent:b.x.length===2,strict:strict,absent:absent,roundtrip:codec.stringify(codec.parse("{\\"v\\":[true,null,42]}"))==="{\\"v\\":[true,null,42]}"};',
'}finally{for(i=names.length-1;i>=0;i--){if(saved[i][0])g[names[i]]=saved[i][1];else delete g[names[i]];}}}());'
].join('\n');
const validate=x=>{for(const k of ['ready','preserves','identity','globalJson','independent','strict','absent','roundtrip'])assert.equal(x[k],true,k);};
const ctx=vm.createContext({});vm.runInContext('this.$={global:this};',ctx);validate(vm.runInContext(code,ctx));console.log('COMTool pinned ESON installer VM regression PASS');
if(process.argv.includes('--live')){
 const {createComToolRunner}=await import(pathToFileURL(process.env.COMTOOL_ESON_COMPAT || resolve(root,'../extendscript-toolchain/src/comtool-compat.mjs')).href);
 const com=createComToolRunner({leaseWaitMs:5000});try{const r=await com.run(['eval','--code','return '+code],{timeoutMs:60000});assert.ok(r.ok,JSON.stringify(r));validate(r.result);console.log('COMTool pinned ESON installer live isolated namespace PASS '+JSON.stringify(r.result));}finally{await com.close()}
}
