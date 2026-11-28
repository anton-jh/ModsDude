using ModsDude.Client.Core.Notices;
using ModsDude.Client.Core.Repos;

namespace ModsDude.Client.Core.Tests.Notices;

public class UnsupportedRepoNoticeTests
{
    [Fact]
    public void It_names_the_repo_and_its_adapter_and_cannot_be_dismissed()
    {
        var notice = UnsupportedRepoNotice.For(new UnsupportedRepo(Guid.NewGuid(), "The farm", "_gone@3"));

        Assert.Contains("The farm", notice.Headline);
        Assert.Equal(NoticeSeverity.Info, notice.Severity);
        Assert.False(notice.CanDismiss);
        Assert.Contains(notice.Facts, x => x.Value == "_gone@3");
    }

    [Fact]
    public void Each_repo_has_its_own_key()
    {
        var first = UnsupportedRepoNotice.For(new UnsupportedRepo(Guid.NewGuid(), "Repo", "_gone@3"));
        var second = UnsupportedRepoNotice.For(new UnsupportedRepo(Guid.NewGuid(), "Repo", "_gone@3"));

        Assert.NotEqual(first.Key, second.Key);
    }
}
