using Aict.Contracts;
using Aict.Core;
namespace Aict.Beta;

// Never replay a cached browser sample: a wake only asks for a fresh sample.
public static class NativeBrowserBridge {
    public static async Task Run(Stream input,Stream output,Func<BrowserSample,Task<Response>> forward,Action<BrowserSample>? observed=null,TimeSpan? wakeInterval=null,CancellationToken ct=default){
        bool wake=false;var interval=wakeInterval??TimeSpan.FromMilliseconds(1500);
        while(true){
            var read=PipeFrames.ReadAsync(input,PipeFrames.MaxRequestBytes,ct);
            string json;
            while(true){
                try{json=wake?await read.WaitAsync(interval,ct):await read;break;}
                catch(TimeoutException){await PipeFrames.WriteAsync(output,"{\"ok\":true,\"code\":\"PULSE_REQUIRED\"}",1024*1024,ct);}
                catch(EndOfStreamException){return;}
            }
            var sample=PolicyJson.Parse<BrowserSample>(json);
            if(sample.TransportVersion is <0 or >1)throw new InvalidDataException("Unsupported native heartbeat protocol");
            observed?.Invoke(sample);
            var response=await forward(sample);
            wake=response.Ok&&sample.TransportVersion==1;
            await PipeFrames.WriteAsync(output,PolicyJson.Serialize(response),1024*1024,ct);
        }
    }
}
