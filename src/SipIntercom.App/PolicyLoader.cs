using Microsoft.Win32;
using SipIntercom.Core;

namespace SipIntercom.App;

/// <summary>
/// Reads the administrator settings: those appended to the exe by the admin tool (lowest priority), then
/// <c>%ProgramData%\SipIntercom\policy.json</c>, then
/// <c>HKCU\Software\Policies\SipIntercom</c>, then <c>HKLM\Software\Policies\SipIntercom</c> (highest priority).
/// </summary>
public static class PolicyLoader
{
    /// <summary>Throws <see cref="ConfigException"/> if a source is broken.</summary>
    public static ConfigPolicy Load()
    {
        var embedded = EmbeddedDefaults.Load(Environment.ProcessPath);
        var file = ConfigPolicy.LoadFile(ConfigPolicy.DefaultFilePath);
        var user = FromRegistry(Registry.CurrentUser, "HKCU");
        var machine = FromRegistry(Registry.LocalMachine, "HKLM");
        return ConfigPolicy.Combine(embedded, file, user, machine);
    }

    private static ConfigPolicy FromRegistry(RegistryKey hive, string hiveName)
    {
        // 64-bit view, so that values set by GPO or reg.exe are found regardless of the process bitness.
        using var baseKey = RegistryKey.OpenBaseKey(hive == Registry.LocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
            RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(ConfigPolicy.RegistryPath);
        return key == null
            ? ConfigPolicy.Empty
            : ConfigPolicy.FromRegistry(new RegistryPolicyKey(key, ownsKey: false), $@"{hiveName}\{ConfigPolicy.RegistryPath}");
    }

    private sealed class RegistryPolicyKey(RegistryKey key, bool ownsKey) : IPolicyKey
    {
        public IEnumerable<string> GetValueNames() => key.GetValueNames();

        public object? GetValue(string name) => key.GetValue(name, null, RegistryValueOptions.None);

        public IEnumerable<string> GetSubKeyNames() => key.GetSubKeyNames();

        public IPolicyKey? OpenSubKey(string name)
        {
            var sub = key.OpenSubKey(name);
            return sub == null ? null : new RegistryPolicyKey(sub, ownsKey: true);
        }

        public void Dispose()
        {
            if (ownsKey) key.Dispose();
        }
    }
}
