namespace Si.ModInspector;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var root = ResolveDataRoot(args);
        System.Windows.Forms.Application.Run(new InspectorForm(root));
    }

    private static string ResolveDataRoot(string[] args)
    {
        if (args.Length == 2 && args[0].Equals("--root", StringComparison.OrdinalIgnoreCase)
            && Path.IsPathFullyQualified(args[1]))
        {
            return Path.GetFullPath(args[1]);
        }

        // Independent of the current working directory, including Explorer and shortcut launches.
        return DesktopDiscovery.DataRoot(AppContext.BaseDirectory);
    }
}
