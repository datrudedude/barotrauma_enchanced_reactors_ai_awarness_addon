using System.Diagnostics;
using System.Xml.Linq;

// Give each concurrent server a private current directory. Only immutable
// inputs are shared; even the native server settings and temporary saves are local.
internal sealed class DrillWorkspace : IDisposable
{
    private static readonly string[] Inputs = { "Content", "Data", "LocalMods" };
    private static readonly string LogFolder = Path.Combine("EnhancedReactorAI", "Logs");
    internal string Root { get; }

    internal DrillWorkspace(string batchDirectory, int index)
    {
        string path = Path.Combine(batchDirectory, $"work-{index}");
        if (Directory.Exists(path)) { throw new IOException($"Drill workspace already exists: {path}"); }
        Root = Directory.CreateDirectory(path).FullName;
    }

    internal async Task Prepare(string batch)
    {
        File.Copy(".reactor-ai-test", Path.Combine(Root, ".reactor-ai-test"));
        Directory.CreateDirectory(Path.Combine(Root, "CrewDrills", batch));
        var saves = Path.Combine(Root, "Saves");
        Directory.CreateDirectory(Path.Combine(saves, "Multiplayer"));
        var config = XDocument.Load("config_player.xml");
        config.Root!.SetAttributeValue("savepath", saves);
        config.Save(Path.Combine(Root, "config_player.xml"));

        if (OperatingSystem.IsWindows())
        {
            // Junctions work without Developer Mode or an elevated shell.
            // Pass only fixed relative names to cmd, never the checkout path.
            var links = string.Join(" && ", Inputs.Select(name => $@"mklink /J {name} ..\..\..\{name}"));
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c " + links)
            {
                WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            using var setup = Process.Start(start) ?? throw new IOException("Could not create drill junctions.");
            await setup.StandardOutput.ReadToEndAsync();
            await setup.WaitForExitAsync();
            if (setup.ExitCode != 0) { throw new IOException("Could not link staged assets. Try ENHANCED_REACTOR_DRILL_WORKERS=1."); }
        }
        else
        {
            foreach (string name in Inputs)
            {
                Directory.CreateSymbolicLink(Path.Combine(Root, name), Path.GetFullPath(name));
            }
        }
    }

    internal string CollectLog(string name, string output)
    {
        if (Path.GetFileName(name) != name || !name.EndsWith(".zip", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Invalid drill report name.");
        }
        string source = Path.Combine(Root, LogFolder, name);
        string destination = Path.Combine(Directory.CreateDirectory(LogFolder).FullName, name);
        File.Move(source, destination);
        return output.Replace(source, destination, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        // Unlink assets without ever enumerating or removing their contents.
        foreach (string name in Inputs)
        {
            string link = Path.Combine(Root, name);
            if (Directory.Exists(link)) { Directory.Delete(link); }
        }
        Directory.Delete(Root, recursive: true);
    }
}
