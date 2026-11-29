namespace UnityRoslynUpdater;

internal interface IUpdateOperation
{
    /// <summary>
    /// Returns why the operation can't be applied to the editor, or null if it can. Such an
    /// operation is left out by default, and asking for it by name is an error.
    /// </summary>
    string? GetUnsupportedReason(UpdateContext context) => null;

    Task ExecuteAsync(UpdateContext context);
}
