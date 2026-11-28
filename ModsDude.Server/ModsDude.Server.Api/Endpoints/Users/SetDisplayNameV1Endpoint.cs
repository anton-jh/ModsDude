using Microsoft.AspNetCore.Http.HttpResults;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Application.Exceptions;
using ModsDude.Server.Application.Services;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;
using ModsDude.Server.Persistence.Tags;
using System.Security.Claims;

namespace ModsDude.Server.Api.Endpoints.Users;

/// <summary>
/// Renames the caller. Only ever the caller: the route has no user in it to be anybody else.
/// </summary>
/// <remarks>
/// Names are not unique - see <see cref="DisplayName"/> - but tags are unique per name, so the
/// caller's tag is kept if it is free under the new name, or replaced if not.
/// </remarks>
public class SetDisplayNameV1Endpoint : IEndpoint
{
    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapPut("users/me/displayName", SetDisplayName)
            .WithTags("Users");
    }


    private static async Task<Results<Ok<CurrentUserDto>, BadRequest<CustomProblemDetails>>> SetDisplayName(
        SetDisplayNameRequest request,
        ClaimsPrincipal claimsPrincipal,
        ApplicationDbContext dbContext,
        ITimeService timeService,
        ILogger<SetDisplayNameV1Endpoint> logger,
        CancellationToken cancellationToken)
    {
        if (!DisplayName.TryParse(request.DisplayName, out var displayName, out var error))
        {
            return TypedResults.BadRequest(Problems.InvalidDisplayName(error));
        }

        var user = await dbContext.Users.GetAsync(claimsPrincipal.GetUserId(), cancellationToken)
            ?? throw new NotAuthenticatedException();

        user.Rename(displayName, timeService.Now());

        if (!await dbContext.SaveWithFreeTagAsync(user, logger, cancellationToken))
        {
            return TypedResults.BadRequest(Problems.NoFreeTag);
        }

        return TypedResults.Ok(CurrentUserDto.FromModel(user));
    }


    public record SetDisplayNameRequest(string DisplayName);
}
