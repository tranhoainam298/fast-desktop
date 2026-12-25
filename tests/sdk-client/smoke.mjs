import { Client } from '@modelcontextprotocol/client';
import { StdioClientTransport } from '@modelcontextprotocol/client/stdio';
import { readFile, writeFile } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import { resolve } from 'node:path';
import { performance } from 'node:perf_hooks';
const exe = resolve(process.argv[2]);
const sdk = process.env.DOTNET_ROOT;
const result = { sdk:'@modelcontextprotocol/client 2.6.0', binary_sha256:createHash('sha256').update(await readFile(exe)).digest('hex'), started:new Date().toISOString(), cases:[] };
const options = {command:exe,args:['--mcp'],env:{DOTNET_ROOT:sdk,DOTNET_ROOT_X64:sdk},stderr:'pipe'};
const checks = [['legacy','legacy'],['auto','auto'],['pinned-modern',{pin:'2026-07-28'}]];
for(const [label,mode] of checks){
 let client=new Client({name:'fast-desktop-external-review',version:'1.0.0'},{versionNegotiation:{mode}});
 const transport=new StdioClientTransport(options);
 try {
   const t=performance.now(); await client.connect(transport);
   const era=client.getProtocolEra();
   const tools=await client.listTools();
   if(tools.tools.length!==14)throw Error('unexpected tools '+tools.tools.length);
   if(era!==(label==='legacy'?'legacy':'modern'))throw Error('wrong era: '+era);
   if(era==='legacy') await client.ping(); else { const again=await client.listTools(); if(again.tools.length!==14) throw Error('modern list repeated mismatch'); }
   const status=await client.callTool({name:'fast_desktop_status',arguments:{}});
   if(status.isError!==true) throw Error('Expected fail-closed status without daemon');
   result.cases.push({label,pass:true,era,tools:tools.tools.length,ms:performance.now()-t,status:'fail-closed'});
 }catch(e){result.cases.push({label,pass:false,error: String(e),code:e?.code??null})}
 finally{try{await client.close()}catch{}}
}
result.finished=new Date().toISOString();
await writeFile(resolve(process.argv[3]),JSON.stringify(result,null,2));
console.log(JSON.stringify(result,null,2));process.exitCode=result.cases.every(x=>x.pass)?0:1;