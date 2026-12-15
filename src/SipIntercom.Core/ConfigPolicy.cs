using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SipIntercom.Core;

/// <summary>
/// Settings set by an administrator for every user of the PC.
/// <list type="bullet">
/// <item><c>Enforced</c>: fixed values; they override <c>appsettings.json</c> and cannot be changed in the dialog.</item>
/// <item><c>Defaults</c>: values preset for the first setup; the user may change them.</item>
/// </list>
/// Both have the same layout as <c>appsettings.json</c>, plus <c>Autostart</c> (start with Windows).
/// Sources, lowest priority first: <c>%ProgramData%\SipIntercom\policy.json</c>,
/// <c>HKCU\Software\Policies\SipIntercom</c>, <c>HKLM\Software\Policies\SipIntercom</c>.
/// </summary>
public sealed class ConfigPolicy
{
    public const string FileName = "policy.json";
    public const string RegistryPath = @"Software\Policies\SipIntercom";

    /// <summary>Key outside of appsettings.json: start with Windows.</summary>
    public const string AutostartKey = "Autostart";

    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string DefaultFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SipIntercom", FileName);

    private readonly List<string> _sources = new();

    public JsonObject Enforced { get; } = new(NodeOptions);
    public JsonObject Defaults { get; } = new(NodeOptions);

    /// <summary>False hides "Einstellungen …"; null = not set (allowed).</summary>
    public bool? AllowSettings { get; private set; }

    /// <summary>Where the policy came from, for the log.</summary>
    public IReadOnlyList<string> Sources => _sources;

    public bool IsEmpty => Enforced.Count == 0 && Defaults.Count == 0 && AllowSettings == null;

    public bool SettingsAllowed => AllowSettings != false;

    public static ConfigPolicy Empty => new();

    // ---------------------------------------------------------------- sources

    /// <summary>Reads policy JSON (comments allowed). Throws <see cref="ConfigException"/> on errors.</summary>
    public static ConfigPolicy Parse(string json, string source = FileName)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json, NodeOptions, DocumentOptions) as JsonObject
                ?? throw new ConfigException($"Admin-Vorgaben ({source}): Inhalt muss ein JSON-Objekt sein.");
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"Admin-Vorgaben ({source}) sind kein gültiges JSON: {ex.Message}", ex);
        }

        var policy = new ConfigPolicy();
        foreach (var (name, value) in root)
        {
            if (Is(name, "Enforced")) Merge(policy.Enforced, AsObject(value, name, source));
            else if (Is(name, "Defaults")) Merge(policy.Defaults, AsObject(value, name, source));
            else if (Is(name, "AllowSettings"))
            {
                policy.AllowSettings = value?.GetValueKind() switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null or null => null,
                    _ => throw new ConfigException($"Admin-Vorgaben ({source}): AllowSettings muss true oder false sein."),
                };
            }
        }

        policy.Check(source);
        policy._sources.Add(source);
        return policy;
    }

    /// <summary>Reads the policy file; a missing file is an empty policy.</summary>
    public static ConfigPolicy LoadFile(string path)
    {
        if (!File.Exists(path))
        {
            return Empty;
        }
        return Parse(File.ReadAllText(path), path);
    }

    /// <summary>
    /// Reads a policy registry key. Layout: values <c>AllowSettings</c>; subkeys <c>Enforced</c> and
    /// <c>Defaults</c> with value <c>Autostart</c> and one subkey per section (<c>Sip</c>, <c>Door</c>, …) whose
    /// values are named like the JSON fields (REG_SZ or REG_DWORD; true/false as DWORD 1/0).
    /// <c>DoorStations</c> is a REG_MULTI_SZ with one <c>SipUser=Name</c> per line.
    /// </summary>
    public static ConfigPolicy FromRegistry(IPolicyKey? root, string source)
    {
        if (root == null)
        {
            return Empty;
        }

        var policy = new ConfigPolicy();
        foreach (var name in root.GetValueNames())
        {
            if (Is(name, "AllowSettings"))
            {
                policy.AllowSettings = (bool)ConvertRegistryValue(root.GetValue(name), typeof(bool), $"{source}\\{name}")!;
            }
        }

        foreach (var sub in root.GetSubKeyNames())
        {
            JsonObject? target = Is(sub, "Enforced") ? policy.Enforced : Is(sub, "Defaults") ? policy.Defaults : null;
            if (target == null) continue;
            using var key = root.OpenSubKey(sub);
            if (key != null)
            {
                ReadRegistryObject(key, RootType, target, $"{source}\\{sub}");
            }
        }

        if (policy.IsEmpty)
        {
            return policy;
        }
        policy.Check(source);
        policy._sources.Add(source);
        return policy;
    }

    /// <summary>Combines policies; later ones win.</summary>
    public static ConfigPolicy Combine(params ConfigPolicy[] lowestFirst)
    {
        var result = new ConfigPolicy();
        foreach (var p in lowestFirst)
        {
            Merge(result.Enforced, p.Enforced);
            Merge(result.Defaults, p.Defaults);
            result.AllowSettings = p.AllowSettings ?? result.AllowSettings;
            result._sources.AddRange(p.Sources);
        }
        return result;
    }

    // ---------------------------------------------------------------- queries

    /// <summary>True if the administrator fixed this setting, e.g. <c>"Sip.Server"</c>, <c>"DoorStations"</c> or <c>"Autostart"</c>.</summary>
    public bool IsEnforced(string path) => Find(Enforced, path) != null;

    /// <summary>Enforced start with Windows, or null.</summary>
    public bool? EnforcedAutostart => GetBool(Enforced, AutostartKey);

    /// <summary>Preset start with Windows for the first setup, or null.</summary>
    public bool? DefaultAutostart => GetBool(Defaults, AutostartKey);

    /// <summary>
    /// The effective configuration: defaults, then the user's file (raw JSON, may be null), then the enforced values.
    /// Throws <see cref="ConfigException"/> if the user's JSON is broken.
    /// </summary>
    public IntercomConfig Apply(string? userJson)
    {
        var merged = new JsonObject(NodeOptions);
        Merge(merged, Defaults);
        if (!string.IsNullOrWhiteSpace(userJson))
        {
            JsonNode? user;
            try
            {
                user = JsonNode.Parse(userJson, NodeOptions, DocumentOptions);
            }
            catch (JsonException ex)
            {
                throw new ConfigException($"Konfigurationsdatei ist kein gültiges JSON: {ex.Message}", ex);
            }
            if (user is not JsonObject userObject)
            {
                throw new ConfigException("Die Konfiguration ist leer.");
            }
            Merge(merged, userObject);
        }
        Merge(merged, Enforced);
        return ToConfig(merged);
    }

    /// <summary>Overrides the enforced values in a configuration (e.g. after the dialog).</summary>
    public IntercomConfig Apply(IntercomConfig config)
    {
        var node = ToNode(config);
        Merge(node, Enforced);
        return ToConfig(node);
    }

    /// <summary>
    /// What is written to the user's file: <paramref name="edited"/>, but every enforced value replaced by what
    /// the user had before (<paramref name="previousUser"/>, without policy), so that the user's own value
    /// comes back when the administrator lifts the setting.
    /// </summary>
    public IntercomConfig WithoutEnforced(IntercomConfig edited, IntercomConfig? previousUser)
    {
        var node = ToNode(edited);
        var previous = previousUser != null ? ToNode(previousUser) : ToNode(new IntercomConfig());
        foreach (var path in LeafPaths(Enforced, ""))
        {
            var old = Find(previous, path);
            Set(node, path, old?.DeepClone());
        }
        return ToConfig(node);
    }

    /// <summary>
    /// Policy JSON that enforces the values of <paramref name="config"/> at <paramref name="lockedPaths"/>
    /// (e.g. <c>"Sip.Server"</c>, <c>"DoorStations"</c>); <paramref name="autostart"/> fixes the autostart if not
    /// null. Used by the Android admin settings and the admin tool.
    /// </summary>
    public static string Build(IntercomConfig config, IEnumerable<string> lockedPaths, bool? autostart, bool allowSettings) =>
        Build(config, lockedPaths, autostart, allowSettings, enforce: true);

    /// <summary>
    /// Like <see cref="Build(IntercomConfig, IEnumerable{string}, bool?, bool)"/>; with <paramref name="enforce"/>
    /// false the values go to <c>Defaults</c> (preset, changeable) instead of <c>Enforced</c>.
    /// </summary>
    public static string Build(IntercomConfig config, IEnumerable<string> paths, bool? autostart, bool allowSettings, bool enforce)
    {
        var lockedPaths = paths;
        var full = ToNode(config);
        var enforced = new JsonObject(NodeOptions);
        foreach (var path in lockedPaths)
        {
            if (Find(full, path) is { } value)
            {
                Set(enforced, path, value.DeepClone());
            }
        }
        if (autostart is bool on)
        {
            enforced[AutostartKey] = on;
        }

        var root = new JsonObject(NodeOptions)
        {
            ["AllowSettings"] = allowSettings,
            [enforce ? "Enforced" : "Defaults"] = enforced,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>
    /// The policy as a .reg file for <c>HKLM\Software\Policies\SipIntercom</c> (import with regedit or
    /// <c>reg import</c>, or as a template for a GPO); same layout as read by <see cref="FromRegistry"/>.
    /// </summary>
    public static string ToRegFile(string policyJson, string keyPath = @"HKEY_LOCAL_MACHINE\" + RegistryPath)
    {
        var policy = Parse(policyJson);
        var text = new System.Text.StringBuilder();
        text.Append("Windows Registry Editor Version 5.00\r\n\r\n");
        text.Append($"[{keyPath}]\r\n");
        if (policy.AllowSettings is bool allow)
        {
            text.Append($"\"AllowSettings\"=dword:{(allow ? 1 : 0):x8}\r\n");
        }
        text.Append("\r\n");
        foreach (var (name, section) in new[] { ("Enforced", policy.Enforced), ("Defaults", policy.Defaults) })
        {
            if (section.Count > 0) WriteRegKey(text, keyPath + "\\" + name, section);
        }
        return text.ToString();
    }

    private static void WriteRegKey(System.Text.StringBuilder text, string path, JsonObject obj)
    {
        text.Append($"[{path}]\r\n");
        foreach (var (name, value) in obj)
        {
            if (value is JsonObject) continue;
            var line = value?.GetValueKind() switch
            {
                JsonValueKind.True => "dword:00000001",
                JsonValueKind.False => "dword:00000000",
                JsonValueKind.Number => $"dword:{value.GetValue<int>():x8}",
                JsonValueKind.String => "\"" + value.GetValue<string>().Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
                JsonValueKind.Array => MultiString(value.AsArray().Select(s => $"{s?["SipUser"]}={s?["Name"]}")),
                _ => null,
            };
            if (line != null) text.Append($"\"{name}\"={line}\r\n");
        }
        text.Append("\r\n");
        foreach (var (name, value) in obj)
        {
            if (value is JsonObject child && child.Count > 0) WriteRegKey(text, path + "\\" + name, child);
        }
    }

    /// <summary>REG_MULTI_SZ in .reg syntax: UTF-16LE, each line ended with a NUL, then a final NUL.</summary>
    private static string MultiString(IEnumerable<string> lines)
    {
        var bytes = System.Text.Encoding.Unicode.GetBytes(string.Concat(lines.Select(l => l + "\0")) + "\0");
        return "hex(7):" + string.Join(",", bytes.Select(b => b.ToString("x2")));
    }

    // ---------------------------------------------------------------- helpers

    private static readonly Type RootType = typeof(IntercomConfig);

    /// <summary>Checks that the values have the right types, so a typo fails at start with a clear message.</summary>
    private void Check(string source)
    {
        foreach (var (name, section) in new[] { ("Enforced", Enforced), ("Defaults", Defaults) })
        {
            try
            {
                ToConfig(section);
                if (Find(section, AutostartKey) is { } autostart && autostart.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new ConfigException("Autostart muss true oder false sein.");
                }
            }
            catch (Exception ex) when (ex is ConfigException or JsonException or InvalidOperationException)
            {
                throw new ConfigException($"Admin-Vorgaben ({source}), Abschnitt {name}: {ex.Message}", ex);
            }
        }
    }

    private static IntercomConfig ToConfig(JsonObject node)
    {
        try
        {
            var config = node.Deserialize<IntercomConfig>(IntercomConfig.JsonOptions) ?? new IntercomConfig();
            config.DoorStations ??= new();
            return config;
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"Ungültiger Wert{(ex.Path is { } p ? " bei " + p.TrimStart('$', '.') : "")}: {ex.Message}", ex);
        }
    }

    private static JsonObject ToNode(IntercomConfig config)
    {
        var json = JsonSerializer.Serialize(config, IntercomConfig.JsonOptions);
        return (JsonObject)JsonNode.Parse(json, NodeOptions)!;
    }

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static JsonObject AsObject(JsonNode? node, string name, string source) =>
        node as JsonObject ?? throw new ConfigException($"Admin-Vorgaben ({source}): {name} muss ein Objekt sein.");

    /// <summary>Deep merge: objects are merged per key, everything else (values, lists) is replaced.</summary>
    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (name, value) in source)
        {
            if (value is JsonObject sourceObject)
            {
                if (target[name] is not JsonObject targetObject)
                {
                    targetObject = new JsonObject(NodeOptions);
                    target[name] = targetObject;
                }
                Merge(targetObject, sourceObject);
            }
            else
            {
                target[name] = value?.DeepClone();
            }
        }
    }

    private static JsonNode? Find(JsonObject root, string path)
    {
        JsonNode? node = root;
        foreach (var part in path.Split('.'))
        {
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(part, out node))
            {
                return null;
            }
        }
        return node;
    }

    private static void Set(JsonObject root, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        var obj = root;
        foreach (var part in parts[..^1])
        {
            if (obj[part] is not JsonObject child)
            {
                child = new JsonObject(NodeOptions);
                obj[part] = child;
            }
            obj = child;
        }
        if (value == null) obj.Remove(parts[^1]);
        else obj[parts[^1]] = value;
    }

    private static IEnumerable<string> LeafPaths(JsonObject obj, string prefix)
    {
        foreach (var (name, value) in obj)
        {
            var path = prefix.Length == 0 ? name : prefix + "." + name;
            if (value is JsonObject child)
            {
                foreach (var p in LeafPaths(child, path)) yield return p;
            }
            else
            {
                yield return path;
            }
        }
    }

    private static bool? GetBool(JsonObject root, string path) => Find(root, path)?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static PropertyInfo? FindProperty(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

    private static void ReadRegistryObject(IPolicyKey key, Type type, JsonObject target, string source)
    {
        foreach (var name in key.GetValueNames())
        {
            if (name.Length == 0) continue; // "(Standard)"
            var location = $"{source}\\{name}";
            var targetType = type == RootType && Is(name, AutostartKey) ? typeof(bool) : FindProperty(type, name)?.PropertyType;
            var value = key.GetValue(name);

            if (targetType == typeof(List<DoorStationSettings>))
            {
                target[name] = ReadStations(value, location);
                continue;
            }

            var converted = ConvertRegistryValue(value, targetType, location);
            target[name] = converted switch
            {
                bool b => JsonValue.Create(b),
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                string s => JsonValue.Create(s),
                _ => null,
            };
        }

        foreach (var sub in key.GetSubKeyNames())
        {
            var property = FindProperty(type, sub);
            if (property == null || property.PropertyType.IsPrimitive || property.PropertyType == typeof(string)) continue;
            using var child = key.OpenSubKey(sub);
            if (child == null) continue;
            var obj = new JsonObject(NodeOptions);
            ReadRegistryObject(child, property.PropertyType, obj, $"{source}\\{sub}");
            target[sub] = obj;
        }
    }

    private static JsonArray ReadStations(object? value, string location)
    {
        var lines = value switch
        {
            string[] multi => multi,
            string single => single.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries),
            _ => throw new ConfigException($"{location}: erwartet REG_MULTI_SZ mit Zeilen „SipUser=Name“."),
        };

        var array = new JsonArray();
        foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                throw new ConfigException($"{location}: Zeile „{line}“ hat nicht die Form „SipUser=Name“.");
            }
            array.Add(new JsonObject { ["SipUser"] = line[..eq].Trim(), ["Name"] = line[(eq + 1)..].Trim() });
        }
        return array;
    }

    /// <summary>Converts REG_SZ / REG_DWORD / REG_QWORD to what the setting expects.</summary>
    private static object? ConvertRegistryValue(object? value, Type? type, string location)
    {
        type = type != null ? Nullable.GetUnderlyingType(type) ?? type : null;

        if (type == typeof(bool))
        {
            return value switch
            {
                int i => i != 0,
                long l => l != 0,
                string s when bool.TryParse(s.Trim(), out var b) => b,
                string s when s.Trim() == "1" => true,
                string s when s.Trim() == "0" => false,
                _ => throw new ConfigException($"{location}: erwartet 1/0 (REG_DWORD) oder true/false."),
            };
        }

        if (type == typeof(int))
        {
            return value switch
            {
                int i => i,
                long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
                string s when int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
                _ => throw new ConfigException($"{location}: erwartet eine Zahl (REG_DWORD)."),
            };
        }

        // Strings, enums (by name) and settings this version does not know yet.
        return value switch
        {
            string s => s,
            int i => type == null ? i : i.ToString(CultureInfo.InvariantCulture),
            long l => type == null ? l : l.ToString(CultureInfo.InvariantCulture),
            string[] multi => string.Join(Environment.NewLine, multi),
            null => null,
            _ => throw new ConfigException($"{location}: Registry-Typ wird nicht unterstützt."),
        };
    }
}

/// <summary>Read-only view of a registry key, so the policy can be read and tested without Windows.</summary>
public interface IPolicyKey : IDisposable
{
    IEnumerable<string> GetValueNames();
    object? GetValue(string name);
    IEnumerable<string> GetSubKeyNames();
    IPolicyKey? OpenSubKey(string name);
}
