using System.IO;

namespace SipIntercom.App;

/// <summary>
/// Command line: an optional path of a configuration file, plus switches used by installation and updates.
/// </summary>
public sealed class StartupOptions
{
    /// <summary>Take over from a running instance (it is asked to exit). Used after installing or updating.</summary>
    public const string Replace = "--replace";

    /// <summary>Started by an update; shows a short notice.</summary>
    public const string Updated = "--updated";

    /// <summary>Start in the notification area, without the window.</summary>
    public const string Hidden = "--hidden";

    /// <summary>Run from where the exe is, without copying it to the program folder.</summary>
    public const string Portable = "--portable";

    /// <summary>
    /// <c>--source=&lt;folder&gt;</c>: the folder the exe was installed from, if it holds a <c>version.json</c>.
    /// Becomes the update source if none is set yet.
    /// </summary>
    public const string SourcePrefix = "--source=";

    public string? ConfigArgument { get; private init; }
    public bool ReplaceRunning { get; private init; }
    public bool WasUpdated { get; private init; }
    public bool StartHidden { get; private init; }
    public bool PortableMode { get; private init; }
    public string? UpdateSourceHint { get; private init; }

    /// <summary>The arguments as given (for handing over to the installed exe).</summary>
    public IReadOnlyList<string> Raw { get; private init; } = [];

    public static StartupOptions Parse(IReadOnlyList<string> args)
    {
        var source = args.FirstOrDefault(a => a.StartsWith(SourcePrefix, StringComparison.OrdinalIgnoreCase));
        var flags = args.Where(a => a.StartsWith("--", StringComparison.Ordinal)).Select(a => a.ToLowerInvariant()).ToHashSet();
        var config = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        return new StartupOptions
        {
            ConfigArgument = config == null ? null : Path.GetFullPath(config),
            ReplaceRunning = flags.Contains(Replace),
            WasUpdated = flags.Contains(Updated),
            StartHidden = flags.Contains(Hidden),
            PortableMode = flags.Contains(Portable),
            UpdateSourceHint = string.IsNullOrWhiteSpace(source?[SourcePrefix.Length..]) ? null : source[SourcePrefix.Length..].Trim(),
            Raw = args.ToArray(),
        };
    }

    /// <summary>Arguments for the next start of the program: the same configuration, plus <paramref name="switches"/>.</summary>
    public IEnumerable<string> ForRestart(params string[] switches)
    {
        if (ConfigArgument != null) yield return ConfigArgument;
        if (PortableMode) yield return Portable;
        foreach (var s in switches) yield return s;
    }
}
