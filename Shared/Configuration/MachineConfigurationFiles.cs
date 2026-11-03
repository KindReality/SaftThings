using System.IO;
using System.Text;

namespace PhotoBooth.Configuration;

public static class MachineConfigurationFiles
{
    private static string DeploymentRoot(string? deploymentRoot = null)
    {
        var root = deploymentRoot ?? Environment.GetEnvironmentVariable("SaftThings")
            ?? Environment.GetEnvironmentVariable("SaftThings", EnvironmentVariableTarget.User)
            ?? Environment.GetEnvironmentVariable("SaftThings", EnvironmentVariableTarget.Machine);
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("Set the SaftThings environment variable to the absolute deployment folder containing Controller and Experience.");
        return Path.GetFullPath(root);
    }

    public static string Resolve(string application, string? deploymentRoot = null, string? hostname = null)
    {
        var root = DeploymentRoot(deploymentRoot);
        var host = hostname ?? Environment.MachineName;
        foreach (var name in new[] { application, host })
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("Application and computer names must be valid filename components.");
        return Path.GetFullPath(Path.Combine(root, "Configuration", application, $"appsettings.{host}.json"));
    }

    public static string ApplicationDirectory(string application) => Path.Combine(DeploymentRoot(), application);

    public static string Local(string application) => Path.Combine(
        ApplicationPaths.DataRoot(), "Configuration", application,
        $"appsettings.{Environment.MachineName}.json");

    // Copy once; a new build/template must never reset this computer's working configuration.
    public static string? Initialize(string path, string templateDirectory, Action<string> validate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var fileLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (File.Exists(path) || File.Exists(path + ".bak")) return null;
                var source = Path.Combine(templateDirectory, "appsettings.defaults.json");
                var json = File.ReadAllText(source);
                validate(json);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var bytes = Encoding.UTF8.GetBytes(json);
                        file.Write(bytes);
                        file.Flush(true);
                    }
                    File.Move(temporary, path);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                return source;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(35);
            }
        }
    }
}
