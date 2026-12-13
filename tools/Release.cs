#:property TargetFramework=net11.0
#:property PublishAot=false
#:property PublishTrimmed=false
#:package NuGet.Versioning@8.0.0
#:package System.CommandLine@2.0.0
using System.CommandLine;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using NuGet.Versioning;
using static Release;

var tag = new Argument<ReleaseTag>("tag")
{
    CustomParser = result =>
    {
        if (result.Tokens is [var token] && ReleaseTag.Parse(token.Value) is { } value) return value;
        result.AddError("Use a canonical vMAJOR.MINOR.PATCH[-prerelease] tag (no build metadata).");
        return null!;
    },
};
var directory = new Argument<DirectoryInfo>("archive-directory");
var root = new RootCommand("Stage, verify, or publish a PodNet release archive.");
root.Directives.Clear();
Add("stage", "Pack the checked-out release tag.", (version, path) => { Stage(version, path); return Task.CompletedTask; });
Add("verify", "Verify a release archive and its prerequisites.", (version, path) => CheckArchive(FromGit(version), path));
Add("publish", "Publish or recover from the original archive.", Publish);
var selfTest = new Command("self-test", "Run checks without packing or publishing.");
selfTest.SetAction(_ => SelfTest());
root.Subcommands.Add(selfTest);
try { return await root.Parse(args, new() { ResponseFileTokenReplacer = null }).InvokeAsync(new() { EnableDefaultExceptionHandler = false }); }
catch (Exception ex) { Console.Error.WriteLine($"Release: {ex.Message}"); return 1; }

void Add(string name, string description, Func<ReleaseTag, string, Task> action)
{
    var command = new Command(name, description) { Arguments = { tag, directory } };
    command.SetAction(result => action(result.GetRequiredValue(tag), result.GetRequiredValue(directory).FullName));
    root.Subcommands.Add(command);
}

static class Release
{
    const string Repo = "podnet-dev/PodNet.Sdk";
    const string TemplateRoot = "content/GitHub-NuGet-Repo/PodNet.ProjectTemplate/";
    const string NuGet = "https://api.nuget.org", PublicFeed = NuGet + "/v3/index.json";
    const string Manifest = "manifest.json";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 64 * 1024 * 1024 };
    static readonly Package Sdk = new("PodNet.Sdk", TemplateRoot + "global.json");
    static readonly Package Drift = new("PodNet.Templates.Drift", TemplateRoot + ".config/dotnet-tools.json");
    static readonly Package Templates = new("PodNet.Templates");
    static readonly string[] SdkFiles = ["Sdk.props", "Sdk.targets"];
    internal sealed record Package(string Id, string? PinFile = null);
    internal sealed record Pin(Package Package, NuGetVersion Version)
    {
        public string Text => Version.ToNormalizedString();
        public string File => $"{Package.Id}.{Text}.nupkg";
    }

    internal sealed record ReleaseTag(NuGetVersion Version)
    {
        public string VersionText => Version.ToNormalizedString();
        public string Text => $"v{VersionText}";
        public static ReleaseTag? Parse(string text) => text.StartsWith('v') && ParseVersion(text[1..]) is { } version ? new(version) : null;
    }

    internal sealed record Plan(ReleaseTag Tag, string Commit, Pin[] Pins)
    {
        public bool Ships(Pin pin) => pin.Text == Tag.VersionText;
        public IEnumerable<Pin> Packages => Pins.Where(Ships).Append(new(Templates, Tag.Version));
    }

    sealed record Archive(string Tag, string Commit, InventoryEntry[] Assets);
    sealed record InventoryEntry(string File, string Id, string Version, string Hash);
    internal sealed record Asset(Pin Pin, string Hash);

    internal static void Stage(ReleaseTag tag, string stage)
    {
        Require(Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") is null or "1",
            "Do not repack on a rerun. Use the original verified archive for manual recovery.");
        var plan = FromGit(tag);
        Require(Git("status", "--porcelain", "--untracked-files=all").Length == 0, "Pack from a clean checkout of the release tag.");
        Require(!Directory.Exists(stage) || !Directory.EnumerateFileSystemEntries(stage).Any(), "Stage directory must be empty.");
        Directory.CreateDirectory(stage);
        var inventory = plan.Packages.Select(pin =>
        {
            var id = pin.Package.Id;
            Console.WriteLine(CheckedRun("dotnet", ["pack", $"src/{id}/{id}.csproj", "-c", "Release", "-o", stage,
                $"-p:Version={pin.Text}", $"-p:RepositoryCommit={plan.Commit}", "-p:RepositoryType=git", "-p:ContinuousIntegrationBuild=true"]));
            using var stream = File.OpenRead(Path.Combine(stage, pin.File));
            return new InventoryEntry(pin.File, id, pin.Text, Hash(stream));
        }).ToArray();
        File.WriteAllText(Path.Combine(stage, Manifest), JsonSerializer.Serialize(new Archive(tag.Text, plan.Commit, inventory)));
        VerifyStage(plan, stage);
        if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is not { Length: > 0 } output) return;
        Require(!stage.Contains('\r') && !stage.Contains('\n'), "Cannot write a multiline stage path to GITHUB_OUTPUT.");
        var sdk = plan.Pins.Single(pin => pin.Package == Sdk);
        File.AppendAllText(output, $"sdk_pin={sdk.Text}\nsdk_feed={(plan.Ships(sdk) ? stage : "")}\ntemplate_package={Path.Combine(stage, inventory[^1].File)}\n");
    }

    internal static async Task Publish(ReleaseTag tag, string stage)
    {
        var plan = FromGit(tag);
        var assets = await CheckArchive(plan, stage);
        var key = Environment.GetEnvironmentVariable("NUGET_API_KEY");
        Require(!string.IsNullOrWhiteSpace(key), "Publish requires an authorized NUGET_API_KEY.");
        await Deliver(assets, asset => EnsurePublic(stage, asset, key), ResolvePublic);
        Require(VerifyStage(plan, stage).SequenceEqual(assets), "The archive changed during publication. Use the original archive to recover.");
        var exit = Run("gh", ["release", "create", tag.Text, "--repo", Repo, "--verify-tag", "--title", tag.Text,
            "--notes", string.Join("\n", assets.Select(asset => $"- {asset.Pin.Package.Id} {asset.Pin.Text}")),
            ..(tag.Version.IsPrerelease ? new[] { "--prerelease" } : []),
            ..assets.Select(asset => Path.Combine(stage, asset.Pin.File)), Path.Combine(stage, Manifest)]).ExitStatus.ExitCode;
        Require(exit == 0, $"GitHub release creation failed (exit {exit}). If it exists, inspect its assets; otherwise recover using the original archive.");
    }

    internal static async Task<Asset[]> CheckArchive(Plan plan, string stage)
    {
        var assets = VerifyStage(plan, stage);
        foreach (var asset in assets) await VerifyPublicVersion(asset.Pin);
        foreach (var pin in plan.Pins.Where(pin => !plan.Ships(pin))) await ResolvePublic(pin);
        return assets;
    }

    static async Task EnsurePublic(string stage, Asset asset, string key)
    {
        var label = $"{asset.Pin.Package.Id}/{asset.Pin.Text}";
        var published = await Download(asset.Pin);
        if (published is null)
        {
            Console.WriteLine($"Pushing {label}.");
            using var file = OpenChecked(stage, asset);
            var exit = Run("dotnet", ["nuget", "push", file.Name, "--source", PublicFeed, "--api-key", key, "--no-symbols"]).ExitStatus.ExitCode;
            Require(exit == 0, $"Push failed for {label} (exit {exit}). Use the original archive to recover.");
            // A successful push can take time to propagate to the public feed.
            for (var attempt = 0; attempt < 30 && published is null; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(10));
                published = await Download(asset.Pin);
            }
            Require(published is not null, $"{label} not yet visible. Resume with the original archive.");
        }
        using var local = OpenChecked(stage, asset);
        using var remote = new MemoryStream(published);
        Require(SamePayload(local, remote), $"Public {label} differs from the original archive. Stop; do not repack.");
        Console.WriteLine($"Verified public {label}.");
    }

    static NuGetVersion? ParseVersion(string text) => NuGetVersion.TryParseStrict(text, out var version)
        && !version.HasMetadata && (version.Major, version.Minor, version.Patch) != (0, 0, 0)
        && version.ToNormalizedString() == text ? version : null;

    static Pin ReadPin(JsonDocument doc, Package package)
    {
        var version = (package == Sdk
            ? Property(Property(doc.RootElement, "msbuild-sdks"), Sdk.Id)
            : Property(Property(Property(doc.RootElement, "tools"), Drift.Id.ToLowerInvariant()), "version")).GetString();
        return new(package, ParseVersion(version ?? "") ?? throw new InvalidOperationException($"Invalid exact version pin for {package.Id}."));

        static JsonElement Property(JsonElement value, string key)
        {
            var matches = value.EnumerateObject().Where(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
            Require(matches is [var match] && match.Name == key, $"Expected exactly one manifest key '{key}' with that casing.");
            return matches[0].Value;
        }
    }

    static Plan MakePlan(ReleaseTag tag, string commit, Pin[] pins, IEnumerable<string> otherTags)
    {
        foreach (var pin in pins)
        {
            var comparison = pin.Version.CompareTo(tag.Version);
            Require(comparison <= 0, $"Template pins {pin.Package.Id}/{pin.Text}, newer than release {tag.Text}.");
            Require(comparison != 0 || pin.Text == tag.VersionText, $"The tag and {pin.Package.Id} pin use different casing for the same NuGet version.");
        }
        foreach (var other in otherTags)
            if (other != tag.Text && ReleaseTag.Parse(other) is { } previous)
                Require(tag.Version.CompareTo(previous.Version) > 0, $"{tag.Text} must advance beyond release tag {other}.");
        return new(tag, commit, pins);
    }

    internal static Plan FromGit(ReleaseTag tag)
    {
        Require(Git("rev-parse", "--show-prefix").Length == 0, "Run from the repository root.");
        Require(Git("rev-parse", "--is-shallow-repository") == "false", "Fetch full history and all repository tags.");
        var commit = Git("rev-parse", "--verify", $"refs/tags/{tag.Text}^{{commit}}");
        Require(Git("rev-parse", "--verify", "HEAD") == commit, "HEAD must be the tagged commit.");
        Require(Run("git", ["merge-base", "--is-ancestor", commit, "refs/remotes/origin/main"]).ExitStatus.ExitCode == 0,
            "The tagged commit must be on origin/main. Fetch main and tags before verifying or recovering a release.");
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            Require(Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") == Repo
                && Environment.GetEnvironmentVariable("GITHUB_REF") == "refs/tags/" + tag.Text
                && Environment.GetEnvironmentVariable("GITHUB_SHA") == commit, "GitHub event does not match the checked-out tag and commit.");

        return MakePlan(tag, commit, [GitPin(Sdk), GitPin(Drift)],
            Git("tag", "--list", "v*").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

        Pin GitPin(Package package)
        {
            using var json = JsonDocument.Parse(Git("show", $"{commit}:src/{Templates.Id}/{package.PinFile}"));
            return ReadPin(json, package);
        }
    }

    static Asset[] VerifyStage(Plan plan, string stage)
    {
        using var manifest = File.OpenRead(Path.Combine(stage, Manifest));
        var archive = JsonSerializer.Deserialize<Archive>(manifest, new JsonSerializerOptions { AllowDuplicateProperties = false });
        Require(archive?.Tag == plan.Tag.Text && archive.Commit == plan.Commit, "Archive tag or commit differs from the plan.");
        var packages = plan.Packages.ToArray();
        Require(archive.Assets?.Length == packages.Length, "Unexpected or duplicate staged package IDs.");
        Require(Directory.EnumerateFileSystemEntries(stage).Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .SequenceEqual(packages.Select(pin => pin.File).Append(Manifest).Order(StringComparer.Ordinal)), "Staged files do not match the inventory.");
        return packages.Select(pin =>
        {
            var matches = archive.Assets.Where(entry => entry?.Id == pin.Package.Id).ToArray();
            Require(matches.Length == 1, "Unexpected or duplicate staged package IDs.");
            var entry = matches[0];
            Require(entry.Version == pin.Text && entry.File == pin.File, "Staged filename or version differs from the plan.");
            var asset = new Asset(pin, entry.Hash);
            using var stream = OpenChecked(stage, asset);
            VerifyPackage(plan, pin, stream);
            return asset;
        }).ToArray();
    }

    static FileStream OpenChecked(string stage, Asset asset)
    {
        var stream = File.OpenRead(Path.Combine(stage, asset.Pin.File));
        try
        {
            Require(string.Equals(Hash(stream), asset.Hash, StringComparison.OrdinalIgnoreCase), $"Hash mismatch: {asset.Pin.File}.");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));

    static void VerifyPackage(Plan plan, Pin package, Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var spec = ZipEntries(zip, allowSignature: false).Single(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        using var specStream = OpenMetadata(spec);
        using var reader = XmlReader.Create(specStream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1024 * 1024 });
        var root = XDocument.Load(reader).Root!;
        var ns = root.Name.Namespace;
        Require(root.Name == ns + "package", "Invalid nuspec root.");
        var metadata = root.Elements(ns + "metadata").Single();
        Require(metadata.Elements(ns + "id").Single().Value == package.Package.Id
            && metadata.Elements(ns + "version").Single().Value == package.Text
            && (string?)metadata.Elements(ns + "repository").Single().Attribute("commit") == plan.Commit,
            $"Nuspec ID, version or repository commit mismatch in {package.File}.");
        if (package.Package == Templates)
            foreach (var pin in plan.Pins)
            {
                var path = "content/" + pin.Package.PinFile;
                using var metadataStream = OpenMetadata(zip.GetEntry(path) ?? throw new InvalidOperationException($"Missing packed {path}."));
                using var json = JsonDocument.Parse(metadataStream);
                Require(ReadPin(json, pin.Package).Text == pin.Text, $"Packed {pin.Package.Id} pin differs from the tagged source.");
            }
        else if (package.Package == Sdk)
            Require(SdkFiles.All(name => zip.GetEntry("Sdk/" + name) is not null), "Staged SDK is missing Sdk.props or Sdk.targets.");
        else Require(zip.Entries.Any(e => e.FullName.StartsWith("tools/", StringComparison.Ordinal)
            && e.Name == "DotnetToolSettings.xml"), "Staged drift tool is missing DotnetToolSettings.xml.");
    }

    static Stream OpenMetadata(ZipArchiveEntry entry)
    {
        Require(entry.Length <= 1024 * 1024, $"Oversized package metadata: {entry.FullName}.");
        return entry.Open();
    }

    static async Task Deliver(Asset[] assets, Func<Asset, Task> ensurePublic, Func<Pin, Task> resolve)
    {
        var prerequisites = assets.Where(asset => asset.Pin.Package != Templates).ToArray();
        foreach (var asset in prerequisites) await ensurePublic(asset);
        foreach (var asset in prerequisites) await resolve(asset.Pin);
        await ensurePublic(assets.Single(asset => asset.Pin.Package == Templates));
    }

    static Task<byte[]?> Download(Pin pin) => ReadPublic($"{pin.Package.Id}/{pin.Text}/{pin.File}".ToLowerInvariant());

    static async Task<byte[]?> ReadPublic(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{NuGet}/v3-flatcontainer/{path}");
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await Http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync();
    }

    static async Task VerifyPublicVersion(Pin pin)
    {
        if (await ReadPublic($"{pin.Package.Id.ToLowerInvariant()}/index.json") is not { } content) return;
        using var index = JsonDocument.Parse(content);
        foreach (var entry in index.RootElement.GetProperty("versions").EnumerateArray())
        {
            var published = entry.GetString()!;
            if (published.Equals(pin.Text, StringComparison.OrdinalIgnoreCase)) continue;
            var previous = ParseVersion(published) ?? throw new InvalidOperationException($"Cannot compare published {pin.Package.Id}/{published}.");
            Require(pin.Version.CompareTo(previous) > 0, $"{pin.Package.Id}/{pin.Text} must advance beyond public version {published}.");
        }
    }

    // A repository-signed nupkg has different ZIP bytes. Compare every uncompressed entry,
    // permitting only NuGet.org's added signature, not changes to the nuspec or payload.
    static bool SamePayload(Stream staged, Stream published)
    {
        var a = Payload(staged, allowSignature: false);
        var b = Payload(published, allowSignature: true);
        return a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var hash) && hash == pair.Value);

        static Dictionary<string, string> Payload(Stream stream, bool allowSignature)
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            return ZipEntries(zip, allowSignature).ToDictionary(entry => entry.FullName, entry =>
            {
                using var content = entry.Open();
                return Hash(content);
            }, StringComparer.Ordinal);
        }
    }

    static IEnumerable<ZipArchiveEntry> ZipEntries(ZipArchive zip, bool allowSignature)
    {
        Require(zip.Entries.Select(entry => entry.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == zip.Entries.Count,
            "Unexpected duplicate ZIP entries.");
        var signature = zip.Entries.SingleOrDefault(entry => entry.FullName.Equals(".signature.p7s", StringComparison.OrdinalIgnoreCase));
        Require(signature is null || (allowSignature && signature.FullName == ".signature.p7s"), "Unexpected ZIP signature entry.");
        return zip.Entries.Where(entry => entry != signature);
    }

    static async Task ResolvePublic(Pin pin)
    {
        var id = pin.Package.Id;
        var published = await Download(pin) ?? throw new InvalidOperationException($"Pinned {id}/{pin.Text} is not available on NuGet.org.");
        var scratch = Directory.CreateTempSubdirectory("podnet-release-probe-");
        try
        {
            var cache = Path.Combine(scratch.FullName, "packages");
            var config = Path.Combine(scratch.FullName, "NuGet.Config");
            File.WriteAllText(config, $"<configuration><packageSources><clear /><add key=\"nuget.org\" value=\"{PublicFeed}\" /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>");
            var env = new Dictionary<string, string?>
            {
                ["DOTNET_CLI_HOME"] = Path.Combine(scratch.FullName, "home"),
                ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
                ["DOTNET_NOLOGO"] = "true",
                ["MSBUILDDISABLENODEREUSE"] = "1",
                ["NUGET_PACKAGES"] = cache,
                ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(scratch.FullName, "http-cache"),
                ["NUGET_FALLBACK_PACKAGES"] = null,
                ["MSBuildSDKsPath"] = null,
                ["MSBuildEnableWorkloadResolver"] = "false",
            };
            File.WriteAllText(Path.Combine(scratch.FullName, "global.json"), JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["sdk"] = new { version = CheckedRun("dotnet", ["--version"]), rollForward = "disable" },
                ["msbuild-sdks"] = pin.Package == Sdk ? new Dictionary<string, string> { [id] = pin.Text } : new(),
            }));
            if (pin.Package == Drift)
                CheckedRun("dotnet", ["tool", "install", id, "--version", $"[{pin.Text}]", "--configfile", config,
                    "--tool-path", Path.Combine(scratch.FullName, "tools")], scratch.FullName, env);
            else
            {
                File.WriteAllText(Path.Combine(scratch.FullName, "Probe.proj"),
                    new XElement("Project", SdkFiles.Select(name => new XElement("Import", new XAttribute("Project", name), new XAttribute("Sdk", id)))).ToString());
                CheckedRun("dotnet", ["msbuild", "Probe.proj", "-nologo", "-preprocess:expanded.xml"], scratch.FullName, env);
                var home = Path.Combine(cache, id.ToLowerInvariant(), pin.Text.ToLowerInvariant());
                Require(File.ReadAllBytes(Path.Combine(home, pin.File.ToLowerInvariant())).AsSpan().SequenceEqual(published),
                    "Freshly resolved SDK did not match the public nupkg.");
                var imports = File.ReadLines(Path.Combine(scratch.FullName, "expanded.xml")).Select(line => line.Trim()).ToHashSet(StringComparer.Ordinal);
                Require(SdkFiles.All(name => imports.Contains(Path.Combine(home, "Sdk", name))), "MSBuild did not import the exact SDK from the fresh package cache.");
            }
            Console.WriteLine($"Fresh resolution verified for public {id}/{pin.Text}.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    static string Git(params string[] args) => CheckedRun("git", args);

    static string CheckedRun(string exe, string[] args, string? cwd = null, Dictionary<string, string?>? env = null)
    {
        var result = Run(exe, args, cwd, env);
        Require(result.ExitStatus.ExitCode == 0, $"{exe} {args[0]} failed (exit {result.ExitStatus.ExitCode}): {result.StandardError.Trim()}\n{result.StandardOutput.Trim()}");
        return result.StandardOutput.Trim();
    }

    static ProcessTextOutput Run(string exe, string[] args, string? cwd = null, Dictionary<string, string?>? env = null)
    {
        var info = new ProcessStartInfo(exe, args) { WorkingDirectory = cwd ?? "", RedirectStandardOutput = true, RedirectStandardError = true };
        if (env is not null) foreach (var (name, value) in env) info.Environment[name] = value;
        // The login key is passed only to dotnet nuget push, never inherited by the SDK probe.
        info.Environment.Remove("NUGET_API_KEY");
        if (exe != "gh")
            foreach (var name in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN" }) info.Environment.Remove(name);
        if (exe == "dotnet") info.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        return Process.RunAndCaptureText(info);
    }

    static void Require([DoesNotReturnIf(false)] bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    internal static async Task SelfTest()
    {
        var tag = ReleaseTag.Parse("v1.3.0-preview.10")!;
        const string commit = "test-commit";
        var equal = MakePlan(tag, commit, [new(Sdk, tag.Version), new(Drift, tag.Version)], ["v1.2.2", "v1.3.0-preview.2"]);
        var older = ParseVersion("1.3.0-preview.2")!;
        var templatesOnly = MakePlan(tag, commit, [new(Sdk, older), new(Drift, older)], []);
        foreach (var (plan, expected) in new (Plan, Package[])[] { (equal, [Sdk, Drift, Templates]), (templatesOnly, [Templates]),
            (MakePlan(tag, commit, [equal.Pins[0], templatesOnly.Pins[1]], []), [Sdk, Templates]),
            (MakePlan(tag, commit, [templatesOnly.Pins[0], equal.Pins[1]], []), [Drift, Templates]) })
            Require(plan.Packages.Select(pin => pin.Package).SequenceEqual(expected), "Incorrect package plan.");
        foreach (var package in new[] { Sdk, Drift })
            Reject(() => MakePlan(tag, commit, [new(package, ParseVersion("1.3.0")!)], []), "newer than release");
        Reject(() => MakePlan(tag, commit, equal.Pins, ["v1.3.0"]), "must advance");
        foreach (var invalid in new[] { "v0.1.0-preview.02", "v0.1.0+build", "v0.1", "v0.1.0.0", "v00.1.0", "v0.0.0-preview.1", "V0.1.0", "v0.1.0 " })
            Require(ReleaseTag.Parse(invalid) is null, $"Accepted invalid tag '{invalid}'.");
        Reject(() => MakePlan(ReleaseTag.Parse("v1.3.0-PREVIEW.10")!, commit, equal.Pins, []), "different casing");

        var assets = equal.Packages.Select(pin => new Asset(pin, "hash")).ToArray();
        var templatePin = assets[^1].Pin;
        using var template = Fixture(equal);
        VerifyPackage(equal, templatePin, template);
        foreach (var (bad, error) in new[] { (templatesOnly, "Packed PodNet.Sdk pin"), (equal with { Commit = "wrong" }, "repository commit mismatch"),
            (equal with { Pins = [equal.Pins[0], templatesOnly.Pins[1]] }, "Packed PodNet.Templates.Drift pin") })
            Reject(() => { using var wrong = Fixture(bad); VerifyPackage(equal, templatePin, wrong); }, error);
        using var signed = Fixture(equal, signed: true);
        using var different = Fixture(templatesOnly, signed: true);
        Require(SamePayload(template, signed) && !SamePayload(template, different), "Public payload comparison failed.");

        var scratch = Directory.CreateTempSubdirectory("podnet-release-self-test-");
        try
        {
            using var content = Fixture(templatesOnly);
            var bytes = content.ToArray();
            var path = Path.Combine(scratch.FullName, templatePin.File);
            File.WriteAllBytes(path, bytes);
            var original = new InventoryEntry(templatePin.File, Templates.Id, templatePin.Text, Convert.ToHexString(SHA256.HashData(bytes)));
            var inventory = new Archive(tag.Text, commit, [original]);
            void WriteManifest(Archive archive) => File.WriteAllText(Path.Combine(scratch.FullName, Manifest), JsonSerializer.Serialize(archive));
            Asset[] VerifyFixture() => VerifyStage(templatesOnly, scratch.FullName);
            foreach (var (bad, error) in new[]
            {
                (inventory with { Commit = "wrong" }, "Archive tag or commit"),
                (inventory with { Assets = [original, original] }, "duplicate staged package IDs"),
                (inventory with { Assets = [original with { File = "../" + original.File }] }, "Staged filename"),
            }) { WriteManifest(bad); Reject(() => VerifyFixture(), error); }
            WriteManifest(inventory);
            Require(VerifyFixture().Single() == new Asset(templatePin, original.Hash), "Staged archive failed verification.");
            File.WriteAllBytes(path, [.. bytes, 0]);
            Reject(() => VerifyFixture(), "Hash mismatch");
            File.WriteAllBytes(path, bytes);
            File.WriteAllBytes(Path.Combine(scratch.FullName, "unexpected.nupkg"), []);
            Reject(() => VerifyFixture(), "do not match the inventory");
        }
        finally { scratch.Delete(recursive: true); }

        List<string> calls = [];
        Task Log(string call) { calls.Add(call); return Task.CompletedTask; }
        Task Ensure(Asset asset) => Log(asset.Pin.Package.Id);
        try { await Deliver(assets, Ensure, _ => throw new InvalidOperationException("simulated probe failure")); }
        catch (InvalidOperationException ex) when (ex.Message == "simulated probe failure") { }
        Require(calls.SequenceEqual([Sdk.Id, Drift.Id]), "Templates must not ship if a prerequisite probe fails.");
        calls.Clear();
        await Deliver(assets, Ensure, pin => Log("resolve " + pin.Package.Id));
        Require(calls.SequenceEqual([Sdk.Id, Drift.Id, "resolve " + Sdk.Id, "resolve " + Drift.Id, Templates.Id]), "Publication order failed.");
        Console.WriteLine("Self-test passed: independent pins, forward-only tags, archive integrity and prerequisites-first publication.");

        static MemoryStream Fixture(Plan plan, bool signed = false)
        {
            var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write("PodNet.Templates.nuspec", $"<package><metadata><id>{Templates.Id}</id><version>{plan.Tag.VersionText}</version><repository commit=\"{plan.Commit}\" /></metadata></package>");
                Write("content/" + Sdk.PinFile, $$"""{"msbuild-sdks":{"PodNet.Sdk":"{{plan.Pins[0].Text}}"} }""");
                Write("content/" + Drift.PinFile, $$"""{"tools":{"podnet.templates.drift":{"version":"{{plan.Pins[1].Text}}"} } }""");
                if (signed) Write(".signature.p7s", "signature fixture");

                void Write(string path, string content) { using var writer = new StreamWriter(zip.CreateEntry(path).Open()); writer.Write(content); }
            }
            return buffer;
        }

        static void Reject(Action action, string expected)
        {
            try { action(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal)) { return; }
            throw new Exception($"Expected failure: {expected}.");
        }
    }
}