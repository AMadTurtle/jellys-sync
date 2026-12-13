using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.JellysSync.Models;
using MediaBrowser.Controller.Authentication;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Sign-in for users imported from a linked server. Jellyfin uses it for every account whose
/// authentication provider is this class (set by <see cref="UserSync"/>). The password is checked
/// by the user's home server and never stored here. After 5 failures in 15 minutes an account is
/// refused without asking the home server, so this server can't be used to guess passwords there.
/// </summary>
public class JellysSyncAuthProvider : IAuthenticationProvider
{
    private const int MaxFailures = 5;
    private static readonly TimeSpan FailWindow = TimeSpan.FromMinutes(15);

    private readonly UserSync _userSync;
    private readonly ILogger<JellysSyncAuthProvider> _logger;

    public JellysSyncAuthProvider(UserSync userSync, ILogger<JellysSyncAuthProvider> logger)
    {
        _userSync = userSync;
        _logger = logger;
    }

    public string Name => "jellys-sync (home server password)";

    public bool IsEnabled => true;

    public async Task<ProviderAuthenticationResult> Authenticate(string username, string password)
    {
        var cfg = Plugin.Instance!.Snapshot();
        var map = cfg.ImportedUsers.FirstOrDefault(m => string.Equals(m.LocalName, username, StringComparison.OrdinalIgnoreCase));
        if (map is null)
        {
            _logger.LogDebug("Sign-in for {User}: not an imported jellys-sync user", Signing.Clean(username, 64));
            throw new AuthenticationException("Invalid username or password.");
        }

        var limitKey = "login:" + map.LocalUserId;
        if (Guard.IsLimited(limitKey, MaxFailures, FailWindow))
        {
            _logger.LogWarning("Sign-in for {User} refused without asking the home server: {Max} failures in the last {Minutes} minutes", map.LocalName, MaxFailures, FailWindow.TotalMinutes);
            throw new AuthenticationException("Too many failed sign-ins. Try again later.");
        }

        if (!map.Active)
        {
            _logger.LogInformation("Sign-in for {User} refused: their home server no longer shares this account", map.LocalName);
            throw new AuthenticationException("This account is no longer shared by its home server.");
        }

        var peer = cfg.Peers.FirstOrDefault(p => p.Id == map.PeerId);
        if (peer is null || peer.State != PeerState.Accepted)
        {
            _logger.LogInformation("Sign-in for {User} refused: home server {Peer} isn't linked (state {State})", map.LocalName, map.PeerId, peer?.State.ToString() ?? "removed");
            throw new AuthenticationException("This account's home server is no longer linked.");
        }

        if (string.IsNullOrEmpty(password) || password.Length > 1024)
        {
            Guard.Fail(limitKey, FailWindow);
            throw new AuthenticationException("Invalid username or password.");
        }

        _logger.LogDebug("Sign-in for {User}: checking password with {Peer} as {Remote}", map.LocalName, peer.Name, map.RemoteName);
        if (!await _userSync.CheckHomePasswordAsync(peer, map, password, CancellationToken.None).ConfigureAwait(false))
        {
            Guard.Fail(limitKey, FailWindow);
            _logger.LogInformation("Sign-in for {User} failed: {Peer} rejected it (wrong password, wrong account, or unreachable)", map.LocalName, peer.Name);
            throw new AuthenticationException("Invalid username or password.");
        }

        Guard.Reset(limitKey);
        _logger.LogInformation("Sign-in for {User} accepted by home server {Peer}", map.LocalName, peer.Name);
        return new ProviderAuthenticationResult { Username = map.LocalName };
    }

    public bool HasPassword(User user) => true;

    public Task ChangePassword(User user, string newPassword)
        => throw new NotSupportedException("This account's password is managed by its home server. Change it there.");
}
