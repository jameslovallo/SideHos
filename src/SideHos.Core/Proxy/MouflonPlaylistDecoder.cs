using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SideHos.Core.Proxy;

/// <summary>
/// Decodes the non-standard <c>#EXT-X-MOUFLON</c> segment token tags used by
/// Stripchat's Doppio CDN HLS playlists (ported from ShowMo's HlsPlaylist.cpp).
/// The CDN serves a placeholder segment URL on the normal URI line and puts the
/// real, obfuscated segment URI in a preceding <c>#EXT-X-MOUFLON:URI:</c> tag.
/// </summary>
internal static partial class MouflonPlaylistDecoder
{
    private const string DefaultPkey = "Fq6m2TO2ZeBkRPm9";

    private static readonly IReadOnlyDictionary<string, string> Keys =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Zokee2OhPh9kugh4"] = "Quean4cai9boJa5a",
            ["Zeechoej4aleeshi"] = "ubahjae7goPoodi6",
            ["Ook7quaiNgiyuhai"] = "EQueeGh2kaewa3ch",
            ["Fq6m2TO2ZeBkRPm9"] = "xb6di1NF9EFXHUwb",
            ["GrRncsoByZmsiT6L"] = "NigHYyOD9l4rvAEb",
            ["1Dzcc6OjP73LKbtI"] = "Y64UVwX5RrIWnOLp",
            ["N2oLovTIXb0o28Uj"] = "ABE7Sj8jh3oPM2ae",
            ["NTK9aqcLmNFMWrpQ"] = "tOcYOap4Ty1l9Jzb",
            ["7uUnbD0jMCB9GH32"] = "lzCQ6QBTnLpB0zMF",
            ["Ohi7eTRBpkAuML0l"] = "kExe29N2sLFrHGqu",
            ["OLzu7QlySkG2fVRn"] = "CsovScFH9VirSJ4Z",
        };

    [GeneratedRegex("_([A-Za-z0-9+/=]{10,})", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    public static string DecryptUri(string uri, string pkey)
    {
        if (string.IsNullOrEmpty(uri))
        {
            return uri;
        }

        var match = TokenRegex().Match(uri);
        if (!match.Success)
        {
            return uri;
        }

        var token = match.Groups[1].Value;
        var decoded = Decrypt(token, pkey, reverseToken: true);
        if (decoded.Length == 0 || string.Equals(decoded, token, StringComparison.Ordinal))
        {
            return uri;
        }

        return string.Concat(
            uri.AsSpan(0, match.Groups[1].Index),
            decoded,
            uri.AsSpan(match.Groups[1].Index + token.Length));
    }

    public static string DecryptFile(string token, string pkey)
        => Decrypt(token, pkey, reverseToken: false);

    private static string Decrypt(string token, string pkey, bool reverseToken)
    {
        if (string.IsNullOrEmpty(token))
        {
            return token;
        }

        if (reverseToken)
        {
            var characters = token.ToCharArray();
            Array.Reverse(characters);
            token = new string(characters);
        }

        var data = DecodeBase64(token);
        if (data.Length == 0)
        {
            return token;
        }

        var key = Keys.TryGetValue(pkey, out var mapped) ? mapped : Keys[DefaultPkey];
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));

        var builder = new StringBuilder(data.Length);
        for (var i = 0; i < data.Length; i++)
        {
            var value = (char)(data[i] ^ hash[i % hash.Length]);
            if (value >= 0x20 && value != 0x7F)
            {
                builder.Append(value);
            }
        }

        return builder.ToString();
    }

    private static byte[] DecodeBase64(string text)
    {
        var bytes = new List<byte>(text.Length * 3 / 4);
        var buffer = 0;
        var bits = 0;
        foreach (var ch in text)
        {
            if (ch == '=')
            {
                break;
            }

            int value;
            if (ch is >= 'A' and <= 'Z')
            {
                value = ch - 'A';
            }
            else if (ch is >= 'a' and <= 'z')
            {
                value = ch - 'a' + 26;
            }
            else if (ch is >= '0' and <= '9')
            {
                value = ch - '0' + 52;
            }
            else if (ch == '+')
            {
                value = 62;
            }
            else if (ch == '/')
            {
                value = 63;
            }
            else
            {
                continue;
            }

            buffer = (buffer << 6) | value;
            bits += 6;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)((buffer >> bits) & 0xFF));
            }
        }

        return bytes.ToArray();
    }
}
