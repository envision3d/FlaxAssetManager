using System;
using System.Collections.Generic;
using System.Text;

namespace FlaxAssetManager.Core.Utils
{
    /// <summary>
    /// Turns arbitrary text into an id the manifest format accepts, and keeps a set of them unique.
    /// <para>
    /// A pack id is not a label: it keys the install record, names the folder the pack installs into, and
    /// is what an update matches against, so the spec asks for <c>^[a-zA-Z0-9._-]+$</c> and the validator
    /// rejects a manifest that repeats one. A generator derives ids from repository folder names, which are
    /// whatever an author typed - spaces, accents, brackets, the odd emoji - and running those through the
    /// installer's <c>Sanitize</c> is not enough, because that replaces illegal <i>filename</i> characters
    /// and a space is a legal filename character. So this restricts to the manifest's own character set
    /// rather than the filesystem's, which is the stricter of the two, and says what it did: an id generated
    /// from <c>My Cool Pack!</c> is <c>My_Cool_Pack</c>, and the label a user sees stays the folder name.
    /// </para>
    /// <para>
    /// Engine-free, like <see cref="GitSafety"/>: the uniqueness rule is the one an author cannot debug from
    /// a broken install (two packs sharing an id merge their records, and one uninstall deletes the other's
    /// files), so it is worth being checkable on its own.
    /// </para>
    /// </summary>
    public static class PackNaming
    {
        /// <summary>Longest id generated here. Folder names longer than this are truncated, not rejected.</summary>
        public const int MaxIdLength = 64;

        /// <summary>
        /// <paramref name="candidate"/> reduced to <c>[A-Za-z0-9._-]</c>: everything else becomes
        /// <c>_</c>, runs of separators collapse, leading and trailing separators are dropped, a
        /// <c>..</c> is broken so it can never read as traversal, and an id that reduces to nothing becomes
        /// <paramref name="fallback"/>.
        /// </summary>
        public static string Id(string candidate, string fallback)
        {
            var sb = new StringBuilder((candidate ?? string.Empty).Length + 8);
            var text = (candidate ?? string.Empty).Trim();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                var keep = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                           c == '.' || c == '-' || c == '_';
                if (!keep)
                    c = '_';
                if (c == '.' || c == '-' || c == '_')
                {
                    // Collapse runs, and never let a pair of dots survive: an id is a folder name, and a
                    // folder named '..' is the one name that must not appear anywhere in a generated path.
                    var last = sb.Length > 0 ? sb[sb.Length - 1] : '\0';
                    if (last == c || (c == '.' && last == '.'))
                        continue;
                    if (sb.Length == 0)
                        continue; // no leading separator
                }
                sb.Append(c);
                if (sb.Length >= MaxIdLength)
                    break;
            }

            // Trim a separator the loop left at the end, and a tail of dots a truncation may have exposed.
            var result = sb.ToString().Trim('.', '-', '_');
            while (result.EndsWith(".", StringComparison.Ordinal) ||
                   result.EndsWith("-", StringComparison.Ordinal) ||
                   result.EndsWith("_", StringComparison.Ordinal))
            {
                result = result.Substring(0, result.Length - 1);
            }

            if (result.Length == 0)
                result = (fallback ?? string.Empty).Trim('.', '-', '_');
            if (result.Length == 0)
                result = "pack";
            return result;
        }

        /// <summary>
        /// <param name="id"/>made unique within <paramref name="used"/>, which it also updates. Suffixes
        /// <c>-2</c>, <c>-3</c>… because a folder named <c>Rock</c> beside one named <c>Rock </c> reduces to
        /// the same id, and the manifest validator rejects that - correctly, since two packs sharing an id
        /// merge their install records - so the generator has to give the second one a different name
        /// instead of emitting a manifest that will not load.
        /// </summary>
        public static string UniqueId(string id, HashSet<string> used)
        {
            if (used == null)
                return id;
            var baseId = id;
            if (used.Add(baseId))
                return baseId;
            for (int n = 2; n < 10000; n++)
            {
                var candidate = baseId + "-" + n;
                if (candidate.Length > MaxIdLength)
                    candidate = candidate.Substring(0, MaxIdLength).Trim('.', '-', '_');
                if (used.Add(candidate))
                    return candidate;
            }
            // Unreachable in practice; an id that cannot be made unique is worse than a long one.
            return baseId + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        /// <summary>
        /// A file name safe to write inside a known folder: the id rules plus a guaranteed extension, and
        /// no path separators by construction.
        /// </summary>
        public static string FileName(string baseName, string extension)
        {
            var id = Id(baseName, "manifest");
            var ext = (extension ?? string.Empty).TrimStart('.');
            return ext.Length == 0 ? id : id + "." + ext;
        }
    }
}
