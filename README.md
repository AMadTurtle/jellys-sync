# jellys-sync: link Jellyfin servers with friends

jellys-sync pairs your Jellyfin with a friend's. Each of you chooses which **libraries** and which **users** to share.

- **Titles.** What your friend shares appears on your server in two libraries, *Movies from linked servers* and
  *Shows from linked servers*, with posters and metadata. Nothing is copied: playback streams from their server.
- **Users.** The users your friend shares get accounts on your server. They sign in with their **home server's
  password**, which their home server checks at each sign-in. Passwords and password hashes are never copied or stored.
- **Watch data.** A shared user's watched / unwatched state, resume position, play count and last-played date stay
  in step between their home account and their account on your server. Pause an episode on one server and resume
  it at the same spot on the other.
- **Playback.** You pick one of two modes for each linked server:
  - **Proxy** (default): your apps stream from your server, which streams from theirs. Works with every app, anywhere.
  - **Direct**: your apps stream straight from their server, using a link that expires after 12 hours. This saves your
    server's bandwidth, but every app must be able to reach their address.

## Install from the plugin catalog (recommended, updates automatically)

1. In Jellyfin, open *Dashboard → Plugins → Repositories* (*Catalog → ⚙* on some versions) and add:
   - **Name:** `jellys-sync`
   - **URL:** `https://raw.githubusercontent.com/AMadTurtle/jellys-sync/main/manifest.json`
2. Open the *Catalog*, choose **jellys-sync**, click **Install**, then restart Jellyfin.
3. Open *Dashboard → Plugins → jellys-sync* and set your public URL.

Jellyfin checks its repositories for plugin updates every day (*Dashboard → Scheduled Tasks → Update Plugins*) and
installs new versions on its own. Restart Jellyfin to load an update. Your friend adds the same repository URL.

Releases are built for Jellyfin 12.4 (.NET 10) and appear in the catalog of Jellyfin 12.4 and later.

To get debug logs from a catalog install, add `"Jellyfin.Plugin.JellysSync": "Debug"` to `/etc/jellyfin/logging.json`
(see *Logs* below), or run `sudo ./install-ubuntu.sh` once, which also does this.

If you installed with the script before, remove that copy before installing from the catalog, so that Jellyfin
doesn't find two copies: `sudo rm -rf /var/lib/jellyfin/plugins/jellys-sync_*`. Your settings and links are kept.

## Install with the script (Ubuntu bare metal)

The script builds the plugin on your server against your exact Jellyfin version. Use it for other Jellyfin versions
or to test unreleased changes. Run it on each server:

```bash
git clone https://github.com/AMadTurtle/jellys-sync && cd jellys-sync
sudo ./install-ubuntu.sh --public-url https://jellyfin.example.com --server-name "Alex's server"
```

The script:
- detects your Jellyfin version (12.4 → .NET 10)
- finds a .NET SDK, reusing JellyDub's in `/opt/jellydub/dotnet` if it's there; otherwise it installs one into `/opt/jellys-sync/dotnet`
- builds the plugin against your exact Jellyfin version
- installs it to `/var/lib/jellyfin/plugins/jellys-sync_<version>/` and removes older versions
- turns on **debug logging** for jellys-sync in `/etc/jellyfin/logging.json` (a backup is kept)
- restricts its files to the Jellyfin account: the secrets folder (700/600), the settings file (600) and the linked titles folder (750)
- checks that your clock is synchronised
- restarts Jellyfin, checks the plugin loaded, writes your public URL and name, and prints your fingerprint

Options: `--no-debug-log`, `--no-restart`, `--jellyfin-version 12.4.0`, `--uninstall`, `--help`. The script is
safe to re-run for updates.

Manual build: `dotnet publish Jellyfin.Plugin.JellysSync -c Release -o dist -p:JellyfinVersion=12.4.0 -p:JellyfinTfm=net10.0`,
then copy `dist/Jellyfin.Plugin.JellysSync.dll` into `/var/lib/jellyfin/plugins/jellys-sync_1.5.0.0/` and restart Jellyfin.

**Upgrading from 1.0.** Re-run the installer, and ask your friend to do the same: 1.1 servers only talk to other 1.1
servers. Your identity and links are kept. On first start, the private key moves from the plugin settings into the
secrets folder. The next sync rewrites every link. Imported users then only see the libraries you tick under
*Libraries their users can see here*, which starts empty, so tick some after upgrading.

## Linking

1. Each of you sets a **public URL** under *Dashboard → Plugins → jellys-sync*. It must be an HTTPS address the
   other server can reach, through your reverse proxy if you use one.
2. The one receiving the request clicks **Accept link requests for 10 minutes** under *Pairing*. Pairing is closed
   by default, so nobody else can send you requests.
3. The other enters that server's address under **Link a server** → *Send link request*.
4. The request appears at the top of **Linked servers**. Before clicking **Accept**, compare fingerprints:
   each of you reads out the *This server* fingerprint, by phone or text, and checks that it matches what your
   own page shows for the other server. This proves nobody is sitting between the two servers. Accepting also
   checks that the server at the address in the request really holds that key.
5. On each side, tick the **libraries** and **users** to share, and the **libraries their users can see here**.
   Choose **Proxy** or **Direct**, then click **Save**.
   A sync runs right away. After that, one runs every 6 hours and whenever Jellyfin starts. *Sync now* starts one by hand.

Nothing is shared until you tick it. Untick something and it disappears from the other side at the next sync.

## How it works

| Part | What it does |
|---|---|
| Identity | On first start, each server makes an ECDSA P-256 key pair. The fingerprint is a short hash of the public key. |
| Server-to-server calls | Each call is signed. The signature covers the method, path, body, time, a one-time nonce and the receiving server's id. The other server checks it against the key it stored when you linked. It rejects replays, requests meant for another server, and clocks more than 5 minutes off. |
| Shows library | Jellyfin treats each folder directly inside a TV library path as a series. So each friend's folder (`…/shows/<Friend [id]>`) is added as its own path of *Shows from linked servers*, and jellys-sync adds and removes these paths as friends link and unlink. |
| Titles | Your friend's server sends a list of its shared movies and episodes (names, years, plot, TMDb/IMDb/TVDb ids, season/episode numbers). Yours writes one `.strm` file per title, plus `.nfo` metadata and posters, under `/var/lib/jellyfin/jellys-sync/{movies,shows}/<Friend [full server id]>/`, then scans those libraries. |
| Already owned | Titles you already have (matched by TMDb/IMDb/TVDb id; for episodes, the series id plus season and episode number) are skipped. You can turn this off. |
| Proxy mode | A `.strm` file holds `https://your-server/JellysSync/Proxy/<server>/<item>?k=<key for this title>`. Your server makes a fresh signed link and passes the video through, including seeking. |
| Direct mode | A `.strm` file holds `https://your-server/JellysSync/Direct/<server>/<item>?k=<key for this title>`. Your server answers with a redirect to a newly signed link on the friend's server, valid for 12 hours. Signed links are never written to disk. |
| Users | Only user names and ids are sent. An imported account is named like the original (`alex`), or `alex@FriendServer` if that name is taken here. It uses the *jellys-sync* sign-in provider, which checks the password with the home server's normal login API, checks that the account it signed into has the imported id, and then closes the session that check opened. |
| Watch data | For each user pair (an imported account and its home account), the server that imported the user runs a full sync at every scheduled sync: it pulls the home account's records, merges them, and pushes its own back. Within a full sync, the more recent play wins. In between, every change (playing, finishing, marking watched or unwatched) is sent to the other server within about 20 seconds. A live change is applied unless the receiving server played that title more recently. Play counts never go down. Titles match by the server that has the file, or by TMDb/IMDb/TVDb id when both servers own a copy. Only titles shared between the two servers are included, and favourites and ratings are not synced. |
| Loops | Titles from linked servers are never shared onward. Changes written by watch sync aren't sent back. |

If your friend stops sharing a user, removes the link, or you block or remove them, that user's account here is
disabled and signed out everywhere. The account and its watch history stay until you delete it, and it's re-enabled
if they share the user again.

## Security

What jellys-sync protects against, and how:

| Risk | Protection |
|---|---|
| Someone pretending to be your friend's server | You compare fingerprints out of band. Before an Accept, the server at the request's address must prove it holds the same key. A link or pending request never changes its key: a second request with another key is refused and flagged on the server's card, and a linked server whose key changes is refused until you re-link. |
| Strangers sending link requests | Pairing is closed unless you open it, for 1–60 minutes. At most 5 requests can wait at once. Each address gets 10 failed pairing attempts per hour. |
| Captured or replayed requests | Signatures cover a one-time nonce and the receiving server's id, so a captured request can't be replayed or sent to another server. Redirects are never followed. |
| Leaked playback links | No long-lived tokens are stored. Each `.strm` link has its own key, so a leaked link exposes one title only. Keys rotate every 30 days on their own, and the previous period's keys are still accepted, so any saved link dies within 60 days and playback never pauses. **Rotate link keys** cancels all of them at once. Direct links expire after 12 hours. Each address gets 20 bad link keys per 15 minutes. |
| Your server calling internal addresses | Connections to linked servers are checked at connect time, after DNS, so a name that later points elsewhere is caught too. IPv6 addresses that carry an IPv4 address (NAT64, 6to4) are judged by that address. Loopback and link-local addresses (including cloud metadata services) are never allowed. Private networks (LAN, VPN, Tailscale) are only allowed if you tick *Allow linked servers on private networks*. |
| Theft of the server's identity | The private key is kept in `<data>/jellys-sync-secrets/identity.json` (owner only), not in the plugin settings, which Jellyfin's API returns to admins. |
| An imported user doing too much | Imported users are never admins and are hidden from the login screen. They can't download, delete, manage collections or subtitles, or control other sessions. They have at most 3 sessions at once and only see the libraries you tick. This is re-applied at every sync (*Keep imported users locked down*). |
| An imported user who should no longer have access | When their home server stops sharing them, or you block or remove that server, the account is disabled and signed out everywhere (not just refused at the next sign-in). It's re-enabled if they're shared again, unless you disabled it yourself. |
| Password guessing through your server | 5 failed sign-ins in 15 minutes lock an imported account without contacting its home server, on top of Jellyfin's own lockout. Passwords are only sent over HTTPS. |
| Watch history | Watch data only moves for user pairs that exist on both sides, so for users you chose to share. Only titles shared between the two servers are included, and each server checks the pairing and its own *Sync watch data* setting for every request. The reply to incoming records doesn't say what matched, so a server can't probe which titles you own. |
| Sharing too much | Nothing is shared until you tick it. Administrators and disabled users can never be shared, and this is re-checked every time a friend asks. Titles from linked servers are never shared onward. |
| A linked server interfering with another | Each linked server's titles live in a folder named with its full 32-character id. A server picks its own id, so with only a short prefix (before 1.5) a hostile one could match a friend's and write into or clean up that friend's folder. |
| Large requests from the internet | Request bodies are capped at 1 MB while they're read, so a body with no stated size can't be buffered whole into memory first. |
| A malicious or broken linked server | Ids must be well-formed. Names and every field written to metadata files are cleaned (control characters, characters XML can't hold, lengths, dates, years, genre and id counts) before they reach file names, `.nfo` files, logs or headers, and empty or missing lists are treated as empty. Catalogs are capped at 256 MB and 200,000 titles. Posters are capped at 20 MB and must be images (no SVG). The proxy passes only video and audio content types, plus `nosniff`. |
| Repeated failed requests from one address | Signature failures, bad stream links and bad pairing attempts are counted per address. Past the limit, that address gets 429 for a while, but correctly signed requests and valid links still get through. Behind a reverse proxy everyone can share one address, so strangers' failures can't lock out your friend. |
| A tampered release | The release workflow uses GitHub Actions pinned to exact commits, gives its token only the permissions it needs, and attaches a SHA-256 checksum to each release. Every push also lists any NuGet packages with known vulnerabilities in the run summary. |
| The installer on a shared machine | It works in a private temporary folder (`mktemp`), so another local account can't plant links in `/tmp` for it to overwrite as root, and it downloads the .NET installer over HTTPS only. |

Known limits (low risk, not changed):
- Replay protection is kept in memory, so a request captured in the last 5 minutes could be replayed right after a
  Jellyfin restart. Capturing one requires breaking HTTPS.
- A linked server can set watch state for a shared user on your own copy of a title it shares, matched by
  TMDb/IMDb/TVDb id, even if that copy is in a library you don't share. It can't see the result.

Trust that remains: a linked server's admin controls the users they share with you. They can reset one of those
users' passwords and sign in here as that user, with the access you gave imported users. Choose that access to match
how much you trust them. Your apps and your server see your friend's video files, and your friend's server sees what
your users play.

Hardening tips:
- Keep the plugin's endpoints behind HTTPS (your reverse proxy).
- Behind a reverse proxy, add the proxy's address under *Dashboard → Networking → Known proxies*. Jellyfin then sees
  each caller's real address, so rate limits and logs are per caller instead of per proxy.
- Protect the GitHub account that publishes the releases with two-factor authentication: every server that added this
  repository installs what it publishes.
- If you can, allow `/JellysSync/` from the internet only for your friends' server addresses. Your apps also need
  `/JellysSync/Proxy` and `/JellysSync/Direct`.
- Check *Dashboard → Logs* for `refused` lines. Every rejection is logged with the address and the reason.

## Logs

The installer sets `Jellyfin.Plugin.JellysSync` to **Debug**. At that level, every step is logged:
- each signed request, with its timing and result, and the reason when one is rejected (unknown server, bad signature, clock skew)
- pairing decisions and fingerprints
- catalog contents and the duplicate checks
- every file written or removed
- poster downloads
- every stream and proxied range request, with the bytes sent and when the player disconnected
- user import
- each sign-in check
- a summary for each sync

To watch it live:

```bash
sudo tail -f $(ls -t /var/log/jellyfin/log_*.log | head -1) | grep -a JellysSync
```

To set the level by hand, add this under `Serilog` → `MinimumLevel` → `Override` in `/etc/jellyfin/logging.json`:
`"Jellyfin.Plugin.JellysSync": "Debug"`. Then restart Jellyfin. The settings page also logs each request it
makes to the browser console, tagged `[jellys-sync]`.

## Troubleshooting

- **"isn't accepting link requests right now".** Pairing is closed on the server you're sending to. Ask its admin to open it, then send again.
- **"uses the older, less secure protocol" / "missing signature headers".** One side still runs 1.0. Both need 1.1.
- **"has a different key than the one that sent this request".** The request didn't come from the server at that address. Block it and ask your friend to send a new one.
- **"resolves to … a local or private address".** Your friend's server address points into a private network. If that's right (same LAN, VPN or Tailscale), tick *Allow linked servers on private networks*.
- **"A different request for this server id is already pending".** Two requests claimed to be the same server. Compare fingerprints with your friend, remove the wrong entry, then have them send again.
- **"Too many failed attempts".** Wait 15 minutes (60 for pairing), or restart Jellyfin to clear the counters, then fix the cause shown in the log.
- **Shows appear as one series named after your friend, with every show as a season** (1.0 and 1.1). Update to 1.2 and run a sync. It replaces the library path `…/jellys-sync/shows` with one path per friend and rescans. If you added the shows folder by hand, add each folder *inside* it instead.
- **Watch progress doesn't carry over.** Both servers need 1.3 with *Sync watch data* ticked for each other. The user must be shared and imported. The title must be shared, or owned by both servers with matching TMDb/IMDb/TVDb ids. On the side that imported the user, the debug log shows a `Watch sync … received … sent …` line for each user. Marking a title unwatched only carries over through the live update, so both servers must be online at the time; the scheduled sync can't tell an unwatched mark from an old state.
- **An imported user sees no libraries.** Tick some under *Libraries their users can see here* for their server.
- **"jellys-sync isn't installed there".** The address reached a Jellyfin without the plugin, or the path is wrong. If their Jellyfin runs under a sub-path, include it, e.g. `https://host/jellyfin`.
- **"clock differs by …".** Run `sudo timedatectl set-ntp true` on the server that's off.
- **"Your key changed".** The other server was reinstalled and has a new identity. Remove it and link again, then compare fingerprints.
- **A link stays at "Waiting for them to accept".** Your friend hasn't accepted yet. Once they do, your server notices at its next sync, or straight away if their server can reach yours.
- **Titles appear but won't play (Proxy).** Your apps and your server must both reach the proxy address. If hairpin NAT is a problem, set *Proxy address* to a LAN address such as `http://192.168.1.10:8096`; apps outside your network then won't work in Proxy mode.
- **Titles won't play (Direct).** The app must reach your server (for the redirect) and the friend's server (for the video).
- **An imported user can't sign in.** The debug log shows the home server's answer. Common causes: the password is wrong there, that account doesn't allow remote access, or the server is unreachable.
- **Build errors mentioning `TaskTriggerInfoType`, `Jellyfin.Database.Implementations.Entities` or `GetUsers`.** These are the spots where Jellyfin's plugin API has moved between versions. They're written for 12.x and 10.11.9+. The script saves the build log as `build.log` next to it; send me that and I'll adjust them.

## Releasing a new version

1. Raise `<AssemblyVersion>` and `<FileVersion>` in `Jellyfin.Plugin.JellysSync/Jellyfin.Plugin.JellysSync.csproj`
   by 0.1 (e.g. `1.3.0.0` → `1.4.0.0`).
2. Set the same `version` in `build.yaml` and add a `1.4: …` line at the top of its `changelog`.
3. Push to `main`. The *Build and release* workflow builds the plugin, creates release `v1.4.0.0` with the zip and
   adds it to `manifest.json`. Jellyfin servers then pick it up at their next plugin update check.

If the build fails, the workflow log on the *Actions* tab shows the compiler errors, and nothing is published.

## Versions

Each release goes up by 0.1. The version is set once, in `AssemblyVersion` in the `.csproj` (the installer reads it
from there), and is mirrored in `build.yaml`.

- **1.5**: vulnerability fixes:
  - a linked server can no longer write into or delete another linked server's titles: folders now carry the full server id, and existing folders are renamed automatically
  - request bodies are capped while they're read, so large anonymous requests can't fill memory
  - the installer uses a private temporary folder, closing a local root exploit through `/tmp`
  - NAT64 and 6to4 IPv6 addresses are checked by the IPv4 address inside them
  - every field from a linked server is cleaned before it reaches metadata files, and empty lists can no longer break a sync
  - a folder whose name merely starts with `jellys-sync` is no longer mistaken for linked titles
  - every build lists NuGet packages with known vulnerabilities
- **1.4**: security review. Changes:
  - removing, blocking or unsharing now disables imported accounts and signs them out
  - correctly signed requests aren't caught by rate limits meant for strangers
  - a pending link request can't be taken over with another key
  - no connections to local or internal addresses unless you allow private networks
  - link keys rotate every 30 days
  - watch-sync replies don't reveal what you own
  - imported users are limited to 3 sessions
  - text from other servers can't carry markup into the settings page
  - the plugin locks down its own folder of friends' titles
  - the release workflow is pinned, and each release has a SHA-256 checksum
  After updating, playback of linked titles may pause for a few minutes until the startup sync rewrites the links with the new keys.
- **1.3**: watch data sync for shared users: watched state, resume position, play count and last played date. Changes are sent live, within about 20 seconds, and a full merge runs at every scheduled sync. It's set for each linked server, on by default, and both servers need 1.3.
- **1.2**: fixes linked shows appearing as a single series per server, with every show as a season. Each server's show folder is now its own path in the Shows library. Existing libraries are fixed automatically at the next sync.
- **1.1**: security hardening, with protocol 2, so both servers need 1.1. Changes:
  - request signatures are replay-proof and bound to the receiving server
  - link requests are only accepted while pairing is open, and the sender's address is checked before you accept
  - each title's link has its own key, Direct links last 12 hours, and link keys can be rotated
  - the private key moved out of the plugin settings
  - imported users are locked down and see only the libraries you choose
  - sign-ins are rate-limited and the account id is checked; administrators can't be shared
  - repeated failures from one address are rate-limited
  - data from linked servers is validated and size-limited
  - redirects aren't followed, and the installer restricts file permissions
- **1.0**: first release. Pairing with fingerprints, per-library and per-user sharing, Proxy and Direct playback, user import with home-server sign-in, skipping titles you already own, debug logging and the Ubuntu installer.

## Layout

```
Jellyfin.Plugin.JellysSync/
  Plugin.cs                        plugin entry, identity (keys) on first start, settings lock
  PluginServiceRegistrator.cs      DI registration
  Configuration/                   settings + settings page
  Models/Models.cs                 linked servers, imported users, wire formats
  Services/Signing.cs              keys, fingerprints, request and stream-link signatures, per-title link keys
  Services/SecretStore.cs          private key + link secret in <data>/jellys-sync-secrets (owner only)
  Services/Guard.cs                replay protection (nonces) and failure rate limits
  Services/NetworkPolicy.cs        which addresses linked-server connections may reach
  Services/PeerClient.cs           signed calls to linked servers, direct stream links
  Services/CatalogBuilder.cs       what we share with a friend
  Services/OwnedIndex.cs           "already have it" matching
  Services/RemoteLibraryWriter.cs  .strm / .nfo / posters for friends' titles
  Services/LibraryEnsurer.cs       creates the two libraries
  Services/UserSync.cs             user import, home-server password check
  Services/JellysSyncAuthProvider.cs  sign-in for imported users
  Services/WatchSync.cs            watch data: title matching, merge rules, full sync, live update queue
  Services/WatchSyncService.cs     listens for playback changes and sends them every 20 s
  Api/PeerController.cs            /JellysSync/Identity, Pair, Catalog, Users, UserData, Image, Stream (signed)
  Api/ProxyController.cs           /JellysSync/Proxy and /JellysSync/Direct (what .strm links point at)
  Api/AdminController.cs           /JellysSync/Admin/* (administrators only)
  ScheduledTasks/SyncPeersTask.cs  Dashboard → Scheduled Tasks → jellys-sync → Sync linked servers
install-ubuntu.sh                  build and install on Ubuntu, debug logging, permissions
build.yaml                         plugin details, version, changelog (feeds the manifest)
manifest.json                      Jellyfin plugin repository (written by the release workflow)
.github/workflows/release.yml      build + GitHub release + manifest update when the version goes up
.github/scripts/update_manifest.py release notes and manifest entries from build.yaml
```
