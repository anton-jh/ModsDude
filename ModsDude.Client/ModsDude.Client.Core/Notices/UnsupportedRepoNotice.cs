using ModsDude.Client.Core.Repos;

namespace ModsDude.Client.Core.Notices;

/// <summary>
/// The notice for a repo this build can't open, one per repo.
/// </summary>
/// <remarks>
/// Info, so it never raises a toast on every start. It reports a state that dismissing would not
/// change, and nothing else in the app mentions the repo, so it can't be dismissed.
/// </remarks>
public static class UnsupportedRepoNotice
{
    public const string KeyPrefix = "repo/unsupported/";


    public static Notice For(UnsupportedRepo repo)
    {
        var headline = $"'{repo.Name}' can't be opened";

        const string body = "This version of ModsDude doesn't support its game.";

        return new Notice(KeyPrefix + repo.Id, string.Join("|~|", headline, repo.AdapterId), NoticeSeverity.Info, headline)
        {
            Facts = [new NoticeFact("Game adapter", repo.AdapterId)],
            Body = body,
            CanDismiss = false
        };
    }
}
