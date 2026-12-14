namespace Si.ModInspector;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var root = ResolveRepositoryRoot(args);
        System.Windows.Forms.Application.Run(new InspectorForm(root));
    }

    private static string ResolveRepositoryRoot(string[] args)
    {
        if (args.Length == 2 && args[0].Equals("--root", StringComparison.OrdinalIgnoreCase)
            && Path.IsPathFullyQualified(args[1]))
        {
            return Path.GetFullPath(args[1]);
        }

        // Published deployments place the executable in <repository>/App. This path is
        // independent of the current working directory, including Explorer launches.
        var appDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Directory.GetParent(appDirectory)?.FullName;
        return parent ?? appDirectory;
    }
}
