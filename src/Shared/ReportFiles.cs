using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace EnhancedReactorAI;

// Only direct children of Logs and one level of known round data are eligible.
internal static class ReportFiles
{
    internal const string Lease = "writer.lock";
    private static readonly Regex Report = new(@"\AERAI-[0-9a-f]{32}\.(tmp|partial|zip)\z");
    private static readonly Regex Data = new(@"\A(events-[0-9]+\.jsonl|snapshot_[0-9]{4,}(\.json|_timeline\.jsonl))\z");

    internal static string Root(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part is "." or "..")) { throw new IOException(); }
        var root = new DirectoryInfo(path);
        if (root.Name != "Logs") { throw new IOException(); }
        for (var parent = root; parent != null; parent = parent.Parent)
        {
            CheckEntry(parent.FullName, directory: true);
        }
        return root.FullName;
    }

    private static void CheckEntry(string path, bool directory)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            attributes.HasFlag(FileAttributes.Directory) != directory) { throw new IOException(); }
    }

    private static string Child(string parent, string name, bool directory = false)
    {
        string path = Path.GetFullPath(Path.Combine(parent, name));
        if (Path.GetDirectoryName(path) != parent || Path.GetFileName(path) != name) { throw new IOException(); }
        CheckEntry(path, directory);
        return path;
    }

    internal static string ReportPath(string root, string name)
    {
        if (!Report.IsMatch(name)) { throw new IOException(); }
        return Child(Root(root), name, name.EndsWith(".tmp", StringComparison.Ordinal));
    }

    internal static string DataPath(string root, string folder, string name)
    {
        if (!Data.IsMatch(name) || !folder.EndsWith(".tmp", StringComparison.Ordinal)) { throw new IOException(); }
        return Child(ReportPath(root, folder), name);
    }

    private static void CheckUnlocked(string path)
    {
        // Also check sharing on Unix, where unlinking an open file can otherwise succeed.
        using var handle = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    private static void CleanupEntry(string root, FileSystemInfo entry, DateTime cutoff)
    {
        if (!Report.IsMatch(entry.Name)) { return; }
        string path = ReportPath(root, entry.Name);
        string folder = Path.ChangeExtension(entry.Name, ".tmp");
        string temp = ReportPath(root, folder);
        string lease = Child(temp, Lease);
        if (File.Exists(lease))
        {
            CheckUnlocked(lease);
            if (new FileInfo(lease).Length != 0) { return; }
        }
        if (entry is FileInfo)
        {
            if (entry.Extension == ".zip" && File.GetLastWriteTimeUtc(path) >= cutoff) { return; }
            CheckUnlocked(path);
            File.Delete(ReportPath(root, entry.Name));
            return;
        }

        // Validate the entire directory before removing anything. Never recurse.
        var files = new DirectoryInfo(temp).GetFileSystemInfos();
        foreach (var file in files)
        {
            if (file is not FileInfo) { return; }
            if (file.Name == Lease) { CheckUnlocked(lease); continue; }
            CheckUnlocked(DataPath(root, folder, file.Name));
        }
        foreach (var file in files)
        {
            if (file.Name != Lease) { File.Delete(DataPath(root, folder, file.Name)); }
        }
        if (files.Any(f => f.Name == Lease)) { File.Delete(Child(ReportPath(root, folder), Lease)); }
        Directory.Delete(ReportPath(root, folder), recursive: false);
    }

    internal static void Cleanup(string path)
    {
        try
        {
            string root = Root(path);
            var cutoff = DateTime.UtcNow.AddHours(-72);
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("ERAI-*"))
            {
                try { CleanupEntry(root, entry, cutoff); }
                catch (Exception) { /* Leave inaccessible or unrecognized entries alone. */ }
            }
        }
        catch (Exception) { /* Missing, redirected or unreadable log root. */ }
    }

    internal static FileInfo[] RoundFiles(string root, string folder)
    {
        var files = new DirectoryInfo(ReportPath(root, folder)).GetFileSystemInfos();
        if (files.Any(f => f is not FileInfo || (f.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (f.Name == Lease ? ((FileInfo)f).Length != 0 : !Data.IsMatch(f.Name)))) { throw new IOException(); }
        return files.OfType<FileInfo>().Where(f => f.Name != Lease).OrderBy(f => f.LastWriteTimeUtc).ToArray();
    }

    internal static bool TryRotate(string root, string folder, string name)
    {
        try
        {
            CheckUnlocked(DataPath(root, folder, name));
            File.Delete(DataPath(root, folder, name));
            return true;
        }
        catch (Exception) { return false; }
    }
}
