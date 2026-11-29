using System.Diagnostics;
using System.Text.RegularExpressions;

namespace UnityRoslynUpdater;

/// <summary>
/// Replaces the C# compiler of a Unity 7 editor with the one from an installed .NET SDK, and
/// nothing else. Unity 7 runs its own tools (Bee, the ILPP runner, Burst, the API updater) on
/// the .NET SDK it ships with and compiles scripts against that SDK's reference pack, so the
/// rest of Editor/Data/DotNetSdk has to stay as it is.
/// </summary>
internal sealed partial class UpdateCompilerOperation : IUpdateOperation
{
    public string? GetUnsupportedReason(UpdateContext context)
    {
        return context.IsUnity7OrLater
            ? null
            : "The 'compiler' operation requires Unity 7 or later. Use the 'sdk' operation for this editor.";
    }

    public Task ExecuteAsync(UpdateContext context)
    {
        var sdk = context.Sdk;
        var dotNetRoot = DotNetRoot.GetLocation();
        var editorSdkPath = Path.Combine(context.EditorDataPath, "DotNetSdk");
        var builtInSdkPath = Path.Combine(context.EditorDataPath, "BuiltInDotNetSdk", "DotNetSdk");

        RestoreLinkedSdk(editorSdkPath, builtInSdkPath);

        //
        // Unity compiles with <first SDK in DotNetSdk/sdk>/Roslyn/bincore/csc.dll, started with
        // its own DotNetSdk/dotnet.exe. Only that directory is linked to the selected SDK, and
        // the SDK directory keeps its name:
        // * Unity's MSBuild host only accepts an SDK with the major version of its own runtime.
        // * The rest of the Roslyn directory holds the compiler's MSBuild task and targets,
        //   which are loaded by the editor's MSBuild and stop working when they are newer
        //   than it is.
        //
        var compilerDirectories = Directory.Exists(Path.Combine(editorSdkPath, "sdk"))
            ? Directory.EnumerateDirectories(Path.Combine(editorSdkPath, "sdk"))
                .Where(directory => UnitySdkDirectoryRegex().IsMatch(Path.GetFileName(directory)) && Directory.Exists(Path.Combine(directory, "Roslyn")))
                .Select(directory => Path.Combine("sdk", Path.GetFileName(directory), "Roslyn", "bincore"))
                .ToList()
            : [];

        if (compilerDirectories.Count == 0)
            throw new UpdateException($"Could not find the editor's compiler: {editorSdkPath} contains no SDK with a Roslyn directory.");

        var bundledRuntimes = DotNetRoot.EnumerateRuntimes(editorSdkPath).Where(runtime => !DirectoryLink.IsLink(runtime.Location)).ToList();

        if (bundledRuntimes.Count == 0)
            throw new UpdateException($"Could not find the editor's .NET runtime in {DotNetRoot.GetRuntimesDirectory(editorSdkPath)}.");

        var compilerPath = Path.Combine(sdk.Location, "Roslyn", "bincore");
        var runtime = SelectRuntime(sdk, dotNetRoot, bundledRuntimes);

        // A file denoting which SDK the compiler is currently linked to.
        var linkFilePath = Path.Combine(context.EditorDataPath, ".dotnet-link");
        string compilerVersion;

        // Nothing was changed up to here (other than undoing the 'sdk' operation).
        RemoveRuntimeLinks(editorSdkPath);

        try
        {
            if (runtime is not null)
                LinkRuntime(editorSdkPath, runtime);

            foreach (var directory in compilerDirectories)
                DirectoryLink.Replace(Path.Combine(editorSdkPath, directory), Path.Combine(builtInSdkPath, directory), compilerPath);

            compilerVersion = GetCompilerVersion(editorSdkPath, Path.Combine(editorSdkPath, compilerDirectories[0]));
        }
        catch (UpdateException e)
        {
            // Don't leave the editor with a compiler that doesn't start.
            foreach (var directory in compilerDirectories)
                DirectoryLink.Restore(Path.Combine(editorSdkPath, directory), Path.Combine(builtInSdkPath, directory));

            RemoveRuntimeLinks(editorSdkPath);
            File.Delete(linkFilePath);
            throw new UpdateException($"{e.Message}{Environment.NewLine}The editor is using its own compiler.");
        }

        File.WriteAllText(linkFilePath, sdk.Location);

        if (runtime is not null)
            Console.WriteLine($"Linked .NET runtime {runtime.Name} for the compiler. The editor's own tools keep using {string.Join(", ", bundledRuntimes.Select(r => r.Name))}.");

        Console.WriteLine($"Linked the C# compiler to .NET SDK at {sdk.Location} (compiler version {compilerVersion})");
        return Task.CompletedTask;
    }

    // The pattern Unity uses to find its SDK (BeeScriptCompilation.RoslynPath).
    [GeneratedRegex(@"^[1-9]+[0-9]*\.[0-9]+\.[0-9]+$")]
    private static partial Regex UnitySdkDirectoryRegex();

    /// <summary>
    /// An editor that the 'sdk' operation was applied to has its whole DotNetSdk directory linked
    /// to the system .NET install. The directory the editor shipped with has to be put back first,
    /// both because Unity 7 needs it, and so that the compiler isn't moved out of the system SDK.
    /// </summary>
    private static void RestoreLinkedSdk(string editorSdkPath, string builtInSdkPath)
    {
        if (!DirectoryLink.IsLink(editorSdkPath))
            return;

        if (!Directory.Exists(builtInSdkPath))
            throw new UpdateException($"{editorSdkPath} is a symbolic link, but the directory the editor shipped with was not found at {builtInSdkPath}. Repair the Unity installation and run this tool again.");

        try
        {
            DirectoryLink.Restore(editorSdkPath, builtInSdkPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"Could not move {builtInSdkPath} back to {editorSdkPath}: {e.Message}");
        }

        Console.WriteLine($"Restored {editorSdkPath}, which the 'sdk' operation had linked to the system .NET install.");
    }

    /// <summary>
    /// Selects the runtime from the .NET install that has to be made available to the editor's
    /// dotnet.exe for the compiler to start, or null if a runtime the editor ships with will do.
    /// </summary>
    private static DotNetRuntime? SelectRuntime(DotNetSdk sdk, string dotNetRoot, List<DotNetRuntime> bundledRuntimes)
    {
        //
        // The compiler of an SDK asks for the runtime that SDK was released with (for example
        // 11.0.0 for SDK 11.0.100), and the host never rolls back to an older one. Unity starts
        // the compiler with its own dotnet.exe, which only looks for runtimes in its own shared
        // directory, so the runtime has to be linked into that directory.
        //
        var requirement = RuntimeRequirement.Read(Path.Combine(sdk.Location, "Roslyn", "bincore", "csc.runtimeconfig.json"));

        if (bundledRuntimes.Any(runtime => requirement.IsSatisfiedBy(runtime.Version)))
            return null;

        //
        // The linked runtime must not be picked up by the editor's own tools. For those, the
        // host takes the lowest runtime at or above the version a tool asks for, and then the
        // newest patch with the same major and minor version. So a runtime is invisible to
        // them as long as its major.minor version is newer than that of every runtime the
        // editor ships with: a newer patch of a version the editor ships with (10.0.14 next
        // to 10.0.11) would replace it for every tool.
        //
        // Only applications that ask for the latest runtime (rollForward LatestMajor or
        // LatestMinor) follow the linked runtime. None of Unity's own tools does.
        //
        var newestBundled = bundledRuntimes.Max(runtime => (runtime.Version.Major, runtime.Version.Minor));
        var candidates = DotNetRoot.EnumerateRuntimes(dotNetRoot)
            .Where(runtime => requirement.IsSatisfiedBy(runtime.Version) && (runtime.Version.Major, runtime.Version.Minor).CompareTo(newestBundled) > 0)
            .ToList();

        // The host only uses a prerelease when it was asked for one, or when there is nothing else.
        if (!requirement.Version.IsPrerelease && candidates.Any(runtime => !runtime.Version.IsPrerelease))
            candidates.RemoveAll(runtime => runtime.Version.IsPrerelease);

        if (candidates.Count == 0)
        {
            throw new UpdateException(
                $"""
                The compiler of .NET SDK {sdk.Name} needs .NET runtime {requirement.Version} or later, but the editor ships with {string.Join(", ", bundledRuntimes.Select(r => r.Name))}.
                A runtime from {dotNetRoot} is only linked into the editor when its major or minor version is newer than that, so the editor's own tools keep running on the runtime they shipped with. No such runtime is installed.
                Install a newer .NET runtime, or select a different SDK with --sdk. Installed runtimes: {string.Join(", ", DotNetRoot.EnumerateRuntimes(dotNetRoot).Select(r => r.Name))}.
                """
            );
        }

        // Like the host: the lowest acceptable version, with its newest patch.
        var lowest = candidates.Min(runtime => runtime.Version)!;
        return candidates.Where(runtime => runtime.Version.Major == lowest.Major && runtime.Version.Minor == lowest.Minor).MaxBy(runtime => runtime.Version)!;
    }

    private static void LinkRuntime(string editorSdkPath, DotNetRuntime runtime)
    {
        var path = Path.Combine(DotNetRoot.GetRuntimesDirectory(editorSdkPath), runtime.Name);

        try
        {
            Directory.CreateSymbolicLink(path, runtime.Location);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"Could not create a symbolic link at {path}: {e.Message}");
        }
    }

    /// <summary>Removes the runtimes linked by a previous run. The editor's own are real directories.</summary>
    private static void RemoveRuntimeLinks(string editorSdkPath)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(DotNetRoot.GetRuntimesDirectory(editorSdkPath)).ToList())
        {
            if (DirectoryLink.IsLink(path))
                DirectoryLink.Remove(path);
        }
    }

    /// <summary>Starts the compiler the way Unity does, to make sure that it runs.</summary>
    private static string GetCompilerVersion(string editorSdkPath, string compilerDirectory)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(editorSdkPath, "dotnet.exe"))
        {
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };

        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(Path.Combine(compilerDirectory, "csc.dll"));
        startInfo.ArgumentList.Add("-version");
        startInfo.Environment["DOTNET_ROOT"] = editorSdkPath;
        startInfo.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";

        try
        {
            using var process = Process.Start(startInfo)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode != 0)
                throw new UpdateException($"The compiler of the selected .NET SDK does not start with the editor's dotnet.exe:{Environment.NewLine}{error.Result.Trim()}");

            return output.Trim();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new UpdateException($"Could not start {startInfo.FileName}: {e.Message}");
        }
    }
}
