using PhotoBooth.Configuration;

internal static class DeploymentRootChecks
{
    internal static void Run()
    {
        var previous = Environment.GetEnvironmentVariable("SaftThings");
        var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        var profile = Environment.GetEnvironmentVariable("SaftThingsProfile");
        try
        {
            Environment.SetEnvironmentVariable("SaftThingsProfile", null);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (ApplicationPaths.Runtime("Experience") != Path.Combine(local, "Programs", "SaftThings", "Experience") ||
                ApplicationPaths.Logs("Experience") != Path.Combine(local, "SaftThings", "Logs", "Experience"))
                throw new Exception("Installed binaries or durable logs are outside their standard Windows folders.");
            var installedData = ApplicationPaths.DataRoot();
            var installedRuntime = ApplicationPaths.Runtime("Controller");
            Environment.SetEnvironmentVariable("SaftThingsProfile", "Preview");
            if (ApplicationPaths.DataRoot() == installedData || ApplicationPaths.Runtime("Controller") == installedRuntime ||
                !ApplicationPaths.Runtime("Controller").Contains(Path.DirectorySeparatorChar + "Preview" + Path.DirectorySeparatorChar))
                throw new Exception("Preview shares the installed data/runtime.");
            Environment.SetEnvironmentVariable("SaftThingsProfile", null);
            var root = Path.Combine(Path.GetTempPath(), "Saft Things & user's deployment");
            Environment.SetEnvironmentVariable("SaftThings", root);
            Environment.SetEnvironmentVariable("OneDrive", null);
            foreach (var app in new[] { "Controller", "Experience" })
            {
                if (MachineConfigurationFiles.ApplicationDirectory(app) != Path.Combine(root, app))
                    throw new Exception("Package source was coupled to the configuration subfolder.");
                var expected = Path.Combine(root, "Configuration", app, "appsettings.TEST.json");
                if (MachineConfigurationFiles.Resolve(app, hostname: "TEST") != expected)
                    throw new Exception("Deployment did not use SaftThings independently of OneDrive.");
                if (MachineConfigurationFiles.Resolve(app, root + Path.DirectorySeparatorChar, "TEST") != expected)
                    throw new Exception("Trailing separator changed the deployment path.");
            }
            Environment.SetEnvironmentVariable("OneDrive", Path.Combine(Path.GetTempPath(), "wrong-root"));
            if (!MachineConfigurationFiles.Resolve("Controller").StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new Exception("OneDrive overrode the configured deployment folder.");
            foreach (var invalid in new[] { " ", "relative", @"C:relative", @"\root-relative" })
            {
                try { MachineConfigurationFiles.Resolve("Controller", invalid); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("SaftThings")) { continue; }
                throw new Exception("Invalid deployment root was accepted.");
            }
            var registered = Environment.GetEnvironmentVariable("SaftThings", EnvironmentVariableTarget.User)
                ?? Environment.GetEnvironmentVariable("SaftThings", EnvironmentVariableTarget.Machine);
            if (!string.IsNullOrWhiteSpace(registered))
            {
                Environment.SetEnvironmentVariable("SaftThings", null);
                if (MachineConfigurationFiles.Resolve("Controller", hostname: "TEST") != Path.GetFullPath(Path.Combine(registered, "Configuration", "Controller", "appsettings.TEST.json")))
                    throw new Exception("Newly registered deployment root was not found.");
            }
            Console.WriteLine("PASS: both applications resolve SaftThings without OneDrive; hostname paths, precedence, separators, invalid roots and registered values checked.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SaftThings", previous);
            Environment.SetEnvironmentVariable("OneDrive", oneDrive);
            Environment.SetEnvironmentVariable("SaftThingsProfile", profile);
        }
    }
}
