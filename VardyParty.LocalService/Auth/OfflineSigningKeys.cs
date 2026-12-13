using Microsoft.IdentityModel.Tokens;

namespace VardyParty.LocalService.Auth;

/// <summary>
/// Reads an identity provider's signing keys from a local JWKS file. Honoured only on
/// isolated hosts (Testing, or a conformance host), so the real JWT validation can run
/// against a mock identity provider with no metadata fetch.
/// </summary>
public static class OfflineSigningKeys
{
    public const string ConfigurationKey = "Auth0:OfflineJwksPath";

    public static IReadOnlyList<SecurityKey>? Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var json = File.ReadAllText(path);
        var set = new JsonWebKeySet(json);
        var keys = set.GetSigningKeys();
        if (keys.Count == 0)
        {
            throw new InvalidOperationException($"{ConfigurationKey} has no signing keys.");
        }

        return keys.ToList();
    }
}
