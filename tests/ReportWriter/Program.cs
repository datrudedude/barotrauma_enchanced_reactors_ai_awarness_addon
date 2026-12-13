using System.IO.Compression;
using EnhancedReactorAI;

static void Check(bool condition, string message)
{
    if (!condition) { throw new InvalidOperationException(message); }
}

string sandbox = Directory.CreateTempSubdirectory("erai-reports-").FullName;
string root = Directory.CreateDirectory(Path.Combine(sandbox, "Logs")).FullName;
string Owned(string extension) => Path.Combine(root, $"ERAI-{Guid.NewGuid():N}.{extension}");
string Temp() => Directory.CreateDirectory(Owned("tmp")).FullName;
string Data(string folder) => Path.Combine(folder, "events-0.jsonl");
try
{
    string invalid = Path.Combine(sandbox, "blocked", "Logs");
    File.WriteAllText(Path.GetDirectoryName(invalid)!, "");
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
    string active = Path.ChangeExtension(path, ".tmp");
    Check(File.Exists(Data(active)), "Cleanup removed an idle recording");
    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-4));
    File.WriteAllText(partial, "");
    ReportWriter.Cleanup(root);
    Check(File.Exists(partial) && File.Exists(path), "Cleanup touched a live export");
    writer.Save("{}", "final");
    writer.Finish();
    Check(writer.Drain() && File.Exists(path) && !File.Exists(partial), "Final export failed");

    string abandoned = Temp(), recent = Temp(), unknown = Temp(), locked = Temp();
    File.WriteAllText(Data(abandoned), "");
    File.WriteAllText(Path.Combine(abandoned, "snapshot_0001_timeline.jsonl"), "");
    Directory.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddDays(-4));
    File.WriteAllText(Path.Combine(recent, "snapshot_0002.json"), "");
    File.WriteAllText(Data(unknown), "");
    File.WriteAllText(Path.Combine(unknown, "notes.txt"), "");
    string incomplete = Owned("partial");
    File.WriteAllText(incomplete, "");
    string outside = Path.Combine(sandbox, Path.GetFileName(Owned("partial")));
    File.WriteAllText(outside, "keep");
    ReportWriter.Cleanup(sandbox);
    ReportWriter.Cleanup(Path.Combine(root, "..", "Logs"));
    Check(File.Exists(outside) && File.Exists(incomplete), "Accepted an invalid root");
    using (File.Open(Data(locked), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
    {
        ReportWriter.Cleanup(root);
        Check(File.Exists(Data(locked)), "Removed a locked file");
        Check(!ReportFiles.TryRotate(root, Path.GetFileName(locked), "events-0.jsonl"), "Rotated a locked file");
    }
    Check(!Directory.Exists(active) && !Directory.Exists(abandoned) && !Directory.Exists(recent) &&
        !File.Exists(incomplete) && File.Exists(path), "Temporary retention failed");
    Check(File.Exists(Data(unknown)) && File.Exists(Path.Combine(unknown, "notes.txt")), "Touched a mixed folder");
    Check(!ReportFiles.TryRotate(root, Path.GetFileName(unknown), "notes.txt") &&
        !ReportFiles.TryRotate(root, Path.GetFileName(locked), Path.GetRelativePath(locked, outside)) &&
        !ReportFiles.TryRotate(root, Path.GetFileName(locked), outside) && File.Exists(outside), "Unsafe rotation");
    Check(ReportFiles.TryRotate(root, Path.GetFileName(locked), "events-0.jsonl"), "Allowed rotation failed");
    ReportWriter.Cleanup(root);
    Check(!Directory.Exists(locked), "Empty folder survived cleanup");

    string external = Directory.CreateDirectory(Path.Combine(sandbox, "external")).FullName;
    string sentinel = Path.Combine(external, Path.GetFileName(Owned("partial")));
    File.WriteAllText(sentinel, "keep");
    File.WriteAllText(Data(external), "keep");
    string linkedRoot = Path.Combine(Directory.CreateDirectory(Path.Combine(sandbox, "other")).FullName, "Logs");
    string linkedTemp = Owned("tmp");
    if (OperatingSystem.IsWindows())
    {
        // Junctions exercise reparse point handling without requiring symlink privileges.
        foreach (var link in new[] { linkedRoot, linkedTemp })
        {
            var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true
            };
            start.Environment["ERAI_TEST_LINK"] = link;
            start.Environment["ERAI_TEST_TARGET"] = external;
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:ERAI_TEST_LINK -Target $env:ERAI_TEST_TARGET -ErrorAction Stop | Out-Null");
            using var process = System.Diagnostics.Process.Start(start)!;
            process.WaitForExit();
            Check(process.ExitCode == 0 && Directory.Exists(link), "Junction creation failed");
        }
    }
    else
    {
        Directory.CreateSymbolicLink(linkedRoot, external);
        Directory.CreateSymbolicLink(linkedTemp, external);
    }
    ReportWriter.Cleanup(linkedRoot);
    ReportWriter.Cleanup(root);
    Check(Directory.Exists(linkedTemp) && File.Exists(sentinel) && File.Exists(Data(external)), "Followed a directory redirect");
    Check(!ReportFiles.TryRotate(root, Path.GetFileName(linkedTemp), "events-0.jsonl"), "Rotated through a redirect");
    Directory.Delete(linkedRoot);
    Directory.Delete(linkedTemp);
    Console.WriteLine("PASS directory redirect isolation");
    try
    {
        string mixed = Temp();
        File.CreateSymbolicLink(Data(mixed), outside);
        ReportWriter.Cleanup(root);
        Check(File.Exists(Data(mixed)) && File.Exists(outside), "Followed a file redirect");
        Console.WriteLine("PASS symlink isolation");
    }
    catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 1314)
    {
        Console.WriteLine("SKIP symlinks require Windows Developer Mode or elevation");
    }
    Console.WriteLine("PASS fallback, export recovery, overflow, retention, active and locked files, rotation and containment");
}
finally
{
    Directory.Delete(sandbox, recursive: true);
}
