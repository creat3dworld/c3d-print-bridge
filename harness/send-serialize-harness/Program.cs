// send-serialize-harness — 2026.1212.1006-x2d-send-serialize-ftps-stall
// Dec 12: collar+Revolution both launched to same X2D, raced single
// FTPS pool, both cancelled flat 15m, no progress/start, IDLE.
using System.Reflection;
int pass=0, fail=0;
void Check(string n,bool c){ if(c){pass++;Console.WriteLine("  PASS "+n);}else{fail++;Console.WriteLine("  FAIL "+n);} }
var asm = typeof(C3DBridge.Program).Assembly;
Type T(string n)=>asm.GetType(n) ?? throw new Exception("missing "+n);
object? Call(Type t,string m,params object?[] a)=>t.GetMethod(m,BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public)!.Invoke(null,a);
object? Field(Type t,string n)=>t.GetField(n,BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public)!.GetValue(null);

var gate=T("C3DBridge.Printers.PrinterSendGate");
Call(gate,"ClearForTest");
object?[] a1={"X2D","collar",null}; bool c1=(bool)gate.GetMethod("TryClaim",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,a1)!;
Check("first send claims printer",c1);
object?[] a2={"X2D","revolution",null}; bool c2=(bool)gate.GetMethod("TryClaim",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,a2)!;
Check("second send same printer refused (waits queued)",!c2);
Check("holder named exact",(string?)a2[2]=="collar");
object?[] a3={"P2S","revolution",null}; bool c3=(bool)gate.GetMethod("TryClaim",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,a3)!;
Check("different printer unaffected",c3);
Call(gate,"Release","X2D","revolution");
Check("wrong-job release does not free",(string?)Call(gate,"Holder","X2D")=="collar");
Call(gate,"Release","X2D","collar");
object?[] a4={"X2D","revolution",null}; bool c4=(bool)gate.GetMethod("TryClaim",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,a4)!;
Check("after release next job claims",c4);
Check("stale claim bound 25m",(TimeSpan)Field(gate,"StaleAfter")! == TimeSpan.FromMinutes(25));

var budget=T("C3DBridge.Printers.UploadBudget");
TimeSpan B(long n)=>(TimeSpan)Call(budget,"ForBytes",n)!;
Check("small file floor 120s",B(1024)==TimeSpan.FromSeconds(120));
Check("10MiB sized ~100s floor",B(10*1024*1024)==TimeSpan.FromSeconds(120));
Check("90MiB sized 420s",B(90L*1024*1024)==TimeSpan.FromSeconds(420));
Check("huge capped 720s",B(900L*1024*1024)==TimeSpan.FromSeconds(720));
Check("stall abort 60s",(TimeSpan)Field(budget,"StallAfter")! == TimeSpan.FromSeconds(60));
var token=(TimeSpan)Call(budget,"SendTokenForBytes",90L*1024*1024)!;
Check("send token file-sized, under stale bound",token==TimeSpan.FromSeconds(660) && token < TimeSpan.FromMinutes(25));

var cache=T("C3DBridge.Printers.CachedFileReprint");
Check("cache check bound 20s",(TimeSpan)Field(cache,"CacheCheckTimeout")! == TimeSpan.FromSeconds(20));
var pool=T("C3DBridge.Printers.FtpsPool");
Check("pool wait bound 6m",(TimeSpan)Field(pool,"MaxWait")! == TimeSpan.FromMinutes(6));
var worker=T("C3DBridge.Worker");
Check("install gate stale 20m",(TimeSpan)Field(worker,"StaleTransferAfter")! == TimeSpan.FromMinutes(20));
Check("version full string",C3DBridge.Program.Version=="2026.1212.1006-x2d-send-serialize-ftps-stall");
Console.WriteLine($"send-serialize harness: {pass} pass, {fail} fail");
return fail==0?0:1;
