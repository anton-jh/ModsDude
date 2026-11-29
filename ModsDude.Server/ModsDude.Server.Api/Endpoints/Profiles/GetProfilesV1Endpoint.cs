using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Profiles;

public class GetProfilesV1Endpoint : IEndpoint
{
    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapGet("repos/{repoId:guid}/profiles", GetAll)
            .WithTags("Profiles")
            .RequireRepoLevel(RepoMembershipLevel.Guest);
    }


    private static async Task<Results<Ok<IEnumerable<ProfileDto>>, BadRequest<CustomProblemDetails>>> GetAll(
        Guid repoId,
        ApplicationDbContext dbContext,
        CancellationToken cancellationToken)
    {
        // Live profiles only. An archived one still exists and everything pointing at it goes on
        // pointing at it; it is simply not in this list - see the repo's Archive page.
        var profiles = await dbContext.Profiles
            .AsNoTracking()
            .Where(x => x.RepoId == new RepoId(repoId) && x.ArchivedAt == null)
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(profiles.Select(ProfileDto.FromModel));
    }
}
