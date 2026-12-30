using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GrainWire;
using NightjarSample.Contracts;

namespace NightjarSample.Server.Heist;

/// <summary>
/// The servers that help the browsers of a voice call find each other. In one network they need none. Between two
/// networks a STUN server tells each browser its public address, and where a network lets nothing in, a TURN server
/// passes the voices on.
/// </summary>
/// <remarks>
/// The TURN server's password is worked out from a secret it shares with this server, as coturn does it with
/// <c>use-auth-secret</c>. It is for one player and holds for some hours, so it is of no use to whoever finds it later.
/// </remarks>
public sealed class CallServers
{
    private static readonly TimeSpan s_validFor = TimeSpan.FromHours(6);
    private readonly string? _stun;
    private readonly string? _turn;
    private readonly byte[] _secret;

    /// <summary>Takes the addresses, such as <c>stun:play.example.com</c>, each of which may be missing.</summary>
    public CallServers(string? stun, string? turn, string? turnSecret)
    {
        _stun = string.IsNullOrWhiteSpace(stun) ? null : stun;
        _turn = string.IsNullOrWhiteSpace(turn) ? null : turn;
        if (_turn is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(turnSecret, "Nightjar:TurnSecret");
        }

        _secret = Encoding.UTF8.GetBytes(turnSecret ?? "");
    }

    /// <summary>The servers for a player who is ready for a call now.</summary>
    public IReadOnlyList<CallServer> For(PlayerId player, DateTimeOffset now)
    {
        List<CallServer> servers = [];
        if (_stun is not null)
        {
            servers.Add(new CallServer(_stun));
        }

        if (_turn is not null)
        {
            string until = (now + s_validFor).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            string userName = $"{until}:{player}";
            servers.Add(new CallServer(_turn, userName, Convert.ToBase64String(HMACSHA1.HashData(_secret, Encoding.UTF8.GetBytes(userName)))));
        }

        return servers;
    }
}
