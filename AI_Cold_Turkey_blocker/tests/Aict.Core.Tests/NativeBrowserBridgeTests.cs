using System.IO.Pipes;
using Aict.Beta;
using Aict.Contracts;
using Aict.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
namespace Aict.Core.Tests;

[TestClass] public class NativeBrowserBridgeTests {
    static BrowserSample Sample(int version)=>new("Edge",new string('a',32),new string('b',64),true,false,"example.com"){TransportVersion=version};
    static async Task Exercise(Func<NamedPipeServerStream,Task,int[],CancellationToken,Task> test){
        string name="aict-native-test-"+Guid.NewGuid().ToString("N");
        using var server=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous);
        using var client=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
        using var limit=new CancellationTokenSource(5000);var waiting=server.WaitForConnectionAsync(limit.Token);await client.ConnectAsync(limit.Token);await waiting;
        int[] forwarded=[0];
        var run=NativeBrowserBridge.Run(client,client,s=>{Interlocked.Increment(ref forwarded[0]);return Task.FromResult(new Response(true,"OK","test",BrowserPlan:new([],false)));},wakeInterval:TimeSpan.FromMilliseconds(60),ct:limit.Token);
        try{await test(server,run,forwarded,limit.Token);}finally{limit.Cancel();server.Dispose();try{await run;}catch(OperationCanceledException){}catch(IOException){}catch(InvalidDataException){}}
    }
    static Task Send(Stream stream,int version,CancellationToken ct)=>PipeFrames.WriteAsync(stream,PolicyJson.Serialize(Sample(version)),PipeFrames.MaxRequestBytes,ct);
    static async Task<Response> Read(Stream stream,CancellationToken ct)=>PolicyJson.Parse<Response>(await PipeFrames.ReadAsync(stream,PipeFrames.MaxResponseBytes,ct));
    [TestMethod] public Task NegotiatedWakeRequiresARealNewSample()=>Exercise(async(server,_,count,ct)=>{
        await Send(server,1,ct);Assert.AreEqual("OK",(await Read(server,ct)).Code);
        Assert.AreEqual("PULSE_REQUIRED",(await Read(server,ct)).Code);Assert.AreEqual(1,count[0]);
        Assert.AreEqual("PULSE_REQUIRED",(await Read(server,ct)).Code);Assert.AreEqual(1,count[0],"Wake must never replay a cached acknowledgement");
        await Send(server,1,ct);Response response;do{response=await Read(server,ct);}while(response.Code=="PULSE_REQUIRED");Assert.AreEqual("OK",response.Code);Assert.AreEqual(2,count[0]);
    });
    [TestMethod] public Task LegacyWorkerDoesNotReceiveUnsolicitedFrames()=>Exercise(async(server,_,count,ct)=>{
        await Send(server,0,ct);Assert.AreEqual("OK",(await Read(server,ct)).Code);
        var next=Read(server,ct);Assert.IsFalse(await Task.WhenAny(next,Task.Delay(200,ct))==next);
        await Send(server,0,ct);Assert.AreEqual("OK",(await next).Code);Assert.AreEqual(2,count[0]);
    });
    [TestMethod] public Task DisconnectEndsBridgeWithoutReplayingProof()=>Exercise(async(server,run,count,ct)=>{
        await Send(server,1,ct);await Read(server,ct);server.Dispose();await run.WaitAsync(TimeSpan.FromSeconds(2),ct);Assert.AreEqual(1,count[0]);
    });
    [TestMethod] public Task UnsupportedTransportDoesNotReachService()=>Exercise(async(server,run,count,ct)=>{
        await Send(server,2,ct);await Assert.ThrowsAsync<InvalidDataException>(async()=>await run);Assert.AreEqual(0,count[0]);
    });
}
