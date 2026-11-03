using PhotoBooth.Configuration;

namespace Experience;

internal static class MachineConfiguration
{
    public static string Resolve(string? deploymentRoot = null, string? hostname = null) =>
        MachineConfigurationFiles.Resolve("Experience", deploymentRoot, hostname);

    public static string? Initialize(string path, string templateDirectory) =>
        MachineConfigurationFiles.Initialize(path, templateDirectory, json => ExperienceOptions.Parse(json));
}
