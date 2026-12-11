using System;
using System.Collections.Generic;
using System.Text;

namespace FlaxAssetManager.Core.Utils
{
    /// <summary>
    /// One GitHub repository, named the way this plugin needs it named: an owner, a repo, a ref, and
    /// URLs that can only be built out of validated pieces.
    /// <para>
    /// The manifest generator takes a repository the user types, and everything that follows is a URL:
    /// the tree listing that says what the repo holds, and one download URL per cataloged file, handed
    /// to another user's editor to install. A URL assembled by concatenating typed text is how a path
    /// with a <c>..</c>, a space, or a stray <c>#</c> silently changes which file a manifest points at, so
    /// a <see cref="GitHubRepo"/> is built once by <see cref="TryParse"/>, its owner and repo are checked
    /// against the character set GitHub itself allows, and the only way to get a URL out of it is through
    /// these methods. There is no field to write a path into.
    /// </para>
    /// <para>
    /// Two hosts serve the same path and are not interchangeable: <c>raw.githubusercontent.com</c> answers
    /// with the committed blob, which for a Git LFS-tracked asset is the ~130-byte pointer file, while
    /// <c>media.githubusercontent.com/media</c> answers with the LFS content behind it. Most Flax asset
    /// repos - the engine's own among them - track <c>.flax</c> files with LFS, so a generator that picks
    /// one host for the whole repo gets pointer files where materials belong. The choice is therefore per
    /// file, made by <see cref="FlaxAssetFormat.IsGitLfsPointer"/> on the bytes the URL actually served,
    /// and both builders live here so the pair cannot drift apart.
    /// </para>
    /// <para>
    /// Engine-free, like <see cref="GitSafety"/>: the parse is the part worth checking on its own.
    /// </para>
    /// </summary>
    public sealed class GitHubRepo
    {
        /// <summary>The REST API root the tree and ref lookups go to.</summary>
        public const string ApiRoot = "https://api.github.com";

        /// <summary>Serves the committed blob; for an LFS-tracked file that blob is the pointer.</summary>
        public const string RawHost = "https://raw.githubusercontent.com";

        /// <summary>Serves the Git LFS content a pointer refers to.</summary>
        public const string MediaHost = "https://media.githubusercontent.com/media";

        /// <summary>The only GitHub host a user may name: the API and media hosts below are its own.</summary>
        public const string WebHost = "github.com";

        /// <summary>How long a segment may be before it stops looking like a GitHub name.</summary>
        private const int MaxSegmentLength = 100;

        public GitHubRepo(string owner, string repo, string requestedRef = null)
        {
            Owner = owner;
            Repo = repo;
            RequestedRef = string.IsNullOrWhiteSpace(requestedRef) ? null : requestedRef.Trim();
        }

        /// <summary>Repository owner (user or org), as GitHub spells it.</summary>
        public string Owner { get; }

        /// <summary>Repository name, without the <c>.git</c> suffix.</summary>
        public string Repo { get; }

        /// <summary>
        /// The branch or tag the user asked for, or null for the repository's default. It is a
        /// <b>request</b>: the generator resolves it to a commit and puts the commit in the URLs, so a
        /// published manifest keeps pointing at the bytes it was generated from.
        /// </summary>
        public string RequestedRef { get; }

        /// <summary><c>owner/repo</c>, for messages and logs.</summary>
        public string FullName => Owner + "/" + Repo;

        /// <summary>The repository page, shown to the user and written to the manifest.</summary>
        public string HtmlUrl => $"https://{WebHost}/{Owner}/{Repo}";

        /// <summary>The repo's own git URL, for a plugin project the manifest could install.</summary>
        public string CloneUrl => HtmlUrl + ".git";

        /// <summary>Repository metadata: default branch, license, homepage.</summary>
        public string ApiRepositoryUrl => $"{ApiRoot}/repos/{Owner}/{Repo}";

        /// <summary>One commit's metadata: the sha a ref resolves to.</summary>
        public string ApiCommitUrl(string @ref) => $"{ApiRoot}/repos/{Owner}/{Repo}/commits/{EscapeSegment(@ref)}";

        /// <summary>
        /// The recursive tree of a commit - every path and blob size in the repo, in one request. The API
        /// answers for a branch or tag name too, but callers pass a resolved commit so the listing and the
        /// download URLs cannot describe different bytes.
        /// </summary>
        public string ApiTreeUrl(string @ref) => $"{ApiRoot}/repos/{Owner}/{Repo}/git/trees/{EscapeSegment(@ref)}?recursive=1";

        /// <summary>
        /// The committed blob at <paramref name="repoPath"/>: the bytes a non-LFS file's install downloads.
        /// </summary>
        public string RawUrl(string @ref, string repoPath) => BuildUrl(RawHost, @ref, repoPath);

        /// <summary>
        /// The Git LFS content behind the pointer that <see cref="RawUrl"/> served for
        /// <paramref name="repoPath"/>.
        /// </summary>
        public string MediaUrl(string @ref, string repoPath) => BuildUrl(MediaHost, @ref, repoPath);

        /// <summary>The repo page scrolled to one path, for a manifest's <c>homepageUrl</c>.</summary>
        public string HtmlFileUrl(string @ref, string repoPath) =>
            string.IsNullOrEmpty(repoPath)
                ? $"{HtmlUrl}/tree/{EscapeSegment(@ref)}"
                : $"{HtmlUrl}/blob/{EscapeSegment(@ref)}/{EscapePath(repoPath)}";

        private string BuildUrl(string host, string @ref, string repoPath)
        {
            if (string.IsNullOrEmpty(@ref))
                throw new InvalidOperationException("GitHubRepo: a download URL needs the ref to build it from.");
            return $"{host}/{Owner}/{Repo}/{EscapeSegment(@ref)}/{EscapePath(repoPath)}";
        }

        /// <summary>
        /// Reads a repository out of whatever the user typed: <c>owner/repo</c>,
        /// <c>github.com/owner/repo</c>, a full <c>https://</c> URL, with or without the <c>.git</c>
        /// suffix, and optionally a <c>/tree/&lt;ref&gt;</c> tail naming the branch or tag to catalog.
        /// </summary>
        /// <param name="input">The text the user typed.</param>
        /// <param name="repo">The parsed repository; null when this returns false.</param>
        /// <param name="error">What to tell the user, in one sentence, when this returns false.</param>
        public static bool TryParse(string input, out GitHubRepo repo, out string error)
        {
            repo = null;
            error = null;

            var text = (input ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                error = "Enter a GitHub repository.";
                return false;
            }

            // Accept the ssh form too - people copy it from the Clone button. It is only parsed for the
            // owner and the name; nothing here ever runs git, so the transport is irrelevant.
            if (text.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
                text = text.Substring("git@github.com:".Length);

            // Drop a scheme, and any host, after checking the host is github.com. An enterprise host
            // would need its own API and media hosts, and guessing those is how a manifest ends up
            // pointing at a server nobody agreed on.
            var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd >= 0)
            {
                var rest = text.Substring(schemeEnd + 3);
                var slash = rest.IndexOf('/');
                var host = slash < 0 ? rest : rest.Substring(0, slash);
                if (!string.Equals(host, WebHost, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Only {WebHost} repositories are supported (got a URL for '{TrimForMessage(host)}').";
                    return false;
                }
                text = slash < 0 ? string.Empty : rest.Substring(slash + 1);
            }
            else if (text.StartsWith($"{WebHost}/", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(WebHost.Length + 1);
            }

            text = text.Trim('/');
            if (text.Length == 0)
            {
                error = $"Enter a repository as {WebHost}/<owner>/<repo>, or <owner>/<repo>.";
                return false;
            }

            var segments = SplitNonEmpty(text, '/');
            if (segments.Count < 2)
            {
                error = $"'{TrimForMessage(text)}' is not a repository. Expected <owner>/<repo>, e.g. octocat/Hello-World.";
                return false;
            }

            var requestedRef = ReadRefSuffix(segments);

            var owner = StripGitSuffix(segments[0]);
            var name = StripGitSuffix(segments[1]);
            if (!IsValidSegment(owner))
            {
                error = $"'{TrimForMessage(segments[0])}' is not a GitHub owner name.";
                return false;
            }
            if (!IsValidSegment(name))
            {
                error = $"'{TrimForMessage(segments[1])}' is not a GitHub repository name.";
                return false;
            }
            if (requestedRef != null && !GitSafety.IsValidRefName(requestedRef))
            {
                error = $"'{TrimForMessage(requestedRef)}' is not a branch or tag name.";
                return false;
            }

            repo = new GitHubRepo(owner, name, requestedRef);
            return true;
        }

        /// <summary>
        /// Pulls a trailing <c>tree/&lt;ref&gt;</c> (or <c>tree/&lt;ref&gt;/&lt;path&gt;</c>) off the URL
        /// segments, so the Clone-button URL that names a folder still identifies the repo and the ref.
        /// The path part stays in <paramref name="segments"/> for the caller to offer as a folder filter.
        /// </summary>
        private static string ReadRefSuffix(List<string> segments)
        {
            for (int i = 2; i < segments.Count - 1; i++)
            {
                if (string.Equals(segments[i], "tree", StringComparison.OrdinalIgnoreCase))
                {
                    var reference = segments[i + 1];
                    segments.RemoveRange(i, 2);
                    return reference;
                }
            }
            return null;
        }

        /// <summary>
        /// GitHub's own character set for owner and repository names: letters, digits, <c>.</c>,
        /// <c>-</c>, <c>_</c>. No <c>..</c>, no leading or trailing dot, and no <c>.git</c> - each of which
        /// would otherwise survive into a URL as a segment that means something else.
        /// </summary>
        public static bool IsValidSegment(string segment)
        {
            if (string.IsNullOrEmpty(segment) || segment.Length > MaxSegmentLength)
                return false;
            if (segment[0] == '.' || segment[segment.Length - 1] == '.')
                return false;
            if (segment.IndexOf("..", StringComparison.Ordinal) >= 0)
                return false;
            if (string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase))
                return false;
            for (int i = 0; i < segment.Length; i++)
            {
                char c = segment[i];
                var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                         c == '.' || c == '-' || c == '_';
                if (!ok)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Percent-encodes one path segment, leaving the characters GitHub's own paths use readable. A
        /// Flax asset name is whatever an artist typed: spaces, brackets, accents and the odd
        /// <c>#</c> are all common, and an unencoded <c>#</c> truncates the URL at the fragment.
        /// <para>
        /// A segment made only of dots is written with its dots encoded, which is the one place this
        /// encoder refuses to be readable. A literal <c>..</c> in a URL is a directive: a client or an
        /// intermediary collapses it before the request is made, so a path that slipped past the caller's
        /// check would quietly ask for a different repository path than the one the scan cataloged. With
        /// the dots encoded it can only mean a file whose name is two dots - and git cannot store such a
        /// file, so nothing real is lost.
        /// </para>
        /// </summary>
        public static string EscapeSegment(string segment)
        {
            if (string.IsNullOrEmpty(segment))
                return string.Empty;

            // ".", "..", "...": every form of a dot segment, encoded rather than passed through.
            var allDots = true;
            for (int i = 0; i < segment.Length; i++)
            {
                if (segment[i] != '.')
                {
                    allDots = false;
                    break;
                }
            }
            if (allDots)
                return string.Concat(System.Linq.Enumerable.Repeat("%2E", segment.Length));
            var sb = new StringBuilder(segment.Length + 8);
            for (int i = 0; i < segment.Length;)
            {
                char c = segment[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                    c == '-' || c == '_' || c == '.' || c == '~')
                {
                    sb.Append(c);
                    i++;
                    continue;
                }
                // Percent-encode the UTF-8 bytes of the whole code point: a name with an emoji or another
                // non-BMP character is two UTF-16 units, and encoding them one at a time would emit two
                // replacement characters where the URL needs the one character GitHub stored.
                int units = char.IsHighSurrogate(c) && i + 1 < segment.Length && char.IsLowSurrogate(segment[i + 1]) ? 2 : 1;
                var bytes = Encoding.UTF8.GetBytes(segment.Substring(i, units));
                for (int b = 0; b < bytes.Length; b++)
                    sb.Append('%').Append(bytes[b].ToString("X2"));
                i += units;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Percent-encodes a repo-relative path segment by segment. <c>/</c> is structure and survives; a
        /// dot segment does not, because <see cref="EscapeSegment"/> encodes its dots, so no path can make
        /// this URL ask for anything but the path it was given. The scan still rejects traversal up front
        /// (<see cref="GitSafety.ContainsTraversal"/>) - that is what tells the user their folder filter was
        /// nonsense - and this is the backstop that keeps a URL honest if a path ever arrives from somewhere
        /// that forgot to ask.
        /// </summary>
        public static string EscapePath(string repoPath)
        {
            if (string.IsNullOrEmpty(repoPath))
                return string.Empty;
            var parts = repoPath.Replace('\\', '/').Split('/');
            var sb = new StringBuilder(repoPath.Length + 16);
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                    sb.Append('/');
                sb.Append(EscapeSegment(parts[i]));
            }
            return sb.ToString();
        }

        private static string StripGitSuffix(string segment)
        {
            if (segment != null && segment.EndsWith(".git", StringComparison.OrdinalIgnoreCase) && segment.Length > 4)
                return segment.Substring(0, segment.Length - 4);
            return segment;
        }

        private static List<string> SplitNonEmpty(string text, char separator)
        {
            var list = new List<string>();
            foreach (var part in text.Split(separator))
            {
                if (!string.IsNullOrEmpty(part))
                    list.Add(part);
            }
            return list;
        }

        private static string TrimForMessage(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            var t = s.Trim();
            return t.Length <= 60 ? t : t.Substring(0, 60) + "...";
        }
    }
}
