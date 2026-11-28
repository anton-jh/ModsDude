using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Repos;

/// <summary>
/// A repo this account is in whose game adapter this build can't build, because it doesn't have the
/// adapter or can't read the repo's base settings. It can't be opened, only listed.
/// </summary>
public sealed record UnsupportedRepo(Guid Id, string Name, string AdapterId)
{
    public static UnsupportedRepo From(RepoDto repo) => new(repo.Id, repo.Name, repo.AdapterId);
}
