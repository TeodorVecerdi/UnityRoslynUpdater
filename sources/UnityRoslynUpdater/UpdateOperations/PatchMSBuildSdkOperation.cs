using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityRoslynUpdater;

/// <summary>
/// Makes the MSBuild compilation mode of Unity 7 compile the way its default pipeline can:
/// against .NET instead of .NET Standard 2.1, and with the latest language version instead
/// of C# 9. Both are defaults of the MSBuild SDKs that Unity's projects are built with
/// (Unity.Sdk and Unity.EntryPoint.Sdk), which the editor ships as NuGet packages.
/// </summary>
internal sealed partial class PatchMSBuildSdkOperation : IUpdateOperation
{
    // The file that tells the packages made by this operation from the editor's own.
    private const string MarkerEntryName = "UnityRoslynUpdater.txt";

    public bool IsOptIn => true;

    public bool CanRestore => true;

    public string? GetUnsupportedReason(UpdateContext context)
    {
        if (!context.IsUnity7OrLater)
            return "The 'msbuild' operation requires Unity 7 or later.";

        return Directory.Exists(GetFeedPath(context))
            ? null
            : $"The 'msbuild' operation needs the MSBuild SDK packages of the editor, but {GetFeedPath(context)} does not exist.";
    }

    public Task ExecuteAsync(UpdateContext context)
    {
        var feedPath = GetFeedPath(context);
        var targetFramework = GetTargetFramework(context);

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
        var packages = new List<(string Id, List<PackageEntry> Entries)>();

        foreach (var path in Directory.EnumerateFiles(feedPath, $"*.{version}.nupkg").Order(StringComparer.OrdinalIgnoreCase))
        {
            var id = Path.GetFileName(path)[..^$".{version}.nupkg".Length];
            packages.Add((id, ReadPatchedEntries(id, path, targetFramework)));
        }

        foreach (var required in (ReadOnlySpan<string>)["Unity.Sdk", "Unity.EntryPoint.Sdk"])
        {
            if (!packages.Any(package => package.Id == required))
                throw new UpdateException($"Could not find {required}.{version}.nupkg in {feedPath}.");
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
            .Select(package => (Path: Path.Combine(feedPath, $"{package.Id}.{patchedVersion}.nupkg"), Content: CreatePackage(package.Id, package.Entries, version, patchedVersion, targetFramework)))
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

        Console.WriteLine($"Added MSBuild SDK packages {patchedVersion} to {feedPath}. In the MSBuild compilation mode, projects now target {targetFramework} and the latest C# version by default.");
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

    /// <summary>Reads the files of a package, with the defaults in its Sdk.props changed.</summary>
    private static List<PackageEntry> ReadPatchedEntries(string id, string path, string targetFramework)
    {
        var entries = new List<PackageEntry>();
        using var archive = ZipFile.OpenRead(path);

        foreach (var entry in archive.Entries)
        {
            using var content = new MemoryStream();

            using (var stream = entry.Open())
                stream.CopyTo(content);

            var bytes = content.ToArray();

            if (entry.FullName == "Sdk/Sdk.props")
            {
                bytes = PatchText(bytes, text => id switch
                {
                    "Unity.Sdk" => PatchUnitySdk(text, targetFramework),
                    "Unity.EntryPoint.Sdk" => PatchEntryPointSdk(text, targetFramework),
                    _ => text,
                });
            }

            entries.Add(new PackageEntry(entry.FullName, bytes, entry.LastWriteTime));
        }

        return entries;
    }

    private static byte[] CreatePackage(string id, List<PackageEntry> entries, Version version, Version patchedVersion, string targetFramework)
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

            WriteEntry(archive, MarkerEntryName, Encoding.UTF8.GetBytes($"{id} {version}, with {targetFramework} and the latest C# version as defaults. Made by UnityRoslynUpdater.{Environment.NewLine}"), entries[0].LastWriteTime);
        }

        return output.ToArray();
    }

    private static string PatchUnitySdk(string props, string targetFramework)
    {
        props = Replace(props, DefaultTargetFrameworkRegex(), targetFramework, 1, "the default target framework in Unity.Sdk");
        props = Replace(props, PackageTargetFrameworkRegex(), targetFramework, 1, "the target framework of packages in Unity.Sdk");
        return Replace(props, DefaultLangVersionRegex(), "latest", 1, "the default language version in Unity.Sdk");
    }

    // The entry point project references every other project, so it has to target what they target.
    private static string PatchEntryPointSdk(string props, string targetFramework)
    {
        return Replace(props, DefaultTargetFrameworkRegex(), targetFramework, 1, "the default target framework in Unity.EntryPoint.Sdk");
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
