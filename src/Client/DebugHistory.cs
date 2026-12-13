#if DEBUG
using System;
using System.Globalization;
using System.IO;
using System.Text;
using Barotrauma;

namespace EnhancedReactorAI;

// The panel groups and evicts entries. Spool the original events separately so long
// sessions can be exported without keeping an unbounded list or retaining entities.
internal sealed class DebugHistory : IDisposable
{
    private readonly Action<string> report;
    private StreamWriter? writer;
    private string? failure;
    internal long Count { get; private set; }

    internal DebugHistory(Action<string> report)
    {
        this.report = report;
        try
        {
            var file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            writer = new StreamWriter(file, new UTF8Encoding(false), 16384);
            writer.WriteLine($"Enhanced Reactor AI {typeof(DebugHistory).Assembly.GetName().Version} | Barotrauma {typeof(GameMain).Assembly.GetName().Version}");
            writer.WriteLine($"Recording started {DateTimeOffset.UtcNow:O}");
            writer.WriteLine("Unpaused seconds\tNPC\tSource / target\tEvent");
        }
        catch (Exception error) { Failed(error); }
    }

    internal void Record(DebugTelemetry.Entry entry, Character? npc, Entity? source)
    {
        if (writer == null) { return; }
        try
        {
            string actor = npc == null ? "-" : DebugTelemetry.Name(npc);
            string target = source == null ? "-" : DebugTelemetry.Name(source);
            writer.WriteLine($"{entry.Time.ToString("F3", CultureInfo.InvariantCulture)}\t{Clean(actor)}\t{Clean(target)}\t{Clean(entry.Text)}");
            Count++;
        }
        catch (Exception error) { Failed(error); }
    }

    private static string Clean(string text) => text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');

    internal void Save()
    {
        if (writer == null) { report($"ERAI history unavailable: {failure}"); return; }
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(root)) { root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
            if (string.IsNullOrEmpty(root)) { throw new IOException("Cannot locate the user folder."); }
            string path = Export(Path.Combine(root, "EnhancedReactorAI"));
            report($"ERAI saved {Count} events: {path}");
        }
        catch (Exception error) { report($"ERAI could not save history: {error.Message}"); }
    }

    internal string Export(string directory)
    {
        Directory.CreateDirectory(directory);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss_fff", CultureInfo.InvariantCulture);
        string path = Path.Combine(directory, $"ERAI_{stamp}_{Guid.NewGuid().ToString("N")[..8]}.txt");
        var output = writer ?? throw new IOException(failure);
        output.Flush();
        var stream = output.BaseStream;
        long end = stream.Position;
        string partial = path + ".partial";
        var destination = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (destination)
            {
                stream.Position = 0;
                stream.CopyTo(destination);
            }
            File.Move(partial, path);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
        finally { stream.Position = end; }
        return path;
    }

    private void Failed(Exception error)
    {
        failure = error.Message;
        Dispose();
        report($"ERAI history export unavailable: {failure}");
    }

    public void Dispose()
    {
        try { writer?.Dispose(); }
        catch (IOException error) { report($"ERAI closing history: {error.Message}"); }
        writer = null;
    }
}
#endif
