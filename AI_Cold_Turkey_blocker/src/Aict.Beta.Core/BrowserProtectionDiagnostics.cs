namespace Aict.Beta;

// Observes missing network readiness; it has no process-control capability.
// Website protection loss must never close a browser or a local PDF document.
public sealed record BrowserProtectionGap(string Kind,long DurationMs,string Reason);
public sealed class BrowserProtectionDiagnostics {
    sealed class Gap {public long Since;public bool Reported;}
    readonly Dictionary<string,Gap> gaps=[];
    public BrowserProtectionGap? Observe(string browser,bool required,bool ready,long awakeMs,string reason){
        if(!required||ready){
            if(!gaps.Remove(browser,out var old)||!old.Reported)return null;
            return new("recovered",Math.Max(0,awakeMs-old.Since),required?reason:"not_required");
        }
        if(!gaps.TryGetValue(browser,out var gap)||awakeMs<gap.Since)gaps[browser]=gap=new(){Since=awakeMs};
        if(gap.Reported||awakeMs-gap.Since<5000)return null;
        gap.Reported=true;return new("unavailable",awakeMs-gap.Since,reason);
    }
}
