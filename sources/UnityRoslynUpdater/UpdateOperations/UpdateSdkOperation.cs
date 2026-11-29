namespace UnityRoslynUpdater;

internal sealed class UpdateSdkOperation : IUpdateOperation
{
    public string? GetUnsupportedReason(UpdateContext context)
    {
        // Linking DotNetSdk to the system .NET install replaces everything Unity 7 gets from it,
        // not just the compiler: the runtime that Bee, the ILPP runner, Burst and the API updater
        // run on, MSBuild, and the reference pack that scripts are compiled against.
        return context.IsUnity7OrLater
            ? "The 'sdk' operation is not supported for Unity 7 and later. It links the editor's whole .NET SDK to the one installed on the machine, but these editors need the SDK they ship with for their own tools and reference assemblies. Use the 'compiler' operation instead, which only replaces the C# compiler."
            : null;
    }

    public Task ExecuteAsync(UpdateContext context)
    {
        var sdk = context.Sdk;
        var dotNetRoot = DotNetRoot.GetLocation();

        //
        // Depending on the version, Unity uses some of these directories:
        // * Editor/Data/NetCoreRuntime
        // * Editor/Data/DotNetSdkRoslyn
        // * Editor/Data/DotNetSdk (Unity 6.5+)
        //
        // Each one the editor ships with is moved into a "BuiltInDotNetSdk"
        // directory and replaced with a symbolic link to the selected SDK.
        //
        LinkDirectory(context, "NetCoreRuntime", dotNetRoot);
        LinkDirectory(context, "DotNetSdkRoslyn", Path.Combine(sdk.Location, "Roslyn", "bincore"));
        LinkDirectory(context, "DotNetSdk", dotNetRoot);

        // Leave behind a file denoting which SDK we are currently linked to.
        File.WriteAllText(Path.Combine(context.EditorDataPath, ".dotnet-link"), sdk.Location);

        Console.WriteLine($"Linked to .NET SDK at {sdk.Location}");
        return Task.CompletedTask;
    }

    private static void LinkDirectory(UpdateContext context, string name, string target)
    {
        var path = Path.Combine(context.EditorDataPath, name);
        var builtInPath = Path.Combine(context.EditorDataPath, "BuiltInDotNetSdk", name);
        var isLink = DirectoryLink.IsLink(path);

        if (!Directory.Exists(builtInPath) && (isLink || !Directory.Exists(path)))
        {
            // Unity doesn't ship with this directory, so there's nothing to redirect.
            // Older versions of this tool created such links anyway, so remove them.
            if (isLink)
                DirectoryLink.Remove(path);

            return;
        }

        DirectoryLink.Replace(path, builtInPath, target);
    }
}
