#:property TargetFramework=net11.0
#:property PublishAot=false
#:property PublishTrimmed=false
#:package NuGet.Versioning@8.0.0
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using NuGet.Versioning;

return await Release.MainAsync(args);

static class Release
{
    const string Sdk = "PodNet.Sdk", Drift = "PodNet.Templates.Drift", Templates = "PodNet.Templates";
    const string Repo = "podnet-dev/PodNet.Sdk";
    const string TemplateRoot = "content/GitHub-NuGet-Repo/PodNet.ProjectTemplate/";
    const string SdkPinFile = TemplateRoot + "global.json", ToolPinFile = TemplateRoot + ".config/dotnet-tools.json";
    const string PublicFeed = "https://api.nuget.org/v3/index.json";
    const string Manifest = "manifest.json";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 64 * 1024 * 1024 };
    record Pin(string Id, NuGetVersion Version)
    {
        public string Text => Version.ToNormalizedString();
    }

    record Plan(string Tag, NuGetVersion Version, string Commit, Pin[] Pins)
    {
        public string VersionText => Version.ToNormalizedString();
        public bool Ships(Pin pin) => pin.Text == VersionText;
        public IEnumerable<string> Ids => Pins.Where(Ships).Select(pin => pin.Id).Append(Templates);
    }

    record Archive(string Tag, string Commit, Asset[] Assets);
    record Asset(string File, string Id, string Version, string Hash);

    public static async Task<int> MainAsync(string[] args)
    {
        try
        {
            if (args is ["self-test"]) { await SelfTest(); return 0; }
            Require(args is ["stage" or "verify" or "publish", _, _],
                "Usage: stage|verify|publish <tag> <archive-directory> | self-test");
            if (args[0] == "stage")
                Require(Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") is null or "1",
                    "Do not repack on a rerun. Use the original verified archive for manual recovery.");
            var plan = FromGit(args[1]);
            var stage = Path.GetFullPath(args[2]);
            if (args[0] == "stage")
            {
                Stage(plan, stage);
                var sdk = plan.Pins.Single(pin => pin.Id == Sdk);
                if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
                    File.AppendAllText(output, $"sdk_pin={sdk.Text}\nsdk_feed={(plan.Ships(sdk) ? stage : "")}\ntemplate_package={Path.Combine(stage, PackageFile(Templates, plan.VersionText))}\n");
                return 0;
            }

            var assets = VerifyStage(plan, stage);
            foreach (var asset in assets) await VerifyPublicVersion(asset);
            foreach (var pin in plan.Pins.Where(pin => !plan.Ships(pin))) await ResolvePublic(pin);
            if (args[0] == "verify") return 0;

            var key = Environment.GetEnvironmentVariable("NUGET_API_KEY");
            Require(!string.IsNullOrWhiteSpace(key), "Publish requires an authorized NUGET_API_KEY.");
            await Deliver(plan, assets, EnsurePublic, ResolvePublic);
            CheckedRun("gh", ["release", "create", plan.Tag, "--repo", Repo, "--verify-tag", "--title", plan.Tag,
                "--notes", string.Join("\n", plan.Ids.Select(id => $"- {id} {plan.VersionText}")),
                ..(plan.Version.IsPrerelease ? new[] { "--prerelease" } : []),
                ..assets.Select(asset => CheckedPath(stage, asset)), Path.Combine(stage, Manifest)]);
            return 0;

            async Task EnsurePublic(Asset asset)
            {
                var path = CheckedPath(stage, asset);
                var published = await Download(asset.Id, asset.Version);
                if (published is null)
                {
                    Console.WriteLine($"Pushing {asset.Id}/{asset.Version}.");
                    var result = Run("dotnet", ["nuget", "push", path, "--source", PublicFeed, "--api-key", key, "--no-symbols"]);
                    Require(result.ExitStatus.ExitCode == 0, $"Push failed for {asset.Id}/{asset.Version} (exit {result.ExitStatus.ExitCode}). Use the original archive to recover.");
                    // A successful push can take time to propagate to the public feed.
                    for (var attempt = 0; attempt < 30 && published is null; attempt++)
                    {
                        if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(10));
                        published = await Download(asset.Id, asset.Version);
                    }
                    Require(published is not null, $"{asset.Id}/{asset.Version} not yet visible. Resume with the original archive.");
                }
                using var local = File.OpenRead(CheckedPath(stage, asset));
                using var remote = new MemoryStream(published);
                Require(SamePayload(local, remote), $"Public {asset.Id}/{asset.Version} differs from the original archive. Stop; do not repack.");
                Console.WriteLine($"Verified public {asset.Id}/{asset.Version}.");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Release: {ex.Message}");
            return 1;
        }
    }

    static string PackageFile(string id, string version) => $"{id}.{version}.nupkg";

    static void Stage(Plan plan, string stage)
    {
        Require(Git("status", "--porcelain", "--untracked-files=all").Length == 0, "Pack from a clean checkout of the release tag.");
        Require(!Directory.Exists(stage) || !Directory.EnumerateFileSystemEntries(stage).Any(), "Stage directory must be empty.");
        Directory.CreateDirectory(stage);
        List<Asset> assets = [];
        foreach (var id in plan.Ids)
        {
            Console.WriteLine(CheckedRun("dotnet", ["pack", $"src/{id}/{id}.csproj", "-c", "Release", "-o", stage,
                $"-p:Version={plan.VersionText}", $"-p:RepositoryCommit={plan.Commit}", "-p:RepositoryType=git", "-p:ContinuousIntegrationBuild=true"]));
            var file = PackageFile(id, plan.VersionText);
            using var stream = File.OpenRead(Path.Combine(stage, file));
            assets.Add(new(file, id, plan.VersionText, Convert.ToHexString(SHA256.HashData(stream))));
        }
        File.WriteAllText(Path.Combine(stage, Manifest), JsonSerializer.Serialize(new Archive(plan.Tag, plan.Commit, [.. assets])));
        VerifyStage(plan, stage);
    }

    static NuGetVersion? Parse(string text) => NuGetVersion.TryParseStrict(text, out var version)
        && !version.HasMetadata && (version.Major, version.Minor, version.Patch) != (0, 0, 0)
        && version.ToNormalizedString() == text ? version : null;

    static NuGetVersion TagVersion(string tag) => (tag.StartsWith('v') ? Parse(tag[1..]) : null)
        ?? throw new InvalidOperationException("Use a canonical vMAJOR.MINOR.PATCH[-prerelease] tag (no build metadata).");

    static Pin ReadPin(Stream json, string id)
    {
        using var doc = JsonDocument.Parse(json);
        var key = id == Sdk ? Sdk : Drift.ToLowerInvariant();
        var entries = Property(doc.RootElement, id == Sdk ? "msbuild-sdks" : "tools");
        var entry = Property(entries, key);
        var version = (id == Sdk ? entry : Property(entry, "version")).GetString();
        return new(id, Parse(version ?? "") ?? throw new InvalidOperationException($"Invalid exact version pin for {id}."));

        static JsonElement Property(JsonElement value, string key)
        {
            var matches = value.EnumerateObject().Where(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
            Require(matches is [var match] && match.Name == key, $"Expected exactly one manifest key '{key}' with that casing.");
            return matches[0].Value;
        }
    }

    static Plan MakePlan(string tag, string commit, Pin[] pins, IEnumerable<string> otherTags)
    {
        var version = TagVersion(tag);
        foreach (var pin in pins)
        {
            var comparison = pin.Version.CompareTo(version);
            Require(comparison <= 0, $"Template pins {pin.Id}/{pin.Text}, newer than release {tag}.");
            Require(comparison != 0 || pin.Text == version.ToNormalizedString(), $"The tag and {pin.Id} pin use different casing for the same NuGet version.");
        }
        foreach (var other in otherTags)
            if (other != tag && Parse(other[1..]) is { } previous)
                Require(version.CompareTo(previous) > 0, $"{tag} must advance beyond release tag {other}.");
        return new(tag, version, commit, pins);
    }

    static Plan FromGit(string tag)
    {
        TagVersion(tag);
        Require(Git("rev-parse", "--show-prefix").Length == 0, "Run from the repository root.");
        Require(Git("rev-parse", "--is-shallow-repository") == "false", "Fetch full history and all repository tags.");
        var commit = Git("rev-parse", $"refs/tags/{tag}^{{commit}}");
        Require(Git("rev-parse", "HEAD") == commit, "HEAD must be the tagged commit.");
        Require(Run("git", ["merge-base", "--is-ancestor", commit, "refs/remotes/origin/main"]).ExitStatus.ExitCode == 0,
            "The tagged commit must be on origin/main. Fetch main and tags before verifying or recovering a release.");
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            Require(Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") == Repo
                && Environment.GetEnvironmentVariable("GITHUB_REF") == "refs/tags/" + tag
                && Environment.GetEnvironmentVariable("GITHUB_SHA") == commit, "GitHub event does not match the checked-out tag and commit.");

        return MakePlan(tag, commit, [GitPin(Sdk, SdkPinFile), GitPin(Drift, ToolPinFile)],
            Git("tag", "--list", "v*").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

        Pin GitPin(string id, string path)
        {
            using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Git("show", $"{commit}:src/{Templates}/{path}")));
            return ReadPin(json, id);
        }
    }

    static Asset[] VerifyStage(Plan plan, string stage)
    {
        var archive = JsonSerializer.Deserialize<Archive>(File.ReadAllText(Path.Combine(stage, Manifest)));
        Require(archive is not null && archive.Tag == plan.Tag && archive.Commit == plan.Commit, "Archive tag or commit differs from the plan.");
        var assets = archive.Assets;
        Require(assets.Select(a => a.Id).Order().SequenceEqual(plan.Ids.Order()), "Unexpected or duplicate staged package IDs.");
        Require(Directory.EnumerateFileSystemEntries(stage).Select(Path.GetFileName).Order()
            .SequenceEqual(assets.Select(a => a.File).Append(Manifest).Order()), "Staged files do not match the inventory.");
        foreach (var asset in assets)
        {
            Require(asset.Version == plan.VersionText && asset.File == PackageFile(asset.Id, asset.Version), "Staged filename or version differs from the plan.");
            using var stream = File.OpenRead(CheckedPath(stage, asset));
            VerifyPackage(plan, asset, stream);
        }
        return assets;
    }

    static string CheckedPath(string stage, Asset asset)
    {
        var path = Path.Combine(stage, asset.File);
        using var file = File.OpenRead(path);
        Require(string.Equals(Convert.ToHexString(SHA256.HashData(file)), asset.Hash, StringComparison.OrdinalIgnoreCase), $"Hash mismatch: {asset.File}.");
        return path;
    }

    static void VerifyPackage(Plan plan, Asset asset, Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        Require(zip.Entries.Select(e => e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == zip.Entries.Count
            && !zip.Entries.Any(e => e.FullName.Equals(".signature.p7s", StringComparison.OrdinalIgnoreCase)),
            $"Staged {asset.File} has duplicate entries or a pre-existing signature.");
        var spec = zip.Entries.Single(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        using var specStream = OpenMetadata(spec);
        using var reader = XmlReader.Create(specStream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1024 * 1024 });
        var root = XDocument.Load(reader).Root!;
        var ns = root.Name.Namespace;
        Require(root.Name == ns + "package", "Invalid nuspec root.");
        var metadata = root.Elements(ns + "metadata").Single();
        Require(metadata.Elements(ns + "id").Single().Value == asset.Id
            && metadata.Elements(ns + "version").Single().Value == plan.VersionText
            && (string?)metadata.Elements(ns + "repository").Single().Attribute("commit") == plan.Commit,
            $"Nuspec ID, version or repository commit mismatch in {asset.File}.");
        if (asset.Id == Templates)
        {
            foreach (var pin in plan.Pins)
            {
                var path = "content/" + (pin.Id == Sdk ? SdkPinFile : ToolPinFile);
                using var json = OpenMetadata(zip.GetEntry(path) ?? throw new InvalidOperationException($"Missing packed {path}."));
                Require(ReadPin(json, pin.Id).Text == pin.Text, $"Packed {pin.Id} pin differs from the tagged source.");
            }
        }
        else if (asset.Id == Sdk)
        {
            Require(zip.GetEntry("Sdk/Sdk.props") is not null && zip.GetEntry("Sdk/Sdk.targets") is not null,
                "Staged SDK is missing Sdk.props or Sdk.targets.");
        }
        else Require(zip.Entries.Any(e => e.FullName.StartsWith("tools/", StringComparison.Ordinal)
            && e.Name == "DotnetToolSettings.xml"), "Staged drift tool is missing DotnetToolSettings.xml.");
    }

    static Stream OpenMetadata(ZipArchiveEntry entry)
    {
        Require(entry.Length <= 1024 * 1024, $"Oversized package metadata: {entry.FullName}.");
        return entry.Open();
    }

    static async Task Deliver(Plan plan, Asset[] assets, Func<Asset, Task> ensurePublic, Func<Pin, Task> resolve)
    {
        foreach (var pin in plan.Pins.Where(plan.Ships)) await ensurePublic(assets.Single(asset => asset.Id == pin.Id));
        foreach (var pin in plan.Pins.Where(plan.Ships)) await resolve(pin);
        await ensurePublic(assets.Single(a => a.Id == Templates));
    }

    static async Task<byte[]?> Download(string id, string version)
    {
        var i = id.ToLowerInvariant();
        var v = version.ToLowerInvariant();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.nuget.org/v3-flatcontainer/{i}/{v}/{i}.{v}.nupkg");
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await Http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync();
    }

    static async Task VerifyPublicVersion(Asset asset)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.nuget.org/v3-flatcontainer/{asset.Id.ToLowerInvariant()}/index.json");
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await Http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        response.EnsureSuccessStatusCode();
        using var index = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        var version = Parse(asset.Version)!;
        foreach (var entry in index.RootElement.GetProperty("versions").EnumerateArray())
        {
            var published = entry.GetString()!;
            if (published.Equals(asset.Version, StringComparison.OrdinalIgnoreCase)) continue;
            var previous = Parse(published) ?? throw new InvalidOperationException($"Cannot compare published {asset.Id}/{published}.");
            Require(version.CompareTo(previous) > 0, $"{asset.Id}/{asset.Version} must advance beyond public version {published}.");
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
            var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var signature = false;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.Equals(".signature.p7s", StringComparison.OrdinalIgnoreCase))
                {
                    Require(allowSignature && !signature && entry.FullName == ".signature.p7s", "Unexpected ZIP signature entry.");
                    signature = true;
                    continue;
                }
                using var content = entry.Open();
                entries.Add(entry.FullName, entry.FullName + "\n" + Convert.ToHexString(SHA256.HashData(content)));
            }
            return entries;
        }
    }

    static async Task ResolvePublic(Pin pin)
    {
        var published = await Download(pin.Id, pin.Text)
            ?? throw new InvalidOperationException($"Pinned {pin.Id}/{pin.Text} is not available on NuGet.org.");
        var scratch = Directory.CreateTempSubdirectory("podnet-release-probe-");
        try
        {
            var cache = Path.Combine(scratch.FullName, "packages");
            var config = Path.Combine(scratch.FullName, "NuGet.Config");
            File.WriteAllText(config, $"""
                <configuration>
                  <packageSources><clear /><add key="nuget.org" value="{PublicFeed}" /></packageSources>
                  <fallbackPackageFolders><clear /></fallbackPackageFolders>
                </configuration>
                """);
            Dictionary<string, string?> env = new()
            {
                ["DOTNET_CLI_HOME"] = Path.Combine(scratch.FullName, "home"),
                ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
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
                ["msbuild-sdks"] = new Dictionary<string, string> { [Sdk] = pin.Text },
            }));
            if (pin.Id == Drift)
            {
                CheckedRun("dotnet", ["tool", "install", Drift, "--version", $"[{pin.Text}]", "--configfile", config,
                    "--tool-path", Path.Combine(scratch.FullName, "tools")], scratch.FullName, env);
                Console.WriteLine($"Fresh tool installation verified for public {Drift}/{pin.Text}.");
                return;
            }
            File.WriteAllText(Path.Combine(scratch.FullName, "Probe.proj"), $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="{Sdk}" />
                  <Import Project="Sdk.targets" Sdk="{Sdk}" />
                </Project>
                """);
            CheckedRun("dotnet", ["msbuild", "Probe.proj", "-nologo", "-preprocess:expanded.xml"], scratch.FullName, env);
            var id = Sdk.ToLowerInvariant();
            var version = pin.Text.ToLowerInvariant();
            var home = Path.Combine(cache, id, version);
            var installed = File.ReadAllBytes(Path.Combine(home, $"{id}.{version}.nupkg"));
            Require(installed.AsSpan().SequenceEqual(published), "Freshly resolved SDK did not match the public nupkg.");
            var imports = File.ReadAllLines(Path.Combine(scratch.FullName, "expanded.xml")).Select(line => line.Trim());
            Require(new[] { "Sdk.props", "Sdk.targets" }.All(name => imports.Contains(Path.Combine(home, "Sdk", name), StringComparer.Ordinal)),
                "MSBuild did not import the exact SDK from the fresh package cache.");
            Console.WriteLine($"Fresh MSBuild resolution verified for public {Sdk}/{pin.Text}.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    static string Git(params string[] args) => CheckedRun("git", args);

    static string CheckedRun(string exe, string[] args, string? cwd = null, Dictionary<string, string?>? env = null)
    {
        var result = Run(exe, args, cwd, env);
        Require(result.ExitStatus.ExitCode == 0, $"{exe} {args[0]} failed: {result.StandardError.Trim()}\n{result.StandardOutput.Trim()}");
        return result.StandardOutput.Trim();
    }

    static ProcessTextOutput Run(string exe, string[] args, string? cwd = null, Dictionary<string, string?>? env = null)
    {
        var info = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (cwd is not null) info.WorkingDirectory = cwd;
        // The login key is passed only to dotnet nuget push, never inherited by the SDK probe.
        info.Environment.Remove("NUGET_API_KEY");
        if (exe != "gh") info.Environment.Remove("GH_TOKEN");
        if (env is not null) foreach (var (name, value) in env) info.Environment[name] = value;
        return Process.RunAndCaptureText(info);
    }

    static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static async Task SelfTest()
    {
        Require(Git("rev-parse", "--is-inside-work-tree") == "true", "Run self-test in a Git checkout.");
        const string tag = "v1.3.0-preview.10";
        const string commit = "test-commit";
        var equal = MakePlan(tag, commit, [new(Sdk, TagVersion(tag)), new(Drift, TagVersion(tag))], ["v1.2.2", "v1.3.0-preview.2"]);
        var older = TagVersion("v1.3.0-preview.2");
        Pin Old(string id) => new(id, older);
        var templatesOnly = MakePlan(tag, commit, [Old(Sdk), Old(Drift)], []);
        Require(equal.Ids.SequenceEqual([Sdk, Drift, Templates]) && templatesOnly.Ids.SequenceEqual([Templates]), "Equal or older plan failed.");
        Require(MakePlan(tag, commit, [equal.Pins[0], Old(Drift)], []).Ids.SequenceEqual([Sdk, Templates]), "SDK-only prerequisite plan failed.");
        Require(MakePlan(tag, commit, [Old(Sdk), equal.Pins[1]], []).Ids.SequenceEqual([Drift, Templates]), "Drift-only prerequisite plan failed.");
        foreach (var id in new[] { Sdk, Drift })
            Reject(() => MakePlan(tag, commit, [new(id, TagVersion("v1.3.0"))], []), "newer than release");
        Reject(() => MakePlan(tag, commit, equal.Pins, ["v1.3.0"]), "must advance");
        foreach (var invalid in new[] { "v0.1.0-preview.02", "v0.1.0+build", "v0.1", "v0.1.0.0", "v00.1.0", "v0.0.0-preview.1", "V0.1.0", "v0.1.0 " })
            Reject(() => TagVersion(invalid), "canonical");
        Reject(() => MakePlan("v1.3.0-PREVIEW.10", commit, equal.Pins, []), "different casing");

        var assets = equal.Ids.Select(id => new Asset(PackageFile(id, equal.VersionText), id, equal.VersionText, "hash")).ToArray();
        using var template = Fixture(equal);
        VerifyPackage(equal, assets[^1], template);
        Reject(() => { using var wrong = Fixture(equal with { Pins = [equal.Pins[0], Old(Drift)] }); VerifyPackage(equal, assets[^1], wrong); }, "Packed PodNet.Templates.Drift pin");
        Reject(() => { using var wrong = Fixture(equal with { Commit = "wrong" }); VerifyPackage(equal, assets[^1], wrong); }, "repository commit mismatch");
        using var signed = Fixture(equal, signed: true);
        using var different = Fixture(templatesOnly, signed: true);
        Require(SamePayload(template, signed) && !SamePayload(template, different), "Public payload comparison failed.");

        var scratch = Directory.CreateTempSubdirectory("podnet-release-self-test-");
        try
        {
            using var content = Fixture(templatesOnly);
            var bytes = content.ToArray();
            var file = $"{Templates}.{equal.VersionText}.nupkg";
            var path = Path.Combine(scratch.FullName, file);
            File.WriteAllBytes(path, bytes);
            var original = new Asset(file, Templates, equal.VersionText, Convert.ToHexString(SHA256.HashData(bytes)));
            var inventory = new Archive(tag, commit, [original]);
            var manifest = Path.Combine(scratch.FullName, Manifest);
            File.WriteAllText(manifest, JsonSerializer.Serialize(inventory with { Commit = "wrong" }));
            Reject(() => VerifyStage(templatesOnly, scratch.FullName), "Archive tag or commit");
            File.WriteAllText(manifest, JsonSerializer.Serialize(inventory));
            Require(VerifyStage(templatesOnly, scratch.FullName).Single() == original, "Staged archive failed verification.");
            File.WriteAllBytes(path, [.. bytes, 0]);
            Reject(() => VerifyStage(templatesOnly, scratch.FullName), "Hash mismatch");
            File.WriteAllBytes(path, bytes);
            File.WriteAllBytes(Path.Combine(scratch.FullName, "unexpected.nupkg"), []);
            Reject(() => VerifyStage(templatesOnly, scratch.FullName), "do not match the inventory");
        }
        finally { scratch.Delete(recursive: true); }

        var calls = new List<string>();
        Task Log(string call) { calls.Add(call); return Task.CompletedTask; }
        try { await Deliver(equal, assets, asset => Log(asset.Id), _ => throw new InvalidOperationException("simulated probe failure")); }
        catch (InvalidOperationException ex) when (ex.Message == "simulated probe failure") { }
        Require(calls.SequenceEqual([Sdk, Drift]), "Templates must not ship if a prerequisite probe fails.");
        calls.Clear();
        await Deliver(equal, assets, asset => Log(asset.Id), pin => Log("resolve " + pin.Id));
        Require(calls.SequenceEqual([Sdk, Drift, "resolve " + Sdk, "resolve " + Drift, Templates]), "Publication order failed.");
        Console.WriteLine("Self-test passed: independent pins, forward-only tags, archive integrity and prerequisites-first publication.");

        static MemoryStream Fixture(Plan plan, bool signed = false)
        {
            var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write("PodNet.Templates.nuspec", $"<package><metadata><id>{Templates}</id><version>{plan.VersionText}</version><repository commit=\"{plan.Commit}\" /></metadata></package>");
                Write("content/" + SdkPinFile, $$"""
                    {"msbuild-sdks":{"PodNet.Sdk":"{{plan.Pins[0].Text}}"} }
                    """);
                Write("content/" + ToolPinFile, $$"""
                    {"tools":{"podnet.templates.drift":{"version":"{{plan.Pins[1].Text}}"} } }
                    """);
                if (signed) Write(".signature.p7s", "signature fixture");

                void Write(string path, string content)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                    writer.Write(content);
                }
            }
            buffer.Position = 0;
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