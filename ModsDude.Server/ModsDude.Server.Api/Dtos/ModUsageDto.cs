using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Dtos;

/// <summary>
/// Which of a repo's profiles pin one registered version in their newest revision, and how many pin it
/// in an older one. A profile that has held it all along is in both.
/// </summary>
/// <remarks>
/// Its own resource rather than a field on <see cref="ModDto"/>, because usage changes when a profile is
/// saved, not when a version is.
/// </remarks>
/// <param name="HeadProfiles">
/// Positions in the page's <c>Profiles</c> list, ascending. Positions rather than ids keep a page of
/// thousands of rows small.
/// </param>
public record ModUsageDto(string ModId, string VersionId, IReadOnlyList<int> HeadProfiles, int PastProfileCount)
{
    public static ModUsageDto FromModel(ModVersionUsage model, IReadOnlyDictionary<ProfileId, int> profilePositions)
    {
        return new ModUsageDto(
            model.ModId.Value,
            model.VersionId.Value,
            [.. model.HeadProfileIds.Select(x => profilePositions[x]).Order()],
            model.PastProfileCount);
    }
}
