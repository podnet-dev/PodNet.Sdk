#:property TargetFramework=net11.0
#:property PublishAot=false
#:property PublishTrimmed=false
#:package NuGet.Versioning@8.0.0
// From the repository root: dotnet run --file tools/Release.cs -- <command> ...
using System.Diagnostics;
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
    const string Sdk = "PodNet.Sdk", Templates = "PodNet.Templates";
    const string TemplateDirectory = "src/PodNet.Templates/";
    const string TemplateProject = TemplateDirectory + "PodNet.Templates.csproj";
    const string TemplateRoot = "content/GitHub-NuGet-Repo/PodNet.ProjectTemplate/global.json";
    const string SourcePin = TemplateDirectory + TemplateRoot;
    const string LegacyTemplateDirectory = "templates/src/Templates/";
    const string LegacyTemplateProject = LegacyTemplateDirectory + "PodNet.Templates.csproj";
    const string LegacySourcePin = LegacyTemplateDirectory + TemplateRoot;
    const string PackedPin = "content/" + TemplateRoot;
    const string PublicFeed = "https://api.nuget.org/v3/index.json";
    const string Manifest = "manifest.json";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 64 * 1024 * 1024 };
    record Plan(string Tag, NuGetVersion Version, NuGetVersion Pin, string Commit, bool ShipsSdk)
    {
        public string VersionText => Version.ToNormalizedString();
        public string PinText => Pin.ToNormalizedString();
        public string Target => ShipsSdk ? "PodNet.Sdk.Release.slnx" : TemplateProject;
        public string[] Ids => ShipsSdk ? [Sdk, Templates] : [Templates];
    }

    // This is pod-nugetizer's existing archive inventory, not a separate release record.
    record Asset(string File, string Id, string Version, string Hash);

    public static async Task<int> MainAsync(string[] args)
    {
        try
        {
            if (args is ["self-test"]) { await SelfTest(); return 0; }
            if (args is not ["plan", _] && args is not ["verify" or "publish", _, _])
                throw new InvalidOperationException("Usage: plan <tag> | verify <tag> <stage> | publish <tag> <original-stage> | self-test");
            var plan = FromGit(args[1]);
            var outputs = $"version={plan.VersionText}\nsdk_pin={plan.PinText}\npack_target={plan.Target}\nships_sdk={plan.ShipsSdk.ToString().ToLowerInvariant()}\ncommit={plan.Commit}\n";
            Console.Write(outputs);
            if (args[0] == "plan")
            {
                if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
                    File.AppendAllText(output, outputs);
                return 0;
            }

            var stage = Path.GetFullPath(args[2]);
            var assets = VerifyStage(plan, stage);
            foreach (var asset in assets) await VerifyPublicVersion(asset);
            if (args[0] == "verify")
            {
                if (!plan.ShipsSdk) await ResolvePublicSdk(plan.Pin, expected: null);
                Console.WriteLine("Verified staged assets.");
                return 0;
            }

            Require(Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") == "podnet-dev/PodNet.Sdk"
                && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "Publish requires the PodNet.Sdk Actions workflow.");
            var key = Environment.GetEnvironmentVariable("NUGET_API_KEY");
            Require(!string.IsNullOrWhiteSpace(key), "Publish requires NUGET_API_KEY from the owner-approved login.");
            await Deliver(plan, assets, EnsurePublic, asset => ResolvePublicSdk(plan.Pin, asset is null ? null : CheckedPath(stage, asset)));
            Console.WriteLine("Verified all release packages on NuGet.org.");
            CreateRelease(plan, assets, stage);
            return 0;

            async Task EnsurePublic(Asset asset)
            {
                var path = CheckedPath(stage, asset);
                var published = await Download(asset.Id, asset.Version);
                if (published is null)
                {
                    Console.WriteLine($"Pushing {asset.Id}/{asset.Version}.");
                    // Do not skip duplicates: a raced push must be verified on resume.
                    var result = Run("dotnet", ["nuget", "push", path, "--source", PublicFeed, "--api-key", key!, "--no-symbols"], hideOutput: true);
                    Require(result.Exit == 0, $"Push failed for {asset.Id}/{asset.Version} (exit {result.Exit}). Resume with the original archive.");
                    for (var attempt = 0; attempt < 12 && published is null; attempt++)
                    {
                        if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(10));
                        published = await Download(asset.Id, asset.Version);
                    }
                    Require(published is not null, $"{asset.Id}/{asset.Version} not yet visible. Resume with the original archive.");
                }
                using var local = File.OpenRead(CheckedPath(stage, asset));
                using var remote = new MemoryStream(published!);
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

    static void CreateRelease(Plan plan, Asset[] assets, string stage)
    {
        var repo = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY");
        Require(repo == "podnet-dev/PodNet.Sdk" && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
            "GitHub release requires the PodNet.Sdk Actions workflow.");
        var existing = Run("gh", ["release", "list", "--repo", repo!, "--limit", "100", "--json", "tagName,isDraft"]);
        Require(existing.Exit == 0, "Unable to inspect GitHub releases.");
        using var releases = JsonDocument.Parse(existing.Output);
        var release = releases.RootElement.EnumerateArray().SingleOrDefault(r => r.GetProperty("tagName").GetString() == plan.Tag);
        if (release.ValueKind == JsonValueKind.Undefined)
        {
            List<string> create = ["release", "create", plan.Tag, "--repo", repo!, "--verify-tag", "--draft", "--title", plan.Tag,
                "--notes", string.Join("\n", plan.Ids.Select(id => $"- {id} {plan.VersionText}"))];
            if (plan.Version.IsPrerelease) create.Add("--prerelease");
            CheckedRun("gh", [..create]);
        }
        else Require(release.GetProperty("isDraft").GetBoolean(), "GitHub release already exists and is public; no assets were changed.");
        CheckedRun("gh", ["release", "upload", plan.Tag, "--repo", repo!, "--clobber",
            ..assets.Select(asset => CheckedPath(stage, asset)), Path.Combine(stage, Manifest)]);
        CheckedRun("gh", ["release", "edit", plan.Tag, "--repo", repo!, "--draft=false"]);
    }

    static NuGetVersion? Parse(string text) => NuGetVersion.TryParseStrict(text, out var version)
        && !version.HasMetadata && (version.Major, version.Minor, version.Patch) != (0, 0, 0)
        && version.ToNormalizedString() == text ? version : null;

    static NuGetVersion TagVersion(string tag) => (tag.StartsWith('v') ? Parse(tag[1..]) : null)
        ?? throw new InvalidOperationException("Use a canonical vMAJOR.MINOR.PATCH[-prerelease] tag (no build metadata), compatible with pod-nugetizer.");

    static NuGetVersion ReadPin(Stream json)
    {
        using var doc = JsonDocument.Parse(json);
        var sdk = doc.RootElement.EnumerateObject().Single(p => p.NameEquals("msbuild-sdks"));
        var pin = sdk.Value.EnumerateObject().Single(p => p.Name.Equals(Sdk, StringComparison.OrdinalIgnoreCase));
        Require(pin.Name == Sdk, $"Expected the canonical {Sdk} SDK ID.");
        return Parse(pin.Value.GetString() ?? "") ?? throw new InvalidOperationException($"Invalid {Sdk} pin in template global.json.");
    }

    static Plan MakePlan(string tag, NuGetVersion pin, string commit, IEnumerable<Plan> otherTags)
    {
        var version = TagVersion(tag);
        var comparison = pin.CompareTo(version);
        Require(comparison <= 0, $"Template pins {pin.ToNormalizedString()}, newer than release {version.ToNormalizedString()}.");
        var shipsSdk = pin.ToNormalizedString() == version.ToNormalizedString();
        Require(comparison != 0 || shipsSdk,
            "The tag and SDK pin use different casing for the same NuGet version.");
        foreach (var other in otherTags)
        {
            // Every selective tag ships Templates; equal-pin tags also occupy the SDK version.
            Require(version.CompareTo(other.Version) > 0,
                $"{tag} must advance beyond selective release tag {other.Tag}.");
            Require(pin.CompareTo(other.Pin) >= 0, $"Template SDK pin would move backwards from {other.PinText}.");
        }
        return new(tag, version, pin, commit, shipsSdk);
    }

    static Plan FromGit(string tag)
    {
        TagVersion(tag);
        Require(Git("rev-parse", "--show-prefix").Length == 0, "Run from the repository root.");
        Require(Git("rev-parse", "--is-shallow-repository") == "false", "Fetch full history and all repository tags.");
        var commit = Git("rev-parse", $"refs/tags/{tag}^{{commit}}");
        Require(Git("rev-parse", "HEAD") == commit, "HEAD must be the tagged commit.");
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            Require(Environment.GetEnvironmentVariable("GITHUB_REF") == "refs/tags/" + tag
                && Environment.GetEnvironmentVariable("GITHUB_SHA") == commit, "GitHub event does not match the checked-out tag and commit.");

        var existing = new List<Plan>();
        foreach (var other in Git("tag", "--list", "v*").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (other == tag || Parse(other[1..]) is null) continue;
            // Pre-monorepo tags only shipped the legacy package; they don't occupy these package IDs.
            var pinPath = FindPinPath(other);
            if (pinPath is not null) existing.Add(MakePlan(other, GitPin(other, pinPath), "", []));
        }
        return MakePlan(tag, GitPin(tag, FindPinPath(tag) ?? throw new InvalidOperationException($"No template SDK pin at {tag}.")), commit, existing);
    }

    static string? FindPinPath(string tag)
    {
        var paths = Git("ls-tree", "-r", "--name-only", $"refs/tags/{tag}^{{tree}}", "--",
            TemplateProject, SourcePin, LegacyTemplateProject, LegacySourcePin).Split('\n');
        // Recognize a selective release even if its pin is missing; GitPin must then fail, not skip it.
        if (paths.Contains(TemplateProject) || paths.Contains(SourcePin)) return SourcePin;
        if (paths.Contains(LegacyTemplateProject) || paths.Contains(LegacySourcePin)) return LegacySourcePin;
        return null;
    }

    static NuGetVersion GitPin(string tag, string path)
    {
        using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Git("show", $"refs/tags/{tag}:{path}")));
        return ReadPin(json);
    }

    static Asset[] VerifyStage(Plan plan, string stage)
    {
        var assets = JsonSerializer.Deserialize<Asset[]>(File.ReadAllText(Path.Combine(stage, Manifest)))
            ?? throw new InvalidOperationException("Missing staging inventory.");
        Require(assets.Length == plan.Ids.Length && assets.Select(a => a.Id).Order().SequenceEqual(plan.Ids.Order()), "Unexpected or duplicate staged package IDs; symbols and legacy packages are not supported.");
        var packages = Directory.EnumerateFiles(stage).Select(Path.GetFileName)
            .Where(name => name!.EndsWith("nupkg", StringComparison.OrdinalIgnoreCase));
        Require(packages.Order().SequenceEqual(assets.Select(a => a.File).Order()), "Staged package files do not match the inventory.");
        foreach (var asset in assets)
        {
            Require(asset.Version == plan.VersionText && asset.File == $"{asset.Id}.{asset.Version}.nupkg", "Staged filename or version differs from the plan.");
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
            var entry = zip.Entries.Single(e => e.FullName.Equals(PackedPin, StringComparison.OrdinalIgnoreCase));
            Require(entry.FullName == PackedPin, "Unexpected casing of packed template global.json.");
            using var pin = OpenMetadata(entry);
            Require(ReadPin(pin).ToNormalizedString() == plan.PinText, "Packed template SDK pin differs from the tagged source.");
        }
        else
        {
            Require(zip.GetEntry("Sdk/Sdk.props") is not null && zip.GetEntry("Sdk/Sdk.targets") is not null,
                "Staged SDK is missing Sdk.props or Sdk.targets.");
        }
    }

    static Stream OpenMetadata(ZipArchiveEntry entry)
    {
        Require(entry.Length <= 1024 * 1024, $"Oversized package metadata: {entry.FullName}.");
        return entry.Open();
    }

    static async Task Deliver(Plan plan, Asset[] assets, Func<Asset, Task> ensurePublic, Func<Asset?, Task> resolveSdk)
    {
        var sdk = plan.ShipsSdk ? assets.Single(a => a.Id == Sdk) : null;
        if (sdk is not null) await ensurePublic(sdk);
        await resolveSdk(sdk);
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
                // Include exact name/casing alongside the digest; reject case-insensitive duplicates.
                entries.Add(entry.FullName, entry.FullName + "\n" + Convert.ToHexString(SHA256.HashData(content)));
            }
            return entries;
        }
    }

    static async Task ResolvePublicSdk(NuGetVersion pin, string? expected)
    {
        var pinText = pin.ToNormalizedString();
        var published = await Download(Sdk, pinText)
            ?? throw new InvalidOperationException($"Pinned {Sdk}/{pinText} is not available on NuGet.org.");
        if (expected is not null)
        {
            using var local = File.OpenRead(expected);
            using var remote = new MemoryStream(published);
            Require(SamePayload(local, remote), "Public SDK differs from staged SDK.");
        }

        var cli = CheckedRun("dotnet", ["--version"]);
        var scratch = Directory.CreateTempSubdirectory("podnet-release-sdk-");
        try
        {
            var cache = Path.Combine(scratch.FullName, "packages");
            File.WriteAllText(Path.Combine(scratch.FullName, "NuGet.Config"), $"""
                <configuration>
                  <packageSources><clear /><add key="nuget.org" value="{PublicFeed}" /></packageSources>
                  <fallbackPackageFolders><clear /></fallbackPackageFolders>
                </configuration>
                """);
            File.WriteAllText(Path.Combine(scratch.FullName, "global.json"), JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["sdk"] = new { version = cli, rollForward = "disable" },
                ["msbuild-sdks"] = new Dictionary<string, string> { [Sdk] = pinText },
            }));
            File.WriteAllText(Path.Combine(scratch.FullName, "Probe.proj"), $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="{Sdk}" />
                  <Import Project="Sdk.targets" Sdk="{Sdk}" />
                </Project>
                """);
            CheckedRun("dotnet", ["msbuild", "Probe.proj", "-nologo", "-preprocess:expanded.xml"], scratch.FullName, new()
            {
                ["NUGET_PACKAGES"] = cache,
                ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(scratch.FullName, "http-cache"),
                ["NUGET_FALLBACK_PACKAGES"] = null,
                ["MSBuildSDKsPath"] = null,
                ["MSBuildEnableWorkloadResolver"] = "false",
            });
            var id = Sdk.ToLowerInvariant();
            var version = pinText.ToLowerInvariant();
            var home = Path.Combine(cache, id, version);
            var installed = File.ReadAllBytes(Path.Combine(home, $"{id}.{version}.nupkg"));
            Require(installed.AsSpan().SequenceEqual(published), "Freshly resolved SDK did not match the public nupkg.");
            var imports = File.ReadAllLines(Path.Combine(scratch.FullName, "expanded.xml")).Select(line => line.Trim());
            Require(new[] { "Sdk.props", "Sdk.targets" }.All(name => imports.Contains(Path.Combine(home, "Sdk", name), StringComparer.Ordinal)),
                "MSBuild did not import the exact SDK from the fresh package cache.");
            Console.WriteLine($"Fresh MSBuild resolution verified for public {Sdk}/{pinText}.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    static string Git(params string[] args) => CheckedRun("git", args);

    static string CheckedRun(string exe, string[] args, string? cwd = null, Dictionary<string, string?>? env = null)
    {
        var result = Run(exe, args, cwd, env);
        Require(result.Exit == 0, $"{exe} {args[0]} failed: {result.Error.Trim()}\n{result.Output.Trim()}");
        return result.Output.Trim();
    }

    static (int Exit, string Output, string Error) Run(string exe, string[] args, string? cwd = null, Dictionary<string, string?>? env = null, bool hideOutput = false)
    {
        var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (cwd is not null) info.WorkingDirectory = cwd;
        // The login key is passed only to dotnet nuget push, never inherited by the SDK probe.
        info.Environment.Remove("NUGET_API_KEY");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        if (env is not null) foreach (var (name, value) in env) info.Environment[name] = value;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {exe}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, hideOutput ? "" : output.GetAwaiter().GetResult(), hideOutput ? "" : error.GetAwaiter().GetResult());
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static async Task SelfTest()
    {
        var pin = TagVersion("v0.1.0-preview.2");
        var equal = MakePlan("v0.1.0-preview.2", pin, "test-commit", []);
        var older = MakePlan("v0.1.0-preview.10", pin, "test-commit", [equal]);
        Require(equal.ShipsSdk && equal.Target == "PodNet.Sdk.Release.slnx" && equal.Ids.SequenceEqual([Sdk, Templates]), "Equal plan failed.");
        Require(!older.ShipsSdk && older.Target == TemplateProject && older.Ids.SequenceEqual([Templates]), "Older plan failed.");
        Require(TagVersion("v0.1.0").CompareTo(older.Version) > 0, "Stable version should follow its prereleases.");
        Reject(() => MakePlan("v0.1.0-preview.1", pin, "", []), "newer than release");
        Reject(() => MakePlan(equal.Tag, pin, "", [older]), "must advance");
        Reject(() => MakePlan("v0.1.1", TagVersion("v0.1.0-preview.1"), "", [equal]), "pin would move backwards");
        foreach (var invalid in new[] { "v0.1.0-preview.02", "v0.1.0+build", "v0.1", "v0.1.0.0", "v00.1.0", "v0.0.0-preview.1", "V0.1.0", "v0.1.0 " })
            Reject(() => TagVersion(invalid), "canonical");
        Reject(() => MakePlan("v0.1.0-PREVIEW.2", pin, "", []), "different casing");
        Reject(() => MakePlan("v0.1.0-PREVIEW.2", TagVersion("v0.1.0-PREVIEW.2"), "", [equal]), "must advance");

        var assets = equal.Ids.Select(id => new Asset(id + ".nupkg", id, equal.VersionText, "hash")).ToArray();
        using var template = Fixture(equal.PinText, equal.Commit);
        VerifyPackage(equal, assets[1], template);
        Reject(() => { using var wrong = Fixture("0.1.0-preview.1", equal.Commit); VerifyPackage(equal, assets[1], wrong); }, "Packed template SDK pin");
        Reject(() => { using var wrong = Fixture(equal.PinText, "wrong"); VerifyPackage(equal, assets[1], wrong); }, "repository commit mismatch");
        using var signed = Fixture(equal.PinText, equal.Commit, signed: true);
        using var different = Fixture(equal.PinText, "wrong", signed: true);
        Require(SamePayload(template, signed) && !SamePayload(template, different), "Published payload comparison failed.");

        var scratch = Directory.CreateTempSubdirectory("podnet-release-self-test-");
        try
        {
            var templatesOnly = MakePlan(equal.Tag, TagVersion("v0.1.0-preview.1"), equal.Commit, []);
            using var content = Fixture(templatesOnly.PinText, templatesOnly.Commit);
            var bytes = content.ToArray();
            var file = $"{Templates}.{equal.VersionText}.nupkg";
            var path = Path.Combine(scratch.FullName, file);
            File.WriteAllBytes(path, bytes);
            var original = new Asset(file, Templates, equal.VersionText, Convert.ToHexString(SHA256.HashData(bytes)));
            File.WriteAllText(Path.Combine(scratch.FullName, Manifest), JsonSerializer.Serialize(new[] { original }));
            Require(VerifyStage(templatesOnly, scratch.FullName).Single() == original, "Staged archive failed verification.");
            File.WriteAllBytes(path, [.. bytes, 0]);
            Reject(() => VerifyStage(templatesOnly, scratch.FullName), "Hash mismatch");
            File.WriteAllBytes(path, bytes);
            File.WriteAllBytes(Path.Combine(scratch.FullName, "PodNet.NuGet.Core.nupkg"), []);
            Reject(() => VerifyStage(templatesOnly, scratch.FullName), "do not match the inventory");
        }
        finally { scratch.Delete(recursive: true); }

        var calls = new List<string>();
        var packages = new Dictionary<string, Asset>();
        var failTemplateOnce = true;
        Task FakeEnsure(Asset asset)
        {
            calls.Add(asset.Id);
            if (packages.TryGetValue(asset.Id, out var prior)) Require(prior == asset, "Resumed with different bytes.");
            else if (asset.Id == Templates && failTemplateOnce)
            {
                failTemplateOnce = false;
                throw new InvalidOperationException("simulated push failure");
            }
            else packages.Add(asset.Id, asset);
            return Task.CompletedTask;
        }
        Task FakeResolve(Asset? asset)
        {
            calls.Add(asset is null ? "public only" : "resolve SDK");
            Require(packages.ContainsKey(Sdk), "Resolved before SDK was public.");
            return Task.CompletedTask;
        }

        try { await Deliver(equal, assets, FakeEnsure, FakeResolve); throw new Exception("Expected interruption."); }
        catch (InvalidOperationException ex) when (ex.Message == "simulated push failure") { }
        Require(packages.Count == 1 && packages.ContainsKey(Sdk), "SDK should remain the only public package after interruption.");
        calls.Add("resume");
        await Deliver(equal, assets, FakeEnsure, FakeResolve);
        Require(packages.Count == 2 && calls.SequenceEqual([Sdk, "resolve SDK", Templates, "resume", Sdk, "resolve SDK", Templates]), "Resume order failed.");
        calls.Clear();
        packages.Remove(Templates);
        var olderTemplate = new Asset($"{Templates}.{older.VersionText}.nupkg", Templates, older.VersionText, "older-hash");
        await Deliver(older, [olderTemplate], FakeEnsure, FakeResolve);
        Require(calls.SequenceEqual(["public only", Templates]), "Templates-only order failed.");
        Console.WriteLine("Dry run passed: equal, older, newer, forward-only, packed metadata, and partial failure/resume (no network or credentials).");

        static MemoryStream Fixture(string pin, string commit, bool signed = false)
        {
            var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write("PodNet.Templates.nuspec", $"<package><metadata><id>{Templates}</id><version>0.1.0-preview.2</version><repository commit=\"{commit}\" /></metadata></package>");
                Write(PackedPin, """{"msbuild-sdks":{"PodNet.Sdk":""" + JsonSerializer.Serialize(pin) + "}}");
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