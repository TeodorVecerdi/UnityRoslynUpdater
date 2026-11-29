using System.Diagnostics;

namespace UnityRoslynUpdater;

internal sealed class UpdateContext
{
    /// <summary>The path to the Unity editor installation.</summary>
    public required string EditorPath { get; init; }

    /// <summary>The path to the Unity editor data directory.</summary>
    public string EditorDataPath => Path.Combine(EditorPath, "Data");

    /// <summary>The major version of the editor (2022, 6000, 7000, ...), read from its executable.</summary>
    public int EditorMajorVersion => field != 0 ? field : field = ReadEditorMajorVersion();

    /// <summary>
    /// Unity 7 runs on CoreCLR and compiles against .NET: it relies on the .NET SDK it ships with for
    /// its own tools and reference assemblies, so that SDK can't be swapped out as a whole.
    /// </summary>
    public bool IsUnity7OrLater => EditorMajorVersion >= 7000;

    /// <summary>The SDK version requested with --sdk, or null to use the newest installed SDK.</summary>
    public string? RequestedSdkVersion { get; init; }

    /// <summary>The .NET SDK to link the editor to. Selected on first use, so operations that don't need it don't require one.</summary>
    public DotNetSdk Sdk => field ??= DotNetRoot.SelectSdk(DotNetRoot.GetLocation(), RequestedSdkVersion);

    private int ReadEditorMajorVersion()
    {
        var executablePath = Path.Combine(EditorPath, "Unity.exe");

        if (!File.Exists(executablePath))
            throw new UpdateException($"Could not determine the Unity version, because {executablePath} does not exist.");

        var version = FileVersionInfo.GetVersionInfo(executablePath).FileMajorPart;

        if (version <= 0)
            throw new UpdateException($"Could not determine the Unity version, because {executablePath} has no version information.");

        return version;
    }
}
