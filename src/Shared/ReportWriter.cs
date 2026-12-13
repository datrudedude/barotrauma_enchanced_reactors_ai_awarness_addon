using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EnhancedReactorAI;

// Only immutable strings cross the thread boundary. Never hold the queue lock during IO.
internal sealed class ReportWriter(string primary, string fallback, string round)
{
    private const int MiB = 1024 * 1024;
    private readonly string name = "ERAI-" + round;
    private readonly Queue<(string File, string Line)> queue = new();
    private readonly Queue<string> segments = new();
    private readonly object gate = new();
    private (string Session, string Summary)? pending;
    private Task? worker;
    private FileStream? lease;
    private Task? closing;
    private int queuedBytes, segment, failures;
    private volatile bool suspended;
    private long writtenBytes;
    private long exportMilliseconds;
    private long rotated, dropped;
    private volatile string? directory;
    private volatile string status = "recording";
    private string Folder => name + ".tmp";
    internal string Location => Path.Combine(directory ?? primary, name + ".zip");
    internal bool Failed => failures != 0;
    internal string Status => $"{status}, dropped={Interlocked.Read(ref dropped)}, rotatedSegments={Interlocked.Read(ref rotated)}, IOErrors={failures}, bytes={Interlocked.Read(ref writtenBytes)}, exportMs={Interlocked.Read(ref exportMilliseconds)}";

    internal static void Cleanup(string path) => ReportFiles.Cleanup(path);

    // Keep the lease between batches, including idle time and the final export.
    internal void Finish()
    {
        lock (gate)
        {
            closing ??= (worker ?? Task.CompletedTask).ContinueWith(_ =>
            {
                try { lease?.Dispose(); }
                catch (Exception) { Interlocked.Increment(ref failures); }
            }, TaskScheduler.Default);
        }
    }

    internal void Append(string json, string file = "")
    {
        lock (gate)
        {
            if (closing != null || suspended || queue.Count >= 8192 || queuedBytes + json.Length * 2 > 16 * MiB)
            {
                Interlocked.Increment(ref dropped);
                return;
            }
            queue.Enqueue((file, json));
            queuedBytes += json.Length * 2;
            worker ??= Task.Run(Run);
        }
    }

    internal void Save(string session, string summary)
    {
        lock (gate)
        {
            if (closing != null) { return; }
            suspended = false;
            pending = (session, summary);
            status = "save queued";
            worker ??= Task.Run(Run);
        }
    }

    internal bool Drain() => (closing ?? worker)?.Wait(TimeSpan.FromSeconds(30)) ?? true;

    private void Open()
    {
        foreach (string root in new[] { primary, fallback }.Distinct())
        {
            try
            {
                string full = ReportFiles.Root(root);
                string path = ReportFiles.ReportPath(full, Folder);
                if (Directory.Exists(path)) { continue; }
                Directory.CreateDirectory(path);
                lease = File.Open(Path.Combine(ReportFiles.ReportPath(full, Folder), ReportFiles.Lease),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                directory = full;
                return;
            }
            catch (Exception) { }
        }
        throw new IOException();
    }

    private async Task Run()
    {
        try
        {
            // Batch bursts of events without blocking the caller or running game code here.
            await Task.Delay(100).ConfigureAwait(false);
            Consume();
        }
        catch (Exception error)
        {
            lock (gate)
            {
                failures++;
                status = "writer stopped (" + error.GetType().Name + ")";
                suspended = true;
                worker = null;
            }
        }
    }

    private void Consume()
    {
        int consecutive = 0;
        while (true)
        {
            (string Session, string Summary)? save;
            (string File, string Line)[] batch;
            lock (gate)
            {
                if (queue.Count == 0 && pending == null) { worker = null; return; }
                batch = queue.ToArray();
                queue.Clear();
                queuedBytes = 0;
                save = pending;
                pending = null;
            }
            bool written = false;
            try
            {
                if (directory == null) { Open(); }
                foreach (var group in batch.GroupBy(row => row.File))
                {
                    string file = group.Key;
                    if (file == "")
                    {
                        if (segments.Count == 0 || new FileInfo(ReportFiles.DataPath(directory!, Folder, segments.Last())).Length >= 32 * MiB)
                        {
                            segments.Enqueue($"events-{segment++}.jsonl");
                        }
                        file = segments.Last();
                    }
                    File.AppendAllLines(ReportFiles.DataPath(directory!, Folder, file), group.Select(row => row.Line));
                }
                written = true;
                var files = ReportFiles.RoundFiles(directory!, Folder);
                long bytes = files.Sum(f => f.Length);
                foreach (var file in files)
                {
                    if (bytes <= 256 * MiB) { break; }
                    if (segments.Contains(file.Name) && file.Name != segments.Peek()) { continue; }
                    if (!ReportFiles.TryRotate(directory!, Folder, file.Name)) { continue; }
                    bytes -= file.Length;
                    if (segments.TryPeek(out string? head) && head == file.Name) { segments.Dequeue(); }
                    Interlocked.Increment(ref rotated);
                }
                Interlocked.Exchange(ref writtenBytes, bytes);
                if (save is { } report)
                {
                    long start = System.Diagnostics.Stopwatch.GetTimestamp();
                    Export(report.Session, report.Summary, files);
                    Interlocked.Exchange(ref exportMilliseconds, (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                consecutive = 0;
            }
            catch (Exception error)
            {
                failures++;
                if (!written) { Interlocked.Add(ref dropped, batch.Length); }
                status = "write failed (" + error.GetType().Name + ")";
                if (++consecutive >= 3 || directory == null)
                {
                    lock (gate)
                    {
                        Interlocked.Add(ref dropped, queue.Count);
                        queue.Clear();
                        queuedBytes = 0;
                        pending = null;
                        suspended = true;
                        worker = null;
                    }
                    return;
                }
            }
        }
    }

    private void Export(string session, string summary, FileInfo[] files)
    {
        string temp = ReportFiles.ReportPath(directory!, name + ".partial");
        using (var stream = File.Create(temp))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            void Write(string key, string data)
            {
                using var writer = new StreamWriter(zip.CreateEntry(key).Open());
                writer.WriteLine(data);
            }
            Write("session.json", session);
            Write("summary.txt", summary + Environment.NewLine + $"Dropped records {dropped}, rotated files {rotated}, IO failures {failures}");
            foreach (var file in files.Where(f => f.Name.StartsWith("snapshot_", StringComparison.Ordinal) && File.Exists(f.FullName)))
            {
                zip.CreateEntryFromFile(ReportFiles.DataPath(directory!, Folder, file.Name), "snapshots/" + file.Name);
            }
            foreach (bool readable in new[] { false, true })
            {
                using var writer = new StreamWriter(zip.CreateEntry(readable ? "events.txt" : "events.jsonl", CompressionLevel.Fastest).Open());
                foreach (string path in segments)
                foreach (string line in File.ReadLines(ReportFiles.DataPath(directory!, Folder, path)))
                {
                    if (!readable) { writer.WriteLine(line); continue; }
                    using var doc = System.Text.Json.JsonDocument.Parse(line);
                    var e = doc.RootElement;
                    string Link(string field, string label) =>
                        e.TryGetProperty(field, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number
                            ? $" {label}={value}" : "";
                    writer.WriteLine($"[{e.GetProperty("time")}s] #{e.GetProperty("eventId")} {e.GetProperty("code")}" +
                        Link("npcId", "npc") + Link("targetId", "target") + Link("taskId", "task") +
                        Link("attemptId", "attempt") + Link("threatId", "threat") + Link("planId", "plan") +
                        $" {e.GetProperty("data")}");
                }
            }
        }
        File.Move(ReportFiles.ReportPath(directory!, name + ".partial"), ReportFiles.ReportPath(directory!, name + ".zip"), true);
        status = "saved";
    }
}
