namespace UnityRoslynUpdater;

/// <summary>
/// Replaces directories of a Unity installation with symbolic links, keeping the
/// directories the editor shipped with so they can be put back.
/// </summary>
internal static class DirectoryLink
{
    public static bool IsLink(string path)
    {
        return new DirectoryInfo(path).LinkTarget is not null;
    }

    /// <summary>
    /// Replaces the directory at <paramref name="path"/> with a symbolic link to <paramref name="target"/>.
    /// A directory the editor shipped with is first moved to <paramref name="builtInPath"/>, and a link
    /// created by a previous run is updated.
    /// </summary>
    public static void Replace(string path, string builtInPath, string target)
    {
        if (!Directory.Exists(target))
            throw new UpdateException($"Cannot link {path} to {target}, because that directory does not exist.");

        if (IsLink(path))
        {
            // The directory IS a symbolic link, meaning we have most likely
            // patched this installation previously. We'll delete the link so
            // it can be updated.
            Remove(path);
        }
        else if (Directory.Exists(path))
        {
            // The directory is not a symbolic link, so either we haven't patched
            // this Unity installation yet, or it was repaired since. We'll move the
            // directory to its built-in location, replacing any older copy from a
            // previous run, so the symbolic link can be created.
            try
            {
                if (Directory.Exists(builtInPath))
                    Directory.Delete(builtInPath, recursive: true);

                Directory.CreateDirectory(Path.GetDirectoryName(builtInPath)!);
                Directory.Move(path, builtInPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new UpdateException($"Could not move {path} to {builtInPath}: {e.Message} Make sure the editor and the processes it leaves behind (VBCSCompiler, dotnet) are not running.");
            }
        }

        try
        {
            Directory.CreateSymbolicLink(path, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Don't leave the editor without the directory.
            Restore(path, builtInPath);
            throw new UpdateException($"Could not create a symbolic link at {path}: {e.Message}");
        }
    }

    /// <summary>
    /// Undoes <see cref="Replace"/>: removes the link at <paramref name="path"/> and moves the
    /// directory the editor shipped with back from <paramref name="builtInPath"/>.
    /// </summary>
    public static void Restore(string path, string builtInPath)
    {
        if (IsLink(path))
            Remove(path);

        if (Directory.Exists(builtInPath) && !Directory.Exists(path))
            Directory.Move(builtInPath, path);
    }

    /// <summary>Removes the symbolic link at <paramref name="path"/>, leaving its target untouched.</summary>
    public static void Remove(string path)
    {
        // A link whose target didn't exist when it was created may be a file
        // link rather than a directory link.
        if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
            Directory.Delete(path);
        else
            File.Delete(path);
    }
}
