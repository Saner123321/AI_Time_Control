using System.Security.Cryptography;
using System.Text.Json;
using Aict.Beta;
using Aict.Core;

internal static class DeviceSyncWorker {
    public static async Task Run(string runId,Func<Request,Task<Response>> call,CancellationToken stop) {
        string path=DeviceSyncSettings.SettingsPath(runId),statusPath=DeviceSyncSettings.StatusPath(runId);
        var deviceId=Guid.ParseExact(runId,"N");
        var studySync=new StudySiteSync(runId);
        string? previous=null,previousPolicy=null,previousFile=null;
        long policyRevision=0;
        DateTimeOffset? mergedAt=null;
        var readFrames=new Dictionary<Guid,string>();
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(12));
        do {
            if(!File.Exists(path))continue;
            string message;
            try {
                var config=PolicyJson.Parse<DeviceSyncSettings>(File.ReadAllText(path));
                var key=config.Key();
                string prefix=DeviceSyncEncryption.FilePrefix(key);
                if(!Directory.Exists(config.Folder))throw new DirectoryNotFoundException("同步文件夹暂时不可访问，继续本机计时。");
                string ownFile=Path.Combine(config.Folder,prefix+runId+".bin");
                if(ownFile!=previousFile){previous=null;previousPolicy=null;previousFile=ownFile;mergedAt=null;readFrames.Clear();}
                var response=await call(new(){Command=Command.DeviceSync,Sync=new(deviceId,config.PublishRules)});
                if(!response.Ok||response.Sync is null)throw new InvalidOperationException(response.Message);
                var outgoing=response.Sync;
                var notices=new List<string>();
                var publishers=new List<Guid>();
                bool conflictingPrimary=false;
                var matches=Directory.EnumerateFiles(config.Folder,prefix+"*.bin")
                    .Where(file=>!file.Equals(ownFile,StringComparison.OrdinalIgnoreCase)
                        &&Guid.TryParseExact(Path.GetFileNameWithoutExtension(file).AsSpan(prefix.Length),"N",out _))
                    .Take(9).ToArray();
                if(matches.Length>8)throw new InvalidDataException("同步文件夹内的设备记录太多。");
                foreach(string file in matches) {
                    stop.ThrowIfCancellationRequested();
                    using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    if(input.Length>DeviceSyncEncryption.MaxFrameBytes+28)throw new InvalidDataException("同步文件超出大小上限。");
                    byte[] encrypted=new byte[(int)input.Length];
                    input.ReadExactly(encrypted);
                    var incoming=DeviceSyncEncryption.Open(encrypted,key);
                    if(Path.GetFileName(file)!=prefix+incoming.DeviceId.ToString("N")+".bin")throw new InvalidDataException("同步文件与设备标识不一致。");
                    var peer=await call(new(){Command=Command.DeviceSync,Sync=new(deviceId,config.PublishRules,incoming)});
                    if(!peer.Ok||peer.Sync is null)throw new InvalidOperationException(peer.Message);
                    outgoing=peer.Sync;
                    if(incoming.WebsiteRules is not null)publishers.Add(incoming.DeviceId);
                    if(peer.Code is "SYNC_PRIMARY_CHANGED" or "SYNC_TWO_PRIMARY")conflictingPrimary=true;
                    string digest=Convert.ToHexString(SHA256.HashData(encrypted));
                    if(peer.Code is "SYNC_MERGED" or "SYNC_RULES_APPLIED" or "SYNC_RULES_QUEUED" or "SYNC_WAITING_LOCAL_EDIT"
                        &&readFrames.GetValueOrDefault(incoming.DeviceId)!=digest) {
                        readFrames[incoming.DeviceId]=digest;
                        mergedAt=DateTimeOffset.UtcNow;
                    }
                    notices.Add(peer.Message);
                }
                string policy=PolicyJson.Sha256(PolicyJson.Serialize(outgoing.WebsiteRules));
                if(previousPolicy!=policy){policyRevision=outgoing.Revision;previousPolicy=policy;}
                outgoing=outgoing with{Revision=policyRevision};
                string current=PolicyJson.Sha256(PolicyJson.Serialize(outgoing));
                if(previous!=current||!File.Exists(ownFile)) {
                    string temp=ownFile+"."+Guid.NewGuid().ToString("N")+".tmp";
                    try{File.WriteAllBytes(temp,DeviceSyncEncryption.Seal(outgoing,key));File.Move(temp,ownFile,true);}
                    finally{if(File.Exists(temp))File.Delete(temp);}
                    previous=current;
                }
                message=notices.Count==0?response.Message:string.Join(" ",notices.Distinct());
                try {
                    if(config.PublishRules && publishers.Count==0)
                        studySync.Publish(config.Folder,key,StudyMaterials.ReadLocal(runId));
                    else if(!config.PublishRules && !conflictingPrimary && publishers.Count==1)
                        studySync.Receive(config.Folder,key,publishers[0]);
                } catch(Exception error) when(error is IOException or UnauthorizedAccessException or ArgumentException
                    or CryptographicException or JsonException or FormatException or InvalidDataException) {
                    message+=" 学习网站同步失败，稍后自动重试。";
                }
            }catch(OperationCanceledException)when(stop.IsCancellationRequested){return;}
            catch(CryptographicException){message="无法验证同步文件。请确认两台设备使用相同配对密钥。";}
            catch(Exception e)when(e is IOException or ArgumentException or FormatException or UnauthorizedAccessException or JsonException or InvalidOperationException or OperationCanceledException){
                message="同步暂未完成，本机继续计时。"+e.Message;
            }
            try{AtomicJsonFile.Save(statusPath,new DeviceSyncStatus(DateTimeOffset.UtcNow,message,mergedAt));}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        }while(await timer.WaitForNextTickAsync(stop));
    }
}
