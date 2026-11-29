using ModsDude.Client.Core.Models;

namespace ModsDude.Client.Core.Profiles.Editor;

/// <summary>
/// What the editor's draft was read from: the revision a save is based on and the ignore list version
/// its change is sent against.
/// </summary>
public sealed record ProfileEditorBasis(int Revision, int IgnoreListVersion)
{
    /// <summary>
    /// What the editor does about the profile as the store now holds it. Only a newer revision or
    /// ignore list counts: the store can trail the editor's own read, such as right after its own save.
    /// </summary>
    public ProfileEditorRemoteChange RemoteChangeFor(Profile profile, bool hasUnsavedChanges)
    {
        var isBehind = profile.HeadRevision > Revision || profile.IgnoreListVersion > IgnoreListVersion;

        return isBehind is false ? ProfileEditorRemoteChange.None
            : hasUnsavedChanges ? ProfileEditorRemoteChange.ShowChangedElsewhere
            : ProfileEditorRemoteChange.Reload;
    }
}


public enum ProfileEditorRemoteChange
{
    None,

    /// <summary>Nothing would be lost, so the draft is read again.</summary>
    Reload,

    /// <summary>The draft holds unsaved changes, so the user decides when to reload.</summary>
    ShowChangedElsewhere
}
