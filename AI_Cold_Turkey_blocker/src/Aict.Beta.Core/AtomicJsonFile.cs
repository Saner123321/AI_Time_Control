using Aict.Core;
namespace Aict.Beta;

public static class AtomicJsonFile {
    public static void Save(string path,object value){
        string json=PolicyJson.Serialize(value),temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                using var writer=new StreamWriter(stream,new System.Text.UTF8Encoding(false),leaveOpen:true);
                writer.Write(json);writer.Flush();stream.Flush(true);
            }
            for(int attempt=0;;attempt++){
                try{File.Move(temp,path,true);return;}
                catch(Exception e)when(attempt<6 && (e is IOException or UnauthorizedAccessException) && (e.HResult&0xffff) is 5 or 32 or 33){Thread.Sleep(20*(attempt+1));}
            }
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
