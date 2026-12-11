using System;
using System.IO;
using System.Text;

using FlaxAssetManager.Core.Utils;

namespace FlaxAssetManager.Core.Services
{
    /// <summary>
    /// The folder a generated manifest is written to, and the rules for writing it.
    /// <para>
    /// A generated manifest is not a settings file and not an installed pack: it is the plugin's
    /// <i>output</i>, a document the user is going to host somewhere and point a source URL at. So it goes
    /// in its own folder beside the plugin's other state (<c>Settings.json</c>, <c>Sources.json</c>,
    /// <c>.installed.json</c>), which is the one folder in a project the user already associates with this
    /// plugin, and never among the installed packs themselves - a pack folder is something the installer
    /// creates, replaces and deletes, and a document the user authored has no business being pruned by an
    /// uninstall.
    /// </para>
    /// <para>
    /// The path it lands on is also what a local source is addressed by: the plugin's source list accepts a
    /// path relative to the project folder, so a generated manifest can be added as a source and installed
    /// from before anybody uploads it. That is the reason <see cref="RelativePathFor"/> exists next to the
    /// absolute path - the string the user pastes into <c>Sources.json</c> is the project-relative one, and
    /// it has to be the same string the file is really at.
    /// </para>
    /// <para>
    /// Engine-free (it is handed the project folder), so the write rules - containment, the size the plugin
    /// can actually fetch, the file name - are checkable without the editor.
    /// </para>
    /// </summary>
    public static class GeneratedManifestStore
    {
        /// <summary>The folder's path inside a project, with forward slashes, as a source URL would spell it.</summary>
        public const string FolderRelative = "Content/FlaxAssetManager/manifests";

        /// <summary>Extension of a written manifest.</summary>
        public const string Extension = "json";

        /// <summary>
        /// The largest document this store will write. It is the plugin's own manifest fetch ceiling, restated here
        /// because it is the rule of this class: a manifest bigger than this would be added as a source and then
        /// fail every Refresh with a size error. Public so the harness and the UI can quote the same number rather
        /// than the internal HTTP helper.
        /// </summary>
        public const long MaxDocumentBytes = HttpStream.MaxManifestBodyBytes;

        /// <summary>Absolute path of the folder for a given project root.</summary>
        public static string FolderFor(string projectFolder)
        {
            var root = Path.GetFullPath(projectFolder ?? throw new ArgumentNullException(nameof(projectFolder)));
            return Path.Combine(root, "Content", "FlaxAssetManager", "manifests");
        }

        /// <summary>
        /// The file name a source's manifest is written to. The source id is used because it is the key the
        /// manifest carries inside it: regenerating the same repository overwrites its own file rather than
        /// leaving a decade of timestamped drafts for a user to choose between.
        /// </summary>
        public static string FileNameFor(string sourceId) => PackNaming.FileName(sourceId, Extension);

        /// <summary>The project-relative path a manifest is written to, in the spelling a source list takes.</summary>
        public static string RelativePathFor(string sourceId) => FolderRelative + "/" + FileNameFor(sourceId);

        /// <summary>Absolute path a manifest would be written to.</summary>
        public static string PathFor(string projectFolder, string sourceId) =>
            Path.Combine(FolderFor(projectFolder), FileNameFor(sourceId));

        /// <summary>
        /// Writes <paramref name="json"/> as the manifest of <paramref name="sourceId"/>, creating the folder
        /// if this is the first one.
        /// <para>
        /// Two refusals, both for reasons a user would otherwise discover later. The file must stay inside
        /// the project: the name comes from a repository the user named, and a path that escaped the project
        /// would write outside the tree the plugin was asked to work in. And the document must be one the
        /// plugin can read back - a manifest over the fetch limit would be added as a source and then fail
        /// every Refresh with a size error, which is a much worse way to learn the limit than being told
        /// now.
        /// </para>
        /// </summary>
        /// <param name="projectFolder">The project root, normally <c>Globals.ProjectFolder</c>.</param>
        /// <param name="sourceId">The manifest's own <c>sourceId</c>; also its file name.</param>
        /// <param name="json">The serialised manifest.</param>
        /// <param name="fullPath">Where it was written.</param>
        /// <param name="relativePath">The same file as a source list would address it.</param>
        /// <param name="writtenBytes">How many bytes are on disk, read back from the file that was written.</param>
        /// <param name="error">Why nothing was written; null on success.</param>
        public static bool TryWrite(string projectFolder, string sourceId, string json,
                                    out string fullPath, out string relativePath, out long writtenBytes,
                                    out string error)
        {
            fullPath = null;
            relativePath = null;
            writtenBytes = 0;
            error = null;

            if (string.IsNullOrWhiteSpace(projectFolder))
            {
                error = "No project folder to write into.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "There is no manifest to write.";
                return false;
            }

            var root = Path.GetFullPath(projectFolder);
            var folder = FolderFor(root);
            var candidate = Path.GetFullPath(Path.Combine(folder, FileNameFor(sourceId)));

            if (!GitSafety.IsUnderRoot(candidate, root))
            {
                error = "The file name this manifest would be written to leaves the project folder, so nothing was written.";
                return false;
            }

            var bytes = Encoding.UTF8.GetByteCount(json);
            if (bytes > MaxDocumentBytes)
            {
                error = $"This manifest is {bytes / (1024.0 * 1024.0):0.#} MB, and this plugin fetches a manifest of at most " +
                        $"{MaxDocumentBytes / (1024L * 1024L)} MB, so it could not be used as a source. Narrow the scan to one folder of the repository.";
                return false;
            }

            try
            {
                Directory.CreateDirectory(folder);
                // No encoding argument: .NET writes UTF-8 without a BOM by default, which is what a JSON
                // document wants, and it is how every other file this plugin writes is written. Naming
                // UTF8Encoding explicitly does not compile here - the type lives in System.Text.Encoding.Extensions,
                // which the engine's C# build does not reference (the editor's script build is the gate, not
                // the compat csproj, which references the whole framework).
                File.WriteAllText(candidate, json);

                // Read the file back before claiming it was written. This method's contract is that true means
                // "the manifest is at fullPath", and a success that leaves no file behind is the worst shape of
                // failure here: the UI reports the write, enables "Add as local source" and "Open file", and the
                // user finds out at the next step - the version of this bug that shipped wrote nothing at all and
                // then threw from a FileInfo on the path it had just promised.
                if (!File.Exists(candidate))
                {
                    error = $"The manifest was not written: nothing is at {candidate} after the write.";
                    return false;
                }

                var written = new FileInfo(candidate).Length;
                if (written != bytes)
                {
                    error = $"The manifest was written short: {written} bytes on disk, {bytes} expected.";
                    return false;
                }

                writtenBytes = written;
            }
            catch (Exception e)
            {
                error = $"The manifest could not be written to {candidate}: {e.Message}";
                return false;
            }

            fullPath = candidate;
            relativePath = RelativePathFor(sourceId);
            return true;
        }
    }
}
