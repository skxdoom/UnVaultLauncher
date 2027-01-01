using System.Text.Json;
using UnVault.Core.EGL;

namespace UnVault.Core.Install;

public enum LocalInstallKind
{
    /// <summary>Installed by UnVault.</summary>
    UnVault,

    /// <summary>Installed by EGL, since managed by UnVault (has our record).</summary>
    AdoptedFromEGL,

    /// <summary>Installed by EGL; components are detected from files when needed.</summary>
    EGL,

    /// <summary>EGL lists it, but the folder is gone.</summary>
    StaleEGLRecord,
}

/// <summary>An engine install as listed in the library — cheap to build; <see cref="Load"/> reads the manifest.</summary>
/// <param name="InstallSize">Bytes on disk; 0 when unknown (an EGL install whose record is gone).</param>
public sealed record LocalEngine(string AppName, string Directory, string BuildVersion, long InstallSize, LocalInstallKind Kind)
{
    public bool Exists => Kind != LocalInstallKind.StaleEGLRecord;

    /// <summary>Loads the full install (manifest, components). Slower: parses the engine's whole manifest.</summary>
    public ExistingInstall? Load() => Exists ? InstallLocator.Find(null, Directory) : null;
}

public static class EngineLibrary
{
    /// <summary>
    /// All engine installs on this machine, without parsing any manifest: those EGL's files list, and those in the engines
    /// folder. The latter need no Epic Games Launcher, nor anything else on the system drive.
    /// </summary>
    public static IReadOnlyList<LocalEngine> ScanLocal(AppSettings? settings = null) =>
        Scan((settings ?? AppSettings.Load()).ResolveEngineInstallRoot().Path, EGLInstallations.ReadLauncherInstalled(), EGLInstallations.ReadItems());

    internal static IReadOnlyList<LocalEngine> Scan(string enginesFolder, IReadOnlyList<LauncherInstalledEntry> launcherInstalled, IReadOnlyList<EGLItem> eglItems)
    {
        var byFolder = new Dictionary<string, LocalEngine>(StringComparer.OrdinalIgnoreCase);

        var listed = launcherInstalled.Where(e => IsEngineApp(e.AppName) && Directory.Exists(e.InstallLocation)).Select(e => e.InstallLocation).ToList();
        foreach (string folder in listed)
        {
            if (InstallRecord.TryRead(folder) is { FileFilter: null } record)
                byFolder[Normalize(folder)] = FromRecord(record, folder);
        }

        var stale = new List<LocalEngine>();
        foreach (var item in eglItems.Where(i => i.IsEngine))
        {
            string key = Normalize(item.InstallLocation);
            if (!Directory.Exists(item.InstallLocation))
            {
                stale.Add(new LocalEngine(item.AppName, item.InstallLocation, item.AppVersionString, item.InstallSize, LocalInstallKind.StaleEGLRecord));
                continue;
            }

            // Our record wins: EGL may still list a folder UnVault has since installed into (a stale record, re-used folder).
            byFolder[key] = InstallRecord.TryRead(item.InstallLocation) is { FileFilter: null } record
                ? FromRecord(record, item.InstallLocation)
                : new LocalEngine(item.AppName, item.InstallLocation, item.AppVersionString, item.InstallSize, LocalInstallKind.EGL);
        }

        // Engines EGL has no record of, known by what's in their own folder.
        foreach (string folder in listed.Concat(Subfolders(enginesFolder)))
        {
            if (!byFolder.ContainsKey(Normalize(folder)) && FromFolder(folder) is { } engine)
                byFolder[Normalize(folder)] = engine;
        }

        // A stale record only matters if nothing real exists for that version.
        var engines = byFolder.Values.ToList();
        engines.AddRange(stale.Where(s => !engines.Any(e => string.Equals(e.AppName, s.AppName, StringComparison.OrdinalIgnoreCase))));
        return engines.OrderByDescending(e => ParseVersion(e.AppName)).ToList();
    }

    /// <summary>
    /// Adds engines missing from LauncherInstalled.dat to it, so UE's tools find them too: without that, a .uproject made
    /// with 5.7 doesn't open. A version that's already listed stays with the folder it has. Best effort: the engines work
    /// in UnVault either way.
    /// </summary>
    /// <param name="launcherInstalledPath">Tests keep their own LauncherInstalled.dat.</param>
    public static void RegisterMissing(IEnumerable<LocalEngine> engines, string? launcherInstalledPath = null)
    {
        try
        {
            var registered = EGLInstallations.ReadLauncherInstalledFrom(launcherInstalledPath ?? EGLInstallations.LauncherInstalledPath)
                .Where(e => Directory.Exists(e.InstallLocation)).Select(e => e.AppName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var engine in engines.Where(e => e.Exists && !registered.Contains(e.AppName)))
            {
                if (EntryFor(engine) is not { } entry)
                    continue;
                EGLInstallations.RegisterLauncherInstall(entry, launcherInstalledPath);
                registered.Add(engine.AppName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Tried again at the next refresh.
        }
    }

    private static LauncherInstalledEntry? EntryFor(LocalEngine engine)
    {
        var record = InstallRecord.TryRead(engine.Directory);
        if (record is { Unregistered: true })
            return null;
        var item = record is null ? EGLInstallations.ReadEngineFolder(engine.Directory) : null;
        string catalogNamespace = record?.CatalogNamespace ?? item?.CatalogNamespace ?? "";
        return new LauncherInstalledEntry
        {
            InstallLocation = engine.Directory,
            NamespaceID = catalogNamespace.Length > 0 ? catalogNamespace : "ue",
            ItemID = record?.CatalogItemID ?? item?.CatalogItemID ?? "",
            ArtifactID = engine.AppName,
            AppVersion = engine.BuildVersion,
            AppName = engine.AppName,
        };
    }

    /// <summary>
    /// The engine in a folder, by our record or what EGL left there. Null for any other folder, one with only part of an
    /// engine included.
    /// </summary>
    private static LocalEngine? FromFolder(string folder)
    {
        if (InstallRecord.TryRead(folder) is { } record)
            return record.FileFilter is null && IsEngineApp(record.AppName) ? FromRecord(record, folder) : null;
        return EGLInstallations.ReadEngineFolder(folder) is { } item
            ? new LocalEngine(item.AppName, folder, item.AppVersionString, InstallSize: 0, LocalInstallKind.EGL)
            : null;
    }

    private static IReadOnlyList<string> Subfolders(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetDirectories(folder) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static LocalEngine FromRecord(InstallRecord record, string directory) =>
        new(record.AppName, directory, record.BuildVersion, record.InstallSize,
            record.AdoptedFromEGL ? LocalInstallKind.AdoptedFromEGL : LocalInstallKind.UnVault);

    public static bool IsEngineApp(string appName) => appName.StartsWith("UE_", StringComparison.Ordinal);

    /// <summary>"UE_5.8" → 5.8; anything unparsable (e.g. "UE_4.27Chaos") sorts last.</summary>
    public static Version ParseVersion(string appName) =>
        IsEngineApp(appName) && Version.TryParse(appName.AsSpan(3), out var version) ? version : new Version(0, 0);

    /// <summary>"5.7.4-51494982+++UE5+Release-5.7-Windows" → "5.7.4-51494982": the build, without the branch it was made from.</summary>
    public static string WithoutBranch(string buildVersion)
    {
        int cut = buildVersion.IndexOf("+++", StringComparison.Ordinal);
        return cut > 0 ? buildVersion[..cut] : buildVersion;
    }

    /// <summary>"5.8.3-58210709+++UE5+Release-5.8-Windows" → "5.8.3".</summary>
    public static string ShortBuildVersion(string buildVersion)
    {
        int cut = buildVersion.IndexOf('-');
        return cut > 0 ? buildVersion[..cut] : buildVersion;
    }

    internal static bool SameFolder(string a, string b) => a.Length > 0 && b.Length > 0 && string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
