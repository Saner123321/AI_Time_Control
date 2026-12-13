using System.Security.Cryptography;
using Aict.Beta;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Aict.Core.Tests;

[TestClass]
public sealed class StudyMaterialsTests {
    static readonly StudyMaterials Rules = new() {
        Folders = [@"D:\课程资料"],
        Files = [@"C:\notes\one file.html"],
        Sites = ["learn.example.org", "example.net/quiz", "bilibili.com", "youtube.com"]
    };

    [TestMethod]
    public void LocalUrlsMatchExactFilesAndDescendantsWithoutLeavingTheAgent() {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows drive paths");
        Rules.Validate();
        var sample = new BrowserSample("Edge", Guid.NewGuid().ToString("N"), "", true, false, null) {
            ActiveTabId = 5, LocalStudyUrl = new Uri(@"D:\课程资料\一\笔记 1.html").AbsoluteUri
        };
        var material = Rules.Apply(sample);
        Assert.AreEqual(5, material.MaterialIdleMinutes);
        Assert.IsNull(material.LocalStudyUrl);
        Assert.IsNull(material.Url);
        new Request { Command = Command.BrowserPulse, Browser = material }.Validate();
        Assert.AreEqual(0, Rules.Apply(sample with { Focused = false }).MaterialIdleMinutes);
        Assert.IsTrue(Rules.MatchesFile("file:///c:/NOTES/one%20file.html#page=1"));
        Assert.IsFalse(Rules.MatchesFile("file:///c:/notes/another.html"));
        Assert.IsFalse(Rules.MatchesFile("file:///D:/课程资料备份/file.html"));
        Assert.IsFalse(Rules.MatchesFile("file:///D:/课程资料/../other/file.html"));
        Assert.IsFalse(Rules.MatchesFile("file:///D:/课程资料/"));
        Assert.IsFalse(Rules.MatchesFile("file://server/share/课程资料/file.html"));
    }

    [TestMethod]
    public void StudySitesRespectVideoClassificationAndRejectLocalPaths() {
        Assert.IsTrue(Rules.MatchesSite("https://sub.learn.example.org/course/1"));
        Assert.IsFalse(Rules.MatchesSite("https://learn.example.org.invalid/course"));
        Assert.IsTrue(Rules.MatchesSite("https://example.net/quiz?attempt=1"));
        Assert.IsFalse(Rules.MatchesSite("https://example.net/quiz2"));
        Assert.IsFalse(Rules.MatchesSite("https://www.bilibili.com/video/BV0000000001"));
        Assert.IsFalse(Rules.MatchesSite("https://m.bilibili.com/video/BV0000000001"));
        Assert.IsFalse(Rules.MatchesSite("https://www.youtube.com/watch?v=M7lc1UVf-VE"));
        Assert.ThrowsExactly<ArgumentException>(() => StudyMaterials.NormalizeSite("file:///D:/notes"));
        Assert.ThrowsExactly<ArgumentException>(() => StudyMaterials.NormalizeSite("D:/notes"));
        Assert.ThrowsExactly<ArgumentException>(() => StudyMaterials.NormalizeSite(@"D:\notes"));
        Assert.ThrowsExactly<ArgumentException>(() => (Rules with { IdleMinutes = 0 }).Validate());
    }

    [TestMethod]
    public void PairedTabletKeepsItsOwnFoldersAndIdleTimeWhenSitesChange() {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows drive paths");
        string dir = Directory.CreateTempSubdirectory().FullName;
        string id = Guid.NewGuid().ToString("N");
        string pairing = DeviceSyncSettings.SettingsPath(id);
        string local = StudyMaterials.SettingsPath(id);
        var config = new DeviceSyncSettings(dir, DeviceSyncSettings.NewKey(), false);
        var key = config.Key();
        string cache = StudyMaterials.SiteCachePath(id, key);
        Directory.CreateDirectory(Path.GetDirectoryName(pairing)!);
        try {
            var tablet = new StudyMaterials { Folders = [@"E:\tablet"], IdleMinutes = 8 };
            AtomicJsonFile.Save(pairing, config);
            AtomicJsonFile.Save(local, tablet);
            var primary = Guid.NewGuid();
            var sender = new StudySiteSync(primary.ToString("N"));
            var receiver = new StudySiteSync(id);
            sender.Publish(dir, key, Rules);
            receiver.Receive(dir, key, primary);
            var effective = StudyMaterials.ReadEffective(id, out bool receiving);
            Assert.IsTrue(receiving);
            Assert.AreEqual(8, effective.IdleMinutes);
            Assert.IsTrue(effective.MatchesFile("file:///E:/tablet/note.html"));
            Assert.IsFalse(effective.MatchesFile("file:///D:/课程资料/note.html"));
            Assert.IsTrue(effective.MatchesSite("https://learn.example.org/"));
            sender.Publish(dir, key, new());
            receiver.Receive(dir, key, primary);
            Assert.IsEmpty(StudyMaterials.ReadEffective(id, out _).Sites);
            Assert.AreEqual(PolicyJson.Serialize(tablet), File.ReadAllText(local));
        } finally {
            File.Delete(pairing);
            File.Delete(local);
            File.Delete(cache);
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void EncryptedStudySyncContainsSitesOnlyAndPropagatesRemovals() {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try {
            var primary = Guid.NewGuid();
            var key = RandomNumberGenerator.GetBytes(32);
            var sync = new StudySiteSync(primary.ToString("N"));
            sync.Publish(dir, key, Rules);
            var file = Directory.GetFiles(dir).Single();
            var data = File.ReadAllBytes(file);
            var received = DeviceSyncEncryption.OpenSites(data, key, primary);
            CollectionAssert.AreEqual(Rules.Sites.ToArray(), received.Sites.ToArray());
            Assert.IsFalse(PolicyJson.Serialize(received).Contains("folders"));
            Assert.IsFalse(PolicyJson.Serialize(received).Contains("files"));
            Assert.ThrowsExactly<InvalidDataException>(() => DeviceSyncEncryption.OpenSites(data, key, Guid.NewGuid()));
            Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => DeviceSyncEncryption.Open(data, key));
            sync.Publish(dir, key, Rules with { Sites = [] });
            Assert.IsEmpty(DeviceSyncEncryption.OpenSites(File.ReadAllBytes(file), key, primary).Sites);
        } finally {
            Directory.Delete(dir, true);
        }
    }
}
