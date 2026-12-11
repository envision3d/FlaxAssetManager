using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using FlaxAssetManager.Core.Models;
using FlaxAssetManager.Core.Utils;

using Newtonsoft.Json;

namespace FlaxAssetManager.Core.Services
{
    /// <summary>
    /// Turns a GitHub repository of Flax content into a manifest this plugin can install.
    /// <para>
    /// Everything else in this plugin reads a manifest; this is the half that <b>writes</b> one, and the
    /// half a user has to get right on their own otherwise - which is the reason it exists. Hand-writing
    /// <c>files[]</c> means typing one URL and one type per asset, and the two ways that goes wrong are
    /// invisible until somebody installs the pack: a type that does not match the asset, and a URL that
    /// answers with something other than the asset. So this asks the repository what it holds (one
    /// recursive tree call), asks each file what it <i>is</i> (the first 128 bytes of the very URL the
    /// manifest will publish - which is both the identification and the proof the URL works), and hands
    /// back a manifest whose every entry was read from the bytes a user will download.
    /// </para>
    /// <para>
    /// Three rules hold it together:
    /// </para>
    /// <list type="number">
    /// <item><b>Nothing is cataloged that was not fetched.</b> The prefix read is a real GET on the real
    /// download URL, so a 404, a folder, or a Git LFS pointer is a skip with a reason, not an entry. This
    /// is also how LFS is handled: the pointer is detected in those bytes and the URL is moved to the host
    /// that serves the content (<see cref="GitHubRepo.MediaUrl"/>), because an asset repo that stores its
    /// <c>.flax</c> files with LFS - the engine's own does - hands back 130 bytes of text from the raw
    /// host, and an install of that is a broken pack with no error anywhere.</item>
    /// <item><b>Nothing is cataloged with a guessed type.</b> A <c>.flax</c> is typed by the asset name in
    /// its own header (<see cref="FlaxAssetFormat"/>) through the catalog
    /// (<see cref="FlaxAssetTypeCatalog"/>); an asset whose engine type has no manifest bucket is skipped
    /// and named, never filed under something close.</item>
    /// <item><b>Nothing is dropped silently.</b> Every skipped file carries a one-line reason and the whole
    /// set comes back in <see cref="Catalog.Skipped"/>, so a manifest that covers 40 of 62 files says so
    /// and says why for the other 22.</item>
    /// </list>
    /// <para>
    /// The URLs it writes are pinned to a <b>commit</b>, never to a branch. A manifest is an artefact other
    /// people install; one that points at <c>main</c> silently changes under them, and a published
    /// <c>version</c> that no longer describes the bytes is worse than one that never changes. The commit is
    /// resolved once, used in every URL, and recorded in the catalog so the UI can show what was captured.
    /// Republishing is a new scan and a version bump, which is exactly what the update badge expects.
    /// </para>
    /// <para>
    /// It reads through <see cref="HttpStream"/> only (constraint 16): the tree document, the metadata
    /// document, and each 128-byte prefix all declare a ceiling, and the prefix reads are capped by
    /// construction so a large asset costs 128 bytes rather than its whole size.
    /// </para>
    /// <para>
    /// No engine calls: everything here is HTTP, JSON and strings, so the flow runs in a plain .NET harness
    /// against a live repository (see <c>docs/DECISIONS.md</c> D20). Only the caller - the window - touches
    /// the editor.
    /// </para>
    /// </summary>
    public sealed class ManifestGeneratorService : IDisposable
    {
        /// <summary>A whole recursive tree listing of a large repository; nothing smaller is safe.</summary>
        public const long MaxTreeBodyBytes = 16L * 1024L * 1024L;

        /// <summary>Repository metadata is a small document; the cap is a bound on a hostile answer.</summary>
        public const long MaxMetadataBodyBytes = 4L * 1024L * 1024L;

        /// <summary>How many bytes of a cataloged file are read to identify it.</summary>
        public const int PrefixBytes = FlaxAssetFormat.RecommendedPrefixBytes;

        /// <summary>
        /// Ceiling on the files whose bytes are read, and therefore on the download URLs a generated
        /// manifest publishes. A pack this large is not a shareable asset pack, and the number of requests
        /// is a courtesy to the host: one prefix per file.
        /// </summary>
        public const int MaxCatalogFiles = 2000;

        /// <summary>Prefix reads in flight. Same width as an install, for the same reason (the host).</summary>
        public const int MaxConcurrency = 6;

        /// <summary>
        /// A repository folder whose contents are not content: build output, caches and VCS plumbing. A
        /// repo of Flax content carries these, and a manifest that cataloged
        /// <c>Binaries/.../Material.flax</c> beside <c>Content/.../Material.flax</c> would double every
        /// pack with copies nobody authored.
        /// </summary>
        private static readonly HashSet<string> SkippedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "binaries", "cache", "intermediate", "saved", "deriveddatacache", "obj", "bin", "packagedata",
            "node_modules", "build", "temp", "logs", "plugins",
        };

        /// <summary>Extensions that are never an asset, whatever folder they sit in.</summary>
        private static readonly HashSet<string> NeverAssetExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".meta", ".log", ".bak", ".tmp", ".orig", ".rej", ".patch", ".diff", ".suo", ".user",
            ".csproj", ".sln", ".vcxproj", ".filters", ".props", ".unity", ".uproject", ".blend1",
            ".gitignore", ".gitattributes", ".gitmodules", ".editorconfig", ".md", ".txt", ".json",
            ".yml", ".yaml", ".xml", ".html", ".css", ".js", ".ts", ".csv", ".ini", ".cfg", ".png-meta",
        };

        // What GitHub's API answers, read as data rather than as a model of GitHub: the properties the
        // generator needs and nothing else, so an API that adds or renames a field cannot break it. They are
        // properties, not fields, because Newtonsoft writes them - and a field that only reflection ever
        // assigns is what the compiler's CS0649 "never assigned" warning is for.
        private sealed class RepoInfo
        {
            [JsonProperty("default_branch")]
            public string DefaultBranch { get; set; }

            [JsonProperty("homepage")]
            public string Homepage { get; set; }

            [JsonProperty("description")]
            public string Description { get; set; }

            [JsonProperty("license")]
            public LicenseInfo License { get; set; }

            [JsonProperty("owner")]
            public OwnerInfo Owner { get; set; }
        }

        private sealed class LicenseInfo
        {
            [JsonProperty("spdx_id")]
            public string SpdxId { get; set; }

            [JsonProperty("url")]
            public string Url { get; set; }
        }

        private sealed class OwnerInfo
        {
            [JsonProperty("login")]
            public string Login { get; set; }
        }

        private sealed class CommitInfo
        {
            [JsonProperty("sha")]
            public string Sha { get; set; }
        }

        private sealed class TreeResponse
        {
            [JsonProperty("truncated")]
            public bool Truncated { get; set; }

            [JsonProperty("tree")]
            public List<TreeEntry> Tree { get; set; }
        }

        private sealed class TreeEntry
        {
            [JsonProperty("path")]
            public string Path { get; set; }

            /// <summary>git's file mode; <c>120000</c> is a symbolic link, which has no downloadable bytes.</summary>
            [JsonProperty("mode")]
            public string Mode { get; set; }

            /// <summary><c>blob</c>, <c>tree</c> (a folder) or <c>commit</c> (a submodule).</summary>
            [JsonProperty("type")]
            public string Type { get; set; }

            [JsonProperty("size")]
            public long Size { get; set; }
        }

        /// <summary>How the cataloged files are grouped into packs.</summary>
        public enum PackGrouping
        {
            /// <summary>One pack per top-level folder of the scanned folder. The default.</summary>
            PerTopLevelFolder,
            /// <summary>One pack per file type - materials together, models together.</summary>
            PerFileType,
            /// <summary>Everything in the catalog is one pack.</summary>
            SinglePack,
            /// <summary>
            /// One pack per asset, so a user can take one thing and leave the rest. The unit is the asset, not
            /// the file: the maps of one material (<see cref="MaterialRoleDetector.SetStemOf"/>: same folder, same
            /// stem) are one pack, because a lone roughness map is neither installable nor a material, while each
            /// resolution tier stays its own pack - 2k and 4k are separate downloads on purpose.
            /// </summary>
            PerAsset,
        }

        /// <summary>What the user asked for, as the dialog collected it.</summary>
        public sealed class Request
        {
            /// <summary>Repository, as typed: a URL, <c>owner/repo</c>, or either with a <c>/tree/ref</c>.</summary>
            public string RepoInput;

            /// <summary>Repository folder to catalog. Empty scans the whole repository.</summary>
            public string Folder = string.Empty;

            /// <summary>Also catalog asset sources (textures, models, audio, shaders, scripts).</summary>
            public bool IncludeAssetSources;

            /// <summary>How to group the files into packs.</summary>
            public PackGrouping Grouping = PackGrouping.PerTopLevelFolder;

            /// <summary>Manifest identity and version; defaults are derived from the repository.</summary>
            public string SourceName;
            public string SourceId;
            public string Version = "1.0.0";
            public string License;
            public string Author;

            /// <summary>
            /// Test hook: read at most this many files instead of <see cref="MaxCatalogFiles"/>, so a live
            /// harness can exercise the whole flow against a big repository without its cost. 0 = the cap.
            /// </summary>
            public int CatalogFileLimitOverride;
        }

        /// <summary>One file that made it into the catalog.</summary>
        public sealed class CatalogedFile
        {
            /// <summary>Path inside the repository, as git stores it ('/' separated).</summary>
            public string RepoPath;

            /// <summary>Path written to the manifest, relative to its pack.</summary>
            public string PackPath;

            /// <summary>Folder the file was grouped into (empty = the scanned folder itself).</summary>
            public string GroupKey;

            /// <summary>File extension, kept so a later pass can tell an image from a model by name.</summary>
            public string Extension;

            public FileAssetType Type;

            /// <summary>What said so: the engine type name from the file, or the extension.</summary>
            public string TypeBasis;

            /// <summary>The URL the manifest publishes - raw, or the LFS host when the blob was a pointer.</summary>
            public string Url;

            /// <summary>True when <see cref="Url"/> serves Git LFS content rather than the committed blob.</summary>
            public bool UsesLfsContent;

            /// <summary>Bytes of the file, from the tree listing.</summary>
            public long Size;
        }

        /// <summary>One file the catalog left out, with the reason shown to the user.</summary>
        public sealed class SkippedFile
        {
            public string RepoPath;
            public string Reason;
        }

        /// <summary>
        /// The skipped list compressed into what a person can actually read: one row per reason, most
        /// frequent first, with a few example paths.
        /// <para>
        /// A repository can skip thousands of files, and every one of them has a reason - but the question a
        /// publisher asks is "is there something I should care about in there", and that is answered by the
        /// reasons, not by the four-thousandth <c>.json</c>. Nothing is hidden by this: the full list stays on
        /// <see cref="Catalog.Skipped"/>, and the window logs every group with its paths.
        /// </para>
        /// </summary>
        public sealed class SkipSummary
        {
            public string Reason;
            public int Count;

            /// <summary>Up to three paths spread through the group, so the samples are not all one folder.</summary>
            public string Examples;

            public static List<SkipSummary> Summarize(List<SkippedFile> skipped)
            {
                var rows = new List<SkipSummary>();
                if (skipped == null)
                    return rows;

                foreach (var group in skipped.GroupBy(s => s.Reason).OrderByDescending(g => g.Count()))
                {
                    var paths = group.Select(s => s.RepoPath).ToList();
                    rows.Add(new SkipSummary
                    {
                        Reason = group.Key,
                        Count = paths.Count,
                        Examples = string.Join(", ", SamplePaths(paths, 3)),
                    });
                }
                return rows;
            }

            /// <summary>
            /// A spread through the list rather than its first items: a group whose three samples come from
            /// one folder tells you nothing about the forty other folders it covers.
            /// </summary>
            private static IEnumerable<string> SamplePaths(List<string> paths, int count)
            {
                if (paths.Count <= count)
                    return paths;
                var picked = new List<string>(count);
                for (int i = 0; i < count; i++)
                    picked.Add(paths[(int)((i * (paths.Count - 1L)) / (count - 1))]);
                return picked;
            }
        }

        /// <summary>A file the repository holds, recognised as worth reading but not yet read.</summary>
        private sealed class Candidate
        {
            public string RepoPath;
            public long Size;
            public string Extension;
            public bool IsFlaxAsset;
            public bool AsSourceAsset;
        }

        /// <summary>The outcome of a scan: what the repository is, and what was cataloged and left out.</summary>
        public sealed class Catalog
        {
            public GitHubRepo Repo;
            public string RefUsed;
            public string CommitSha;
            public string RepoDescription;
            public string RepoHomepage;
            public string RepoLicense;
            public string RepoLicenseUrl;
            public string OwnerLogin;

            /// <summary>The folder actually scanned; empty for the whole repository.</summary>
            public string Folder;

            /// <summary>Blobs the tree listed, before any filtering.</summary>
            public int TotalBlobs;

            /// <summary>Blobs left out because they sit outside <see cref="Folder"/>.</summary>
            public int OutsideFolderCount;

            /// <summary>The cataloged files, in repository path order.</summary>
            public List<CatalogedFile> Files = new List<CatalogedFile>();

            /// <summary>Everything the repository held that was not cataloged, with its reason.</summary>
            public List<SkippedFile> Skipped = new List<SkippedFile>();

            /// <summary>Cataloged count per <see cref="FileAssetType"/>, for the summary line.</summary>
            public Dictionary<FileAssetType, int> TypeCounts = new Dictionary<FileAssetType, int>();

            /// <summary>True when any URL publishes Git LFS content, so the summary can say so.</summary>
            public bool HasLfsFiles;

            /// <summary>True when the catalog stopped at <see cref="MaxCatalogFiles"/>.</summary>
            public bool ReachedFileLimit;

            /// <summary>Files that install as code - the trust note the UI owes the user.</summary>
            public bool InstallsCode;
        }

        private readonly HttpClient _client;

        public ManifestGeneratorService()
        {
            // The polite contract with an asset host starts with saying who is asking (HttpIdentity), and
            // 30s covers a slow prefix read on a cold CDN without hanging a dialog.
            _client = HttpIdentity.NewClient(TimeSpan.FromSeconds(30));
        }

        /// <summary>
        /// Reads a repository and builds its catalog: list the tree, recognise the assets, read the first
        /// bytes of each one, decide the type. Reports progress as fractions of the whole flow, because the
        /// dialog shows a bar and a file-by-file count is the only honest estimate of a scan's time.
        /// </summary>
        /// <exception cref="GeneratorException">A one-line, user-readable reason to stop.</exception>
        public async Task<Catalog> ScanAsync(Request request, IProgress<(float, string)> progress, CancellationToken ct)
        {
            if (request == null)
                throw new GeneratorException("Nothing to catalog.");

            if (!GitHubRepo.TryParse(request.RepoInput, out var repo, out var parseError))
                throw new GeneratorException(parseError);

            var folder = NormalizeFolder(request.Folder);
            if (folder != null && folder.Item2 != null)
                throw new GeneratorException(folder.Item2);
            var folderPrefix = folder.Item1;

            Report(progress, 0.02f, $"Reading {repo.FullName}...");
            var info = await GetJsonAsync<RepoInfo>(repo.ApiRepositoryUrl, MaxMetadataBodyBytes,
                $"GitHub has no repository '{repo.FullName}'. Is it public? This plugin sends no credentials, so a private repository is not readable.", ct);

            var reference = repo.RequestedRef;
            if (string.IsNullOrEmpty(reference))
            {
                reference = info?.DefaultBranch;
                if (string.IsNullOrEmpty(reference))
                    throw new GeneratorException($"GitHub reported no default branch for '{repo.FullName}'.");
                if (!GitSafety.IsValidRefName(reference))
                    throw new GeneratorException($"The default branch name '{reference}' is not usable here.");
            }

            Report(progress, 0.06f, $"Resolving '{reference}' to a commit...");
            var commit = await GetJsonAsync<CommitInfo>(repo.ApiCommitUrl(reference), MaxMetadataBodyBytes,
                $"GitHub has no branch or tag '{reference}' in '{repo.FullName}'.", ct);
            if (commit == null || string.IsNullOrEmpty(commit.Sha))
                throw new GeneratorException($"'{reference}' did not resolve to a commit in '{repo.FullName}'.");
            var commitSha = commit.Sha;

            Report(progress, 0.10f, $"Listing the files of {Short(commitSha)}...");
            var tree = await GetJsonAsync<TreeResponse>(repo.ApiTreeUrl(commitSha), MaxTreeBodyBytes,
                $"GitHub could not list the files of '{repo.FullName}' at '{reference}'.", ct);
            if (tree?.Tree == null)
                throw new GeneratorException($"GitHub returned no file listing for '{repo.FullName}' at '{reference}'.");
            if (tree.Truncated)
                throw new GeneratorException(
                    $"GitHub truncated its listing of '{repo.FullName}' - the repository is too large to catalog in one pass. Catalog a folder inside it instead of the whole repository.");

            var catalog = new Catalog
            {
                Repo = repo,
                RefUsed = reference,
                CommitSha = commitSha,
                Folder = folderPrefix ?? string.Empty,
                RepoDescription = Trim(info?.Description, 500),
                RepoHomepage = Trim(info?.Homepage, 300),
                RepoLicense = UsableLicense(info?.License),
                RepoLicenseUrl = Trim(info?.License?.Url, 300),
                OwnerLogin = Trim(info?.Owner?.Login, 120),
            };

            // 1. Recognise. Everything that is not a file, not in scope, or not a possible asset is answered
            //    here, with a reason, so the read stage below only ever spends requests on candidates.
            var candidates = new List<Candidate>();
            foreach (var entry in tree.Tree)
            {
                ct.ThrowIfCancellationRequested();
                if (entry == null || string.IsNullOrWhiteSpace(entry.Path))
                    continue;

                // Only blobs are files: a tree entry is a folder, and a commit is a submodule.
                if (!string.Equals(entry.Type, "blob", StringComparison.OrdinalIgnoreCase))
                    continue;
                // 120000 is a symlink; a raw URL for it serves the link text, not the target.
                if (string.Equals(entry.Mode, "120000", StringComparison.OrdinalIgnoreCase))
                {
                    AddSkipped(catalog, entry.Path, "it is a symbolic link, so its URL serves the link, not the file.");
                    continue;
                }

                catalog.TotalBlobs++;

                var path = entry.Path.Replace('\\', '/').TrimStart('/');
                if (GitSafety.ContainsTraversal(path) || path.IndexOf(':') >= 0 || path.StartsWith("."))
                {
                    // A tree path is remote data. Traversal is refused outright (it would be a path the
                    // installer rejects anyway); a root dotfile (.github, .gitignore) is never content.
                    if (GitSafety.ContainsTraversal(path))
                        AddSkipped(catalog, path, "its path escapes the project.");
                    else if (path.IndexOf(':') >= 0)
                        AddSkipped(catalog, path, "its path contains a ':'.");
                    else
                        AddSkipped(catalog, path, "it is repository plumbing, not content.");
                    continue;
                }

                if (!string.IsNullOrEmpty(folderPrefix) && !StartsUnder(path, folderPrefix))
                {
                    catalog.OutsideFolderCount++;
                    continue;
                }

                if (IsBuildOutput(path))
                {
                    AddSkipped(catalog, path, "it sits in a build-output folder.");
                    continue;
                }

                var ext = ExtensionOf(path);
                if (NeverAssetExtensions.Contains(ext))
                {
                    AddSkipped(catalog, path, $"'{ext}' is not an asset.");
                    continue;
                }

                var isFlax = FlaxAssetTypeCatalog.IsFlaxAssetExtension(ext);
                var isAsset = isFlax || IsAlwaysAssetExtension(ext);
                if (!isAsset && !request.IncludeAssetSources)
                {
                    AddSkipped(catalog, path, "an asset source, and sources are not included (turn on \"Include asset sources\" to catalog it).");
                    continue;
                }
                if (!isAsset && !FlaxAssetTypeCatalog.IsImageExtension(ext) && !IsKnownSourceExtension(ext))
                {
                    AddSkipped(catalog, path, $"'{ext}' is not a Flax asset this plugin knows how to catalog.");
                    continue;
                }

                candidates.Add(new Candidate
                {
                    RepoPath = path,
                    Size = entry.Size,
                    Extension = ext,
                    IsFlaxAsset = isFlax,
                    AsSourceAsset = !isAsset,
                });
            }

            // 2. Cap before the network, not after: the cap is about how much of somebody's repository this
            //    one scan reads.
            candidates.Sort((a, b) => string.CompareOrdinal(a.RepoPath, b.RepoPath));
            var limit = request.CatalogFileLimitOverride > 0
                ? Math.Min(request.CatalogFileLimitOverride, MaxCatalogFiles)
                : MaxCatalogFiles;
            if (candidates.Count > limit)
            {
                catalog.ReachedFileLimit = true;
                for (int i = limit; i < candidates.Count; i++)
                    AddSkipped(catalog, candidates[i].RepoPath, $"the catalog stopped at {limit:N0} files (a manifest publishes that many download URLs at most).");
                candidates.RemoveRange(limit, candidates.Count - limit);
            }

            // 3. Read. One prefix per candidate, against the exact URL the manifest would publish.
            var total = Math.Max(1, candidates.Count);
            var done = 0;
            var results = new CatalogedFile[candidates.Count];
            var skipped = new string[candidates.Count];
            using (var gate = new SemaphoreSlim(MaxConcurrency))
            {
                var tasks = new Task[candidates.Count];
                for (int i = 0; i < candidates.Count; i++)
                {
                    var index = i;
                    tasks[i] = Task.Run(async () =>
                    {
                        await gate.WaitAsync(ct);
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            var candidate = candidates[index];
                            var outcome = await ReadOneAsync(repo, commitSha, folderPrefix, candidate, ct);
                            results[index] = outcome.file;
                            skipped[index] = outcome.reason;
                        }
                        finally
                        {
                            var read = Interlocked.Increment(ref done);
                            gate.Release();
                            // 0.10..0.95 of the bar is the read stage; the count is the only useful estimate.
                            Report(progress, 0.10f + 0.85f * read / total,
                                $"Identified {read:N0} of {total:N0} files...");
                        }
                    }, ct);
                }

                try
                {
                    await Task.WhenAll(tasks);
                }
                catch (OperationCanceledException)
                {
                    // Task.Run with a token also refuses to *start* work after a cancel, which surfaces as
                    // an cancellation on a task that never ran; the scan is over either way.
                    throw;
                }
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                var file = results[i];
                if (file != null)
                    catalog.Files.Add(file);
                else
                    AddSkipped(catalog, candidates[i].RepoPath, skipped[i] ?? "its bytes could not be read.");
            }

            // 4. Decide the one type that needs to know its neighbours: a loose image is a texture, unless
            //    the folder it sits in is a texture set, in which case it is material input.
            FinalizeTextureSets(catalog);
            Summarise(catalog);

            catalog.Files.Sort((a, b) => string.CompareOrdinal(a.RepoPath, b.RepoPath));
            catalog.Skipped.Sort((a, b) => string.CompareOrdinal(a.RepoPath, b.RepoPath));

            if (catalog.Files.Count == 0)
            {
                var firstSkip = catalog.Skipped.Count > 0 ? $" First skipped: {catalog.Skipped[0].RepoPath} - {catalog.Skipped[0].Reason}" : string.Empty;
                throw new GeneratorException($"No catalogable Flax asset found in {(string.IsNullOrEmpty(catalog.Folder) ? repo.FullName : repo.FullName + "/" + catalog.Folder)}.{firstSkip}");
            }

            Report(progress, 1f, $"Cataloged {catalog.Files.Count:N0} file(s).");
            return catalog;
        }

        /// <summary>
        /// Decides the one type that cannot be known from a file alone. A <c>.png</c> is a texture on its
        /// own, and material input when it is part of a PBR set - and the plugin builds a material from a
        /// pack only when its files are typed <see cref="FileAssetType.MaterialTextures"/>, so this choice
        /// is the difference between a generated texture pack that installs flat and one that arrives with a
        /// working material.
        /// <para>
        /// The rule is the plugin's own, applied at generation time rather than at install time: an image
        /// becomes <c>MaterialTextures</c> when its name carries a recognised PBR role
        /// (<see cref="FlaxAssetTypeCatalog.TryFromTextureRole"/>) and its folder holds no built asset that
        /// what it is. A folder of <c>*_BaseColor.png</c>/<c>*_Normal.png</c> therefore catalogs the way
        /// the same set would be written by hand; a folder of UI icons keeps its type, because promoting
        /// those would make the installer hunt for roles that are not there. Only the author knows whether a
        /// folder is a texture set, and the naming convention is how they say so - which is why the role has
        /// to be in the name and the type is never guessed from the fact that several images share a folder.
        /// </para>
        /// </summary>
        private static void FinalizeTextureSets(Catalog catalog)
        {
            // Which folders already hold something that says what it is: a built asset in the folder means
            // the images beside it are its inputs or its leftovers, not a set waiting for a material.
            var builtFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in catalog.Files)
            {
                if (!FlaxAssetTypeCatalog.IsImageExtension(file.Extension))
                    builtFolders.Add(file.GroupKey ?? string.Empty);
            }

            foreach (var file in catalog.Files)
            {
                if (file.Type != FileAssetType.Texture || !FlaxAssetTypeCatalog.IsImageExtension(file.Extension))
                    continue;
                var group = file.GroupKey ?? string.Empty;
                if (builtFolders.Contains(group))
                {
                    file.TypeBasis = "its extension (a texture sitting beside built assets in the same folder, so it stays a plain texture)";
                    continue;
                }

                // The catalog owns the mapping decision; this service owns only the pack-level question of
                // whether a folder of images is a texture set at all.
                if (!FlaxAssetTypeCatalog.TryFromTextureRole(Path.GetFileName(file.RepoPath), out var role, out _))
                {
                    file.TypeBasis = "its extension (no PBR role in its name, so it stays a plain texture rather than material input)";
                    continue;
                }

                file.Type = role.Type;
                file.TypeBasis = $"{role.Note}, in a folder holding no built assets (installing it builds a material)";
            }
        }

        /// <summary>Per-type counts and the two flags the summary line and the trust note read.</summary>
        private static void Summarise(Catalog catalog)
        {
            catalog.TypeCounts.Clear();
            catalog.HasLfsFiles = false;
            catalog.InstallsCode = false;
            foreach (var file in catalog.Files)
            {
                catalog.TypeCounts.TryGetValue(file.Type, out var count);
                catalog.TypeCounts[file.Type] = count + 1;
                if (file.UsesLfsContent)
                    catalog.HasLfsFiles = true;
                // The window's install gate (`FlaxAssetManagerWindow.PackInstallsCode`) is the definition of
                // "this installs code" in this plugin: a Script file, or a plugin project clone. The scan
                // reports the same thing under the same word rather than inventing a wider one - imported
                // assets are already covered by the install confirmation for the pack itself.
                if (file.Type == FileAssetType.Script)
                    catalog.InstallsCode = true;
            }
        }

        /// <summary>
        /// Reads the first <see cref="PrefixBytes"/> of one candidate and decides whether it is catalogable.
        /// The URL asked is the one the manifest would publish, so the answer covers both questions the
        /// generator would otherwise have to guess: does this URL serve the file, and what file is it.
        /// </summary>
        private async Task<(CatalogedFile file, string reason)> ReadOneAsync(GitHubRepo repo, string commitSha, string folder, Candidate candidate, CancellationToken ct)
        {
            var url = repo.RawUrl(commitSha, candidate.RepoPath);
            var read = await HttpStream.ReadPrefixAsync(_client, url, PrefixBytes, ct);
            if (!read.Ok)
                return (null, ReadFailure(read));

            var bytes = read.Bytes;
            var length = read.Length;

            // A Git LFS pointer is the committed bytes; the content lives behind the media host. Ask that
            // one file once more, and only publish a URL that answers with the asset itself.
            var usesLfs = false;

            // How big the thing behind the URL is, as the host itself said in its Content-Range. For a file
            // stored with Git LFS this is the only true number available: git's listing reports the size of
            // the 130-byte pointer, and a pack described as "0.02 MB" that turns out to be 400 MB of
            // textures is a lie told by the generator about its own output.
            long? servedBytes = read.TotalBytes;
            if (FlaxAssetFormat.IsGitLfsPointer(bytes, length))
            {
                var media = await HttpStream.ReadPrefixAsync(_client, repo.MediaUrl(commitSha, candidate.RepoPath), PrefixBytes, ct);
                if (!media.Ok)
                    return (null, $"it is stored with Git LFS, and its LFS content could not be read ({ReadFailure(media)}).");
                if (FlaxAssetFormat.IsGitLfsPointer(media.Bytes, media.Length))
                    return (null, "it is a Git LFS pointer that GitHub still answers with a pointer, so its content is not downloadable from the repository.");
                usesLfs = true;
                bytes = media.Bytes;
                length = media.Length;
                servedBytes = media.TotalBytes;
            }

            if (length == 0)
                return (null, "its URL served no bytes.");

            FlaxAssetTypeCatalog.Decision decision;
            if (candidate.IsFlaxAsset)
            {
                if (!FlaxAssetFormat.TryReadAssetTypeName(bytes, length, out var assetTypeName, out var headerVersion, out var headerReason))
                    return (null, $"the .flax asset could not be identified: {headerReason}");
                if (!FlaxAssetTypeCatalog.TryFromAssetTypeName(assetTypeName, out decision, out var mapReason))
                    return (null, mapReason);
                _ = headerVersion; // the version is in the reason text when it mattered; nothing else uses it
            }
            else if (!FlaxAssetTypeCatalog.TryFromExtension(candidate.Extension, out decision, out var extReason))
            {
                return (null, extReason);
            }

            // A pack of loose texture sources is the one case where an image means "build a material from
            // these" - and only when the folder holds no built asset that already says what it is.
            var type = decision.Type;
            var basis = decision.Note;
            var file = new CatalogedFile
            {
                RepoPath = candidate.RepoPath,
                GroupKey = TopFolderOf(folder, candidate.RepoPath),
                Extension = candidate.Extension,
                Type = type,
                TypeBasis = basis,
                Url = usesLfs ? repo.MediaUrl(commitSha, candidate.RepoPath) : repo.RawUrl(commitSha, candidate.RepoPath),
                UsesLfsContent = usesLfs,
                Size = servedBytes ?? candidate.Size,
            };
            return (file, null);
        }

        /// <summary>The one readable sentence a failed prefix read deserves.</summary>
        private static string ReadFailure(HttpStream.PrefixReadResult read)
        {
            if (read.NotFound)
                return "GitHub has no file at its URL (404)";
            if (read.RateLimited)
                return "GitHub rate-limited these downloads; try again in a few minutes";
            return $"its URL answered {(int)read.Status}";
        }

        private async Task<T> GetJsonAsync<T>(string url, long maxBytes, string notFoundMessage, CancellationToken ct) where T : class
        {
            try
            {
                // GitHub's API answers JSON for any Accept it is not told otherwise; the version header is
                // what pins the shape of the answer so a future API change is a fetch error, not a wrong
                // manifest.
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    // The versioned Accept is what pins the shape of the answer: an API that changes what
                    // `tree` means should fail the fetch, not silently produce a manifest of the wrong files.
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                    using (var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        if (response.StatusCode == HttpStatusCode.NotFound)
                            throw new GeneratorException(notFoundMessage);
                        if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)429)
                            throw new GeneratorException(
                                "GitHub's rate limit for these requests is used up (unauthenticated requests are limited per hour). Wait a few minutes and try again.");
                        if (!response.IsSuccessStatusCode)
                            throw new GeneratorException($"GitHub answered {(int)response.StatusCode} for {Shorten(url)}.");

                        var json = await ReadCappedTextAsync(response, maxBytes, url, ct);
                        var parsed = JsonConvert.DeserializeObject<T>(json);
                        if (parsed == null)
                            throw new GeneratorException($"GitHub returned something unreadable for {Shorten(url)}.");
                        return parsed;
                    }
                }
            }
            catch (GeneratorException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (JsonException e)
            {
                throw new GeneratorException($"GitHub's answer for {Shorten(url)} is not the JSON expected ({e.Message}).");
            }
            catch (HttpRequestException e)
            {
                throw new GeneratorException($"Could not reach {Shorten(url)} ({e.Message}).");
            }
        }

        private static async Task<string> ReadCappedTextAsync(HttpResponseMessage response, long maxBytes, string url, CancellationToken ct)
        {
            var declared = response.Content.Headers.ContentLength;
            if (declared.HasValue && declared.Value > maxBytes)
                throw new GeneratorException($"GitHub's answer for {Shorten(url)} is larger than the {maxBytes / (1024L * 1024L)} MiB limit.");

            using (var stream = await response.Content.ReadAsStreamAsync())
            using (var buffer = new MemoryStream(declared.HasValue ? (int)Math.Min(declared.Value, maxBytes) : 81920))
            {
                var chunk = new byte[81920];
                long total = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(chunk, 0, chunk.Length, ct);
                    if (read <= 0)
                        break;
                    total += read;
                    if (total > maxBytes)
                        throw new GeneratorException($"GitHub's answer for {Shorten(url)} is larger than the {maxBytes / (1024L * 1024L)} MiB limit.");
                    await buffer.WriteAsync(chunk, 0, read, ct);
                }
                return Encoding.UTF8.GetString(buffer.ToArray());
            }
        }

        /// <summary>
        /// Groups a catalog into a manifest. Pure: it does no I/O, so changing the grouping or the
        /// identity fields costs no requests, and the same catalog can be re-manifested until it reads
        /// right.
        /// </summary>
        public AssetSourceManifest BuildManifest(Catalog catalog, Request request)
        {
            if (catalog?.Files == null || catalog.Files.Count == 0)
                throw new GeneratorException("Nothing to write: the catalog is empty.");
            if (request == null)
                throw new GeneratorException("Nothing to write: no request.");

            var version = SafeVersion(request.Version);
            var license = Trim(FirstNonEmpty(request.License, catalog.RepoLicense), 120);
            var author = Trim(FirstNonEmpty(request.Author, catalog.OwnerLogin), 120);

            // Group, then give every group a stable, unique, installable id.
            var groups = new List<(string Key, string Label, List<CatalogedFile> Files)>();
            var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var file in catalog.Files)
            {
                var key = GroupKeyOf(catalog, file, request.Grouping);
                if (!byKey.TryGetValue(key, out var index))
                {
                    index = groups.Count;
                    byKey.Add(key, index);
                    // The label is taken from the first file of the group, which for "each asset" is where the
                    // author's own casing survives: the key itself is lower-cased to make "Brick" and "brick"
                    // one asset rather than two packs differing only in case.
                    groups.Add((key, GroupLabelOf(key, request.Grouping, catalog, file), new List<CatalogedFile>()));
                }
                groups[index].Files.Add(file);
            }

            var manifest = new AssetSourceManifest
            {
                SourceName = Trim(FirstNonEmpty(request.SourceName, catalog.Repo.Repo), 120),
                SourceId = PackNaming.Id(FirstNonEmpty(request.SourceId, $"{catalog.Repo.Owner}.{catalog.Repo.Repo}"), "generated-source"),
                SourceVersion = version,
                HomepageUrl = catalog.Repo.HtmlFileUrl(catalog.CommitSha, catalog.Folder),
                Description = Trim(catalog.RepoDescription, 500),
                Author = string.IsNullOrEmpty(author) ? null : author,
                LicenseUrl = string.IsNullOrEmpty(catalog.RepoLicenseUrl) ? null : catalog.RepoLicenseUrl,
                Assets = new List<PackEntry>(),
            };
            if (!string.IsNullOrEmpty(catalog.RepoHomepage))
                manifest.Website = catalog.RepoHomepage;

            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var id = PackNaming.UniqueId(PackIdFor(catalog, group, request.Grouping), usedIds);
                var pack = new PackEntry
                    {
                        Id = id,
                        Name = Trim(group.Label, 120),
                        Version = version,
                        PackType = PackType.AssetPack,
                        Category = Trim(GroupCategory(request.Grouping, group.Key, group.Files[0]), 120),
                        Description = BuildPackDescription(catalog, group.Files),
                        License = string.IsNullOrEmpty(license) ? null : license,
                        LicenseUrl = string.IsNullOrEmpty(catalog.RepoLicenseUrl) ? null : catalog.RepoLicenseUrl,
                        Author = string.IsNullOrEmpty(author) ? null : author,
                        Files = new List<FileEntry>(),
                    };

                // Every path in the pack is measured from one root: the folder the pack stands for. For
                // "each asset" that is the asset's own folder, so the pack holds the file and nothing else.
                var packRoot = PackRootOf(catalog, group.Key, group.Files, request.Grouping);
                foreach (var file in group.Files)
                {
                    pack.Files.Add(new FileEntry
                    {
                        Url = file.Url,
                        Path = RelativeToPack(file.RepoPath, packRoot),
                        Type = file.Type,
                    });
                }

                // The manifest's own proof of what it captured, in the one free-form field a reader of a
                // manifest actually looks at: a wrong version number is invisible, a wrong commit is not.
                var tags = new List<string> { "flaxassetmanager-generated", $"commit-{Short(catalog.CommitSha)}" };
                if (!string.IsNullOrEmpty(license))
                {
                    // The catalog's own convention: a tag names the license, because that is the field a
                    // user reads to find out whether they may repackage what they installed.
                    tags.Add(license.ToLowerInvariant());
                }
                pack.Tags = tags;

                manifest.Assets.Add(pack);
            }

            return manifest;
        }

        /// <summary>Serialises a manifest the way the plugin's own examples are written.</summary>
        public static string Serialize(AssetSourceManifest manifest)
        {
            return JsonConvert.SerializeObject(manifest, Formatting.Indented, new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore,
            });
        }

        private static string GroupKeyOf(Catalog catalog, CatalogedFile file, PackGrouping grouping)
        {
            switch (grouping)
            {
                case PackGrouping.PerFileType:
                    return file.Type.ToString();
                case PackGrouping.PerAsset:
                    return AssetUnitKeyOf(file);
                case PackGrouping.SinglePack:
                    return string.Empty;
                default:
                    // The read stage already put every file in its top-level folder for the texture-set
                    // rule; grouping by folder is the same partition, so it reuses that key rather than
                    // recomputing it and risking the two disagreeing.
                    return file.GroupKey ?? TopFolderOf(catalog.Folder, file.RepoPath);
            }
        }

        private static string GroupLabelOf(string key, PackGrouping grouping, Catalog catalog = null, CatalogedFile first = null)
        {
            if (grouping == PackGrouping.PerFileType)
                return TypeGroupName(key);
            if (grouping == PackGrouping.PerAsset)
                return AssetUnitLabelOf(first, catalog);
            var leaf = LeafName(key);
            return string.IsNullOrEmpty(leaf) ? "Assets" : leaf;
        }

        /// <summary>
        /// The asset a file belongs to, as a grouping key: its folder and the asset's name, lower-cased so that
        /// maps differing only in case (<c>Brick_Albedo</c>, <c>brick_normal</c>) land in one pack instead of two
        /// packs whose names differ by nothing a user would notice.
        /// <para>
        /// The asset's name is the file name without its extension for everything except a PBR map, where the role
        /// token identifies the <i>file</i> and the rest of the name identifies the <i>asset</i>: three maps of one
        /// material share a key, and each resolution tier keeps its own (<c>brick_4k</c> vs <c>brick_2k</c>).
        /// </para>
        /// </summary>
        private static string AssetUnitKeyOf(CatalogedFile file)
        {
            var asset = AssetUnitNameOf(file);
            if (string.IsNullOrWhiteSpace(asset))
                asset = "material";   // a folder of maps named only by role is one material with no name of its own
            var folder = DirNameOf(file.RepoPath);
            return (folder.Length == 0 ? asset : folder + "/" + asset).ToLowerInvariant();
        }

        /// <summary>The asset name of a file, in the author's own casing: see <see cref="AssetUnitKeyOf"/>.</summary>
        private static string AssetUnitNameOf(CatalogedFile file)
        {
            var name = Path.GetFileName(file.RepoPath);
            return file.Type == FileAssetType.MaterialTextures
                       ? MaterialRoleDetector.SetStemOf(name)
                       : Path.GetFileNameWithoutExtension(name);
        }

        private static string AssetUnitLabelOf(CatalogedFile first, Catalog catalog)
        {
            if (first == null)
                return "Asset";
            var asset = AssetUnitNameOf(first);
            if (string.IsNullOrWhiteSpace(asset))
                asset = "Material";

            // One-per-asset means a long list, and a long list of assets named after their files runs into
            // names that repeat: every repository has its thumb.flax, its material.flax, its brick.png. Two rows
            // reading "Brick" cannot be told apart, so say which folder the asset is in - except when the folder
            // is the one the scan was scoped to (every row would carry the same suffix, which says nothing) or
            // the asset is already named after its folder.
            var folder = DirNameOf(first.RepoPath);
            var scan = catalog != null ? catalog.Folder ?? string.Empty : string.Empty;
            if (folder.Length > 0 && !folder.Equals(scan, StringComparison.OrdinalIgnoreCase))
            {
                var leaf = LeafName(folder);
                if (leaf.Length > 0 && !asset.EndsWith(leaf, StringComparison.OrdinalIgnoreCase))
                    return asset + " (" + leaf + ")";
            }

            return asset;
        }

        /// <summary>The folder part of a repository path; <c>""</c> for a file sitting at the repository root.</summary>
        private static string DirNameOf(string repoPath)
        {
            if (string.IsNullOrEmpty(repoPath))
                return string.Empty;
            var slash = repoPath.LastIndexOf('/');
            return slash < 0 ? string.Empty : repoPath.Substring(0, slash);
        }

        private static string GroupCategory(PackGrouping grouping, string key, CatalogedFile first = null)
        {
            if (grouping == PackGrouping.PerFileType)
                return TypeGroupName(key);
            // Per-asset packs carry their type as their category: the name says which asset, the category says
            // what kind of thing it is, and the browser's category chip is the only place either is visible.
            if (grouping == PackGrouping.PerAsset)
                return TypeGroupName(first != null ? first.Type.ToString() : string.Empty);
            return grouping == PackGrouping.SinglePack ? null : (string.IsNullOrEmpty(key) ? null : key);
        }

        /// <summary>
        /// The id of one pack: its type for "by type", its folder for "by folder", and for "each asset" the
        /// folder and the asset together, so two assets sharing a file name get ids that say which is which
        /// (<c>thumb</c> and <c>Wood_thumb</c>) instead of <c>thumb</c> and <c>thumb-2</c>. The id names the
        /// folder the install lands in, which is the only place a user ever sees it.
        /// </summary>
        private static string PackIdFor(Catalog catalog, (string Key, string Label, List<CatalogedFile> Files) group, PackGrouping grouping)
        {
            if (grouping == PackGrouping.PerFileType)
                return group.Key;
            if (grouping == PackGrouping.PerAsset && group.Files.Count > 0)
            {
                // Casing comes from the file, like the other groupings' ids do: the lower-cased key is what
                // merges "Rock_Normal" and "rock_albedo" into one asset, and folding that identity into the id
                // would quietly rename an entry whenever the catalog order picks a differently-cased first file.
                var asset = AssetUnitNameOf(group.Files[0]);
                var folder = LeafName(RelativeFolderOf(catalog, group.Files[0].RepoPath));
                return PackNaming.Id(string.IsNullOrEmpty(folder) ? asset : folder + "_" + asset, catalog.Repo.Repo);
            }

            return PackNaming.Id(LeafName(group.Key), catalog.Repo.Repo);
        }

        /// <summary>The folder of a repository path, measured from the folder the scan was scoped to.</summary>
        private static string RelativeFolderOf(Catalog catalog, string repoPath)
        {
            var folder = DirNameOf(repoPath);
            var scan = catalog != null ? catalog.Folder ?? string.Empty : string.Empty;
            if (scan.Length == 0)
                return folder;
            if (folder.Equals(scan, StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            var prefix = scan + "/";
            return folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? folder.Substring(prefix.Length) : folder;
        }

        /// <summary>Plural label for the file-type buckets, used as a pack name and category.</summary>
        private static string TypeGroupName(string typeName)
        {
            switch (typeName)
            {
                case "Material": return "Materials";
                case "MaterialNode": return "Material Nodes";
                case "Texture": return "Textures";
                case "MaterialTextures": return "Texture Sets";
                case "Model": return "Models";
                case "Prefab": return "Prefabs";
                case "AnimGraph": return "Animation";
                case "Audio": return "Audio";
                case "Shader": return "Shaders";
                case "Script": return "Scripts";
                default: return string.IsNullOrEmpty(typeName) ? "Assets" : typeName;
            }
        }

        /// <summary>
        /// The repository folder a pack stands for, which is what its file paths are measured from.
        /// <para>
        /// Both halves of the scan's address belong here: the folder the user scoped the scan to, and the
        /// group inside it. Leave the first half out and a scan of <c>Content</c> writes
        /// <c>Content/Rock.flax</c> for a file at the top of that folder - a path inside the pack that
        /// repeats a folder the pack already is, and the installer then lands it in
        /// <c>files/Content/Rock.flax</c>.
        /// </para>
        /// </summary>
        private static string PackRootOf(Catalog catalog, string groupKey, List<CatalogedFile> files, PackGrouping grouping)
        {
            var folder = catalog.Folder ?? string.Empty;
            // "Each asset" stands for one asset, so its root is the folder that asset lives in - not the folder
            // the scan was scoped to. Measuring from the scan folder instead would put every asset's whole path
            // inside its own pack (files/Rocks/Brick.flax for a pack that IS Brick), which is the same mistake
            // the folder grouping's double-prefix bug was, one level down.
            if (grouping == PackGrouping.PerAsset && files != null && files.Count > 0)
                return DirNameOf(files[0].RepoPath);
            if (grouping != PackGrouping.PerTopLevelFolder || string.IsNullOrEmpty(groupKey))
                return folder;
            return folder.Length == 0 ? groupKey : folder + "/" + groupKey;
        }

        /// <summary>
        /// The path written to the manifest: the file's position inside its pack, not inside the repository.
        /// The installer already places a pack's files under <c>&lt;dest&gt;/&lt;sourceId&gt;/&lt;packId&gt;/files/</c>,
        /// so a repo path written here verbatim would bury them in a copy of the repository's folders. A file
        /// that is somehow not under its pack's folder keeps its own name rather than producing a path that
        /// escapes the pack (which the installer's own guard would refuse anyway).
        /// </summary>
        private static string RelativeToPack(string repoPath, string packRoot)
        {
            if (string.IsNullOrEmpty(packRoot))
                return repoPath;
            var prefix = packRoot + "/";
            return repoPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? repoPath.Substring(prefix.Length)
                : Path.GetFileName(repoPath);
        }

        /// <summary>First folder under the scanned folder; empty when the file sits in the scanned folder.</summary>
        private static string TopFolderOf(string folder, string repoPath)
        {
            var rest = string.IsNullOrEmpty(folder) || repoPath.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)
                ? (string.IsNullOrEmpty(folder) ? repoPath : repoPath.Substring(folder.Length + 1))
                : repoPath;
            var slash = rest.IndexOf('/');
            return slash < 0 ? string.Empty : rest.Substring(0, slash);
        }

        private static string LeafName(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;
            var trimmed = path.TrimEnd('/');
            var slash = trimmed.LastIndexOf('/');
            return slash < 0 ? trimmed : trimmed.Substring(slash + 1);
        }

        private static string BuildPackDescription(Catalog catalog, List<CatalogedFile> files)
        {
            var bytes = 0L;
            foreach (var f in files)
                bytes += Math.Max(0, f.Size);
            var lfs = catalog.HasLfsFiles ? " Content served from a Git LFS pointer is fetched from GitHub's LFS host." : string.Empty;
            return Trim($"Cataloged from {catalog.Repo.FullName}@{Short(catalog.CommitSha)}: {files.Count:N0} file(s), {FormatBytes(bytes)}. URLs are pinned to that commit.{lfs}", 500);
        }

        /// <summary>
        /// Turns a repository folder into the prefix it filters by, or reports why it cannot. Compared as
        /// segments, ordinal: a folder filter is the one place the user says "look here", and a
        /// case-insensitive or fuzzy match would silently catalog a different folder than the one typed.
        /// </summary>
        private static Tuple<string, string> NormalizeFolder(string folder)
        {
            var text = (folder ?? string.Empty).Trim().Replace('\\', '/').Trim('/');
            if (text.Length == 0)
                return Tuple.Create<string, string>(string.Empty, null);
            if (GitSafety.ContainsTraversal(text))
                return Tuple.Create<string, string>(null, "The folder cannot contain '..'.");
            if (text.IndexOf(':') >= 0 || text.StartsWith("~"))
                return Tuple.Create<string, string>(null, "The folder must be a path inside the repository, like Content or Content/MyPack.");
            foreach (var segment in text.Split('/'))
            {
                if (segment.Length == 0 || segment == ".")
                    return Tuple.Create<string, string>(null, "The folder must be a path inside the repository, like Content or Content/MyPack.");
            }
            return Tuple.Create<string, string>(text, null);
        }

        private static bool StartsUnder(string path, string folderPrefix)
        {
            if (path.Equals(folderPrefix, StringComparison.Ordinal))
                return true;
            return path.StartsWith(folderPrefix + "/", StringComparison.Ordinal);
        }

        private static bool IsBuildOutput(string repoPath)
        {
            foreach (var segment in repoPath.Split('/'))
            {
                if (SkippedFolders.Contains(segment))
                    return true;
            }
            return false;
        }

        private static string ExtensionOf(string path)
        {
            var name = LeafName(path);
            var dot = name.LastIndexOf('.');
            if (dot < 0 || dot == name.Length - 1)
                return string.Empty;
            return name.Substring(dot);
        }

        /// <summary>Flax asset files that are not <c>.flax</c> - a prefab is an asset, not a source.</summary>
        private static bool IsAlwaysAssetExtension(string ext) =>
            string.Equals(ext, ".prefab", StringComparison.OrdinalIgnoreCase);

        private static bool IsKnownSourceExtension(string ext)
        {
            if (string.IsNullOrEmpty(ext))
                return false;
            return FlaxAssetTypeCatalog.TryFromExtension(ext, out _, out _);
        }

        private static void AddSkipped(Catalog catalog, string path, string reason)
        {
            if (string.IsNullOrEmpty(reason))
                return;
            catalog.Skipped.Add(new SkippedFile { RepoPath = path, Reason = reason });
        }

        /// <summary>
        /// A license GitHub reports is not always a license: "NOASSERTION" and "other" are GitHub saying it
        /// could not identify one, and a manifest that says <c>"license": "NOASSERTION"</c> tells a user the
        /// pack is licensed when the opposite is true.
        /// </summary>
        private static string UsableLicense(LicenseInfo license)
        {
            var spdx = Trim(license?.SpdxId, 120);
            if (string.IsNullOrEmpty(spdx))
                return null;
            if (spdx.Equals("NOASSERTION", StringComparison.OrdinalIgnoreCase) ||
                spdx.Equals("OTHER", StringComparison.OrdinalIgnoreCase))
                return null;
            return spdx;
        }

        private static string SafeVersion(string version)
        {
            var text = Trim(FirstNonEmpty(version, "1.0.0"), 40);
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                    c == '.' || c == '-' || c == '_' || c == '+')
                    sb.Append(c);
                else
                    sb.Append('-');
            }
            var safe = sb.ToString().Trim('.', '-', '_');
            return safe.Length == 0 ? "1.0.0" : safe;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v))
                    return v.Trim();
            }
            return string.Empty;
        }

        private static string Trim(string s, int max)
        {
            if (string.IsNullOrWhiteSpace(s))
                return null;
            var t = s.Trim();
            return t.Length <= max ? t : t.Substring(0, max).TrimEnd();
        }

        private static string Short(string sha) =>
            string.IsNullOrEmpty(sha) ? string.Empty : (sha.Length <= 8 ? sha : sha.Substring(0, 8));

        private static string Shorten(string url)
        {
            if (string.IsNullOrEmpty(url))
                return string.Empty;
            return url.Length <= 90 ? url : url.Substring(0, 90) + "...";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024)
                return $"{bytes} B";
            double mb = bytes / (1024.0 * 1024.0);
            if (mb < 1024)
                return $"{mb:0.##} MB";
            return $"{mb / 1024.0:0.##} GB";
        }

        private static void Report(IProgress<(float, string)> progress, float value, string message)
        {
            try
            {
                progress?.Report((Math.Max(0f, Math.Min(1f, value)), message));
            }
            catch
            {
                // A progress reporter is never the reason a scan should fail.
            }
        }

        public void Dispose()
        {
            _client?.Dispose();
        }

        /// <summary>A scan that stopped for a reason the user can act on, in one sentence.</summary>
        public sealed class GeneratorException : Exception
        {
            public GeneratorException(string message) : base(message)
            {
            }
        }
    }
}
