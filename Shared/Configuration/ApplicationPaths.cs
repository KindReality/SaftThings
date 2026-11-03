using System.IO;

namespace PhotoBooth.Configuration;

public static class ApplicationPaths
{
    public static bool IsPreview => string.Equals(Environment.GetEnvironmentVariable("SaftThingsProfile"), "Preview", StringComparison.OrdinalIgnoreCase);
    private static string Profile(string root) => IsPreview ? Path.Combine(root, "Preview") : root;
    public static string DataRoot(string? localApplicationData = null) => Profile(Path.Combine(
        localApplicationData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaftThings"));
    public static string ProgramsRoot => Profile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SaftThings"));
    public static string Runtime(string application) => Path.Combine(ProgramsRoot, application);
    public static string Media(string application) => Path.Combine(DataRoot(), application, "Media");
    public static string Logs(string application) => Path.Combine(DataRoot(), "Logs", application);
    public static string Packages(string application) => Path.Combine(DataRoot(), "Packages", application);
}
