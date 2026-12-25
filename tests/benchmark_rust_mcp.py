"""Non-GUI A/B: sequential warmed MCP tools/list, no daemon/input."""
import argparse, json, statistics, time
from pathlib import Path
from test_gesture_contracts import McpProcess, initialize_legacy, sha256_file, query_pipe_name, assert_pipe_absent

def trial(exe, n):
    assert_pipe_absent(query_pipe_name(exe))
    samples=[]
    with McpProcess(exe) as client:
        initialize_legacy(client)
        for i in range(n+25):
            t=time.perf_counter_ns()
            result=client.request(i+100,'tools/list',{})
            elapsed=(time.perf_counter_ns()-t)/1e6
            assert len(result['result']['tools'])==14
            if i>=25: samples.append(elapsed)
    assert_pipe_absent(query_pipe_name(exe))
    return samples

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--baseline',type=Path,required=True)
    p.add_argument('--candidate',type=Path,required=True)
    p.add_argument('--evidence',type=Path,required=True)
    args=p.parse_args()
    bins={'csharp':args.baseline.resolve(strict=True),'rust':args.candidate.resolve(strict=True)}
    data={key:{'sha256':sha256_file(exe),'runs':[]} for key,exe in bins.items()}
    for i in range(3):
        for key in (('csharp','rust') if i%2==0 else ('rust','csharp')):
            data[key]['runs'].append(trial(bins[key],250))
    for key, item in data.items():
        assert sha256_file(bins[key])==item['sha256']
        s=sorted(x for run in item['runs'] for x in run)
        item.update(n=len(s),p50_ms=statistics.median(s),p95_ms=s[int(.95*len(s))-1],max_ms=max(s))
    with args.evidence.open('x',encoding='utf-8') as f: json.dump(data,f,indent=2)
    print(json.dumps({k:{x:y for x,y in v.items() if x!='runs'} for k,v in data.items()},indent=2))

if __name__=='__main__': main()
