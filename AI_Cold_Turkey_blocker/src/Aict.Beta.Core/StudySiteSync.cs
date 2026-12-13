using Aict.Core;

namespace Aict.Beta;

// Separate encrypted files let older clients keep reading the original quota and policy frames.
public sealed class StudySiteSync(string runId) {
    string? publishedPath;
    string? publishedJson;

    static string FileName(string folder, byte[] key, Guid primary) =>
        Path.Combine(folder, DeviceSyncEncryption.FilePrefix(key) + "sites-" + primary.ToString("N") + ".bin");

    public void Publish(string folder, byte[] key, StudyMaterials settings) {
        var frame = new StudySites(Guid.ParseExact(runId, "N"), settings.Sites);
        string path = FileName(folder, key, frame.DeviceId);
        string json = PolicyJson.Serialize(frame);
        if (publishedPath == path && publishedJson == json && File.Exists(path)) return;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllBytes(temp, DeviceSyncEncryption.SealSites(frame, key));
            File.Move(temp, path, true);
        } finally {
            if (File.Exists(temp)) File.Delete(temp);
        }
        publishedPath = path;
        publishedJson = json;
    }

    public void Receive(string folder, byte[] key, Guid primary) {
        string path = FileName(folder, key, primary);
        if (!File.Exists(path)) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > DeviceSyncEncryption.MaxFrameBytes + 28) throw new InvalidDataException("学习网站同步文件过大。");
        byte[] data = new byte[stream.Length];
        stream.ReadExactly(data);
        var frame = DeviceSyncEncryption.OpenSites(data, key, primary);
        string cache = StudyMaterials.SiteCachePath(runId, key);
        if (!File.Exists(cache) || File.ReadAllText(cache) != PolicyJson.Serialize(frame))
            AtomicJsonFile.Save(cache, frame);
    }
}
