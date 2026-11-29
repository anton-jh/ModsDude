using ModsDude.Server.Domain.Tags;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Api.Dtos;

/// <summary>
/// <paramref name="DisplayName"/> is what the user is called and is not unique;
/// <paramref name="Tag"/> is four digits that separate them from anybody else called the same. A
/// client shows the tag only where a list actually holds two of a name.
/// <paramref name="AvatarHash"/> is the address of their picture in the image store
/// (<c>GET images/{hash}</c>), or null where they are drawn as their initial.
/// </summary>
public record UserDto(string Id, string DisplayName, string Tag, string? AvatarHash)
{
    public static UserDto FromModel(User user)
    {
        return new(user.Id.Value, user.DisplayName.Value, user.Tag.Value, user.AvatarHash);
    }

    /// <summary>
    /// Somebody a record names by id, with no foreign key holding the user in place. A user who
    /// cannot be resolved falls back to the id and the tag derived from it rather than dropping the record.
    /// </summary>
    public static UserDto Of(UserId userId, UserNameplate? nameplate)
        => new(
            userId.Value,
            nameplate?.DisplayName.Value ?? userId.Value,
            (nameplate?.Tag ?? FourDigitTag.Derive(userId.Value)).Value,
            nameplate?.AvatarHash);
}
