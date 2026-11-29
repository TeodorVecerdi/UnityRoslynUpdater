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
        // Unity finds the compiler in the Roslyn directory of the SDK in DotNetSdk/sdk:
        // * Bee starts Roslyn/bincore/csc.dll with the editor's dotnet.exe.
        // * The MSBuild compilation mode runs the compiler's MSBuild task, which is in the
        //   Roslyn directory itself and starts the compiler in Roslyn/bincore.
        //
        // The SDK directory keeps its name, since Unity's MSBuild host only accepts an SDK
        // with the major version of its own runtime.
        //
        var roslynDirectories = FindRoslynDirectories(editorSdkPath);

        if (roslynDirectories.Count == 0)
            throw new UpdateException($"Could not find the editor's compiler: {editorSdkPath} contains no SDK with a Roslyn directory.");

        var bundledRuntimes = DotNetRoot.EnumerateRuntimes(editorSdkPath).Where(runtime => !DirectoryLink.IsLink(runtime.Location)).ToList();

        if (bundledRuntimes.Count == 0)
            throw new UpdateException($"Could not find the editor's .NET runtime in {DotNetRoot.GetRuntimesDirectory(editorSdkPath)}.");

        var roslynPath = Path.Combine(sdk.Location, "Roslyn");
        var runtime = SelectRuntime(sdk, dotNetRoot, bundledRuntimes);

        // A file denoting which SDK the compiler is currently linked to.
        var linkFilePath = Path.Combine(context.EditorDataPath, ".dotnet-link");
        string compilerVersion;
        string? buildTaskError;

        // Nothing was changed up to here (other than undoing the 'sdk' operation).
        RemoveRuntimeLinks(editorSdkPath);

        try
        {
            if (runtime is not null)
                LinkRuntime(editorSdkPath, runtime);

            // Start from the directories the editor shipped with, whatever a previous run linked.
            foreach (var directory in roslynDirectories)
                RestoreCompiler(Path.Combine(editorSdkPath, directory), Path.Combine(builtInSdkPath, directory));

            //
            // The whole Roslyn directory is linked when the editor's MSBuild can run the MSBuild
            // task of the selected SDK. Task and compiler then come from the same SDK, which the
            // compiler server insists on: it rejects a task of another version, failing the build.
            //
            foreach (var directory in roslynDirectories)
                DirectoryLink.Replace(Path.Combine(editorSdkPath, directory), Path.Combine(builtInSdkPath, directory), roslynPath);

            buildTaskError = CheckBuildTask(editorSdkPath);

            if (buildTaskError is not null)
            {
                //
                // The task needs a newer MSBuild than the editor has (the one of SDK 11 does, for
                // the MSBuild 18.6 of Unity 7000.0). Only the compiler is linked then, which is all
                // that Bee uses. The MSBuild compilation mode doesn't work in this state.
                //
                foreach (var directory in roslynDirectories)
                {
                    DirectoryLink.Restore(Path.Combine(editorSdkPath, directory), Path.Combine(builtInSdkPath, directory));
                    DirectoryLink.Replace(Path.Combine(editorSdkPath, directory, "bincore"), Path.Combine(builtInSdkPath, directory, "bincore"), Path.Combine(roslynPath, "bincore"));
                }
            }

            compilerVersion = GetCompilerVersion(editorSdkPath, Path.Combine(editorSdkPath, roslynDirectories[0], "bincore"));
        }
        catch (UpdateException e)
        {
            // Don't leave the editor with a compiler that doesn't start.
            foreach (var directory in roslynDirectories)
                RestoreCompiler(Path.Combine(editorSdkPath, directory), Path.Combine(builtInSdkPath, directory), throwIfMissing: false);

            RemoveRuntimeLinks(editorSdkPath);
            File.Delete(linkFilePath);
            throw new UpdateException($"{e.Message}{Environment.NewLine}The editor is using its own compiler.");
        }

        File.WriteAllText(linkFilePath, sdk.Location);

        if (runtime is not null)
            Console.WriteLine($"Linked .NET runtime {runtime.Name} for the compiler. The editor's own tools keep using {string.Join(", ", bundledRuntimes.Select(r => r.Name))}.");

        if (buildTaskError is null)
        {
            Console.WriteLine($"Linked the C# compiler and its MSBuild task to .NET SDK at {sdk.Location} (compiler version {compilerVersion})");
        }
        else
        {
            var editorSdkVersions = string.Join(", ", roslynDirectories.Select(directory => Path.GetFileName(Path.GetDirectoryName(directory))));

            Console.WriteLine($"Linked the C# compiler to .NET SDK at {sdk.Location} (compiler version {compilerVersion})");
            Console.WriteLine(
                $"""
                The MSBuild task of this SDK does not run in the editor's MSBuild, so the editor keeps its own task:
                  {buildTaskError}
                Unity's MSBuild compilation mode does not work in this state, because the compiler server rejects a task of another version. To use that mode, select an SDK closer to the editor's own ({editorSdkVersions}) with --sdk.
                """
            );
        }

        return Task.CompletedTask;
    }

    public bool CanRestore => true;

    public Task RestoreAsync(UpdateContext context)
    {
        var editorSdkPath = Path.Combine(context.EditorDataPath, "DotNetSdk");
        var builtInSdkPath = Path.Combine(context.EditorDataPath, "BuiltInDotNetSdk", "DotNetSdk");
        var linkFilePath = Path.Combine(context.EditorDataPath, ".dotnet-link");

        RestoreLinkedSdk(editorSdkPath, builtInSdkPath);

        var roslynDirectories = FindRoslynDirectories(editorSdkPath);
        var isLinked = File.Exists(linkFilePath) || roslynDirectories.Any(directory => DirectoryLink.IsLink(Path.Combine(editorSdkPath, directory)) || DirectoryLink.IsLink(Path.Combine(editorSdkPath, directory, "bincore")));

        try
        {
            foreach (var directory in roslynDirectories)
                RestoreCompiler(Path.Combine(editorSdkPath, directory), Path.Combine(builtInSdkPath, directory));

            if (Directory.Exists(DotNetRoot.GetRuntimesDirectory(editorSdkPath)))
                RemoveRuntimeLinks(editorSdkPath);

            File.Delete(linkFilePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"Could not put the editor's compiler back: {e.Message} Make sure the editor and the processes it leaves behind (VBCSCompiler, dotnet) are not running.");
        }

        if (isLinked)
            Console.WriteLine($"Restored the C# compiler the editor shipped with in {editorSdkPath}.");

        return Task.CompletedTask;
    }

    private static List<string> FindRoslynDirectories(string editorSdkPath)
    {
        return Directory.Exists(Path.Combine(editorSdkPath, "sdk"))
            ? Directory.EnumerateDirectories(Path.Combine(editorSdkPath, "sdk"))
                .Where(directory => UnitySdkDirectoryRegex().IsMatch(Path.GetFileName(directory)))
                .Select(directory => Path.Combine("sdk", Path.GetFileName(directory), "Roslyn"))
                .Where(directory => Directory.Exists(Path.Combine(editorSdkPath, directory)) || DirectoryLink.IsLink(Path.Combine(editorSdkPath, directory)))
                .ToList()
            : [];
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

    /// <summary>
    /// Puts back the Roslyn directory the editor shipped with, whether a previous run linked the
    /// whole directory or only the compiler in it.
    /// </summary>
    private static void RestoreCompiler(string roslynPath, string builtInRoslynPath, bool throwIfMissing = true)
    {
        if (DirectoryLink.IsLink(roslynPath))
            DirectoryLink.Restore(roslynPath, builtInRoslynPath);
        else if (DirectoryLink.IsLink(Path.Combine(roslynPath, "bincore")))
            DirectoryLink.Restore(Path.Combine(roslynPath, "bincore"), Path.Combine(builtInRoslynPath, "bincore"));

        if (throwIfMissing && !Directory.Exists(Path.Combine(roslynPath, "bincore")))
            throw new UpdateException($"The compiler the editor shipped with was not found in {roslynPath} or {builtInRoslynPath}. Repair the Unity installation and run this tool again.");
    }

    /// <summary>
    /// Runs the compiler's MSBuild task in the editor's MSBuild, as Unity's MSBuild compilation
    /// mode does. Returns null if that works, or the error if it doesn't.
    /// </summary>
    private static string? CheckBuildTask(string editorSdkPath)
    {
        var packsPath = Path.Combine(editorSdkPath, "packs", DotNetRoot.RuntimeName + ".Ref");
        var reference = Directory.Exists(packsPath)
            ? Directory.EnumerateFiles(packsPath, "System.Runtime.dll", SearchOption.AllDirectories).FirstOrDefault()
            : null;

        if (reference is null)
            return $"The task could not be tried, because the editor has no .NET reference pack in {packsPath}.";

        var directory = Directory.CreateTempSubdirectory("UnityRoslynUpdater-").FullName;

        try
        {
            // The compiler server is left out of it: it would keep running after the check.
            File.WriteAllText(Path.Combine(directory, "Check.cs"), "class Check { }");
            File.WriteAllText(Path.Combine(directory, "Check.proj"),
                $"""
                <Project>
                  <UsingTask TaskName="Microsoft.CodeAnalysis.BuildTasks.Csc" AssemblyFile="$(MSBuildToolsPath)\Roslyn\Microsoft.Build.Tasks.CodeAnalysis.dll" />
                  <Target Name="Check">
                    <Csc Sources="Check.cs" OutputAssembly="Check.dll" TargetType="library" NoConfig="true" NoStandardLib="true" References="{System.Security.SecurityElement.Escape(reference)}" UseSharedCompilation="false" />
                  </Target>
                </Project>
                """
            );

            var (exitCode, output, error) = RunEditorDotNet(editorSdkPath, directory, "msbuild", "Check.proj", "-nologo", "-verbosity:quiet", "-nodeReuse:false", "-noAutoResponse");

            if (exitCode == 0)
                return null;

            // MSBuild reports a task that can't run as "The task failed unexpectedly", followed by the exception.
            var lines = (output + Environment.NewLine + error).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var message = lines.FirstOrDefault(line => line.Contains("Exception: "))
                ?? lines.FirstOrDefault(line => line.Contains("error", StringComparison.OrdinalIgnoreCase))
                ?? lines.FirstOrDefault()
                ?? $"MSBuild exited with code {exitCode}.";

            // Leave out the location in the temporary project.
            return message.Contains(": error ") ? message[(message.IndexOf(": error ") + 2)..] : message;
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A leftover directory in the temporary folder is not worth failing for.
            }
        }
    }

    /// <summary>Starts the compiler the way Unity does, to make sure that it runs.</summary>
    private static string GetCompilerVersion(string editorSdkPath, string compilerDirectory)
    {
        var (exitCode, output, error) = RunEditorDotNet(editorSdkPath, null, "exec", Path.Combine(compilerDirectory, "csc.dll"), "-version");

        if (exitCode != 0)
            throw new UpdateException($"The compiler of the selected .NET SDK does not start with the editor's dotnet.exe:{Environment.NewLine}{error.Trim()}");

        return output.Trim();
    }

    /// <summary>Runs the editor's dotnet.exe with the environment that Unity gives it.</summary>
    private static (int ExitCode, string Output, string Error) RunEditorDotNet(string editorSdkPath, string? workingDirectory, params ReadOnlySpan<string> arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(editorSdkPath, "dotnet.exe"))
        {
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? string.Empty
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        startInfo.Environment["DOTNET_ROOT"] = editorSdkPath;
        startInfo.Environment["DOTNET_HOST_PATH"] = startInfo.FileName;
        startInfo.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";

        // Keep the .NET CLI from printing its welcome text and from keeping processes around.
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        try
        {
            using var process = Process.Start(startInfo)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output, error.Result);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new UpdateException($"Could not start {startInfo.FileName}: {e.Message}");
        }
    }
}
