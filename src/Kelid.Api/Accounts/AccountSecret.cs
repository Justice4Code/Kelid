using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Kelid.Api.Accounts;

internal sealed class AccountSecret(string value, byte[] hash)
{
    public const string ApiKeyPrefix = "kelid_";
    public const string InvitationPrefix = "kelid-invite-";
    private const int EncodedLength = 43;

    public string Value { get; } = value;
    public byte[] Hash { get; } = hash;

    public static AccountSecret Create(string prefix)
    {
        var value = prefix + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return new(value, SHA256.HashData(Encoding.ASCII.GetBytes(value)));
    }

    public static byte[]? ParseHash(string? value, string prefix)
    {
        if (value is null || value.Length != prefix.Length + EncodedLength ||
            !value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var character in value.AsSpan(prefix.Length))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '-' && character != '_')
                return null;
        }

        return SHA256.HashData(Encoding.ASCII.GetBytes(value));
    }
}
