namespace UnityRoslynUpdater;

internal sealed class UpdateSdkOperation : IUpdateOperation
{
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
