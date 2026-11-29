namespace UnityRoslynUpdater;

internal interface IUpdateOperation
{
    /// <summary>
    /// Returns why the operation can't be applied to the editor, or null if it can. Such an
    /// operation is left out by default, and asking for it by name is an error.
    /// </summary>
    string? GetUnsupportedReason(UpdateContext context) => null;

    /// <summary>Whether the operation is only applied when it is asked for by name.</summary>
    bool IsOptIn => false;

    /// <summary>Whether <see cref="RestoreAsync"/> undoes the operation.</summary>
    bool CanRestore => false;

    Task ExecuteAsync(UpdateContext context);

    /// <summary>Puts back what the editor shipped with.</summary>
    Task RestoreAsync(UpdateContext context) => throw new NotSupportedException();
}
