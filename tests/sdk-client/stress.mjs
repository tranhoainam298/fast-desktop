import { Client } from '@modelcontextprotocol/client';
import { StdioClientTransport } from '@modelcontextprotocol/client/stdio';
import { readFile,writeFile } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import { resolve } from 'node:path';
import { performance } from 'node:perf_hooks';
const exe=resolve(process.argv[2]);const sdk=process.env.DOTNET_ROOT;const getHash=async()=>createHash('sha256').update(await readFile(exe)).digest('hex');
const totalClients=8, requestsPerClient=100, inFlight=4;
const started=performance.now(); const data=await Promise.all(Array.from({length:totalClients},async(_,i)=>{
 const modern=i%2===1; const client=new Client({name:'independent-sdk-stress-'+i,version:'1.0.0'},{versionNegotiation:{mode:modern?'auto':'legacy'}});
 const transport=new StdioClientTransport({command:exe,args:['--mcp'],env:{DOTNET_ROOT:sdk,DOTNET_ROOT_X64:sdk},stderr:'pipe'});
 const durations=[];const errors=[];
 try{await client.connect(transport);if(client.getProtocolEra()!==(modern?'modern':'legacy'))throw Error('wrong era');
 for(let base=0;base<requestsPerClient;base+=inFlight){
  await Promise.all(Array.from({length:Math.min(inFlight,requestsPerClient-base)},async(_,j)=>{
   const t=performance.now();try{const res=await client.listTools();if(res.tools.length!==14)throw Error('tool count '+res.tools.length);durations.push(performance.now()-t);}catch(e){errors.push({request:base+j,message:String(e)});}
  }));
 }
 }catch(e){errors.push({request:-1,message:String(e)})}finally{try{await client.close()}catch{}}
 return {client:i,era:modern?'modern':'legacy',ok:durations.length,errors,durations};
}));
const samples=data.flatMap(x=>x.durations).sort((a,b)=>a-b);const ok=samples.length;const pct=p=>samples[Math.max(0,Math.ceil(samples.length*p)-1)]??null;
const result={sdk:'@modelcontextprotocol/client 2.6.0',binary_sha256:await getHash(),scope:'8 independent MCP stdio clients; listTools only, no daemon or native input, 4 in-flight requests per client',totalClients,requestsPerClient,inFlight,expected:totalClients*requestsPerClient,ok,errors:data.flatMap(x=>x.errors),p50_ms:pct(.5),p95_ms:pct(.95),max_ms:samples.at(-1),wall_ms:performance.now()-started,clients:data.map(({client,era,ok,errors})=>({client,era,ok,errors:errors.length})),raw_samples_ms:samples};
await writeFile(resolve(process.argv[3]),JSON.stringify(result,null,2));console.log(JSON.stringify({...result,raw_samples_ms:undefined},null,2));process.exitCode=(ok===result.expected && !result.errors.length)?0:1;