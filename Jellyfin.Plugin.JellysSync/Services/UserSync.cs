using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.JellysSync.Models;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Copies user accounts between linked servers. Only the user name and id cross over. An imported user signs in
/// with their home server's password: <see cref="JellysSyncAuthProvider"/> asks the home server to check it,
/// so passwords and password hashes are never copied or stored.
/// <para>Security: administrators and disabled users are never shared. Imported accounts are locked down
/// (not admin, hidden from the login screen, no downloads, deletion or remote control) and only see the
/// libraries chosen for that linked server.</para>
/// </summary>
public partial class UserSync
{
    /// <summary>Most users imported from one linked server.</summary>
    private const int MaxUsersPerPeer = 100;

    /// <summary>Most simultaneous sessions for an imported account.</summary>
    private const int MaxSessions = 3;

    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly PeerClient _client;
    private readonly ILogger<UserSync> _logger;

    public UserSync(IUserManager userManager, ISessionManager sessionManager, PeerClient client, ILogger<UserSync> logger)
    {
        _userManager = userManager;
        _sessionManager = sessionManager;
        _client = client;
        _logger = logger;
    }

    /// <summary>
    /// Makes each imported account's enabled state match its link: disabled (and signed out everywhere) when its home
    /// server no longer shares it, is blocked or removed; enabled again when it is shared again. An account an admin
    /// disabled by hand stays disabled. Runs at the end of every sync, and blocking or removing a server starts one.
    /// </summary>
    public async Task EnforceAccountStatesAsync()
    {
        var cfg = Plugin.Instance!.Snapshot();
        foreach (var m in cfg.ImportedUsers)
        {
            if (!Guid.TryParse(m.LocalUserId, out var id) || _userManager.GetUserById(id) is not { } user)
            {
                continue;
            }

            var peer = cfg.Peers.FirstOrDefault(p => p.Id == m.PeerId);
            var shouldWork = m.Active && peer is { State: PeerState.Accepted };
            var policy = _userManager.GetUserDto(user).Policy;
            if (!shouldWork && !policy.IsDisabled)
            {
                policy.IsDisabled = true;
                policy.AuthenticationProviderId = ProviderId;
                await _userManager.UpdatePolicyAsync(id, policy).ConfigureAwait(false);
                Plugin.Instance.Change(c =>
                {
                    var x = c.ImportedUsers.FirstOrDefault(u => u.LocalUserId == m.LocalUserId);
                    if (x is not null)
                    {
                        x.DisabledBySync = true;
                    }
                });
                await RevokeSessionsAsync(id, m.LocalName).ConfigureAwait(false);
                _logger.LogInformation("Disabled imported account {Local} and signed it out: its home server {Peer} {Reason}", m.LocalName, peer?.Name ?? m.PeerId, peer is null ? "was removed" : peer.State == PeerState.Blocked ? "is blocked" : "no longer shares it");
            }
            else if (shouldWork && policy.IsDisabled && m.DisabledBySync)
            {
                policy.IsDisabled = false;
                policy.AuthenticationProviderId = ProviderId;
                await _userManager.UpdatePolicyAsync(id, policy).ConfigureAwait(false);
                Plugin.Instance.Change(c =>
                {
                    var x = c.ImportedUsers.FirstOrDefault(u => u.LocalUserId == m.LocalUserId);
                    if (x is not null)
                    {
                        x.DisabledBySync = false;
                    }
                });
                _logger.LogInformation("Re-enabled imported account {Local}: {Peer} shares it again", m.LocalName, peer!.Name);
            }
        }
    }

    /// <summary>Ends every session of an account. Called by name so a changed signature between Jellyfin versions can't break the build.</summary>
    private async Task RevokeSessionsAsync(Guid userId, string name)
    {
        try
        {
            var method = _sessionManager.GetType().GetMethod("RevokeUserTokens");
            if (method?.Invoke(_sessionManager, method.GetParameters().Length == 2 ? new object?[] { userId, null } : new object?[] { userId }) is Task t)
            {
                await t.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // The account is disabled either way, which Jellyfin checks on every request.
            _logger.LogWarning(ex, "Couldn't end the sessions of {User}; the account is disabled, so they can't be used", name);
        }
    }

    public static string ProviderId => typeof(JellysSyncAuthProvider).FullName!;

    /// <summary>Our own users that may be shared: not imported from a friend, not administrators, not disabled.</summary>
    public List<SharedUser> ShareableUsers()
        => _userManager.GetUsers()
            .Where(u => u.AuthenticationProviderId != ProviderId)
            .Where(u =>
            {
                var policy = _userManager.GetUserDto(u).Policy;
                return policy is not null && !policy.IsAdministrator && !policy.IsDisabled;
            })
            .Select(u => new SharedUser { Id = u.Id.ToString("N"), Name = u.Username })
            .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Serving side: the users we share with this friend (re-checked now, so a user made admin since is left out).</summary>
    public List<SharedUser> SharedWith(PeerServer peer)
    {
        var ids = peer.SharedUserIds.ToHashSet(StringComparer.Ordinal);
        var users = ShareableUsers().Where(u => ids.Contains(u.Id)).ToList();
        if (users.Count < ids.Count)
        {
            _logger.LogInformation("{Count} user(s) ticked for {Peer} are no longer shareable (deleted, disabled or now an administrator) and were left out", ids.Count - users.Count, peer.Name);
        }

        _logger.LogDebug("Sharing {Count} users with {Peer}: {Names}", users.Count, peer.Name, string.Join(", ", users.Select(u => u.Name)));
        return users;
    }

    /// <summary>Importing side: create accounts for the users this friend shares. Returns how many are active.</summary>
    public async Task<int> ImportAsync(PeerServer peer, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var plugin = Plugin.Instance!;
        if (!PeerClient.IsHttps(peer.Url) && !plugin.Snapshot().AllowHttpPeers)
        {
            _logger.LogWarning("Not importing users from {Peer}: its address isn't HTTPS, so passwords would cross the network in the clear", peer.Name);
            return 0;
        }

        var remote = await _client.SendSignedJsonAsync<UsersResponse>(peer.Url, peer.Id, HttpMethod.Get, "/JellysSync/Users", null, ct).ConfigureAwait(false);
        var shared = new List<SharedUser>();
        foreach (var ru in (remote.Users ?? new List<SharedUser>()).Where(u => u is not null))
        {
            var id = Signing.NormalizeId(ru.Id);
            var name = Signing.Clean(ru.Name, 64);
            if (id is null || name.Length == 0)
            {
                _logger.LogWarning("{Peer} sent a user with an invalid id or name; ignored", peer.Name);
                continue;
            }

            if (shared.Count >= MaxUsersPerPeer)
            {
                _logger.LogWarning("{Peer} shares more than {Max} users; the rest are ignored", peer.Name, MaxUsersPerPeer);
                break;
            }

            shared.Add(new SharedUser { Id = id, Name = name });
        }

        _logger.LogDebug("{Peer} shares {Count} users: {Names}", peer.Name, shared.Count, string.Join(", ", shared.Select(u => u.Name)));

        var cfg = plugin.Snapshot();
        var mappings = cfg.ImportedUsers.Where(m => m.PeerId == peer.Id).ToList();
        var sharedIds = shared.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var created = 0;

        foreach (var ru in shared)
        {
            ct.ThrowIfCancellationRequested();
            var map = mappings.FirstOrDefault(m => m.RemoteUserId == ru.Id);
            if (map is not null && Guid.TryParse(map.LocalUserId, out var localId) && _userManager.GetUserById(localId) is { } existing)
            {
                if (existing.AuthenticationProviderId != ProviderId)
                {
                    // Someone changed this account's sign-in method by hand; don't take it over again.
                    _logger.LogWarning("Account {Local} no longer uses jellys-sync sign-in; leaving it alone and unlinking it from {Peer}", map.LocalName, peer.Name);
                    plugin.Change(c => c.ImportedUsers.RemoveAll(x => x.LocalUserId == map.LocalUserId));
                    continue;
                }

                plugin.Change(c =>
                {
                    var m = c.ImportedUsers.First(x => x.LocalUserId == map.LocalUserId);
                    if (m.RemoteName != ru.Name || !m.Active)
                    {
                        _logger.LogInformation("Imported user {Local}: home account is now {Remote} on {Peer}, active", m.LocalName, ru.Name, peer.Name);
                    }

                    m.RemoteName = ru.Name;
                    m.Active = true;
                });
                if (cfg.LockImportedUsers)
                {
                    await ApplyPolicyAsync(existing.Id, peer).ConfigureAwait(false);
                }

                _logger.LogDebug("User {Remote} from {Peer} already exists here as {Local}", ru.Name, peer.Name, map.LocalName);
                continue;
            }

            if (map is not null)
            {
                _logger.LogInformation("Imported user {Local} was deleted here; creating it again", map.LocalName);
                plugin.Change(c => c.ImportedUsers.RemoveAll(x => x.LocalUserId == map.LocalUserId));
            }

            var localName = PickLocalName(ru.Name, peer.Name);
            if (localName is null)
            {
                _logger.LogWarning("Can't import user {Remote} from {Peer}: no free user name here", ru.Name, peer.Name);
                continue;
            }

            try
            {
                var user = await _userManager.CreateUserAsync(localName).ConfigureAwait(false);
                user.AuthenticationProviderId = ProviderId;
                await _userManager.UpdateUserAsync(user).ConfigureAwait(false);

                // Always locked down at creation, even if re-locking at every sync is off.
                await ApplyPolicyAsync(user.Id, peer).ConfigureAwait(false);

                plugin.Change(c => c.ImportedUsers.Add(new ImportedUser
                {
                    LocalUserId = user.Id.ToString("N"),
                    LocalName = localName,
                    PeerId = peer.Id,
                    RemoteUserId = ru.Id,
                    RemoteName = ru.Name,
                    Active = true
                }));
                created++;
                _logger.LogInformation("Imported user {Remote} from {Peer} as {Local} (restricted; sees {Count} libraries). They sign in with their {Peer} password", ru.Name, peer.Name, localName, peer.ImportedUserLibraryIds.Count, peer.Name);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Creating user {Local} for {Remote} from {Peer} failed", localName, ru.Name, peer.Name);
            }
        }

        // Users they stopped sharing are disabled and signed out by EnforceAccountStatesAsync at the end of the sync.
        // Their accounts (and watch history) are kept.
        plugin.Change(c =>
        {
            foreach (var m in c.ImportedUsers.Where(m => m.PeerId == peer.Id && m.Active && !sharedIds.Contains(m.RemoteUserId)))
            {
                m.Active = false;
                _logger.LogInformation("{Peer} no longer shares {Remote}; {Local} will be disabled", peer.Name, m.RemoteName, m.LocalName);
            }
        });

        var active = plugin.Snapshot().ImportedUsers.Count(m => m.PeerId == peer.Id && m.Active);
        _logger.LogDebug("User import from {Peer}: {Created} created, {Active} active, in {Ms} ms", peer.Name, created, active, sw.ElapsedMilliseconds);
        return active;
    }

    /// <summary>
    /// Asks the user's home server whether the password is right, through Jellyfin's normal login API, and checks
    /// the account it signed into is the one we imported (same id), not another account renamed to that name.
    /// </summary>
    public async Task<bool> CheckHomePasswordAsync(PeerServer peer, ImportedUser map, string password, CancellationToken ct)
    {
        var plugin = Plugin.Instance!;
        if (!PeerClient.IsHttps(peer.Url) && !plugin.Snapshot().AllowHttpPeers)
        {
            _logger.LogWarning("Sign-in check for {Local} refused: {Peer}'s address isn't HTTPS", map.LocalName, peer.Name);
            return false;
        }

        var (selfId, _) = plugin.SigningKey();
        var device = plugin.Snapshot().ServerName.Replace('"', '\'');
        var auth = "MediaBrowser Client=\"jellys-sync\", Device=\"" + device + "\", DeviceId=\"jellys-sync-" + selfId + "\", Version=\"" + plugin.VersionText + "\"";
        var http = _client.ApiClient;
        var url = PeerClient.Combine(peer.Url, "/Users/AuthenticateByName");
        var body = JsonSerializer.Serialize(new { Username = map.RemoteName, Pw = password });

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Sign-in check for {Remote} at {Peer} failed: can't reach {Url} ({Error})", map.RemoteName, peer.Name, url, ex.Message);
            return false;
        }

        using (resp)
        {
            _logger.LogDebug("Sign-in check for {Remote} at {Peer}: {Status} in {Ms} ms", map.RemoteName, peer.Name, (int)resp.StatusCode, sw.ElapsedMilliseconds);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            string? token = null;
            var sameAccount = false;
            try
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("AccessToken", out var tokenEl))
                {
                    token = tokenEl.GetString();
                }

                if (doc.RootElement.TryGetProperty("User", out var userEl) && userEl.TryGetProperty("Id", out var idEl))
                {
                    sameAccount = Signing.NormalizeId(idEl.GetString()) == map.RemoteUserId;
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning("Sign-in check for {Remote} at {Peer}: unreadable answer ({Error})", map.RemoteName, peer.Name, ex.Message);
            }

            // Log out the session the check created, so it doesn't pile up in their dashboard.
            if (!string.IsNullOrEmpty(token))
            {
                try
                {
                    using var logout = new HttpRequestMessage(HttpMethod.Post, PeerClient.Combine(peer.Url, "/Sessions/Logout"));
                    logout.Headers.TryAddWithoutValidation("Authorization", auth + ", Token=\"" + token + "\"");
                    using var lr = await http.SendAsync(logout, cts.Token).ConfigureAwait(false);
                    _logger.LogDebug("Closed the check session at {Peer}: {Status}", peer.Name, (int)lr.StatusCode);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    _logger.LogDebug("Couldn't close the check session at {Peer}: {Error}", peer.Name, ex.Message);
                }
            }

            if (!sameAccount)
            {
                _logger.LogWarning("Sign-in check for {Local}: {Peer} accepted the password for a different account than the one imported (expected id {Expected}). Refused", map.LocalName, peer.Name, map.RemoteUserId);
            }

            return sameAccount;
        }
    }

    /// <summary>
    /// Imported accounts: never admin, hidden from the login screen, no downloading, deleting, remote control
    /// or management, and only the libraries chosen for this linked server.
    /// </summary>
    private async Task ApplyPolicyAsync(Guid userId, PeerServer peer)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return;
        }

        var policy = _userManager.GetUserDto(user).Policy;
        policy.IsAdministrator = false;
        policy.IsHidden = true;
        policy.EnableAllFolders = false;
        policy.EnabledFolders = peer.ImportedUserLibraryIds.Select(Guid.Parse).ToArray();
        policy.EnableContentDeletion = false;
        policy.EnableContentDeletionFromFolders = Array.Empty<string>();
        policy.EnableContentDownloading = false;
        policy.EnableRemoteControlOfOtherUsers = false;
        policy.EnableSharedDeviceControl = false;
        policy.EnableLiveTvManagement = false;
        policy.EnableCollectionManagement = false;
        policy.EnableSubtitleManagement = false;
        policy.MaxActiveSessions = MaxSessions;

        // The policy also carries the sign-in method; keep it on jellys-sync.
        policy.AuthenticationProviderId = ProviderId;

        await _userManager.UpdatePolicyAsync(userId, policy).ConfigureAwait(false);
        _logger.LogDebug("Applied the restricted policy to {User}: {Count} libraries", user.Username, policy.EnabledFolders.Length);
    }

    /// <summary>Their name if it's free here, else name@server. Jellyfin allows letters, digits, space and - ' . _ @ +.</summary>
    private string? PickLocalName(string remoteName, string peerName)
    {
        var clean = AllowedChars().Replace(remoteName, string.Empty).Trim();
        if (clean.Length == 0)
        {
            clean = "user";
        }

        var server = AllowedChars().Replace(peerName.Replace(' ', '-'), string.Empty).Trim('-');
        if (server.Length == 0)
        {
            server = "linked";
        }

        var candidates = new[] { clean, $"{clean}@{server}", $"{clean}@{server}2", $"{clean}@{server}3" };
        return candidates.FirstOrDefault(c => _userManager.GetUserByName(c) is null);
    }

    [GeneratedRegex(@"[^\w \-'._@+]")]
    private static partial Regex AllowedChars();
}
