using System.Diagnostics;
using DocuPatch;

namespace DocuPatch.Tests;

public class McpHostWatchTests
{
    [Fact]
    public async Task McpServer_DoesNotRecursivelyWatchItsWorkingDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;

        var root = Path.Combine(Path.GetTempPath(), "docupatch-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (var i = 0; i < 32; i++)
                Directory.CreateDirectory(Path.Combine(root, $"subdir-{i}"));

            var start = new ProcessStartInfo(Environment.ProcessPath!, typeof(Program).Assembly.Location)
            {
                WorkingDirectory = root,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.Environment.Remove("DOTNET_USE_POLLING_FILE_WATCHER");
            start.Environment.Remove("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE");
            using var server = Process.Start(start)!;
            try
            {
                await Task.Delay(1500);
                Assert.False(server.HasExited, "MCP server exited before the watcher check");
                Assert.True(CountInotifyWatches(server.Id) < 32,
                    "MCP server recursively installed inotify watches on its working directory");
            }
            finally
            {
                server.StandardInput.Close();
                if (!server.WaitForExit(5000)) server.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static int CountInotifyWatches(int pid)
    {
        var total = 0;
        foreach (var file in Directory.EnumerateFiles($"/proc/{pid}/fdinfo"))
        {
            try { total += File.ReadLines(file).Count(line => line.StartsWith("inotify wd:")); }
            catch (IOException) { /* File descriptors can close between enumeration and read. */ }
        }
        return total;
    }
}
