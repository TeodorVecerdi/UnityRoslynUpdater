using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityRoslynUpdater;

/// <summary>
/// Patches the MSBuild SDKs that the projects of Unity's MSBuild compilation mode are built
/// with (Unity.Sdk and Unity.EntryPoint.Sdk), which the editor ships as NuGet packages:
/// <list type="bullet">
/// <item>
/// Unity 7 up to 7000.0.0a22: projects compile the way the default pipeline can, against
/// .NET instead of .NET Standard 2.1, and with the latest language version instead of C# 9.
/// Both are defaults of the SDKs. Later SDKs follow the API compatibility level themselves.
/// </item>
/// <item>
/// A change to UnityProject.Build.props or UnityProject.Build.targets rebuilds the projects
/// that import them. The SDKs don't count the two files as inputs of a build, so a change
/// only reached a project once something else made it compile.
/// </item>
/// <item>
/// A change to the files that the editor generates for every project (scripting defines,
/// references, analyzers) rebuilds every project, for the same reason: switching to a build
/// profile with other defines compiled with the earlier ones until the editor was restarted.
/// </item>
/// <item>
/// SDKs that import the generated reference imports of every project into every project
/// (Unity 6.7) import those of the project alone, as later SDKs do. Every project got the
/// analyzers and settings that any assembly definition hands to its referencers, and each
/// build reported the repeated imports with thousands of MSB4011 warnings.
/// </item>
/// </list>
/// </summary>
internal sealed partial class PatchMSBuildSdkOperation : IUpdateOperation
{
    // The file that tells the packages made by this operation from the editor's own.
    private const string MarkerEntryName = "UnityRoslynUpdater.txt";

    private const string GeneratedCommonPath = "$(SolutionDir)Library/MSBuild/GeneratedPropsTargets/Common/";
    private const string NotRestoring = "'$(IsUnityRestoring)' != 'true'";

    public bool IsOptIn => true;

    public bool CanRestore => true;

    public string? GetUnsupportedReason(UpdateContext context)
    {
        return Directory.Exists(GetFeedPath(context))
            ? null
            : $"The 'msbuild' operation needs the MSBuild SDK packages of the editor, which Unity 6.7 and later ship, but {GetFeedPath(context)} does not exist.";
    }

    public Task ExecuteAsync(UpdateContext context)
    {
        var feedPath = GetFeedPath(context);


        //
        // The packages can't be patched in place. MSBuild doesn't read them from the editor:
        // NuGet extracts each version once into the global packages folder of the user, and
        // uses that copy from then on, without checking it against the package again. A copy
        // extracted before the patch would hide it, on this machine and on any other.
        //
        // So the editor's packages are left alone, and patched copies with a higher version
        // are added next to them. The editor pins the highest version of Unity.Sdk it finds
        // here for all of its SDKs, in the global.json of a project, and NuGet extracts that
        // version into a directory of its own.
        //
        var version = GetEditorSdkVersion(feedPath);

        foreach (var required in (ReadOnlySpan<string>)["Unity.Sdk", "Unity.EntryPoint.Sdk"])
        {
            if (!File.Exists(Path.Combine(feedPath, $"{required}.{version}.nupkg")))
                throw new UpdateException($"Could not find {required}.{version}.nupkg in {feedPath}.");
        }

        var unitySdkPath = Path.Combine(feedPath, $"Unity.Sdk.{version}.nupkg");
        var unitySdkTargets = ReadEntryText(unitySdkPath, "Sdk/Sdk.targets");

        //
        // Unity 6 runs scripts on Mono: its projects keep targeting .NET Standard 2.1. In Unity 7
        // the SDKs pinned that framework and C# 9 up to 1.0.128 (7000.0.0a22). Later ones take
        // both from the API compatibility level of the project, as the default pipeline does,
        // and are left alone.
        //
        var frameworkFollowsSettings = unitySdkTargets.Contains("UnityRuntimeTargetFramework", StringComparison.Ordinal);
        var targetFramework = context.IsUnity7OrLater && !frameworkFollowsSettings ? GetTargetFramework(context) : null;

        // Both SDKs import the generated files the same way, so both are changed or neither is.
        var scopeImports = AllGeneratedCommonImportsRegex().IsMatch(ReadEntryText(unitySdkPath, "Sdk/Sdk.props"));

        // Later SDKs import UnityProject.Build.targets themselves.
        var importProjectTargets = !unitySdkTargets.Contains("UnityProject.Build.targets", StringComparison.Ordinal);

        // The folder of the build tasks is named after the .NET version that MSBuild runs on.
        var addTasksFallback = TryReadEntryText(unitySdkPath, "Sdk/Tasks.props") is { } tasksProps && NetFrameworkTasksFolderRegex().Count(tasksProps) == 1;

        var changes = new List<string>();

        if (targetFramework is not null)
            changes.Add($"projects target {targetFramework} and the latest C# version by default");

        if (importProjectTargets)
            changes.Add("UnityProject.Build.targets is imported into every project outside a package, after the project's own content");

        changes.Add("a change to UnityProject.Build.props or UnityProject.Build.targets rebuilds the projects that import them");
        changes.Add("a change to the scripting defines, references or analyzers that the editor generates rebuilds every project");

        if (scopeImports)
            changes.Add("a project imports its own generated reference imports instead of those of every project");

        if (addTasksFallback)
            changes.Add("an IDE that runs MSBuild on a newer .NET than the editor's loads the build tasks that the SDK has");

        var packages = new List<(string Id, List<PackageEntry> Entries)>();

        foreach (var path in Directory.EnumerateFiles(feedPath, $"*.{version}.nupkg").Order(StringComparer.OrdinalIgnoreCase))
        {
            var id = Path.GetFileName(path)[..^$".{version}.nupkg".Length];
            packages.Add((id, ReadPatchedEntries(id, path, targetFramework, scopeImports, importProjectTargets, addTasksFallback)));
        }

        // The fourth version component is derived from the patched content. The same patch of
        // the same packages always gets the same version, and anything else another one, so
        // a copy that NuGet extracted earlier is never mistaken for these packages.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        foreach (var (id, entries) in packages)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(id));

            foreach (var entry in entries)
            {
                hash.AppendData(Encoding.UTF8.GetBytes(entry.Name));
                hash.AppendData(entry.Content);
            }
        }

        var revision = 1 + BinaryPrimitives.ReadUInt32LittleEndian(hash.GetHashAndReset()) % 999_999_999;
        var patchedVersion = new Version(version.Major, version.Minor, version.Build, (int)revision);

        // Everything is prepared before the directory is changed.
        var patchedPackages = packages
            .Select(package => (Path: Path.Combine(feedPath, $"{package.Id}.{patchedVersion}.nupkg"), Content: CreatePackage(package.Id, package.Entries, version, patchedVersion, changes)))
            .ToList();

        try
        {
            RemovePatchedPackages(feedPath);

            foreach (var (path, content) in patchedPackages)
                File.WriteAllBytes(path, content);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"Could not write the patched MSBuild SDK packages to {feedPath}: {e.Message}");
        }

        Console.WriteLine($"Added MSBuild SDK packages {patchedVersion} to {feedPath}. In the MSBuild compilation mode:");

        foreach (var change in changes)
            Console.WriteLine($"  - {char.ToUpperInvariant(change[0])}{change[1..]}.");

        return Task.CompletedTask;
    }

    public Task RestoreAsync(UpdateContext context)
    {
        var count = RemovePatchedPackages(GetFeedPath(context));

        if (count > 0)
            Console.WriteLine($"Removed the patched MSBuild SDK packages from {GetFeedPath(context)}.");

        return Task.CompletedTask;
    }

    [GeneratedRegex(@"^net(\d+)\.(\d+)$")]
    private static partial Regex NetTargetFrameworkRegex();

    [GeneratedRegex("""(<TargetFramework Condition="\$\(TargetFramework\) == ''">)[^<]+(</TargetFramework>)""")]
    private static partial Regex DefaultTargetFrameworkRegex();

    // Unity.Sdk forces this on the projects of packages.
    [GeneratedRegex(@"(<TargetFramework>)netstandard2\.1(</TargetFramework>)")]
    private static partial Regex PackageTargetFrameworkRegex();

    [GeneratedRegex("""(<LangVersion Condition="\$\(LangVersion\) == ''">)[^<]+(</LangVersion>)""")]
    private static partial Regex DefaultLangVersionRegex();

    [GeneratedRegex("(<version>)[^<]+(</version>)")]
    private static partial Regex PackageVersionRegex();

    // Unity.Sdk before 1.0.128: one import of the files that Unity generates for all projects.
    [GeneratedRegex("""^(?<indent>[ \t]*)<Import Project="\$\(SolutionDir\)Library/MSBuild/GeneratedPropsTargets/Common/\*\.(?<kind>props|targets)" Condition="'\$\(IsUnityRestoring\)' != 'true'"\s*/>""", RegexOptions.Multiline)]
    private static partial Regex AllGeneratedCommonImportsRegex();

    // The same import in Unity.EntryPoint.Sdk, whose project is the one that every build starts from.
    [GeneratedRegex("""^(?<indent>[ \t]*)<Import Project="\$\(GeneratedPropsTargetsFilesLocation\)/Common/\*\.props"\s*/>""", RegexOptions.Multiline)]
    private static partial Regex EntryPointAllGeneratedCommonPropsRegex();

    [GeneratedRegex("""^(?<indent>[ \t]*)<Import Project="\$\(SolutionDir\)UnityProject\.Build\.props" Condition="[^"]*"\s*/>""", RegexOptions.Multiline)]
    private static partial Regex ProjectBuildPropsImportRegex();

    [GeneratedRegex("""^(?<indent>[ \t]*)<Import Project="\$\(BaseIntermediateOutputPath\)Generated/\*\.targets"\s*/>""", RegexOptions.Multiline)]
    private static partial Regex GeneratedProjectTargetsImportRegex();

    // The last of the lines in Tasks.props that pick the folder of the build tasks.
    [GeneratedRegex("""^(?<indent>[ \t]*)<_UnityTasksSubDir Condition="'\$\(MSBuildRuntimeType\)' != 'Core'">netfx</_UnityTasksSubDir>""", RegexOptions.Multiline)]
    private static partial Regex NetFrameworkTasksFolderRegex();

    [GeneratedRegex(@"^Sdk/tasks/(net\d+\.\d+)/")]
    private static partial Regex TasksFolderRegex();

    private static string GetFeedPath(UpdateContext context)
    {
        return Path.Combine(context.EditorDataPath, "MSBuild", "sdk-nugets");
    }

    /// <summary>
    /// The .NET target framework of the editor: the newest one that Unity ships its own
    /// reference assemblies for, which Unity.Sdk adds to a project by target framework.
    /// </summary>
    private static string GetTargetFramework(UpdateContext context)
    {
        var targetingPacksPath = Path.Combine(context.EditorDataPath, "BCLExtensions", "TargetingPacks");

        var targetFramework = Directory.Exists(targetingPacksPath)
            ? Directory.EnumerateDirectories(targetingPacksPath)
                .Select(directory => NetTargetFrameworkRegex().Match(Path.GetFileName(directory)))
                .Where(match => match.Success)
                .MaxBy(match => new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value)))
            : null;

        return targetFramework?.Value
            ?? throw new UpdateException($"Could not determine the .NET version of the editor: {targetingPacksPath} contains no .NET targeting pack.");
    }

    /// <summary>The version of its SDKs that the editor ships with, found the way the editor finds it.</summary>
    private static Version GetEditorSdkVersion(string feedPath)
    {
        const string Prefix = "Unity.Sdk.";
        const string Suffix = ".nupkg";
        Version? version = null;

        foreach (var path in Directory.EnumerateFiles(feedPath, $"{Prefix}*{Suffix}"))
        {
            var fileName = Path.GetFileName(path);

            if (Version.TryParse(fileName[Prefix.Length..^Suffix.Length], out var candidate) && (version is null || candidate > version) && !IsPatchedPackage(path))
                version = candidate;
        }

        if (version is null)
            throw new UpdateException($"Could not find the Unity.Sdk package in {feedPath}.");

        if (version.Build < 0 || version.Revision >= 0)
            throw new UpdateException($"Unity.Sdk has version {version}, which this tool can't derive a version for the patched packages from.");

        return version;
    }

    private sealed record PackageEntry(string Name, byte[] Content, DateTimeOffset LastWriteTime);

    /// <summary>Reads the files of a package, with its Sdk.props and Sdk.targets patched.</summary>
    private static List<PackageEntry> ReadPatchedEntries(string id, string path, string? targetFramework, bool scopeImports, bool importProjectTargets, bool addTasksFallback)
    {
        var entries = new List<PackageEntry>();
        using var archive = ZipFile.OpenRead(path);

        // The newest .NET that the package has build tasks for (Sdk/tasks/net10.0/...).
        var tasksFolder = archive.Entries
            .Select(entry => TasksFolderRegex().Match(entry.FullName))
            .Where(match => match.Success)
            .Select(match => match.Groups[1].Value)
            .Distinct()
            .MaxBy(name => Version.Parse(name["net".Length..]));

        foreach (var entry in archive.Entries)
        {
            using var content = new MemoryStream();

            using (var stream = entry.Open())
                stream.CopyTo(content);

            var bytes = content.ToArray();

            bytes = (id, entry.FullName) switch
            {
                ("Unity.Sdk", "Sdk/Sdk.props") => PatchText(bytes, text => PatchUnitySdkProps(text, targetFramework, scopeImports)),
                ("Unity.Sdk", "Sdk/Sdk.targets") when scopeImports || importProjectTargets => PatchText(bytes, text => PatchUnitySdkTargets(text, scopeImports, importProjectTargets)),
                ("Unity.Sdk", "Sdk/Tasks.props") when addTasksFallback && tasksFolder is not null => PatchText(bytes, text => PatchUnitySdkTasksProps(text, tasksFolder)),
                ("Unity.EntryPoint.Sdk", "Sdk/Sdk.props") => PatchText(bytes, text => PatchEntryPointSdkProps(text, targetFramework, scopeImports)),
                _ => bytes,
            };

            entries.Add(new PackageEntry(entry.FullName, bytes, entry.LastWriteTime));
        }

        return entries;
    }

    private static string ReadEntryText(string path, string entryName)
    {
        return TryReadEntryText(path, entryName)
            ?? throw new UpdateException($"Could not find {entryName} in {path}. The MSBuild SDKs of this Unity version are not supported.");
    }

    private static string? TryReadEntryText(string path, string entryName)
    {
        using var archive = ZipFile.OpenRead(path);

        if (archive.GetEntry(entryName) is not { } entry)
            return null;

        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    //
    // Unity.Sdk loads its build tasks from the folder named after the .NET version that MSBuild
    // runs on, and ships that folder for the .NET of the editor alone. An IDE that runs MSBuild
    // on a newer .NET then fails to load them (MSB4062 for every project with an IL post
    // processor). Tasks built for an older .NET load in a newer one, so the folder that exists is
    // used instead. Unity's own builds are not affected: they find their folder.
    //
    private static string PatchUnitySdkTasksProps(string props, string tasksFolder)
    {
        return ReplaceLine(props, NetFrameworkTasksFolderRegex(), "the tasks folder for .NET Framework in Unity.Sdk", match =>
        [
            match.Value.TrimStart(),
            "<!-- An IDE can run MSBuild on a newer .NET than the one that Unity ships its tasks for. -->",
            $"""<_UnityTasksSubDir Condition="'$(MSBuildRuntimeType)' == 'Core' And !Exists('$(MSBuildThisFileDirectory)tasks/$(_UnityTasksSubDir)/')">{tasksFolder}</_UnityTasksSubDir>""",
        ]);
    }

    private static byte[] CreatePackage(string id, List<PackageEntry> entries, Version version, Version patchedVersion, List<string> changes)
    {
        using var output = new MemoryStream();

        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                var bytes = entry.Content;

                // NuGet takes the version of a package from its .nuspec file.
                if (entry.Name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".psmdcp", StringComparison.OrdinalIgnoreCase))
                    bytes = PatchText(bytes, text => Replace(text, PackageVersionRegex(), patchedVersion.ToString(), 1, $"the version of {id}"));

                WriteEntry(archive, entry.Name, bytes, entry.LastWriteTime);
            }

            WriteEntry(archive, MarkerEntryName, Encoding.UTF8.GetBytes($"{id} {version}, changed by UnityRoslynUpdater: {string.Join("; ", changes)}.{Environment.NewLine}"), entries[0].LastWriteTime);
        }

        return output.ToArray();
    }

    private static string PatchUnitySdkProps(string props, string? targetFramework, bool scopeImports)
    {
        if (targetFramework is not null)
        {
            props = Replace(props, DefaultTargetFrameworkRegex(), targetFramework, 1, "the default target framework in Unity.Sdk");
            props = Replace(props, PackageTargetFrameworkRegex(), targetFramework, 1, "the target framework of packages in Unity.Sdk");
            props = Replace(props, DefaultLangVersionRegex(), "latest", 1, "the default language version in Unity.Sdk");
        }

        if (scopeImports)
        {
            props = ReplaceLine(props, AllGeneratedCommonImportsRegex(), "the import of the generated props files in Unity.Sdk", _ =>
            [
                OwnGeneratedImport("$(MSBuildProjectName).ProjectReferenceImports.props"),
                OwnGeneratedImport("UnityPackages.props"),
            ]);
        }

        //
        // Unity's project cache skips a project whose inputs are older than its outputs, and
        // takes the inputs from the items named in UpToDateBuildItems.props. The two files that
        // a Unity project configures all of its projects with are not among them: after a change
        // to one of them nothing was built, and a project that was built for another reason got
        // the new settings while the others kept the old ones.
        //
        // Listing them also gives a way to make MSBuild evaluate the projects again, which it
        // only does when a file that they import has changed: saving UnityProject.Build.props
        // is enough for a condition such as Exists(...) to be read anew.
        //
        return ReplaceLine(props, ProjectBuildPropsImportRegex(), "the import of UnityProject.Build.props in Unity.Sdk", match =>
        [
            match.Value.TrimStart(),
            """<ItemGroup Condition="'$(CurrentPackageName)' == ''">""",
            """  <_PropsAndTargetsThatCanInvalidateTheBuild Include="$(SolutionDir)UnityProject.Build.props" Condition="Exists('$(SolutionDir)UnityProject.Build.props')"/>""",
            """  <_PropsAndTargetsThatCanInvalidateTheBuild Include="$(SolutionDir)UnityProject.Build.targets" Condition="Exists('$(SolutionDir)UnityProject.Build.targets')"/>""",
            "</ItemGroup>",
            //
            // The same holds for the files that the editor generates for every project, packages
            // included: the scripting defines, the references, the analyzers. The editor starts a
            // compilation after it has rewritten one, for example when the active build profile
            // changes the defines, and that compilation used the earlier content until the editor
            // was restarted. The editor only writes a file whose content changes, so a compilation
            // or a restart without such a change builds no more than before.
            //
            "<ItemGroup>",
            """  <_PropsAndTargetsThatCanInvalidateTheBuild Include="$(SolutionDir)Library/MSBuild/UnityProps/Common/*.props"/>""",
            "</ItemGroup>",
        ]);
    }

    private static string PatchUnitySdkTargets(string targets, bool scopeImports, bool importProjectTargets)
    {
        // The files that mark an assembly as editor-only (*.comp.targets) still apply to every project.
        if (scopeImports)
        {
            targets = ReplaceLine(targets, AllGeneratedCommonImportsRegex(), "the import of the generated targets files in Unity.Sdk", _ =>
            [
                $"""<Import Project="{GeneratedCommonPath}*.comp.targets" Condition="{NotRestoring}"/>""",
                OwnGeneratedImport("$(MSBuildProjectName).ProjectReferenceImports.targets"),
                OwnGeneratedImport("UnityPackages.targets"),
            ]);
        }

        //
        // Imported where Unity.Sdk 1.0.128 imports it: after the files that Unity generates, and
        // before the SDK turns UpmProjectReference items into project references. A project can
        // then still change those items, for example to point the reference that an assembly
        // definition has to a hand-written project at that project.
        //
        if (importProjectTargets)
        {
            targets = ReplaceLine(targets, GeneratedProjectTargetsImportRegex(), "the import of the generated targets of a project in Unity.Sdk", match =>
            [
                match.Value.TrimStart(),
                "",
                "<!-- We only import Project Extensions for none packages -->",
                """<Import Project="$(SolutionDir)UnityProject.Build.targets" Condition="'$(CurrentPackageName)' == '' and Exists('$(SolutionDir)UnityProject.Build.targets')"/>""",
            ]);
        }

        return targets;
    }

    private static string PatchEntryPointSdkProps(string props, string? targetFramework, bool scopeImports)
    {
        // The entry point project references every other project, so it has to target what they target.
        if (targetFramework is not null)
            props = Replace(props, DefaultTargetFrameworkRegex(), targetFramework, 1, "the default target framework in Unity.EntryPoint.Sdk");

        // It compiles nothing, so of the generated files it only needs the list of packages.
        if (scopeImports)
        {
            props = ReplaceLine(props, EntryPointAllGeneratedCommonPropsRegex(), "the import of the generated props files in Unity.EntryPoint.Sdk", _ =>
            [
                """<Import Project="$(GeneratedPropsTargetsFilesLocation)/Common/UnityPackages.props" Condition="Exists('$(GeneratedPropsTargetsFilesLocation)/Common/UnityPackages.props')"/>""",
            ]);
        }

        return props;
    }

    private static string OwnGeneratedImport(string fileName)
    {
        return $"""<Import Project="{GeneratedCommonPath}{fileName}" Condition="{NotRestoring} And Exists('{GeneratedCommonPath}{fileName}')"/>""";
    }

    /// <summary>
    /// Replaces the one line that <paramref name="regex"/> matches with the given lines, at the
    /// indentation and with the line endings of that line. As with <see cref="Replace"/>, anything
    /// but one match is an error.
    /// </summary>
    private static string ReplaceLine(string text, Regex regex, string description, Func<Match, string[]> getLines)
    {
        var count = regex.Count(text);

        if (count != 1)
            throw new UpdateException($"Could not patch {description}: expected 1 place to change, but found {count}. The MSBuild SDKs of this Unity version are not supported.");

        var newLine = text.Contains("\r\n") ? "\r\n" : "\n";

        return regex.Replace(text, match =>
        {
            var indent = match.Groups["indent"].Value;
            return string.Join(newLine, getLines(match).Select(line => line.Length == 0 ? line : indent + line));
        });
    }

    /// <summary>
    /// Replaces the value between the two groups of <paramref name="regex"/>. The SDKs of another
    /// Unity version may be written differently, so anything but the expected matches is an error.
    /// </summary>
    private static string Replace(string text, Regex regex, string value, int expectedCount, string description)
    {
        var count = regex.Count(text);

        if (count != expectedCount)
            throw new UpdateException($"Could not patch {description}: expected {expectedCount} place(s) to change, but found {count}. The MSBuild SDKs of this Unity version are not supported.");

        return regex.Replace(text, match => match.Groups[1].Value + value + match.Groups[2].Value);
    }

    private static byte[] PatchText(byte[] bytes, Func<string, string> patch)
    {
        // A byte order mark survives the round trip as a character.
        return Encoding.UTF8.GetBytes(patch(Encoding.UTF8.GetString(bytes)));
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes, DateTimeOffset lastWriteTime)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = lastWriteTime;

        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static int RemovePatchedPackages(string feedPath)
    {
        var count = 0;

        foreach (var path in Directory.EnumerateFiles(feedPath, "*.nupkg").ToList())
        {
            if (!IsPatchedPackage(path))
                continue;

            File.Delete(path);
            count++;
        }

        return count;
    }

    private static bool IsPatchedPackage(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.GetEntry(MarkerEntryName) is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
