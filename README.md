# jellys-sync: link Jellyfin servers with friends

jellys-sync pairs your Jellyfin with a friend's. Each of you chooses which **libraries** and which **users** to share.

- **Titles.** What your friend shares appears on your server in two libraries, *Movies from linked servers* and
  *Shows from linked servers*, with posters and metadata. Nothing is copied: playback streams from their server.
- **Users.** The users your friend shares get accounts on your server. They sign in with their **home server's
  password**, which their home server checks at each sign-in. Passwords and password hashes are never copied or stored.
- **Playback.** You pick one of two modes for each linked server:
  - **Proxy** (default): your apps stream from your server, which streams from theirs. Works with every app, anywhere.
  - **Direct**: your apps stream straight from their server, using a link that expires after 12 hours. This saves your
    server's bandwidth, but every app must be able to reach their address.

## Install (Ubuntu bare metal)

Both you and your friend run the installer on your own servers:

```bash
unzip jellyfin-plugin-jellys-sync-1.1.zip && cd jellyfin-plugin-jellys-sync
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
then copy `dist/Jellyfin.Plugin.JellysSync.dll` into `/var/lib/jellyfin/plugins/jellys-sync_1.1.0.0/` and restart Jellyfin.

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
| Titles | Your friend's server sends a list of its shared movies and episodes (names, years, plot, TMDb/IMDb/TVDb ids, season/episode numbers). Yours writes one `.strm` file per title, plus `.nfo` metadata and posters, under `/var/lib/jellyfin/jellys-sync/{movies,shows}/<Friend [id]>/`, then scans those libraries. |
| Already owned | Titles you already have (matched by TMDb/IMDb/TVDb id; for episodes, the series id plus season and episode number) are skipped. You can turn this off. |
| Proxy mode | A `.strm` file holds `https://your-server/JellysSync/Proxy/<server>/<item>?k=<key for this title>`. Your server makes a fresh signed link and passes the video through, including seeking. |
| Direct mode | A `.strm` file holds `https://your-server/JellysSync/Direct/<server>/<item>?k=<key for this title>`. Your server answers with a redirect to a newly signed link on the friend's server, valid for 12 hours. Signed links are never written to disk. |
| Users | Only user names and ids are sent. An imported account is named like the original (`alex`), or `alex@FriendServer` if that name is taken here. It uses the *jellys-sync* sign-in provider, which checks the password with the home server's normal login API, checks that the account it signed into has the imported id, and then closes the session that check opened. |
| Loops | Titles from linked servers are never shared onward. |

If your friend stops sharing a user, removes the link, or you block or remove them, that user can no longer sign in
here. The account and its watch history stay until you delete it.

## Security

What 1.1 protects against, and how:

| Risk | Protection |
|---|---|
| Someone pretending to be your friend's server | You compare fingerprints out of band. Before an Accept, the server at the request's address must prove it holds the same key. A linked server whose key changes is refused until you re-link. |
| Strangers sending link requests | Pairing is closed unless you open it, for 1–60 minutes. At most 5 requests can wait at once. Each address gets 10 failed pairing attempts per hour. |
| Captured or replayed requests | Signatures cover a one-time nonce and the receiving server's id, so a captured request can't be replayed or sent to another server. Redirects are never followed. |
| Leaked playback links | No long-lived tokens are stored. Each `.strm` link has its own key, so a leaked link exposes one title only. **Rotate link keys** cancels all of them. Direct links expire after 12 hours. Each address gets 20 bad link keys per 15 minutes. |
| Theft of the server's identity | The private key is kept in `<data>/jellys-sync-secrets/identity.json` (owner only), not in the plugin settings, which Jellyfin's API returns to admins. |
| An imported user doing too much | Imported users are never admins and are hidden from the login screen. They can't download, delete, manage collections or subtitles, or control other sessions, and they only see the libraries you tick. This is re-applied at every sync (*Keep imported users locked down*). |
| Password guessing through your server | 5 failed sign-ins in 15 minutes lock an imported account without contacting its home server, on top of Jellyfin's own lockout. Passwords are only sent over HTTPS. |
| Sharing too much | Nothing is shared until you tick it. Administrators and disabled users can never be shared, and this is re-checked every time a friend asks. Titles from linked servers are never shared onward. |
| A malicious or broken linked server | Ids must be well-formed and names are cleaned before they reach file names, logs or headers. Catalogs are capped at 256 MB and 200,000 titles. Posters are capped at 20 MB and must be images (no SVG). The proxy passes only video and audio content types, plus `nosniff`. |
| Repeated failed requests from one address | Signature failures, bad stream links and bad pairing attempts are counted per address. Past the limit, that address gets 429 for a while. |

Trust that remains: a linked server's admin controls the users they share with you. They can reset one of those
users' passwords and sign in here as that user, with the access you gave imported users. Choose that access to match
how much you trust them. Your apps and your server see your friend's video files, and your friend's server sees what
your users play.

Hardening tips:
- Keep the plugin's endpoints behind HTTPS (your reverse proxy).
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
- **"Too many failed attempts".** Wait 15 minutes (60 for pairing), or restart Jellyfin to clear the counters, then fix the cause shown in the log.
- **An imported user sees no libraries.** Tick some under *Libraries their users can see here* for their server.
- **"jellys-sync isn't installed there".** The address reached a Jellyfin without the plugin, or the path is wrong. If their Jellyfin runs under a sub-path, include it, e.g. `https://host/jellyfin`.
- **"clock differs by …".** Run `sudo timedatectl set-ntp true` on the server that's off.
- **"Your key changed".** The other server was reinstalled and has a new identity. Remove it and link again, then compare fingerprints.
- **A link stays at "Waiting for them to accept".** Your friend hasn't accepted yet. Once they do, your server notices at its next sync, or straight away if their server can reach yours.
- **Titles appear but won't play (Proxy).** Your apps and your server must both reach the proxy address. If hairpin NAT is a problem, set *Proxy address* to a LAN address such as `http://192.168.1.10:8096`; apps outside your network then won't work in Proxy mode.
- **Titles won't play (Direct).** The app must reach your server (for the redirect) and the friend's server (for the video).
- **An imported user can't sign in.** The debug log shows the home server's answer. Common causes: the password is wrong there, that account doesn't allow remote access, or the server is unreachable.
- **Build errors mentioning `TaskTriggerInfoType`, `Jellyfin.Database.Implementations.Entities` or `GetUsers`.** These are the spots where Jellyfin's plugin API has moved between versions. They're written for 12.x and 10.11.9+. Send me the build log and I'll adjust them.

## Versions

Each release goes up by 0.1. The version is set once, in `AssemblyVersion` in the `.csproj` (the installer reads it
from there), and is mirrored in `build.yaml`.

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
  Services/PeerClient.cs           signed calls to linked servers, direct stream links
  Services/CatalogBuilder.cs       what we share with a friend
  Services/OwnedIndex.cs           "already have it" matching
  Services/RemoteLibraryWriter.cs  .strm / .nfo / posters for friends' titles
  Services/LibraryEnsurer.cs       creates the two libraries
  Services/UserSync.cs             user import, home-server password check
  Services/JellysSyncAuthProvider.cs  sign-in for imported users
  Api/PeerController.cs            /JellysSync/Identity, Pair, Catalog, Users, Image, Stream (signed)
  Api/ProxyController.cs           /JellysSync/Proxy and /JellysSync/Direct (what .strm links point at)
  Api/AdminController.cs           /JellysSync/Admin/* (administrators only)
  ScheduledTasks/SyncPeersTask.cs  Dashboard → Scheduled Tasks → jellys-sync → Sync linked servers
install-ubuntu.sh, build.yaml
```
