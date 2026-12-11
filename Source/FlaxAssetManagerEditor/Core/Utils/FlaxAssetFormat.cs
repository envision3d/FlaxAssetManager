using System;
using System.Text;

namespace FlaxAssetManager.Core.Utils
{
    /// <summary>
    /// What a <c>.flax</c> file <b>is</b>, read from the first bytes of the file only.
    /// <para>
    /// The manifest model has ten file types and no catch-all (<c>FileAssetType</c>, D12: an unknown type
    /// must fail rather than be filed under "something"), so cataloging a repo of Flax assets needs to
    /// know which asset each <c>.flax</c> holds. A file name does not say: <c>M_Rock.flax</c> and
    /// <c>Rock.flax</c> are the same name for a material and a texture. The file does. A Flax binary asset
    /// starts with its storage magic, a format version, the asset's id, and the <b>asset type name</b> as a
    /// UTF-16 string - <c>FlaxEngine.Material</c>, <c>FlaxEngine.Texture</c>, <c>FlaxEngine.AnimGraph</c> -
    /// which is the engine's own answer, not a guess from a path.
    /// </para>
    /// <para>
    /// The offsets are not a private invention: they are <c>FlaxStorage::MagicCode</c> and the
    /// <c>AssetHeader</c> written ahead of the chunks (<c>Content/Storage/AssetHeader.h</c>), and they were
    /// measured against every <c>.flax</c> file of an installed 1.13 editor plus nine local Flax projects -
    /// 851 assets, all of them version 8 or 9, all of them naming their type at byte 44. Version 5 (the
    /// oldest assets in the editor's own content) stores no type name there, so those report
    /// <see cref="UnknownReason"/> and the caller decides what to do with them. A caller that cannot ask
    /// the file needs to fetch 128 bytes of it, which is what the manifest generator does with a
    /// <c>Range</c> request - enough for the header plus the Git LFS pointer check below.
    /// </para>
    /// <para>
    /// Engine-free, like <see cref="GitSafety"/> and <see cref="FlaxProjectLocator"/>: it takes bytes and
    /// answers, so the rules are checkable outside the editor (see the harness notes in
    /// <c>docs/DECISIONS.md</c> D20).
    /// </para>
    /// </summary>
    public static class FlaxAssetFormat
    {
        /// <summary>
        /// The storage magic at byte 0 of every Flax binary asset - the four bytes <c>'C' 'F' 'W' 'F'</c>,
        /// little-endian (<c>FlaxStorage::MagicCode</c>).
        /// </summary>
        public const int MagicCode = 0x46574643;

        /// <summary>Byte offset of the <see cref="MagicCode"/>.</summary>
        public const int MagicOffset = 0;

        /// <summary>Byte offset of the storage format version that follows the magic.</summary>
        public const int VersionOffset = 4;

        /// <summary>
        /// Byte offset of the asset type name: after the magic, the version, the 16-byte asset id, a
        /// 4-byte flag, and the 16-byte parent id, the header's UTF-16 <c>TypeName</c> string begins.
        /// Measured on 851 real assets (see the class summary); the value is also what makes a wrong guess
        /// loud rather than silent, because a name read from anywhere else is almost never readable text.
        /// </summary>
        public const int TypeNameOffset = 44;

        /// <summary>
        /// Lowest storage version that carries a type name. Version 5 assets (the editor's own oldest
        /// content) predate it; a name read at <see cref="TypeNameOffset"/> in one of those is binary
        /// noise, which the caller is told about through <see cref="UnknownReason"/>.
        /// </summary>
        public const int MinimumVersionWithTypeName = 8;

        /// <summary>
        /// Bytes a caller should have in hand before calling: the header plus room to tell a truncated
        /// header from a real one, and room for the Git LFS pointer signature.
        /// </summary>
        public const int RecommendedPrefixBytes = 128;

        /// <summary>Why a file could not be named by its header, in one line, for a report.</summary>
        public const string UnknownReason = "the file does not name its asset type (no Flax header, or a storage version older than 8)";

        /// <summary>A type name longer than this is not a type name.</summary>
        private const int MaxTypeNameChars = 128;

        /// <summary>The asset-type-name strings the engine writes are all of one shape.</summary>
        private const string TypeNamePrefix = "FlaxEngine.";

        /// <summary>
        /// True when the prefix starts with the Flax storage magic. False for a Git LFS pointer, a text
        /// file, or a truncated download that stopped before byte 4.
        /// </summary>
        public static bool HasMagic(byte[] prefix, int length)
        {
            if (prefix == null || length < MagicOffset + 4 || length > prefix.Length)
                return false;
            return BitConverter.ToInt32(prefix, MagicOffset) == MagicCode;
        }

        /// <summary>
        /// Reads the storage format version. False when the prefix is not a Flax binary asset at all.
        /// </summary>
        public static bool TryGetFormatVersion(byte[] prefix, int length, out int version)
        {
            version = 0;
            if (!HasMagic(prefix, length))
                return false;
            if (length < VersionOffset + 4)
                return false;
            version = BitConverter.ToInt32(prefix, VersionOffset);
            return version > 0;
        }

        /// <summary>
        /// Reads the asset type name - <c>FlaxEngine.Material</c> - out of a Flax binary asset header.
        /// <para>
        /// Nothing here is trusted to be well-formed: the prefix can be a LFS pointer, a JSON asset, a
        /// half-downloaded file, or a file from an engine whose header moved. A name is returned only when
        /// the magic matches, the storage version is one that writes a name, and what sits at
        /// <see cref="TypeNameOffset"/> decodes as a printable <c>FlaxEngine.*</c> string. Every other
        /// answer is <c>false</c> with a reason the user can read, so an unidentified asset is reported as
        /// unidentified instead of being filed under a type nobody chose.
        /// </para>
        /// </summary>
        /// <param name="prefix">The leading bytes of the file (<see cref="RecommendedPrefixBytes"/> is enough).</param>
        /// <param name="length">How many bytes of <paramref name="prefix"/> are valid.</param>
        /// <param name="typeName">The engine's asset type name, e.g. <c>FlaxEngine.Texture</c>.</param>
        /// <param name="version">The storage format version, for the report.</param>
        /// <param name="reason">Why the name could not be read; null on success.</param>
        public static bool TryReadAssetTypeName(byte[] prefix, int length, out string typeName, out int version, out string reason)
        {
            typeName = null;
            version = 0;
            reason = null;

            if (prefix == null || length <= 0)
            {
                reason = "no bytes to read.";
                return false;
            }
            if (length > prefix.Length)
                length = prefix.Length;

            if (IsGitLfsPointer(prefix, length))
            {
                reason = "the bytes are a Git LFS pointer, not the asset.";
                return false;
            }
            if (!HasMagic(prefix, length))
            {
                reason = "the file does not start with the Flax asset header.";
                return false;
            }
            if (!TryGetFormatVersion(prefix, length, out version))
            {
                reason = "the Flax header has no readable format version.";
                return false;
            }
            if (version < MinimumVersionWithTypeName)
            {
                reason = $"the file is storage version {version}, which stores no asset type name (version {MinimumVersionWithTypeName} or newer does).";
                return false;
            }
            if (length <= TypeNameOffset)
            {
                reason = $"only {length} byte(s) of the header were read, which does not reach the asset type name.";
                return false;
            }

            var name = ReadUtf16String(prefix, TypeNameOffset, length);
            if (name == null)
            {
                reason = $"no readable asset type name at byte {TypeNameOffset} of a version {version} header.";
                return false;
            }
            if (!name.StartsWith(TypeNamePrefix, StringComparison.Ordinal) || name.Length <= TypeNamePrefix.Length)
            {
                reason = $"'{TrimForReport(name)}' at byte {TypeNameOffset} is not a Flax asset type name.";
                return false;
            }

            typeName = name;
            return true;
        }

        /// <summary>
        /// True when the prefix is a Git LFS pointer - the small text file git stores in place of a large
        /// binary, which a raw download hands over instead of the asset.
        /// <para>
        /// This is not a nicety. A repo that tracks its assets with LFS answers a raw URL with ~130 bytes of
        /// text whose first line is <c>version https://git-lfs.github.com/spec/v1</c>; an install of that is
        /// a 130-byte file where a material should be, and the editor's only complaint comes later. The
        /// engine's own repository is one of these, so the case is the norm for Flax assets, not the
        /// exception - which is why the generator asks each file what it is rather than assuming a host.
        /// </para>
        /// </summary>
        public static bool IsGitLfsPointer(byte[] prefix, int length)
        {
            if (prefix == null || length < 40 || length > prefix.Length)
                return false;
            // Compare the signature as ASCII bytes; the pointer is a text file and always starts with it.
            for (int i = 0; i < LfsPointerSignature.Length; i++)
            {
                if (prefix[i] != (byte)LfsPointerSignature[i])
                    return false;
            }
            return true;
        }

        private const string LfsPointerSignature = "version https://git-lfs.github.com/spec/v1";

        /// <summary>
        /// Reads a NUL-terminated UTF-16LE string, or null when there is no terminator in range, the bytes
        /// are not text, or the length is implausible. Deliberately strict: the caller turns a null into a
        /// report line, and a wrong non-null would silently catalog an asset as the wrong type.
        /// </summary>
        private static string ReadUtf16String(byte[] bytes, int offset, int length)
        {
            var sb = new StringBuilder(32);
            for (int i = offset; i + 1 < length; i += 2)
            {
                char c = (char)(bytes[i] | (bytes[i + 1] << 8));
                if (c == '\0')
                    return sb.Length == 0 ? null : sb.ToString();
                // An asset type name is an engine class name: printable ASCII, nothing else.
                if (c < 0x20 || c > 0x7e)
                    return null;
                sb.Append(c);
                if (sb.Length > MaxTypeNameChars)
                    return null;
            }
            // No terminator inside the bytes we were given: the caller only fetched a prefix, so this is
            // a truncated read, not a corrupt file - but the name is still unknown either way.
            return null;
        }

        /// <summary>Shortens a string for a one-line report.</summary>
        private static string TrimForReport(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            var t = s.Trim();
            return t.Length <= 40 ? t : t.Substring(0, 40) + "...";
        }
    }
}
