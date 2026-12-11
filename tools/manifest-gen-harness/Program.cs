using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using FlaxAssetManager.Core.Models;
using FlaxAssetManager.Core.Services;
using FlaxAssetManager.Core.Utils;

namespace ManifestGenHarness
{
    /// <summary>
    /// Offline rules, then a live repository.
    /// <para>
    /// The offline half checks the decisions the generator makes from data it already holds - what a repo
    /// URL means, what a header says, which engine types have a manifest bucket, what an id may contain.
    /// The live half runs the same code against a repository the operator names, writes the manifest, and
    /// then hands it to <see cref="AssetSourceManager.ValidateManifest"/>, the plugin's own acceptance rule,
    /// and re-fetches a sample of the URLs it published to prove they serve the bytes the manifest claims.
    /// </para>
    /// </summary>
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main(string[] args)
        {
            var live = args.FirstOrDefault(a => !a.StartsWith("-"));
            var folder = GetOption(args, "--folder");
            var group = GetOption(args, "--group") ?? "folder";
            var outPath = GetOption(args, "--out");
            var limitOption = GetOption(args, "--limit");
            var sources = args.Contains("--sources");
            var skipLive = args.Contains("--no-live");

            Console.WriteLine("== engine-free rules ==");
            OfflineRepoRules();
            OfflineFormatRules();
            OfflineCatalogRules();
            OfflineNamingRules();
            OfflineSkipSummaryRules();
            OfflineManifestShapeRules(group);
            OfflinePerAssetRules();
            OfflineRealNamingRules();
            OfflineGeneratedManifestStoreRules();

            Console.WriteLine();
            Console.WriteLine($"offline: {_passed} passed, {_failed} failed");

            if (_failed > 0)
            {
                Console.WriteLine("FAILED before the live stage: the generator's own rules are broken.");
                return 1;
            }

            if (live == null || skipLive)
            {
                Console.WriteLine("no repository argument given, so the live scan was not run.");
                return 0;
            }

            return RunLiveAsync(live, folder, group, outPath, sources, args.Contains("--no-spot"), limitOption).GetAwaiter().GetResult();
        }

        // ---------------------------------------------------------------- live

        private static async Task<int> RunLiveAsync(string repoInput, string folder, string group, string outPath, bool sources, bool skipSpotCheck, string limitOption)
        {
            int passedBefore = _passed;
            int failedBefore = _failed;

            Console.WriteLine();
            Console.WriteLine($"== live scan: {repoInput} {(string.IsNullOrEmpty(folder) ? string.Empty : "folder " + folder)} ==");

            int? limit = null;
            if (!string.IsNullOrEmpty(limitOption) && int.TryParse(limitOption, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                limit = parsed;

            var request = new ManifestGeneratorService.Request
            {
                RepoInput = repoInput,
                Folder = folder ?? string.Empty,
                IncludeAssetSources = sources,
                Grouping = ParseGrouping(group),
                Version = "1.0.0",
                CatalogFileLimitOverride = limit ?? 0,
            };

            var lastLine = string.Empty;
            var progress = new Progress<(float Value, string Message)>(p =>
            {
                if (p.Message == lastLine || p.Value >= 0.999f)
                    return;
                lastLine = p.Message;
                Console.WriteLine($"  {p.Value,5:P0}  {p.Message}");
            });

            using (var service = new ManifestGeneratorService())
            using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30)))
            {
                ManifestGeneratorService.Catalog catalog;
                try
                {
                    catalog = await service.ScanAsync(request, progress, cts.Token);
                }
                catch (ManifestGeneratorService.GeneratorException e)
                {
                    Console.WriteLine($"  scan refused: {e.Message}");
                    return 2;
                }

                Console.WriteLine();
                Console.WriteLine($"  repo            {catalog.Repo.FullName} @ {catalog.CommitSha}");
                Console.WriteLine($"  blobs seen      {catalog.TotalBlobs:N0}  (outside the folder: {catalog.OutsideFolderCount:N0})");
                Console.WriteLine($"  cataloged      {catalog.Files.Count:N0}");
                Console.WriteLine($"  skipped         {catalog.Skipped.Count:N0}");
                Console.WriteLine($"  LFS content     {(catalog.HasLfsFiles ? "yes, some files are served from the LFS host" : "no LFS pointers met")}");
                Console.WriteLine($"  installs code   {catalog.InstallsCode}");
                Console.WriteLine("  by type         " + string.Join(", ",
                    catalog.TypeCounts.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}")));

                Check(catalog.Files.Count > 0, "the scan cataloged at least one file");
                Check(!string.IsNullOrEmpty(catalog.CommitSha) && catalog.CommitSha.Length >= 7, "the scan pinned a commit sha");
                Check(catalog.Files.Count + catalog.Skipped.Count >= catalog.TotalBlobs - catalog.OutsideFolderCount,
                    "every blob in scope is either cataloged or skipped with a reason");

                Console.WriteLine();
                Console.WriteLine("  skip reasons (grouped):");
                foreach (var g in catalog.Skipped.GroupBy(s => s.Reason).OrderByDescending(g => g.Count()).Take(12))
                    Console.WriteLine($"    {g.Count(),5:N0}  {g.Key}");

                var manifest = service.BuildManifest(catalog, request);
                var json = ManifestGeneratorService.Serialize(manifest);
                Console.WriteLine();
                Console.WriteLine($"  manifest        {manifest.Assets.Count} pack(s), {json.Length / 1024.0:0.#} KiB");
                foreach (var pack in manifest.Assets.OrderBy(p => p.Id))
                {
                    var kinds = string.Join("/", pack.Files.GroupBy(f => f.Type).OrderBy(g => g.Key).Select(g => $"{g.Key}x{g.Count()}"));
                    Console.WriteLine($"    {pack.Id,-34} {pack.Files.Count,4} {kinds}");
                }

                // The plugin's own acceptance rule, not a paraphrase of it.
                var validation = AssetSourceManager.ValidateManifest(manifest);
                Check(validation == null, $"the plugin's ValidateManifest accepts the generated manifest (got: {validation ?? "ok"})");

                // Round trip through the plugin's model, which is what a source's fetch actually does.
                var reloaded = Newtonsoft.Json.JsonConvert.DeserializeObject<AssetSourceManifest>(json);
                var revalidation = AssetSourceManager.ValidateManifest(reloaded);
                Check(revalidation == null, $"the manifest survives a JSON round trip and still validates (got: {revalidation ?? "ok"})");
                Check(reloaded?.Assets?.Sum(p => p.Files?.Count ?? 0) == catalog.Files.Count,
                    "every cataloged file is in the manifest exactly once");

                // A published URL must be the URL of the pinned commit, on a host that serves the bytes.
                var badUrl = manifest.Assets.SelectMany(p => p.Files)
                    .FirstOrDefault(f => !(f.Url.StartsWith(GitHubRepo.RawHost + "/", StringComparison.Ordinal) ||
                                           f.Url.StartsWith(GitHubRepo.MediaHost + "/", StringComparison.Ordinal)) ||
                                         !f.Url.Contains(catalog.CommitSha));
                Check(badUrl == null, $"every published URL is a commit-pinned GitHub download URL (first offender: {badUrl?.Url ?? "none"})");

                var badPath = manifest.Assets.SelectMany(p => p.Files)
                    .FirstOrDefault(f => Path.IsPathRooted(f.Path) || f.Path.Contains("..") || f.Path.StartsWith("/") ||
                                         string.IsNullOrEmpty(Path.GetExtension(f.Path)));
                Check(badPath == null, $"every manifest path is a relative file path (first offender: {badPath?.Path ?? "none"})");

                var duplicatePackIds = manifest.Assets.GroupBy(p => p.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
                Check(duplicatePackIds == null, $"pack ids are unique (duplicate: {duplicatePackIds?.Key ?? "none"})");

                var duplicateFilePaths = manifest.Assets
                    .SelectMany(p => (p.Files ?? new List<FileEntry>()).Select(f => new { p.Id, f.Path }))
                    .GroupBy(x => x.Id + "|" + x.Path, StringComparer.Ordinal)
                    .FirstOrDefault(g => g.Count() > 1);
                Check(duplicateFilePaths == null, $"no pack lists the same path twice (duplicate: {duplicateFilePaths?.Key ?? "none"})");

                if (!skipSpotCheck)
                    await SpotCheckUrlsAsync(manifest);

                if (!string.IsNullOrEmpty(outPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)) ?? Directory.GetCurrentDirectory());
                    File.WriteAllText(outPath, json);
                    Console.WriteLine();
                    Console.WriteLine($"  wrote           {Path.GetFullPath(outPath)}");
                }
            }

            Console.WriteLine();
            Console.WriteLine($"live: {_passed - passedBefore} passed, {_failed - failedBefore} failed");
            return _failed > failedBefore ? 1 : 0;
        }

        /// <summary>
        /// Re-downloads a sample of the published URLs. A manifest whose entries were each read from the
        /// bytes at that URL should need no proof at all - but "the generator wrote a URL" and "the URL
        /// serves the asset" are different claims, and the second is the one a user finds out about late.
        /// </summary>
        private static async Task SpotCheckUrlsAsync(AssetSourceManifest manifest)
        {
            var sample = manifest.Assets.SelectMany(p => p.Files)
                .GroupBy(f => f.Type)
                .SelectMany(g => g.Take(2))
                .Take(12)
                .ToList();
            Console.WriteLine();
            Console.WriteLine($"  spot-checking {sample.Count} published URL(s)...");

            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
            using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
            {
                // The harness probes for itself rather than calling the plugin's HttpStream, which is
                // internal to the plugin assembly. That is the right shape anyway: a check that reuses the
                // code under test proves nothing about the network, and this one only borrows the plugin's
                // byte-reading rules to judge what the probe brought back.
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "FlaxAssetManager-manifest-harness (probe of a generated manifest)");
                foreach (var file in sample)
                {
                    var (status, bytes) = await ProbeAsync(client, file.Url, cts.Token);
                    var length = bytes?.Length ?? 0;
                    var isFlax = string.Equals(Path.GetExtension(file.Path), ".flax", StringComparison.OrdinalIgnoreCase);
                    var pointer = FlaxAssetFormat.IsGitLfsPointer(bytes, length);
                    var magic = FlaxAssetFormat.HasMagic(bytes, length);
                    var ok = status >= 200 && status < 300 && length > 0 && !pointer && (!isFlax || magic);
                    Check(ok, $"{file.Type} {file.Path} downloads as its asset ({status}, {length} B, lfsPointer={pointer}, flaxHeader={magic})");
                    if (!ok)
                        Console.WriteLine($"      {file.Url}");
                }
            }
        }

        /// <summary>A 1-byte-range GET: the smallest request that proves an object exists at a URL.</summary>
        private static async Task<(int Status, byte[] Bytes)> ProbeAsync(HttpClient client, string url, CancellationToken ct)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, FlaxAssetFormat.RecommendedPrefixBytes - 1);
                    using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        if (!response.IsSuccessStatusCode)
                            return ((int)response.StatusCode, null);
                        using (var stream = await response.Content.ReadAsStreamAsync())
                        using (var buffer = new MemoryStream())
                        {
                            await stream.CopyToAsync(buffer, 8192, ct);
                            return ((int)response.StatusCode, buffer.ToArray());
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"      probe failed for {url}: {e.GetType().Name} {e.Message}");
                return (0, null);
            }
        }

        private static ManifestGeneratorService.PackGrouping ParseGrouping(string group)
        {
            switch ((group ?? string.Empty).ToLowerInvariant())
            {
                case "type": return ManifestGeneratorService.PackGrouping.PerFileType;
                case "single": return ManifestGeneratorService.PackGrouping.SinglePack;
                case "asset":
                case "each": return ManifestGeneratorService.PackGrouping.PerAsset;
                default: return ManifestGeneratorService.PackGrouping.PerTopLevelFolder;
            }
        }

        // ------------------------------------------------------------- offline

        private static void OfflineRepoRules()
        {
            Console.WriteLine("-- GitHubRepo");

            Check(GitHubRepo.TryParse("octocat/Hello-World", out var a, out _) && a.Owner == "octocat" && a.Repo == "Hello-World" && a.RequestedRef == null,
                "owner/repo parses");
            Check(GitHubRepo.TryParse("https://github.com/octocat/Hello-World", out a, out _) && a.FullName == "octocat/Hello-World",
                "a full https URL parses");
            Check(GitHubRepo.TryParse("https://github.com/octocat/Hello-World.git", out a, out _) && a.Repo == "Hello-World",
                "the .git suffix is dropped");
            Check(GitHubRepo.TryParse("git@github.com:octocat/Hello-World.git", out a, out _) && a.FullName == "octocat/Hello-World",
                "the ssh Clone form parses");
            Check(GitHubRepo.TryParse("https://github.com/octocat/Hello-World/tree/dev/Content", out a, out _) &&
                  a.Repo == "Hello-World" && a.RequestedRef == "dev",
                "a /tree/<ref>/<path> URL yields the repo and the ref");
            Check(GitHubRepo.TryParse("github.com/octocat/Hello-World/", out a, out _) && a.Repo == "Hello-World",
                "a scheme-less host and a trailing slash parse");

            Check(!GitHubRepo.TryParse("", out _, out var e1) && e1 != null, "empty input is refused");
            Check(!GitHubRepo.TryParse("just-a-name", out _, out var e2) && e2 != null, "a name with no owner is refused");
            Check(!GitHubRepo.TryParse("https://gitlab.com/octocat/Hello-World", out _, out var e3) && e3 != null,
                "a host that is not github.com is refused rather than guessed at");
            Check(!GitHubRepo.TryParse("https://github.com/octocat/..", out _, out _), "a '..' repo name is refused");
            Check(!GitHubRepo.TryParse("https://github.com/octocat/.git", out _, out _), "a '.git' repo name is refused");
            Check(!GitHubRepo.TryParse("https://github.com/octocat/Hello-World/tree/-b;rm", out _, out _),
                "a ref that is not a legal git ref is refused");
            Check(!GitHubRepo.TryParse("https://github.com/octo cat/Hello-World", out _, out _), "a space in a name is refused");

            var repo = new GitHubRepo("octocat", "Hello-World");
            var url = repo.RawUrl("0123456789abcdef", "Content/My Pack/Tex 1.png");
            Check(url == "https://raw.githubusercontent.com/octocat/Hello-World/0123456789abcdef/Content/My%20Pack/Tex%201.png",
                "a raw URL escapes spaces per segment and keeps the folder separators (got " + url + ")");
            Check(repo.MediaUrl("abc", "Content/a.flax") == "https://media.githubusercontent.com/media/octocat/Hello-World/abc/Content/a.flax",
                "the LFS media URL mirrors the raw URL's layout");
            Check(repo.ApiTreeUrl("abc").Contains("recursive=1"), "the tree request is recursive");
            Check(repo.HtmlFileUrl("abc", "").EndsWith("/tree/abc", StringComparison.Ordinal), "an empty path yields the repo page for the ref");

            // A path is remote data: nothing typed into a folder box may add a segment to a URL.
            var injected = repo.RawUrl("abc", "../../evil/x.flax");
            Check(!injected.Contains("/../") && !injected.Contains("%2F%2E%2E"), "a traversal path cannot escape the repo in a URL (got " + injected + ")");
            Check(repo.RawUrl("abc", "a/b#c?.flax") == "https://raw.githubusercontent.com/octocat/Hello-World/abc/a/b%23c%3F.flax",
                "query and fragment characters in a file name are escaped, not passed through");
            Check(!GitHubRepo.IsValidSegment("..") && !GitHubRepo.IsValidSegment(".git") && !GitHubRepo.IsValidSegment("a\\b") &&
                  GitHubRepo.IsValidSegment("My.Repo-2_x"), "segment validation takes GitHub's character set");
        }

        private static void OfflineFormatRules()
        {
            Console.WriteLine("-- FlaxAssetFormat");

            var header = BuildHeader(9, "FlaxEngine.Material");
            Check(FlaxAssetFormat.HasMagic(header, header.Length), "the CFWF magic is recognised");
            Check(FlaxAssetFormat.TryReadAssetTypeName(header, header.Length, out var name, out var version, out _),
                "a version 9 header names its asset type");
            Check(name == "FlaxEngine.Material" && version == 9, $"the name read is the name written (got {name} v{version})");

            // The name starts at byte 44, so a prefix has to reach 44 + the name's own bytes to carry it.
            // 128 is what the generator asks for; this is the smallest read that still identifies a file.
            var shortRead = new byte[84];
            Array.Copy(header, shortRead, shortRead.Length);
            Check(FlaxAssetFormat.TryReadAssetTypeName(shortRead, shortRead.Length, out var shortName, out _, out _),
                $"84 bytes are enough to read a 19-character type name (got '{shortName}')");
            var halfName = new byte[60];
            Array.Copy(header, halfName, halfName.Length);
            Check(!FlaxAssetFormat.TryReadAssetTypeName(halfName, halfName.Length, out _, out _, out var halfReason),
                $"a prefix that stops inside the name is refused with a reason (got '{halfReason}')");
            var tooShort = new byte[30];
            Array.Copy(header, tooShort, tooShort.Length);
            Check(!FlaxAssetFormat.TryReadAssetTypeName(tooShort, tooShort.Length, out _, out _, out var shortReason) && shortReason != null,
                "a prefix that stops before the name is refused with a reason");

            var old = BuildHeader(5, "FlaxEngine.Texture");
            Check(!FlaxAssetFormat.TryReadAssetTypeName(old, old.Length, out _, out var oldVersion, out var oldReason) && oldVersion == 5,
                "a storage version with no type name is refused, and says which version it is");
            Check(oldReason != null && oldReason.Contains("5"), "the reason names the version (got " + oldReason + ")");

            var junk = Encoding.ASCII.GetBytes("{\"packType\": \"assetPack\", \"assets\": []}");
            Check(!FlaxAssetFormat.TryReadAssetTypeName(junk, junk.Length, out _, out _, out var junkReason) && junkReason != null,
                "a JSON file is refused as an unidentified asset");
            Check(!FlaxAssetFormat.HasMagic(junk, junk.Length), "JSON is not a Flax header");

            var pointerBytes = Encoding.ASCII.GetBytes("version https://git-lfs.github.com/spec/v1\noid sha256:" + new string('a', 64) + "\nsize 12345\n");
            Check(FlaxAssetFormat.IsGitLfsPointer(pointerBytes, pointerBytes.Length), "a Git LFS pointer is recognised");
            Check(!FlaxAssetFormat.TryReadAssetTypeName(pointerBytes, pointerBytes.Length, out _, out _, out var pointerReason) &&
                  pointerReason.Contains("LFS"), "a pointer is refused as an asset with an LFS-specific reason");

            var wrongPrefix = BuildHeader(9, "SomethingElse.Material");
            Check(!FlaxAssetFormat.TryReadAssetTypeName(wrongPrefix, wrongPrefix.Length, out _, out _, out _),
                "a header whose name is not a FlaxEngine type is refused");
        }

        private static void OfflineCatalogRules()
        {
            Console.WriteLine("-- FlaxAssetTypeCatalog");

            CheckType("FlaxEngine.Material", FileAssetType.Material);
            CheckType("Material", FileAssetType.Material, "the bare name works too");
            CheckType("FlaxEngine.Texture", FileAssetType.Texture);
            CheckType("FlaxEngine.CubeTexture", FileAssetType.Texture, "a cubemap is still a texture");
            CheckType("FlaxEngine.SpriteAtlas", FileAssetType.Texture, "a sprite atlas is an image asset");
            CheckType("FlaxEngine.Model", FileAssetType.Model);
            CheckType("FlaxEngine.SkinnedModel", FileAssetType.Model, "a skinned model is a model");
            CheckType("FlaxEngine.MaterialInstance", FileAssetType.Material, "a material instance installs as a material");
            CheckType("FlaxEngine.HLSLMaterial", FileAssetType.Material, "an HLSL material is a material");
            CheckType("FlaxEngine.MaterialFunction", FileAssetType.MaterialNode, "a material function is a material node");
            CheckType("FlaxEngine.AnimationGraph", FileAssetType.AnimGraph);
            CheckType("FlaxEngine.Animation", FileAssetType.AnimGraph, "an animation clip shares the one animation bucket");
            CheckType("FlaxEngine.SkeletonMask", FileAssetType.AnimGraph, "a skeleton mask shares the one animation bucket");
            CheckType("FlaxEngine.AudioClip", FileAssetType.Audio);
            CheckType("FlaxEngine.Shader", FileAssetType.Shader);
            CheckType("FlaxEngine.Prefab", FileAssetType.Prefab);
            CheckType("FlaxEngine.SceneAsset", FileAssetType.Prefab, "a scene is installed as a prefab");

            // The honest refusals, using the class names real projects contain. Two of them - the raw mesh
            // data and the collision cook - are the most common .flax files in any project that has imported
            // a model, and they are derived data: refusing them costs a catalog nothing, which is exactly
            // what the reason text has to say.
            foreach (var name in new[] { "RawDataAsset", "CollisionData", "FontAsset", "ParticleEmitter",
                                          "ParticleSystem", "BehaviorTree", "VisualScript", "GameplayGlobals", "Mesh" })
            {
                Check(!FlaxAssetTypeCatalog.TryFromAssetTypeName("FlaxEngine." + name, out _, out var reason),
                    $"'{name}' is refused, not filed under a near type");
                Check(reason != null && reason.Contains(name), $"the refusal for '{name}' names the type");
            }
            Check(FlaxAssetTypeCatalog.TryFromAssetTypeName("FlaxEngine.RawDataAsset", out _, out var rawReason) == false &&
                  rawReason.Contains("imports"), $"the refusal for a derived asset says it is derived (got '{rawReason}')");
            Check(!FlaxAssetTypeCatalog.TryFromAssetTypeName("FlaxEngine.SomethingNewInAFutureEngine", out _, out var unknown) &&
                  unknown.Contains("newer engine"), "an unknown engine class gets the 'newer engine' wording");
            Check(!FlaxAssetTypeCatalog.TryFromAssetTypeName("", out _, out _) &&
                  !FlaxAssetTypeCatalog.TryFromAssetTypeName("FlaxEngine.", out _, out _), "an empty type name is refused");

            CheckExt(".fbx", FileAssetType.Model);
            CheckExt(".gltf", FileAssetType.Model);
            CheckExt(".wav", FileAssetType.Audio);
            CheckExt(".ogg", FileAssetType.Audio);
            CheckExt(".hlsl", FileAssetType.Shader);
            CheckExt(".cs", FileAssetType.Script);
            CheckExt(".prefab", FileAssetType.Prefab);
            CheckExt(".png", FileAssetType.Texture, "an image is a texture from its extension alone");
            Check(!FlaxAssetTypeCatalog.TryFromExtension(".png", out var img, out _) ||
                  img.Type != FileAssetType.MaterialTextures, "an extension never decides MaterialTextures by itself");

            foreach (var ext in new[] { ".dll", ".so", ".py", ".sh", ".zip", ".exe", "" })
                Check(!FlaxAssetTypeCatalog.TryFromExtension(ext, out _, out _), $"'{ext}' is not a catalogable source");

            Check(FlaxAssetTypeCatalog.TryFromTextureRole("Rock_BaseColor.png", out var role, out _) &&
                  role.Type == FileAssetType.MaterialTextures, "a named PBR member is material input");
            Check(FlaxAssetTypeCatalog.TryFromTextureRole("Rock_Normal.png", out var role2, out _) &&
                  role2.Type == FileAssetType.MaterialTextures, "a normal map is material input");
            Check(!FlaxAssetTypeCatalog.TryFromTextureRole("logo.png", out _, out _), "a name with no role stays a plain texture");

            Check(FlaxAssetTypeCatalog.IsFlaxAssetExtension(".flax") && !FlaxAssetTypeCatalog.IsFlaxAssetExtension(".prefab"),
                "only .flax is identified by its header");
            Check(FlaxAssetTypeCatalog.IsImageExtension(".PNG"), "image detection ignores case");
            Check(FlaxAssetTypeCatalog.TryFromExtension(".scene", out var scene, out _) && scene.Type == FileAssetType.Prefab,
                "a .scene file is cataloged as a prefab, which is the bucket its asset class shares");
            Check(FlaxAssetTypeCatalog.TryFromExtension(".prefab", out var prefab, out _) && prefab.Type == FileAssetType.Prefab,
                "a .prefab file is cataloged without reading its bytes (a prefab is JSON, not a Flax header)");

            // The names above are not a wish list: they are every asset type name found in the .flax files of
            // 52 Flax projects on this machine (2,800 files, engine storage versions 8 and 9). Any of them
            // arriving from a repository must land in a bucket or in the explicit refusal list - never in the
            // "never heard of it" branch, which is the one that would make a 1.13 pack uninstallable.
            foreach (var observed in ObservedAssetTypeNames)
            {
                var mapped = FlaxAssetTypeCatalog.TryFromAssetTypeName("FlaxEngine." + observed, out var decision, out var why);
                Check(mapped || (why != null && why.Contains(observed)),
                    $"the catalog has a deliberate answer for the real Flax type '{observed}' (got: {why})");
                if (mapped)
                    Check(decision.Type != FileAssetType.Script, $"'{observed}' is never cataloged as Script, which installs elsewhere (got {decision.Type})");
            }
        }

        /// <summary>
        /// Every asset type name read out of the headers of real 1.13 project content on this machine.
        /// The list is evidence, not opinion: it is what a scan actually meets.
        /// </summary>
        private static readonly string[] ObservedAssetTypeNames =
        {
            "Material", "MaterialInstance", "HLSLMaterial", "MaterialFunction",
            "Texture", "CubeTexture", "SpriteAtlas", "FontAsset", "FontTextureAtlas",
            "Model", "SkinnedModel", "CollisionData", "RawDataAsset",
            "Animation", "AnimationGraph", "AnimationGraphFunction", "SkeletonMask", "SkeletonWeightedMask",
            "AudioClip", "Shader", "ParticleEmitter", "ParticleEmitterFunction", "ParticleSystem",
            "GameplayGlobals", "BehaviorTree", "VisualScript",
        };

        private static void OfflineNamingRules()
        {
            Console.WriteLine("-- PackNaming");

            Check(PackNaming.Id("My Cool Pack!", null) == "My_Cool_Pack", $"a folder name becomes an id (got '{PackNaming.Id("My Cool Pack!", null)}')");
            Check(PackNaming.Id("  ", "fallback") == "fallback", "an empty name falls back");
            Check(PackNaming.Id("../evil", null) == "_evil" || !PackNaming.Id("../evil", null).Contains(".."),
                $"a '..' never survives into an id (got '{PackNaming.Id("../evil", null)}')");
            Check(PackNaming.Id("///", "x") == "x", "a name of only separators falls back");
            Check(PackNaming.Id("Rock  Base  Color", null) == "Rock_Base_Color", "runs of separators collapse");
            Check(PackNaming.Id("Packé", null) == "Pack",
                "a non-ASCII character becomes a separator, and a separator left at the end is trimmed");

            var used = new HashSet<string>(StringComparer.Ordinal);
            var first = PackNaming.UniqueId("Rock", used);
            var second = PackNaming.UniqueId("Rock", used);
            var third = PackNaming.UniqueId("Rock", used);
            Check(first == "Rock" && second == "Rock-2" && third == "Rock-3", $"collisions are made unique ({first}, {second}, {third})");

            // Every id this can produce has to be a single safe path segment: it becomes a folder name.
            var nasty = new[] { "", ".", "..", "...", "/", "\\", "a/b", "a\\b", " ", "~", "$HOME", "`x`", "..\\..\\windows", "a.b.c", "-x-", "CON" };
            foreach (var candidate in nasty)
            {
                var id = PackNaming.Id(candidate, "fb");
                var safe = id.Length > 0 && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                           !id.Contains("..") && id != "." && id != ".." &&
                           System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9._-]+$") &&
                           id == id.Trim('.', '-', '_');
                Check(safe, $"'{candidate}' yields a safe id (got '{id}')");
            }

            var longId = PackNaming.Id(new string('a', 300), null);
            Check(longId.Length <= PackNaming.MaxIdLength, "an over-long folder name is truncated, not passed through");
            Check(PackNaming.FileName("my source", "json") == "my_source.json", "a file name is an id plus its extension");
        }

        /// <summary>
        /// The window shows this summary instead of one row per skipped file, so it has to lose nothing:
        /// every skipped file is counted exactly once, the order is the order a reader wants, and the
        /// sampled paths are drawn from across a group rather than its front - which is the only way a
        /// sample tells you anything about the rest.
        /// </summary>
        private static void OfflineSkipSummaryRules()
        {
            Console.WriteLine("-- skip summary");
            var skipped = new List<ManifestGeneratorService.SkippedFile>();
            for (int i = 0; i < 5; i++)
                skipped.Add(new ManifestGeneratorService.SkippedFile { RepoPath = $"Content/A/f{i}.json", Reason = "Not a Flax asset or a known source file" });
            for (int i = 0; i < 7; i++)
                skipped.Add(new ManifestGeneratorService.SkippedFile { RepoPath = $"Content/B/deep/dir/asset{i}.wav", Reason = "Unknown engine asset type" });
            skipped.Add(new ManifestGeneratorService.SkippedFile { RepoPath = "README.md", Reason = "Documentation" });

            var rows = ManifestGeneratorService.SkipSummary.Summarize(skipped);
            Check(rows.Count == 3, "one row per distinct skip reason");
            Check(rows.Count > 0 && rows[0].Count == 7 && rows[1].Count == 5, "rows are ordered by how often the reason occurred");
            Check(rows.Sum(r => r.Count) == skipped.Count, "every skipped file is counted exactly once");
            Check(rows[2].Examples == "README.md", "a small group shows all of its paths");

            var spread = rows[0].Examples.Split(',').Select(s => s.Trim()).ToList();
            Check(spread.Count == 3, "a large group samples three paths");
            Check(spread.Contains("Content/B/deep/dir/asset0.wav") &&
                  spread.Contains("Content/B/deep/dir/asset3.wav") &&
                  spread.Contains("Content/B/deep/dir/asset6.wav"),
                  "the samples are spread through the group, not its first three files");

            Check(ManifestGeneratorService.SkipSummary.Summarize(new List<ManifestGeneratorService.SkippedFile>()).Count == 0,
                  "no skips summarise to no rows");
            Check(ManifestGeneratorService.SkipSummary.Summarize(null).Count == 0,
                  "a missing skip list summarises to no rows rather than throwing");
        }

        /// <summary>
        /// The rules of <see cref="GeneratedManifestStore"/>, checked here because the class is engine-free — and
        /// because of the bug this catches: it created the folder, returned true with a path, and never wrote the
        /// file. Every other check in this file works on strings in memory, so a "success" that leaves nothing on
        /// disk is invisible to all of them. This one touches the filesystem, in a temp folder, and reads back.
        /// </summary>
        private static void OfflineGeneratedManifestStoreRules()
        {
            Console.WriteLine("-- generated manifest store");

            var root = Path.Combine(Path.GetTempPath(), "flaxam-store-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var json = "{\"sourceId\":\"octocat.demo\",\"assets\":[]}";

                // The happy path. true means "the manifest is at fullPath", so both spellings are read back.
                var ok = GeneratedManifestStore.TryWrite(root, "octocat.demo", json,
                                                         out var fullPath, out var relative, out var writtenBytes, out var error);
                Check(ok, $"TryWrite succeeds in an empty project (error: {error ?? "none"})");
                Check(error == null, "a successful write reports no error");
                Check(File.Exists(fullPath), $"the file is really at the path it reported ({fullPath})");
                Check(File.Exists(GeneratedManifestStore.PathFor(root, "octocat.demo")),
                      "PathFor names the file TryWrite produced — one layout, not two");
                Check(File.ReadAllText(fullPath) == json, "the file holds the manifest handed to it, byte for byte");
                Check(writtenBytes == Encoding.UTF8.GetByteCount(json), $"the reported size is the size on disk ({writtenBytes} bytes)");
                Check(new FileInfo(fullPath).Length == writtenBytes, "the store's byte count is what FileInfo reports");

                // The project-relative spelling is what a source list gets, so it has to address that file.
                Check(!string.IsNullOrEmpty(relative) && relative.Replace('\\', '/').EndsWith("octocat.demo.json"),
                      $"the relative path is the file name the source id implies ({relative})");
                var fromRelative = Path.GetFullPath(Path.Combine(root, relative!.Replace('/', Path.DirectorySeparatorChar)));
                Check(File.Exists(fromRelative), "the project-relative path a source list is given resolves to the written file");
                Check(string.Equals(fromRelative, Path.GetFullPath(fullPath), StringComparison.Ordinal),
                      "the absolute and relative spellings are the same file");

                Check(Directory.Exists(Path.GetDirectoryName(fullPath)), "the manifests folder is created on the way");
                Check(GitSafety.IsUnderRoot(Path.GetFullPath(fullPath), Path.GetFullPath(root)),
                      "the written file stays inside the project folder");

                // No BOM: the plugin fetches this document back and hands it to a JSON reader.
                Check(File.ReadAllBytes(fullPath)[0] == (byte)'{', "the manifest starts with its JSON, not with a BOM");

                // Regenerating the same repository replaces its own file instead of leaving drafts behind.
                var again = GeneratedManifestStore.TryWrite(root, "octocat.demo", json, out _, out _, out var bytes2, out _);
                Check(again && bytes2 == writtenBytes, "writing the same source again replaces its file rather than failing");
                Check(Directory.GetFiles(Path.GetDirectoryName(fullPath), "*.json").Length == 1,
                      "a regenerated manifest leaves one file, not two");

                // Oversize: refused, with a reason, and nothing left behind.
                var huge = new string('x', (int)GeneratedManifestStore.MaxDocumentBytes + 10);
                var oversize = GeneratedManifestStore.TryWrite(root, "octocat.huge", huge, out var hugePath, out _, out var hugeBytes, out var hugeError);
                Check(!oversize, "a manifest above the plugin's own fetch limit is refused");
                Check(!string.IsNullOrEmpty(hugeError), "the oversize refusal says why");
                Check(hugeBytes == 0, "a refused write reports no bytes");
                Check(hugePath == null || !File.Exists(hugePath), "a refused write leaves no file");

                // The file name comes from a repository the user named, so a hostile id must not escape.
                var escaped = GeneratedManifestStore.TryWrite(root, "../../evil", json, out var evilPath, out var evilRelative, out _, out var evilError);
                if (escaped)
                {
                    Check(GitSafety.IsUnderRoot(Path.GetFullPath(evilPath), Path.GetFullPath(root)),
                          $"a source id built to escape the project still writes inside it ({evilPath})");
                    Check(!Path.GetFileName(evilPath).Contains(".."),
                          $"the escaping id is sanitised out of the file name ({Path.GetFileName(evilPath)})");
                    Check(evilRelative.Replace('\\', '/').StartsWith(GeneratedManifestStore.FolderRelative + "/", StringComparison.Ordinal),
                          $"and its relative path is still under the manifests folder ({evilRelative})");
                }
                else
                {
                    Check(!string.IsNullOrEmpty(evilError), "or the hostile id is refused with a reason");
                }

                // Nothing to write, nowhere to write it.
                Check(!GeneratedManifestStore.TryWrite(root, "octocat.demo", "  ", out _, out _, out _, out var noJson)
                      && !string.IsNullOrEmpty(noJson), "empty content is refused with a reason");
                Check(!GeneratedManifestStore.TryWrite("   ", "octocat.demo", json, out _, out _, out _, out var noRoot)
                      && !string.IsNullOrEmpty(noRoot), "an empty project folder is refused with a reason");
            }
            catch (Exception e)
            {
                Check(false, $"the store rules ran without throwing (got {e.GetType().Name}: {e.Message})");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        /// <summary>
        /// The emitted shape, checked offline against a catalog written here, so a structural mistake in
        /// grouping, ids or paths is caught without a network - and the plugin's own validator runs on the
        /// result either way.
        /// </summary>
        private static void OfflineManifestShapeRules(string group)
        {
            Console.WriteLine("-- manifest shape");

            var catalog = new ManifestGeneratorService.Catalog
            {
                Repo = new GitHubRepo("octocat", "Content-Pack"),
                RefUsed = "main",
                CommitSha = "0123456789abcdef0123456789abcdef01234567",
                Folder = "Content",
                RepoDescription = "A pack of things.",
                OwnerLogin = "octocat",
                RepoLicense = "MIT",
            };
            catalog.Files.Add(new ManifestGeneratorService.CatalogedFile
            {
                RepoPath = "Content/Rocks/Rock.flax", GroupKey = "Rocks", Extension = ".flax",
                Type = FileAssetType.Material, TypeBasis = "FlaxEngine.Material",
                Url = "https://raw.githubusercontent.com/octocat/Content-Pack/0123456789abcdef0123456789abcdef01234567/Content/Rocks/Rock.flax",
                Size = 1024,
            });
            catalog.Files.Add(new ManifestGeneratorService.CatalogedFile
            {
                RepoPath = "Content/Rocks/Rock_BaseColor.png", GroupKey = "Rocks", Extension = ".png",
                Type = FileAssetType.MaterialTextures, TypeBasis = "texture set member: BaseColor",
                Url = "https://media.githubusercontent.com/media/octocat/Content-Pack/0123456789abcdef0123456789abcdef01234567/Content/Rocks/Rock_BaseColor.png",
                UsesLfsContent = true, Size = 4096,
            });
            catalog.Files.Add(new ManifestGeneratorService.CatalogedFile
            {
                RepoPath = "Content/Wood/Planks.flax", GroupKey = "Wood", Extension = ".flax",
                Type = FileAssetType.Material, TypeBasis = "FlaxEngine.Material",
                Url = "https://raw.githubusercontent.com/octocat/Content-Pack/0123456789abcdef0123456789abcdef01234567/Content/Wood/Planks.flax",
                Size = 900,
            });
            catalog.Files.Add(new ManifestGeneratorService.CatalogedFile
            {
                RepoPath = "Content/Standalone.flax", GroupKey = "", Extension = ".flax",
                Type = FileAssetType.Texture, TypeBasis = "FlaxEngine.Texture",
                Url = "https://raw.githubusercontent.com/octocat/Content-Pack/0123456789abcdef0123456789abcdef01234567/Content/Standalone.flax",
                Size = 10,
            });
            catalog.TypeCounts[FileAssetType.Material] = 2;
            catalog.TypeCounts[FileAssetType.Texture] = 1;
            catalog.TypeCounts[FileAssetType.MaterialTextures] = 1;
            catalog.HasLfsFiles = true;

            var service = new ManifestGeneratorService();
            var request = new ManifestGeneratorService.Request { RepoInput = "octocat/Content-Pack", Folder = "Content" };

            var manifest = service.BuildManifest(catalog, request);
            var validation = AssetSourceManager.ValidateManifest(manifest);
            Check(validation == null, $"the offline catalog yields a valid manifest (got: {validation ?? "ok"})");
            Check(manifest.SourceId == "octocat.Content-Pack", $"the source id names the repo (got '{manifest.SourceId}')");
            Check(manifest.Assets.Count == 3, $"one pack per top-level folder plus one for the loose file (got {manifest.Assets.Count})");
            Check(manifest.Assets.Sum(p => p.Files.Count) == 4, "every file landed in exactly one pack");
            Check(manifest.Assets.All(p => p.PackType == PackType.AssetPack), "a generated pack is always an assetPack");
            Check(manifest.Assets.All(p => p.Distribution == null), "a generated pack carries no distribution");
            Check(manifest.Assets.All(p => !string.IsNullOrEmpty(p.Version)), "every pack carries a version");
            Check(manifest.Assets.All(p => p.Tags != null && p.Tags.Any(t => t.StartsWith("commit-", StringComparison.Ordinal))),
                "every pack records the commit it was captured from");
            Check(manifest.Assets.All(p => p.License == "MIT"),
                "the repository's license reaches every pack");
            Check(manifest.HomepageUrl.Contains("0123456789abcdef") && manifest.HomepageUrl.EndsWith("/Content", StringComparison.Ordinal),
                $"the homepage is the pinned repo page for the scanned folder (got '{manifest.HomepageUrl}')");

            var rocks = manifest.Assets.First(p => p.Id == "Rocks");
            Check(rocks.Name == "Rocks", "a pack is labelled with its folder name");
            Check(rocks.Files.Any(f => f.Path == "Rock.flax"), $"a pack's paths are relative to the pack (got {string.Join(",", rocks.Files.Select(f => f.Path))})");
            Check(rocks.Files.All(f => !f.Path.StartsWith("Content/", StringComparison.Ordinal)), "no repo folder is repeated inside a pack");
            Check(manifest.Assets.SelectMany(p => p.Files).Any(f => f.Path == "Standalone.flax"),
                "a file in the scanned folder keeps its own name");

            // Grouping is a presentation choice, and no grouping may produce an invalid, lossy or id-clashing
            // manifest. Every member of the enum belongs in this loop: an option the picker offers and this list
            // skips is an option nobody proved.
            foreach (var grouping in new[]
                     {
                         ManifestGeneratorService.PackGrouping.PerTopLevelFolder,
                         ManifestGeneratorService.PackGrouping.PerFileType,
                         ManifestGeneratorService.PackGrouping.SinglePack,
                         ManifestGeneratorService.PackGrouping.PerAsset,
                     })
            {
                request.Grouping = grouping;
                var m = service.BuildManifest(catalog, request);
                var v = AssetSourceManager.ValidateManifest(m);
                var ids = m.Assets.Select(p => p.Id).ToList();
                Check(v == null && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count &&
                      m.Assets.Sum(p => p.Files.Count) == 4,
                    $"grouping {grouping} yields a valid, id-unique, complete manifest ({m.Assets.Count} pack(s){(v == null ? string.Empty : ": " + v)})");
            }
            request.Grouping = ParseGrouping(group);

            // Identity fields the user typed win over the derived ones, and never break the format.
            request.SourceName = "Community Content";
            request.SourceId = "  Weird <> Id/../  ";
            request.Version = "1.0 build 7 ✓";
            var custom = service.BuildManifest(catalog, request);
            Check(custom.SourceName == "Community Content", "a typed source name is used");
            Check(!custom.SourceId.Contains("..") && System.Text.RegularExpressions.Regex.IsMatch(custom.SourceId, "^[A-Za-z0-9._-]+$"),
                $"a typed source id is reduced to a safe token (got '{custom.SourceId}')");
            Check(custom.SourceVersion.Length > 0 && !custom.SourceVersion.Contains(" ") &&
                  !custom.SourceVersion.Contains("✓"), $"a typed version is reduced to a safe token (got '{custom.SourceVersion}')");
            Check(AssetSourceManager.ValidateManifest(custom) == null, "the customised manifest still validates");

            // An empty catalog is a refusal, not an empty manifest.
            var empty = new ManifestGeneratorService.Catalog { Repo = new GitHubRepo("octocat", "r"), CommitSha = "abc" };
            try
            {
                service.BuildManifest(empty, request);
                Check(false, "an empty catalog is refused");
            }
            catch (ManifestGeneratorService.GeneratorException)
            {
                Check(true, "an empty catalog is refused");
            }

            // The JSON the plugin ships as an example is written the same way: no nulls in the file.
            var json = ManifestGeneratorService.Serialize(service.BuildManifest(catalog, request));
            Check(!json.Contains("null"), "the serialised manifest contains no null fields");
            // Written the way the plugin reads: names, not numbers. A manifest this plugin generates has to
            // be loadable by this plugin, and the enum converter's write side used to emit the integer.
            Check(json.Contains("\"type\": \"Material\"") || json.Contains("\"type\":\"Material\""),
                "a file type is written as the name the plugin reads");
            Check(json.Contains("\"packType\": \"assetPack\"") || json.Contains("\"packType\":\"assetPack\""),
                "packType is written as the name the plugin reads");
            service.Dispose();
        }

        // ------------------------------------------------------------- helpers

        private static byte[] BuildHeader(int version, string typeName)
        {
            var buffer = new byte[128];
            buffer[0] = (byte)'C';
            buffer[1] = (byte)'F';
            buffer[2] = (byte)'W';
            buffer[3] = (byte)'F';
            Array.Copy(BitConverter.GetBytes(version), 0, buffer, 4, 4);
            var bytes = Encoding.Unicode.GetBytes(typeName + "\0");
            Array.Copy(bytes, 0, buffer, FlaxAssetFormat.TypeNameOffset, Math.Min(bytes.Length, buffer.Length - FlaxAssetFormat.TypeNameOffset));
            return buffer;
        }
        /// <summary>
        /// The set rule against the naming conventions real texture sets use, taken from the shape of real
        /// Flax project content rather than invented names: `<set>_<role>_<tier>` with short role tokens
        /// (`diff`, `nor`, `arm`, `disp`), the same normal map stored twice for two graphics APIs
        /// (`nor_dx`, `nor_gl`, `normal_directx`), and set names that contain a role word themselves
        /// (`metal_plate_...`). Every map of one material must share a stem, or the "each asset" grouping
        /// splits one material into several entries and the material it builds is one box wide - the exact
        /// failure the set rule exists to prevent.
        /// </summary>
        private static void OfflineRealNamingRules()
        {
            Console.WriteLine("-- real naming conventions");

            var apiSet = new[]
            {
                "dirt_arm_2k.png", "dirt_diff_2k.jpg", "dirt_disp_2k.png", "dirt_nor_dx_2k.png", "dirt_nor_gl_2k.png",
            };
            Check(apiSet.Select(n => MaterialRoleDetector.SetStemOf(n)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1,
                  $"a set whose normal maps come per-API is one asset (stems: {string.Join(" | ", apiSet.Select(n => $"{n} -> '{MaterialRoleDetector.SetStemOf(n)}'"))})");
            Check(MaterialRoleDetector.SetStemOf(apiSet[0]) == "dirt_2k",
                  $"the stem keeps the tier (got '{MaterialRoleDetector.SetStemOf(apiSet[0])}')");

            var roleInNameSet = new[]
            {
                "metal_plate_ao_4k.jpg", "metal_plate_arm_4k.jpg", "metal_plate_color_4k.jpg",
                "metal_plate_height_4k.png", "metal_plate_metallic_4k.jpg", "metal_plate_normal_directx_4k.jpg",
                "metal_plate_roughness_4k.jpg",
            };
            Check(roleInNameSet.Select(n => MaterialRoleDetector.SetStemOf(n)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1,
                  $"a set whose own name contains a role word is still one asset (stems: {string.Join(" | ", roleInNameSet.Select(n => $"{n} -> '{MaterialRoleDetector.SetStemOf(n)}'"))})");
            Check(MaterialRoleDetector.SetStemOf(roleInNameSet[0]) == "metal_plate_4k",
                  $"the role token nearest the tier is the one removed (got '{MaterialRoleDetector.SetStemOf(roleInNameSet[0])}')");

            // A role word inside the set name must not steal the role from the real token.
            Check(MaterialRoleDetector.Detect("metal_plate_roughness_4k.jpg") == MaterialRole.Roughness,
                  $"a roughness map is Roughness even when the set name starts with a role word (got {MaterialRoleDetector.Detect("metal_plate_roughness_4k.jpg")})");
            Check(MaterialRoleDetector.Detect("metal_plate_metallic_4k.jpg") == MaterialRole.Metallic,
                  $"a metalness map is Metallic (got {MaterialRoleDetector.Detect("metal_plate_metallic_4k.jpg")})");
            Check(MaterialRoleDetector.Detect("dirt_nor_gl_2k.png") == MaterialRole.Normal,
                  $"an OpenGL normal map is Normal (got {MaterialRoleDetector.Detect("dirt_nor_gl_2k.png")})");
            Check(MaterialRoleDetector.Detect("rock_albedo_2k.png") == MaterialRole.BaseColor,
                  $"the tier does not hide the role (got {MaterialRoleDetector.Detect("rock_albedo_2k.png")})");

            // The grouping consequence, end to end: one material's maps are one entry.
            var sha = "0123456789abcdef0123456789abcdef01234567";
            var catalog = new ManifestGeneratorService.Catalog
            {
                Repo = new GitHubRepo("octocat", "Set-Pack"),
                RefUsed = "main",
                CommitSha = sha,
                Folder = "Textures",
            };
            foreach (var name in apiSet.Concat(roleInNameSet))
            {
                catalog.Files.Add(new ManifestGeneratorService.CatalogedFile
                {
                    RepoPath = "Textures/Sets/" + name,
                    GroupKey = "Sets",
                    Extension = Path.GetExtension(name),
                    Type = FileAssetType.MaterialTextures,
                    TypeBasis = "texture set member: " + MaterialRoleDetector.Detect(name),
                    Url = $"https://media.githubusercontent.com/media/octocat/Set-Pack/{sha}/Textures/Sets/{name}",
                    Size = 4096,
                });
            }
            catalog.TypeCounts[FileAssetType.MaterialTextures] = catalog.Files.Count;

            var manifest = new ManifestGeneratorService().BuildManifest(catalog, new ManifestGeneratorService.Request
            {
                RepoInput = "octocat/Set-Pack",
                Folder = "Textures",
                Grouping = ManifestGeneratorService.PackGrouping.PerAsset,
            });
            Check(manifest.Assets.Count == 2,
                  $"two materials in one folder become two entries, not {manifest.Assets.Count} (ids: {string.Join(", ", manifest.Assets.Select(p => p.Id))})");
            Check(manifest.Assets.All(p => p.Files.Count > 2),
                  $"every entry holds a complete set (sizes: {string.Join(", ", manifest.Assets.Select(p => p.Files.Count))})");
            Check(AssetSourceManager.ValidateManifest(manifest) == null, "the set manifest validates");
        }
        /// <summary>
        /// "Each asset": one entry per asset, so a user can install one thing and leave the rest. The unit is the
        /// <i>asset</i>, not the file - the maps of one material are one entry, because a lone roughness map is
        /// neither installable nor a material - while each resolution tier stays a separate download.
        /// </summary>
        private static void OfflinePerAssetRules()
        {
            Console.WriteLine("-- per-asset grouping");

            // What part of a map's name identifies the material rather than the role it plays.
            Check(MaterialRoleDetector.SetStemOf("Rock_BaseColor_4k.png") == "Rock_4k",
                  $"a stem keeps the tier and drops the role (got '{MaterialRoleDetector.SetStemOf("Rock_BaseColor_4k.png")}')");
            Check(MaterialRoleDetector.SetStemOf("brick-normal-map.png") == "brick",
                  $"a hyphenated name and a 'map' tail both go with the role (got '{MaterialRoleDetector.SetStemOf("brick-normal-map.png")}')");
            Check(MaterialRoleDetector.SetStemOf("normal.png") == string.Empty,
                  "a name that is nothing but a role has no stem of its own");
            Check(MaterialRoleDetector.SetStemOf("brick.png") == "brick",
                  "a name with no role token is unchanged, so a plain texture is a set of one");
            Check(MaterialRoleDetector.SetStemOf("Rock.Albedo.tga") == "Rock",
                  $"dot separators survive the removal (got '{MaterialRoleDetector.SetStemOf("Rock.Albedo.tga")}')");
            Check(MaterialRoleDetector.SetStemOf("ground_arm.png") == "ground",
                  "a combined ARM map is still a map of one material");

            var sha = "0123456789abcdef0123456789abcdef01234567";
            var catalog = new ManifestGeneratorService.Catalog
            {
                Repo = new GitHubRepo("octocat", "Asset-Pack"),
                RefUsed = "main",
                CommitSha = sha,
                Folder = "Content",
            };

            ManifestGeneratorService.CatalogedFile Add(string path, FileAssetType type, string basis)
            {
                var rest = path.StartsWith("Content/", StringComparison.Ordinal) ? path.Substring(8) : path;
                var slash = rest.IndexOf('/');
                var file = new ManifestGeneratorService.CatalogedFile
                {
                    RepoPath = path,
                    GroupKey = slash < 0 ? string.Empty : rest.Substring(0, slash),
                    Extension = Path.GetExtension(path),
                    Type = type,
                    TypeBasis = basis,
                    Url = $"https://raw.githubusercontent.com/octocat/Asset-Pack/{sha}/{path}",
                    Size = 100,
                };
                catalog.Files.Add(file);
                return file;
            }

            Add("Content/Rocks/Rock.flax", FileAssetType.Material, "FlaxEngine.Material");
            Add("Content/Rocks/Rock_BaseColor.png", FileAssetType.MaterialTextures, "texture set member: BaseColor");
            Add("Content/Rocks/Rock_Normal.png", FileAssetType.MaterialTextures, "texture set member: Normal");
            Add("Content/Rocks/rock_albedo.png", FileAssetType.MaterialTextures, "texture set member: BaseColor");
            Add("Content/Rocks/Rock_BaseColor_4k.png", FileAssetType.MaterialTextures, "texture set member: BaseColor");
            Add("Content/Rocks/Rock_Normal_4k.png", FileAssetType.MaterialTextures, "texture set member: Normal");
            Add("Content/Rocks/Rock_BaseColor_2k.png", FileAssetType.MaterialTextures, "texture set member: BaseColor");
            Add("Content/Wood/Planks.flax", FileAssetType.Model, "FlaxEngine.Model");
            Add("Content/Wood/thumb.flax", FileAssetType.Texture, "FlaxEngine.Texture");
            Add("Content/thumb.flax", FileAssetType.Texture, "FlaxEngine.Texture");
            catalog.TypeCounts[FileAssetType.Material] = 1;
            catalog.TypeCounts[FileAssetType.Model] = 1;
            catalog.TypeCounts[FileAssetType.Texture] = 2;
            catalog.TypeCounts[FileAssetType.MaterialTextures] = 6;

            var all = string.Join(", ", catalog.Files.Select(f => Path.GetFileName(f.RepoPath)));
            var service = new ManifestGeneratorService();
            var manifest = service.BuildManifest(catalog, new ManifestGeneratorService.Request
            {
                RepoInput = "octocat/Asset-Pack",
                Folder = "Content",
                Grouping = ManifestGeneratorService.PackGrouping.PerAsset,
            });

            var ids = string.Join(", ", manifest.Assets.Select(p => p.Id));
            var validation = AssetSourceManager.ValidateManifest(manifest);
            Check(validation == null, $"a per-asset manifest is a valid source (got: {validation ?? "ok"})");
            Check(manifest.Assets.Count == 6, $"one entry per asset, a material and its maps merged (got {manifest.Assets.Count}: {ids})");
            Check(manifest.Assets.Sum(p => p.Files.Count) == catalog.Files.Count, $"every file is in exactly one entry (got {manifest.Assets.Sum(p => p.Files.Count)} of {catalog.Files.Count})");
            Check(manifest.Assets.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() == manifest.Assets.Count, $"pack ids are unique (got {ids})");
            Check(manifest.Assets.All(p => p.Files.All(f => !f.Path.Contains("/"))),
                  "an asset's entry holds its files bare, not the repository path that led to them");

            var rock = manifest.Assets.FirstOrDefault(p => p.Id == "Rocks_Rock");
            Check(rock != null, $"the built material and the maps named after it are one entry (got {ids})");
            Check(rock != null && rock.Files.Count == 4,
                  $"a map whose name differs only in case joins its material's entry (got {(rock == null ? -1 : rock.Files.Count)} of the 4: {all})");
            Check(rock != null && rock.Files.All(f => !f.Path.Contains("4k") && !f.Path.Contains("2k")),
                  "the tiered maps are not mixed into the untiered entry");
            Check(rock != null && rock.Category == "Materials", $"an entry says what kind of thing it is (got '{rock?.Category}')");

            var tier4 = manifest.Assets.FirstOrDefault(p => p.Id == "Rocks_Rock_4k");
            Check(tier4 != null && tier4.Files.Count == 2, "each resolution tier is its own download");

            var rootThumb = manifest.Assets.FirstOrDefault(p => p.Id == "thumb");
            var woodThumb = manifest.Assets.FirstOrDefault(p => p.Id == "Wood_thumb");
            Check(rootThumb != null && woodThumb != null, $"two assets sharing a file name get distinct ids (got {ids})");
            Check(woodThumb != null && woodThumb.Name == "thumb (Wood)",
                  $"a repeated asset name says which folder it is in (got '{woodThumb?.Name}')");
            Check(rootThumb != null && rootThumb.Name == "thumb",
                  $"an asset in the scanned folder carries no folder suffix (got '{rootThumb?.Name}')");
            Check(rootThumb != null && rootThumb.Category == "Textures", $"the category is the asset's type (got '{rootThumb?.Category}')");
            Check(manifest.Assets.All(p => !string.IsNullOrWhiteSpace(p.Name) && p.Name.Length <= 120),
                  "every entry has a name a user can read");

            // The other groupings still behave with the same catalog: the new case must not have moved them.
            var byFolder = service.BuildManifest(catalog, new ManifestGeneratorService.Request
            {
                RepoInput = "octocat/Asset-Pack",
                Folder = "Content",
                Grouping = ManifestGeneratorService.PackGrouping.PerTopLevelFolder,
            });
            Check(byFolder.Assets.Count == 3, $"the folder grouping still groups by folder (got {byFolder.Assets.Count})");
            var onePack = service.BuildManifest(catalog, new ManifestGeneratorService.Request
            {
                RepoInput = "octocat/Asset-Pack",
                Folder = "Content",
                Grouping = ManifestGeneratorService.PackGrouping.SinglePack,
            });
            Check(onePack.Assets.Count == 1 && onePack.Assets[0].Files.Count == catalog.Files.Count,
                  $"the one-pack grouping still puts everything in one entry (got {onePack.Assets.Count} pack(s))");
            Check(onePack.Assets[0].Files.All(f => f.Path.StartsWith("Rocks/", StringComparison.Ordinal)
                                                   || f.Path.StartsWith("Wood/", StringComparison.Ordinal)
                                                   || !f.Path.Contains("/")),
                  "the one-pack entry keeps the folder structure inside itself");
        }

        private static void CheckType(string assetTypeName, FileAssetType expected, string what = null)
        {
            var ok = FlaxAssetTypeCatalog.TryFromAssetTypeName(assetTypeName, out var decision, out var reason);
            Check(ok && decision.Type == expected, $"{what ?? assetTypeName} maps to {expected}{(ok ? string.Empty : $" (refused: {reason})")}");
        }

        private static void CheckExt(string extension, FileAssetType expected, string what = null)
        {
            var ok = FlaxAssetTypeCatalog.TryFromExtension(extension, out var decision, out var reason);
            Check(ok && decision.Type == expected, $"{what ?? extension} maps to {expected}{(ok ? string.Empty : $" (refused: {reason})")}");
        }

        private static void Check(bool ok, string what)
        {
            if (ok)
            {
                _passed++;
                return;
            }
            _failed++;
            Console.WriteLine("  FAIL  " + what);
        }

        private static string GetOption(string[] args, string name)
        {
            var prefix = name + "=";
            var hit = args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return hit == null ? null : hit.Substring(prefix.Length);
        }
    }
}
