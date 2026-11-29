using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;

namespace ModsDude.Client.Core.Persistence;

public static class LocalStateMigrations
{
    /// <summary>
    /// Version 7 to 8: times are read as <see cref="DateTimeOffset"/>. A time stored without an offset
    /// was UTC, and is given one so it reads as UTC rather than as this machine's local time.
    /// </summary>
    public static JsonObject TimesGainAnOffset(JsonObject state)
    {
        if (state["FriendActivitySeenUntil"] is JsonObject seen)
        {
            foreach (var userId in seen.Select(x => x.Key).ToList())
            {
                if (TryAsUtc(seen[userId], out var utc))
                {
                    seen[userId] = utc;
                }
            }
        }

        if (state["Games"] is JsonObject games)
        {
            foreach (var game in games.Select(x => x.Value).OfType<JsonObject>())
            {
                if (game["SavegameCheckouts"] is not JsonArray checkouts)
                {
                    continue;
                }

                foreach (var checkout in checkouts.OfType<JsonObject>())
                {
                    if (TryAsUtc(checkout["WrittenAt"], out var utc))
                    {
                        checkout["WrittenAt"] = utc;
                    }
                }
            }
        }

        return state;
    }


    private static bool TryAsUtc(JsonNode? time, [NotNullWhen(true)] out JsonNode? utc)
    {
        utc = null;

        if (time is not JsonValue value
            || value.TryGetValue<string>(out var text) is false
            || DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) is false
            || parsed.Kind != DateTimeKind.Unspecified)
        {
            return false;
        }

        utc = JsonValue.Create(new DateTimeOffset(parsed.Ticks, TimeSpan.Zero));

        return true;
    }
}
