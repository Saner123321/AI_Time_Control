using Aict.Beta;
using Microsoft.VisualStudio.TestTools.UnitTesting;
namespace Aict.Core.Tests;

[TestClass] public class AtomicJsonFileTests {
    static void InFolder(Action<string> test){string dir=Path.Combine(Path.GetTempPath(),"aict-atomic-test-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);try{test(Path.Combine(dir,"status.json"));}finally{Directory.Delete(dir,true);}}
    [TestMethod] public void ReplaceWritesCompleteJsonAndLeavesNoTemporaryFiles()=>InFolder(path=>{
        File.WriteAllText(path,"old");AtomicJsonFile.Save(path,new{healthy=true});Assert.AreEqual("{\"healthy\":true}",File.ReadAllText(path));Assert.HasCount(1,Directory.GetFiles(Path.GetDirectoryName(path)!));
    });
    [TestMethod] public void TransientReaderLockDoesNotCrashTheStatusWriter()=>InFolder(path=>{
        File.WriteAllText(path,"old");using var locked=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        var release=new Thread(()=>{Thread.Sleep(80);locked.Dispose();});release.Start();AtomicJsonFile.Save(path,new{healthy=true});release.Join();Assert.AreEqual("{\"healthy\":true}",File.ReadAllText(path));
    });
    [TestMethod] public void PermanentFailurePreservesOriginalAndIsReported()=>InFolder(path=>{
        File.WriteAllText(path,"old");using(var locked=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))Assert.IsTrue(Assert.Throws<Exception>(()=>AtomicJsonFile.Save(path,new{healthy=true})) is IOException or UnauthorizedAccessException);
        Assert.AreEqual("old",File.ReadAllText(path));Assert.HasCount(1,Directory.GetFiles(Path.GetDirectoryName(path)!));
    });
}
