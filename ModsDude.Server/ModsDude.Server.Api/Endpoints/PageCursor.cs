using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace ModsDude.Server.Api.Endpoints;

/// <summary>
/// The opaque cursor every paged listing hands out: the keyset of the last row it returned, as
/// base64url JSON. A listing asks with <c>cursor</c> and answers with <c>NextCursor</c>, which is
/// <c>null</c> once nothing follows.
/// </summary>
public static class PageCursor
{
    private static readonly JsonSerializerOptions _options = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };


    public static string Encode<TKey>(TKey key) where TKey : class
    {
        return Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(key, _options));
    }

    /// <summary>Reads a cursor back. False for anything this server did not issue as a <typeparamref name="TKey"/>.</summary>
    public static bool TryDecode<TKey>(string cursor, [NotNullWhen(true)] out TKey? key) where TKey : class
    {
        key = null;

        if (Base64Url.IsValid(cursor) is false)
        {
            return false;
        }

        try
        {
            key = JsonSerializer.Deserialize<TKey>(Base64Url.DecodeFromChars(cursor), _options);
        }
        catch (JsonException)
        {
            // Client input that is not a cursor. The caller answers with the invalid-cursor problem.
            return false;
        }

        return key is not null;
    }
}
