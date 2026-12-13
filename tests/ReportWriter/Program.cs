using System.IO.Compression;
using EnhancedReactorAI;

static void Check(bool condition, string message)
{
    if (!condition) { throw new InvalidOperationException(message); }
}

string root = Directory.CreateTempSubdirectory("erai-reports-").FullName;
try
{
    string invalid = Path.Combine(root, "not-a-directory");
    File.WriteAllText(invalid, "");
    string round = Guid.NewGuid().ToString("N");
    var writer = new ReportWriter(invalid, root, round);
    const string entry = """{"time":0,"eventId":1,"code":"тест","npcId":1,"targetId":2,"taskId":3,"data":{}}""";
    writer.Append(entry);
    writer.Save("{}", "first");
    Check(writer.Drain() && !writer.Failed, "Fallback failed");
    string path = Path.Combine(root, $"ERAI-{round}.zip");
    Check(writer.Location == path, "Wrong fallback path");
    byte[] original = File.ReadAllBytes(path);
    string partial = Path.ChangeExtension(path, ".partial");
    Directory.CreateDirectory(partial);
    writer.Append(entry.Replace("тест", "second"));
    writer.Save("{}", "second");
    Check(writer.Drain() && writer.Failed && File.ReadAllBytes(path).SequenceEqual(original), "Damaged previous report");
    Directory.Delete(partial);
    writer.Save("{}", "retry");
    Check(writer.Drain(), "Retry timed out");
    using (var archive = ZipFile.OpenRead(path))
    using (var reader = new StreamReader(archive.GetEntry("events.txt")!.Open()))
    {
        Check(reader.ReadLine()!.Contains("тест") && reader.ReadLine()!.Contains("second") && reader.EndOfStream,
            "Incomplete history");
    }
    var blocked = new ReportWriter(invalid, invalid, round);
    blocked.Append(entry);
    blocked.Save("{}", "blocked");
    Check(blocked.Drain() && blocked.Failed, "Missing write error");
    var overflow = new ReportWriter(root, root, Guid.NewGuid().ToString("N"));
    overflow.Append(new string('x', 9 * 1024 * 1024));
    Check(overflow.Status.Contains("dropped=1"), "Unbounded queue");
    string old = Path.Combine(root, $"ERAI-{Guid.NewGuid():N}.zip");
    string foreign = Path.Combine(root, "ERAI-keep.zip");
    foreach (string file in new[] { old, foreign })
    {
        File.WriteAllText(file, "");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-4));
    }
    ReportWriter.Cleanup(root);
    Check(!File.Exists(old) && File.Exists(foreign) && File.Exists(path), "Unsafe retention");
    Console.WriteLine("PASS fallback, atomic replacement, retry, blocked storage, overflow, retention");
}
finally
{
    Directory.Delete(root, recursive: true);
}
