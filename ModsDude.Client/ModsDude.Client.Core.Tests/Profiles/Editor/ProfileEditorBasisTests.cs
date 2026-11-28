using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Profiles.Editor;

namespace ModsDude.Client.Core.Tests.Profiles.Editor;

public class ProfileEditorBasisTests
{
    private static readonly ProfileEditorBasis _basis = new(Revision: 5, IgnoreListVersion: 3);


    [Fact]
    public void A_profile_as_the_draft_was_read_changes_nothing()
    {
        Assert.Equal(ProfileEditorRemoteChange.None, _basis.RemoteChangeFor(Profile(head: 5, ignored: 3), hasUnsavedChanges: true));
        Assert.Equal(ProfileEditorRemoteChange.None, _basis.RemoteChangeFor(Profile(head: 5, ignored: 3), hasUnsavedChanges: false));
    }

    [Theory]
    [InlineData(6, 3)]
    [InlineData(5, 4)]
    [InlineData(6, 4)]
    public void A_newer_revision_or_ignore_list_reloads_a_clean_draft(int head, int ignored)
    {
        Assert.Equal(ProfileEditorRemoteChange.Reload, _basis.RemoteChangeFor(Profile(head, ignored), hasUnsavedChanges: false));
    }

    [Theory]
    [InlineData(6, 3)]
    [InlineData(5, 4)]
    [InlineData(6, 4)]
    public void A_newer_revision_or_ignore_list_is_shown_over_unsaved_changes(int head, int ignored)
    {
        Assert.Equal(ProfileEditorRemoteChange.ShowChangedElsewhere, _basis.RemoteChangeFor(Profile(head, ignored), hasUnsavedChanges: true));
    }

    [Theory]
    [InlineData(4, 3)]
    [InlineData(5, 2)]
    [InlineData(4, 2)]
    public void A_store_trailing_the_drafts_own_read_changes_nothing(int head, int ignored)
    {
        Assert.Equal(ProfileEditorRemoteChange.None, _basis.RemoteChangeFor(Profile(head, ignored), hasUnsavedChanges: false));
        Assert.Equal(ProfileEditorRemoteChange.None, _basis.RemoteChangeFor(Profile(head, ignored), hasUnsavedChanges: true));
    }


    private static Profile Profile(int head, int ignored)
        => new(new ProfileDto { Id = Guid.NewGuid(), RepoId = Guid.NewGuid(), Name = "Main", HeadRevision = head, IgnoreListVersion = ignored });
}
