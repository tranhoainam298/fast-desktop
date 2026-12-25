using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FastDesktop;
internal static class NativeMethods { public static bool IsAuthorizedInteractiveDesktop() => false; }
public class DesktopActionTimeoutException : TimeoutException { public string ErrorCode => "UNKNOWN_OUTCOME"; }
public class DesktopController
{
    private int _running, _peak;
    public int Peak => _peak;
    public ConcurrentDictionary<string,int> Calls { get; } = new();
    public TaskCompletionSource<bool> BlockStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ManualResetEventSlim ReleaseBlock { get; } = new(false);
    public object ExecuteAction(string action, JsonObject args, CancellationToken token, DateTime? deadline)
    {
        string id = args["id"]?.GetValue<string>() ?? "missing";
        int delay = args["delay"]?.GetValue<int>() ?? 0;
        Calls.AddOrUpdate(id,1,(_,n)=>n+1);
        int active=Interlocked.Increment(ref _running);
        int seen;
        do { seen=Volatile.Read(ref _peak); if(active<=seen) break; } while(Interlocked.CompareExchange(ref _peak,active,seen)!=seen);
        try {
            if(action=="block") { BlockStarted.TrySetResult(true); ReleaseBlock.Wait(TimeSpan.FromSeconds(12)); } else Thread.Sleep(delay);
            return new { ok=true,id };
        }
        finally { Interlocked.Decrement(ref _running); }
    }
}

class Program
{
    static int Passed, Failed;
    static void Check(bool ok,string name) { Console.WriteLine((ok?"PASS ":"FAIL ")+name); if(ok)Passed++;else Failed++; }
    static string Code(string response) { try{return JsonNode.Parse(response)?["errorCode"]?.GetValue<string>()??"OK";}catch{return "INVALID_RESPONSE";} }
    static string Req(string id,int timeout,int delay=0,string action="fixture")=>JsonSerializer.Serialize(new { action, timeoutMs=timeout, args=new{id,delay} });
    static async Task Main()
    {
        ThreadPool.GetMinThreads(out var w,out var io); ThreadPool.SetMinThreads(Math.Max(w,32),Math.Max(io,32));
        var fixture=new DesktopController();
        var flags=BindingFlags.NonPublic|BindingFlags.Static;
        var handler=typeof(IpcBridge).GetMethod("HandleAndReleaseAsync",flags)!;
        var slots=(SemaphoreSlim)typeof(IpcBridge).GetField("ClientSlots",flags)!.GetValue(null)!;
        string pipe="fast_desktop_stress_isolated_"+Guid.NewGuid().ToString("N");
        using var total=new CancellationTokenSource(30_000);
        var pending=new ConcurrentBag<Task>();
        int peakSlots=0;
        async Task RunListener()
        {
            try{
              while(!total.IsCancellationRequested)
              {
                await slots.WaitAsync(total.Token);
                NamedPipeServerStream? stream=null;
                try{
                  stream=new NamedPipeServerStream(pipe,PipeDirection.InOut,16,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                  await stream.WaitForConnectionAsync(total.Token);
                  peakSlots=Math.Max(peakSlots,16-slots.CurrentCount);
                  var t=(Task)handler.Invoke(null,new object[]{stream,fixture,total.Token})!;
                  pending.Add(t); stream=null;
                }
                finally{if(stream!=null){stream.Dispose();slots.Release();}}
              }
            }catch(OperationCanceledException)when(total.IsCancellationRequested){}
        }
        var listener=RunListener();
        async Task<(string response,double ms)> Client(string request,int disconnectAfter=-1, string? trailing=null)
        {
            var sw=Stopwatch.StartNew();
            using var client=new NamedPipeClientStream(".",pipe,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(total.Token); deadline.CancelAfter(6000);
            await client.ConnectAsync(deadline.Token);
            await client.WriteAsync(Encoding.UTF8.GetBytes(request+"\n"),deadline.Token);
            if(disconnectAfter>=0)
            {
                await Task.Delay(disconnectAfter,deadline.Token);
                if(trailing!=null) { try { await client.WriteAsync(Encoding.UTF8.GetBytes(trailing),deadline.Token); Console.WriteLine("TRAILING_WRITE_OK"); } catch(IOException ex) { Console.WriteLine("TRAILING_WRITE_FAILED="+ex.GetType().Name); return ("TRAILING_WRITE_FAILED",sw.Elapsed.TotalMilliseconds); } }
                return ("FIXTURE_DISCONNECTED",sw.Elapsed.TotalMilliseconds);
            }
            try{return (await IpcBridge.ReadBoundedLineAsync(client,1<<20,deadline.Token),sw.Elapsed.TotalMilliseconds);}
            catch(Exception e)when(e is IOException or OperationCanceledException){return ("CONNECTION_ENDED:"+e.GetType().Name,sw.Elapsed.TotalMilliseconds);}
        }
        try{
          var stopwatch=Stopwatch.StartNew();
          var normal=await Task.WhenAll(Enumerable.Range(0,16).Select(i=>Client(Req("normal"+i,5000,20))));
          var lat=normal.Select(x=>x.ms).Order().ToArray();
          Check(normal.All(x=>Code(x.response)=="OK"),"16 concurrent clients receive valid response");
          Check(Enumerable.Range(0,16).All(i=>fixture.Calls.TryGetValue("normal"+i,out var n)&&n==1),"each of 16 requests executes exactly once");
          Check(fixture.Peak==1,"native fixture never overlaps");
          Console.WriteLine($"NORMAL_16 total_ms={stopwatch.Elapsed.TotalMilliseconds:F2} latency_p50_ms={lat[7]:F2} latency_p95_ms={lat[15]:F2} accepted_slots_peak={peakSlots}");

          // One blocking action stays active after its short reply deadline. All later
          // requests expire/disconnect while queued; none may run when blocker drains.
          var block=Client(Req("block0",200,1000,"block"));
          await fixture.BlockStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
          var timed=Enumerable.Range(0,8).Select(i=>Client(Req("timed"+i,120,10))).ToArray();
          var disconnected=Client(Req("disconnected",5000,5),80);
          var trailing=Client(Req("trailing",5000,5),80,"{}\n");
          var allTimed=await Task.WhenAll(timed);
          await disconnected; var trailingResult=await trailing; bool trailingSent=trailingResult.response=="FIXTURE_DISCONNECTED"; if(!trailingSent) Console.WriteLine("UNVERIFIED split post-frame trailing bytes receipt (client pipe closed before send completion)");
          var blockResponse=await block;
          Check(Code(blockResponse.response)=="UNKNOWN_OUTCOME","started native fixture times out uncertain");
          Check(allTimed.All(x=>Code(x.response)=="TIMEOUT_BEFORE_START"),"8 queued deadlines classified before-start");
          Console.WriteLine($"TIMEOUT_8 ms_range={allTimed.Min(x=>x.ms):F2}..{allTimed.Max(x=>x.ms):F2} blocker_reply_ms={blockResponse.ms:F2}");
          fixture.ReleaseBlock.Set();
          var after=await Client(Req("recovered",3000,0));
          Check(Code(after.response)=="OK","queue recovers after native fixture drains");
          await Task.Delay(150);
          Check(Enumerable.Range(0,8).All(i=>!fixture.Calls.ContainsKey("timed"+i)),"expired queued actions never execute later");
          Check(!fixture.Calls.ContainsKey("disconnected"),"queued disconnected action never executes");
          Check(!fixture.Calls.ContainsKey("trailing"),"trailing test connection did not dispatch"); if(trailingSent) Console.WriteLine("OBSERVED split trailing frame write succeeded; queued action not dispatched");
          Check(fixture.Calls.TryGetValue("block0",out var bn)&&bn==1,"uncertain action is never retried");

          int callCount=fixture.Calls.Count;
          var bad=await Client("{\"action\":\"fixture\",\"action\":\"fixture\",\"args\":{\"id\":\"duplicate\"}}");
          Console.WriteLine("DUPLICATE_JSON reply="+bad.response);
          Check(Code(bad.response)=="INVALID_ARGUMENT","duplicate JSON returns structured INVALID_ARGUMENT");
          var nested=await Client("{\"action\":\"fixture\",\"args\":{\"id\":\"nested\",\"id\":\"duplicate\"}}");
          Check(Code(nested.response)=="INVALID_ARGUMENT","nested duplicate returns structured INVALID_ARGUMENT");
          Check(fixture.Calls.Count==callCount,"duplicate JSON cases do not dispatch");
          var combined=await Client(Req("combined",5000)+"\n{}");
          Check(!fixture.Calls.ContainsKey("combined") && combined.response.StartsWith("CONNECTION_ENDED"),"combined two frames rejected on actual transport");
          var final=await Client(Req("final",3000));
          Check(Code(final.response)=="OK","connection capacity returns after malformed input");
        } finally{fixture.ReleaseBlock.Set();total.Cancel();await listener; await Task.WhenAll(pending.Select(async t=>{try{await t;}catch(Exception e){Console.WriteLine("HANDLER_EXCEPTION="+e.GetType().Name);}}));}
        Check(slots.CurrentCount==16,"all handler slots restored");
        Console.WriteLine($"RESULT {Passed}/{Passed+Failed} pass, failures={Failed}; fixture_peak={fixture.Peak}; call_count={fixture.Calls.Count}");
        Environment.ExitCode=Failed==0?0:1;
    }
}
