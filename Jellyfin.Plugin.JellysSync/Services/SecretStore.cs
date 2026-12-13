using System.Text.Json;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Holds this server's private key and proxy secret in &lt;data&gt;/jellys-sync-secrets/identity.json,
/// readable only by the account Jellyfin runs as (0600, folder 0700). Kept out of the plugin settings,
/// because Jellyfin returns plugin settings through its API.
/// </summary>
public sealed class SecretStore
{
    private readonly object _lock = new();
    private readonly string _dir;
    private readonly string _path;
    private Secrets _secrets;

    public SecretStore(string dataPath)
    {
        _dir = Path.Combine(dataPath, "jellys-sync-secrets");
        _path = Path.Combine(_dir, "identity.json");
        _secrets = Load() ?? new Secrets();
    }

    public string FilePath => _path;

    public bool IsComplete => !string.IsNullOrEmpty(_secrets.PrivateKey) && !string.IsNullOrEmpty(_secrets.PublicKey) && !string.IsNullOrEmpty(_secrets.ProxySecret);

    public string PrivateKey { get { lock (_lock) { return _secrets.PrivateKey; } } }

    public string PublicKey { get { lock (_lock) { return _secrets.PublicKey; } } }

    public string ProxySecret { get { lock (_lock) { return _secrets.ProxySecret; } } }

    /// <summary>Fills in whatever is missing (from legacy 1.0 settings if given, else new values) and saves.</summary>
    public void Ensure(string? legacyPrivateKey, string? legacyPublicKey, string? legacyProxySecret)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(_secrets.PrivateKey) || string.IsNullOrEmpty(_secrets.PublicKey))
            {
                if (!string.IsNullOrEmpty(legacyPrivateKey) && Signing.IsValidPublicKey(legacyPublicKey))
                {
                    _secrets.PrivateKey = legacyPrivateKey;
                    _secrets.PublicKey = legacyPublicKey!;
                }
                else
                {
                    (_secrets.PrivateKey, _secrets.PublicKey) = Signing.GenerateKeys();
                }
            }

            if (string.IsNullOrEmpty(_secrets.ProxySecret))
            {
                _secrets.ProxySecret = string.IsNullOrEmpty(legacyProxySecret) ? Signing.RandomToken() : legacyProxySecret;
            }

            Save();
        }
    }

    /// <summary>New proxy secret: every Proxy/Direct link written so far stops working until the next sync rewrites it.</summary>
    public void RotateProxySecret()
    {
        lock (_lock)
        {
            _secrets.ProxySecret = Signing.RandomToken();
            Save();
        }
    }

    private Secrets? Load()
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        TightenPermissions();
        return JsonSerializer.Deserialize<Secrets>(File.ReadAllText(_path));
    }

    private void Save()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_dir);
        }
        else
        {
            Directory.CreateDirectory(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var tmp = _path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var fs = new FileStream(tmp, options))
        {
            JsonSerializer.Serialize(fs, _secrets);
        }

        File.Move(tmp, _path, true);
        TightenPermissions();
    }

    private void TightenPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.Exists(_path))
        {
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private sealed class Secrets
    {
        public string PrivateKey { get; set; } = string.Empty;

        public string PublicKey { get; set; } = string.Empty;

        public string ProxySecret { get; set; } = string.Empty;
    }
}
