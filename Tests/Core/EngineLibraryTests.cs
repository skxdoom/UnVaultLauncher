using UnVault.Core.EGL;
using UnVault.Core.Install;
using UnVault.Core.Manifests;

namespace UnVault.Core.Tests;

/// <summary>Finding engines without the Epic Games Launcher's records, as after reinstalling Windows with the engines on another drive.</summary>
public sealed class EngineLibraryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"unvault-library-{Guid.NewGuid():N}");
    private string DatPath => Path.Combine(_dir, "ProgramData", "LauncherInstalled.dat");

    /// <summary>The engines folder from settings.</summary>
    private string Root => Path.Combine(_dir, "Epic Games");

    public EngineLibraryTests() => Directory.CreateDirectory(Root);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Finds_engines_in_the_engines_folder_without_any_EGL_records()
    {
        string ours = OurEngine("UE_5.8", "5.8.4");
        string epics = EGLEngine("UE_5.5", "5.5.4");

        Assert.Equal(
            [
                new LocalEngine("UE_5.8", ours, "5.8.4-100+++UE5+Release-5.8-Windows", 1000, LocalInstallKind.UnVault),
                new LocalEngine("UE_5.5", epics, "5.5.4-100+++UE5+Release-5.5-Windows", 0, LocalInstallKind.EGL),
            ],
            EngineLibrary.Scan(Root, [], []));
    }

    [Fact]
    public void Leaves_out_folders_that_are_not_whole_engines()
    {
        Directory.CreateDirectory(Path.Combine(Root, "VaultCache"));
        WriteEngineFile(Path.Combine(Root, "UE_5.1")); // files alone: nothing says which build they should be
        new InstallRecord { AppName = "UE_5.2", FileFilter = "Engine/Build/**" }.Save(Path.Combine(Root, "UE_5.2"), [1]);
        new InstallRecord { AppName = "SomeGame" }.Save(Path.Combine(Root, "SomeGame"), [1]);
        string pluginOnly = Path.Combine(Root, "UE_5.3");
        WriteEngineFile(pluginOnly);
        WriteStore(pluginOnly, "B1", "QuixelBridge_5.3", "1.0");
        File.Delete(Path.Combine(EGLEngine("UE_5.4", "5.4.0"), ".egstore", "A0.manifest")); // not finished

        Assert.Empty(EngineLibrary.Scan(Root, [], []));
        Assert.Empty(EngineLibrary.Scan(Path.Combine(_dir, "Missing"), [], []));
    }

    [Fact]
    public void An_engine_EGL_lists_too_is_shown_once_as_EGL_lists_it()
    {
        string engine = EGLEngine("UE_5.5", "5.5.4");
        var item = new EGLItem { AppName = "UE_5.5", AppVersionString = "5.5.4-listed", InstallLocation = engine + "\\", InstallSize = 5, AppCategories = ["engines"] };

        var only = Assert.Single(EngineLibrary.Scan(Root, [Entry("UE_5.5", engine)], [item]));
        Assert.Equal(("5.5.4-listed", 5L), (only.BuildVersion, only.InstallSize));
    }

    [Fact]
    public void A_listed_engine_outside_the_engines_folder_needs_no_EGL_record_either()
    {
        string elsewhere = EGLEngine("UE_5.5", "5.5.4", Path.Combine(_dir, "Elsewhere"));
        Assert.Equal(elsewhere, Assert.Single(EngineLibrary.Scan(Root, [Entry("UE_5.5", elsewhere)], [])).Directory);
    }

    [Fact]
    public void Loads_an_engine_from_what_EGL_left_in_its_folder()
    {
        string engine = EGLEngine("UE_5.5", "5.5.4");
        WriteStore(engine, "B1", "QuixelBridge_5.5", "1.0"); // newer, but a plugin's

        var install = Assert.Single(EngineLibrary.Scan(Root, [], [])).Load()!;

        Assert.Equal("UE_5.5", install.Manifest.Meta.AppName);
        Assert.Equal(engine, install.Directory);
        Assert.True(install.IsEGLOnly);
        // Changing it makes it ours, with its catalog identity intact.
        var record = install.ToRecord(new HashSet<string>());
        Assert.Equal(("ue", "item-UE_5.5", true), (record.CatalogNamespace, record.CatalogItemID, record.AdoptedFromEGL));
    }

    [Fact]
    public void Registers_engines_UE_tools_do_not_know_of()
    {
        string ours = OurEngine("UE_5.8", "5.8.4");
        string epics = EGLEngine("UE_5.5", "5.5.4");

        EngineLibrary.RegisterMissing(EngineLibrary.Scan(Root, [], []), DatPath);
        EngineLibrary.RegisterMissing(EngineLibrary.Scan(Root, [], []), DatPath); // again changes nothing

        var entries = EGLInstallations.ReadLauncherInstalledFrom(DatPath);
        Assert.Equal(
            [("UE_5.8", ours, "ue", "item-UE_5.8", "5.8.4-100+++UE5+Release-5.8-Windows"), ("UE_5.5", epics, "ue", "item-UE_5.5", "5.5.4-100+++UE5+Release-5.5-Windows")],
            entries.Select(e => (e.AppName, e.InstallLocation, e.NamespaceID, e.ItemID, e.AppVersion)));
    }

    [Fact]
    public void Registering_leaves_a_listed_version_and_an_unregistered_install_alone()
    {
        OurEngine("UE_5.8", "5.8.4");
        string listed = Directory.CreateDirectory(Path.Combine(_dir, "Elsewhere", "UE_5.8")).FullName;
        EGLInstallations.RegisterLauncherInstall(Entry("UE_5.8", listed), DatPath);
        OurEngine("UE_5.9", "5.9.0", unregistered: true); // installed with --no-register

        EngineLibrary.RegisterMissing(EngineLibrary.Scan(Root, [], []), DatPath);

        Assert.Equal(listed, Assert.Single(EGLInstallations.ReadLauncherInstalledFrom(DatPath)).InstallLocation);
    }

    [Fact]
    public void Reads_the_build_from_the_start_of_a_manifest()
    {
        const string Build = "4.27.2-18319896+++UE4+Release-4.27-2023.1-Windows";
        string path = Path.Combine(_dir, "build.manifest");
        string? Read(byte[] content)
        {
            File.WriteAllBytes(path, content);
            return Manifest.ReadBuildVersion(path);
        }

        byte[] binary = BinaryManifestWriter.Write(EmptyManifest("UE_4.27", Build));
        Assert.Equal(Build, Read(binary));
        Assert.Equal(Build, Read(BinaryManifestWriter.Write(EmptyManifest("UE_4.27", Build), compress: false)));

        // The older format; only the start is read, so the file list may go on past it.
        string json = $$"""{ "PrereqIds": ["A"], "BuildVersionString": "{{Build}}", "FileManifestList": [ "{{new string('x', 100_000)}}""";
        Assert.Equal(Build, Read(System.Text.Encoding.UTF8.GetBytes(json)));

        Assert.Null(Read([]));
        Assert.Null(Read(binary[..45]));
        Assert.Null(Read("{ \"AppNameString\": \"UE_4.27\" }"u8.ToArray()));
        Assert.Null(Read("not a manifest, but long enough to have a header"u8.ToArray()));
        Assert.Null(Manifest.ReadBuildVersion(Path.Combine(_dir, "missing.manifest")));
    }

    private string OurEngine(string app, string version, bool unregistered = false)
    {
        string folder = Path.Combine(Root, app);
        new InstallRecord
        {
            AppName = app, BuildVersion = BuildVersion(app, version), CatalogNamespace = "ue", CatalogItemID = "item-" + app, InstallSize = 1000, Unregistered = unregistered,
        }.Save(folder, [1]);
        return folder;
    }

    private string EGLEngine(string app, string version, string? parent = null)
    {
        string folder = Path.Combine(parent ?? Root, app);
        WriteEngineFile(folder);
        WriteStore(folder, "A0", app, BuildVersion(app, version));
        return folder;
    }

    private static void WriteEngineFile(string engine) =>
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(engine, "Engine", "Build")).FullName, "Build.version"), "{}");

    private static void WriteStore(string engine, string guid, string app, string buildVersion)
    {
        string store = Directory.CreateDirectory(Path.Combine(engine, ".egstore")).FullName;
        File.WriteAllText(Path.Combine(store, guid + ".mancpn"),
            $$"""{ "FormatVersion": 0, "CatalogNamespace": "ue", "CatalogItemId": "item-{{app}}", "AppName": "{{app}}" }""");
        File.WriteAllBytes(Path.Combine(store, guid + ".manifest"), BinaryManifestWriter.Write(EmptyManifest(app, buildVersion)));
    }

    private static Manifest EmptyManifest(string app, string buildVersion) => new()
    {
        Version = 21,
        Meta = new ManifestMeta { FeatureLevel = 21, AppName = app, BuildVersion = buildVersion },
        Chunks = [],
        Files = [],
        CustomFields = new Dictionary<string, string>(),
    };

    private static string BuildVersion(string app, string version) => $"{version}-100+++UE5+Release-{app[3..]}-Windows";

    private static LauncherInstalledEntry Entry(string app, string location) => new() { AppName = app, ArtifactID = app, InstallLocation = location };
}
