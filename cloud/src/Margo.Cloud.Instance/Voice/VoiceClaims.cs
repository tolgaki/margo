using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Margo.Cloud.State.Core;

namespace Margo.Cloud.Voice;

/// <summary><c>check_claims</c>: what a validated token's claims must say for a voice session.</summary>
public static class VoiceClaims
{
    /// <summary>
    /// <c>check_claims(claims, tenant_id=, client_id=, scope=, now=)</c>: the caller's object ID if the claims allow a
    /// voice session. The signature, issuer and expiry are checked first (<see cref="Jwt.EntraTokenVerifier"/>); this checks
    /// what the claims mean: the right tenant, audience and delegated scope, and a user (not an app) caller.
    /// </summary>
    /// <param name="claims">The token's payload.</param>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="clientId">The blueprint's application ID.</param>
    /// <param name="scope">The delegated voice scope.</param>
    /// <param name="now">Seconds since the epoch; null for the current time.</param>
    /// <exception cref="TokenRejectedException">With Python's reason.</exception>
    public static string Check(JsonNode? claims, string tenantId, string clientId, string scope, double? now = null)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentNullException.ThrowIfNull(scope);
        var time = now ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        if (claims is not JsonObject values)
        {
            throw new TokenRejectedException("no claims");
        }

        if (!PyNode.Is(PyNode.Get(values, "tid"), tenantId))
        {
            throw new TokenRejectedException("token is from another tenant");
        }

        if (!PyNode.IsOneOf(PyNode.Get(values, "aud"), clientId, "api://" + clientId))
        {
            throw new TokenRejectedException("token is for another application");
        }

        var scopes = values.ContainsKey("scp") ? PyNode.Str(values["scp"]) : "";
        if (!SplitWhitespace(scopes).Contains(scope, StringComparer.Ordinal))
        {
            throw new TokenRejectedException("token lacks the voice scope");
        }

        var exp = PyNode.Get(values, "exp");
        if (!PyNode.IsNumber(exp) || AtOrBefore(exp!, time))
        {
            throw new TokenRejectedException("token has expired");
        }

        var oid = PyNode.AsString(PyNode.Get(values, "oid"));
        if (string.IsNullOrEmpty(oid) || PyNode.Is(PyNode.Get(values, "idtyp"), "app"))
        {
            throw new TokenRejectedException("token does not identify a person");
        }

        return oid;
    }

    /// <summary>Python <c>str.split()</c>: runs of whitespace (<c>str.isspace</c>) separate the words.</summary>
    internal static List<string> SplitWhitespace(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var index = 0; index < text.Length;)
        {
            var codePoint = PyText.CodePointAt(text, index, out var length);
            if (PyText.IsSpace(codePoint))
            {
                if (start >= 0)
                {
                    words.Add(text[start..index]);
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = index;
            }

            index += length;
        }

        if (start >= 0)
        {
            words.Add(text[start..]);
        }

        return words;
    }

    /// <summary>Python <c>value &lt;= now</c> for a number (an int, float or bool), compared exactly.</summary>
    private static bool AtOrBefore(JsonNode value, double now)
    {
        if (PyJson.KindOf(value) == PyKind.Float)
        {
            return PyJson.AsDouble(value) <= now;
        }

        var integer = PyJson.IsBool(value) ? (PyJson.Truthy(value) ? BigInteger.One : BigInteger.Zero) : PyJson.AsInt(value);
        return !double.IsNaN(now) && PyNumbers.CompareIntFloat(integer, now) <= 0;
    }
}
