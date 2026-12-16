using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Microsoft.Extensions.Logging;
using SipIntercom.Core;

namespace SipIntercom.Android;

/// <summary>
/// Administrator settings on the device. There is no MDM, adb or file access on the target tablets, so the
/// administrator sets them in the app behind a PIN. They are stored as <c>policy.json</c> in the app's private
/// storage, in the same format as on Windows, and applied with the same <see cref="ConfigPolicy"/>.
/// </summary>
public static class AdminPolicy
{
    private const string PinHashKey = "adminPinHash";
    private const string PinSaltKey = "adminPinSalt";
    private const int PinIterations = 100_000;
    public const int MinPinLength = Core.Provisioning.SetupProfile.MinPinLength;

    private static int _failedAttempts;
    private static DateTime _lockedUntil;

    public static string PolicyPath(Context context) => Path.Combine(context.FilesDir!.AbsolutePath, ConfigPolicy.FileName);

    /// <summary>The administrator settings; broken ones are logged and ignored, so the app still starts.</summary>
    public static ConfigPolicy Load(Context context, ILogger? logger = null)
    {
        try
        {
            return ConfigPolicy.LoadFile(PolicyPath(context));
        }
        catch (Exception ex) when (ex is ConfigException or IOException)
        {
            logger?.LogError(ex, "Administrator settings cannot be read, ignoring them.");
            return ConfigPolicy.Empty;
        }
    }

    /// <summary>
    /// Saves the administrator settings: the values of <paramref name="config"/> at <paramref name="lockedPaths"/>
    /// (e.g. "Sip.Server") are enforced; <paramref name="autostart"/> fixes "start after booting" if not null.
    /// </summary>
    public static void Save(Context context, IntercomConfig config, IEnumerable<string> lockedPaths, bool? autostart, bool allowSettings)
    {
        SaveJson(context, ConfigPolicy.Build(config, lockedPaths, autostart, allowSettings));
    }

    /// <summary>Writes policy.json as given (checked by the caller); empty removes the administrator settings.</summary>
    public static void SaveJson(Context context, string json)
    {
        var path = PolicyPath(context);
        if (string.IsNullOrWhiteSpace(json))
        {
            File.Delete(path);
            return;
        }
        var temp = path + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Shows or hides "Einstellungen", keeping the fixed values (e.g. for a moment from the admin tool).</summary>
    public static void SetAllowSettings(Context context, bool allow)
    {
        var path = PolicyPath(context);
        var root = File.Exists(path)
            ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path), null,
                  new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as System.Text.Json.Nodes.JsonObject
            : null;
        root ??= new System.Text.Json.Nodes.JsonObject();
        root["AllowSettings"] = allow;
        SaveJson(context, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Start after booting: fixed by the administrator, otherwise the device setting.</summary>
    public static bool StartOnBoot(Context context) => Load(context).EnforcedAutostart ?? Prefs.StartOnBoot(context);

    public static bool HasPin(Context context) => Prefs.GetString(context, PinHashKey) != null;

    public static void SetPin(Context context, string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        Prefs.SetString(context, PinSaltKey, Convert.ToBase64String(salt));
        Prefs.SetString(context, PinHashKey, Convert.ToBase64String(Hash(pin, salt)));
    }

    /// <summary>Checks the PIN; after five wrong attempts further attempts are refused for a minute.</summary>
    public static PinResult CheckPin(Context context, string pin)
    {
        if (DateTime.UtcNow < _lockedUntil) return PinResult.LockedOut;

        var hash = Prefs.GetString(context, PinHashKey);
        var salt = Prefs.GetString(context, PinSaltKey);
        if (hash == null || salt == null) return PinResult.Correct;

        bool ok = CryptographicOperations.FixedTimeEquals(Hash(pin, Convert.FromBase64String(salt)), Convert.FromBase64String(hash));
        if (ok)
        {
            _failedAttempts = 0;
            return PinResult.Correct;
        }
        if (++_failedAttempts >= 5)
        {
            _failedAttempts = 0;
            _lockedUntil = DateTime.UtcNow.AddMinutes(1);
            return PinResult.LockedOut;
        }
        return PinResult.Wrong;
    }

    private static byte[] Hash(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, PinIterations, HashAlgorithmName.SHA256, 32);

    public enum PinResult { Correct, Wrong, LockedOut }
}
