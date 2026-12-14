using System.Runtime.CompilerServices;

namespace ArtifactFixture;

// Any execution of this assembly leaves a file behind. Inspection must never create it.
public static class Sentinel
{
    public const string Variable = "SI_INSPECTOR_FIXTURE_SENTINEL";

    [ModuleInitializer]
    internal static void Activate()
    {
        if (Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } path)
        {
            File.WriteAllText(path, "executed");
        }
    }

    public static void Touch()
    {
    }
}
