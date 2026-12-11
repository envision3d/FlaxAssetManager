using System;
using System.Collections.Generic;

using FlaxAssetManager.Core.Models;

namespace FlaxAssetManager.Core.Utils
{
    /// <summary>
    /// The bridge between what Flax calls an asset and what a manifest may call a file.
    /// <para>
    /// <see cref="FileAssetType"/> has ten values and no catch-all, and that strictness is the point (D12:
    /// a manifest that says <c>"type": "Other"</c> is a manifest nobody can install correctly). The cost
    /// lives here: an engine asset type is not one of those ten names, and neither is a file extension.
    /// This class is the one place that decides how a Flax asset type name -
    /// <c>FlaxEngine.MaterialInstance</c>, read out of the file by <see cref="FlaxAssetFormat"/> - or a
    /// file extension maps onto the ten, and what to say about the ones that map onto none.
    /// </para>
    /// <para>
    /// Two rules shape the tables. <b>The ten are destinations, not classes</b>: what a type decides on
    /// install is which root a file lands under (<see cref="FileAssetType.Script"/> → <c>Source/</c>),
    /// whether the editor imports it (a <see cref="FileAssetType.Model"/> source does), and whether
    /// <see cref="FileAssetType.MaterialTextures"/> files should be assembled into a material. So several
    /// engine classes share a bucket honestly - <c>Material</c> and <c>MaterialInstance</c> are both
    /// <see cref="FileAssetType.Material"/> because the installer treats them identically - and a class with
    /// no bucket is reported rather than squeezed into the nearest one, because a wrong type is a wrong
    /// install and the user cannot see it. <b>Never silently drop a file</b>: every rejection carries a
    /// reason, so a catalog that skipped something says so out loud.
    /// </para>
    /// <para>
    /// Engine-free, so the tables are checkable without the editor (see the harness in
    /// <c>docs/DECISIONS.md</c> D20, which runs them over the asset types of a real 1.13 install).
    /// </para>
    /// </summary>
    public static class FlaxAssetTypeCatalog
    {
        /// <summary>How a file's type was decided, shown with it so a catalog can be audited.</summary>
        public enum Basis
        {
            /// <summary>The engine's own name, read from the asset's header.</summary>
            AssetHeader,
            /// <summary>A known asset source extension (<c>.fbx</c>, <c>.wav</c>, <c>.hlsl</c>...).</summary>
            Extension,
            /// <summary>An image whose file name carries a PBR role, so it can build a material.</summary>
            TextureRole,
        }

        /// <summary>One file's type decision: the type to write, and the story behind it.</summary>
        public readonly struct Decision
        {
            public Decision(FileAssetType type, Basis basis, string note)
            {
                Type = type;
                Basis = basis;
                Note = note;
            }

            public FileAssetType Type { get; }

            public Basis Basis { get; }

            /// <summary>Short human note: the engine type name, the extension, or the detected role.</summary>
            public string Note { get; }
        }

        // Flax's asset class -> the manifest file type. Keys are the type names FlaxAssetFormat reads,
        // without the "FlaxEngine." prefix. Grouped by the bucket they share, with the reason in the
        // comment: what matters is that the installer behaves the same for every member of a bucket.
        private static readonly Dictionary<string, FileAssetType> AssetTypes =
            new Dictionary<string, FileAssetType>(StringComparer.OrdinalIgnoreCase)
            {
                // Materials: nothing on the install path distinguishes a material from an instance of one.
                { "Material", FileAssetType.Material },
                { "MaterialInstance", FileAssetType.Material },
                { "HLSLMaterial", FileAssetType.Material },

                // Material functions are the graph nodes a material is built from.
                { "MaterialFunction", FileAssetType.MaterialNode },

                // Texture assets, whatever shape they carry their pixels in. A sprite atlas is a texture
                // with sprite rectangles beside it, and an IES profile is a light's measured distribution
                // stored as a texture: both are image assets the plugin copies without touching them.
                { "Texture", FileAssetType.Texture },
                { "CubeTexture", FileAssetType.Texture },
                { "RenderTarget", FileAssetType.Texture },
                { "TextureAtlas", FileAssetType.Texture },
                { "SpriteAtlas", FileAssetType.Texture },
                { "IESProfile", FileAssetType.Texture },

                // Model assets. The Flax .flax model is already imported, so unlike a .fbx source this
                // type marks the destination and the UI, and asks for no re-import (the installer imports
                // the extensions it knows, not a file that is already a Flax asset).
                { "Model", FileAssetType.Model },
                { "SkinnedModel", FileAssetType.Model },
                { "ModelLOD", FileAssetType.Model },
                { "SkinnedModelLOD", FileAssetType.Model },

                // Animation. The manifest has one animation bucket; the installer treats everything in it
                // the same way, so a graph, a clip, or a mask shares it.
                { "AnimGraph", FileAssetType.AnimGraph },
                { "AnimationGraph", FileAssetType.AnimGraph },
                { "AnimationGraphFunction", FileAssetType.AnimGraph },
                { "Animation", FileAssetType.AnimGraph },
                { "SkeletonMask", FileAssetType.AnimGraph },
                { "SkeletonWeightedMask", FileAssetType.AnimGraph },

                // Audio assets and their sources.
                { "AudioClip", FileAssetType.Audio },

                // Shaders, and the HLSL sources of a material.
                { "Shader", FileAssetType.Shader },

                // Prefab and scene assets. Flax writes these as .prefab and .scene - JSON, not a Flax
                // header - so in practice they are typed by their extension (see ByExtension); the class
                // names are mapped too so a header that ever names one agrees with the extension.
                { "Prefab", FileAssetType.Prefab },
                { "SceneAsset", FileAssetType.Prefab },
                { "Scene", FileAssetType.Prefab },
            };

        // Engine asset classes with no bucket in the manifest format, each with the sentence that tells a
        // user what they are looking at. Listed explicitly rather than reported as "unsupported type",
        // because the answer that decides whether a pack can ever be published is which Flax type is
        // missing from the ten - and because the two most common ones in any real project are not content
        // anybody wrote: Flax generates them when it imports a mesh, so a scan that skipped them lost
        // nothing. The wording says so, since "skipped" alone reads like a failure.
        private static readonly Dictionary<string, string> AssetTypesWithoutBucket =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["RawDataAsset"] =
                    "RawDataAsset is the vertex and index data Flax writes when it imports a mesh, not a file anybody authored: the model asset beside it already carries it.",
                ["CollisionData"] =
                    "CollisionData is the physics shape Flax cooks from a mesh when it imports it, so the model asset beside it already carries it.",
                ["FontAsset"] =
                    "the manifest format has no file type for a font, and installing one without its atlas would show nothing in the project.",
                ["FontTextureAtlas"] =
                    "a font atlas belongs to the font asset that has no manifest file type.",
                ["ParticleEmitter"] =
                    "the manifest format has no file type for a particle emitter.",
                ["ParticleEmitterFunction"] =
                    "the manifest format has no file type for a particle emitter function.",
                ["ParticleSystem"] =
                    "the manifest format has no file type for a particle system.",
                ["BehaviorTree"] =
                    "the manifest format has no file type for a behaviour tree.",
                ["VisualScript"] =
                    "the manifest format has no file type for a visual script, and its Script type means a C# file, which is installed somewhere else entirely.",
                ["VisualScriptingBinaryModule"] =
                    "a visual scripting binary module is plugin code, which a file list cannot install.",
                ["GameplayGlobals"] =
                    "the manifest format has no file type for gameplay globals, and their values refer to assets by reference, so only the project that owns them can install them meaningfully.",
                ["Mesh"] = "the manifest format has no file type for a raw mesh.",
                ["BlendTree"] = "the manifest format has no file type for an animation blend tree.",
                ["AnimNode"] = "the manifest format has no file type for an animation node.",
                ["PhysicsMaterial"] = "the manifest format has no file type for a physics material.",
                ["RenderGeometry"] = "the manifest format has no file type for render geometry.",
                ["SurfaceData"] = "a material surface is stored inside its material, not as a separate asset.",
                ["TextureGroup"] = "a texture group is engine configuration, not project content.",
                ["AssetTypeInfo"] = "an asset type record is engine metadata, not project content.",
            };

        // Asset source extensions, used when the catalog is asked to publish the sources alongside (or
        // instead of) the built assets. Kept to what the editor's own import pipeline knows, so a
        // cataloged source installs into something the editor can open.
        private static readonly Dictionary<string, FileAssetType> ByExtension =
            new Dictionary<string, FileAssetType>(StringComparer.OrdinalIgnoreCase)
            {
                { ".flax", FileAssetType.Texture },      // never used: a .flax is identified by its header
                { ".fbx", FileAssetType.Model },
                { ".obj", FileAssetType.Model },
                { ".gltf", FileAssetType.Model },
                { ".glb", FileAssetType.Model },
                { ".dae", FileAssetType.Model },
                { ".blend", FileAssetType.Model },
                { ".max", FileAssetType.Model },
                { ".wav", FileAssetType.Audio },
                { ".ogg", FileAssetType.Audio },
                { ".mp3", FileAssetType.Audio },
                { ".flac", FileAssetType.Audio },
                { ".hlsl", FileAssetType.Shader },
                { ".ush", FileAssetType.Shader },
                { ".shader", FileAssetType.Shader },
                { ".cs", FileAssetType.Script },
                { ".prefab", FileAssetType.Prefab },
                { ".scene", FileAssetType.Prefab },
            };

        // Images. Whether an image is a Texture or MaterialTextures is a second question, answered by
        // MaterialRoleDetector; the extension alone says "an image".
        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".dds", ".hdr", ".exr", ".psd", ".tif", ".tiff",
            ".gif", ".webp",
        };

        /// <summary>Extensions whose files are Flax binary assets, identified by their header.</summary>
        public static bool IsFlaxAssetExtension(string extension) =>
            string.Equals(extension, ".flax", StringComparison.OrdinalIgnoreCase);

        /// <summary>True when the extension names an image.</summary>
        public static bool IsImageExtension(string extension) =>
            !string.IsNullOrEmpty(extension) && ImageExtensions.Contains(extension);

        /// <summary>
        /// Maps a Flax asset type name (<c>FlaxEngine.Material</c>, or the bare <c>Material</c>) onto a
        /// manifest file type.
        /// </summary>
        /// <param name="flaxAssetTypeName">The name read from the asset header.</param>
        /// <param name="decision">The type to write, and the engine name as the note.</param>
        /// <param name="reason">
        /// Why it could not be mapped, naming the Flax type. Null on success. A name this catalog has never
        /// seen gets its own wording, because an unknown class is different news from a known one that has
        /// no bucket: the first may be a newer engine, the second is a hole in the manifest format.
        /// </param>
        public static bool TryFromAssetTypeName(string flaxAssetTypeName, out Decision decision, out string reason)
        {
            decision = default;
            reason = null;

            var name = flaxAssetTypeName?.Trim() ?? string.Empty;
            if (name.StartsWith("FlaxEngine.", StringComparison.OrdinalIgnoreCase))
                name = name.Substring("FlaxEngine.".Length);
            if (name.Length == 0)
            {
                reason = "the asset names no type.";
                return false;
            }

            if (AssetTypes.TryGetValue(name, out var type))
            {
                decision = new Decision(type, Basis.AssetHeader, $"FlaxEngine.{name}");
                return true;
            }

            if (AssetTypesWithoutBucket.TryGetValue(name, out var detail))
            {
                reason = $"'{name}' is not cataloged: {detail}";
                return false;
            }
            reason = $"'{name}' is not a Flax asset type this version of the plugin knows how to catalog, so it may come from a newer engine.";
            return false;
        }

        /// <summary>
        /// Maps a file extension onto a manifest file type, for the asset sources a repo ships next to
        /// its built assets.
        /// <para>
        /// An image is only ever <see cref="FileAssetType.Texture"/> from here.
        /// <see cref="FileAssetType.MaterialTextures"/> is a statement that the images of this pack belong
        /// to one material and should be assembled into one on install - a decision about the pack, not
        /// about a file - so it is made by <see cref="TryFromTextureRole"/>, and only where the pack holds
        /// no built assets of its own. Guessing it from an extension would make installing a repo of
        /// unrelated textures invent a material the author never described.
        /// </para>
        /// </summary>
        public static bool TryFromExtension(string extension, out Decision decision, out string reason)
        {
            decision = default;
            reason = null;

            var ext = (extension ?? string.Empty).Trim();
            if (ext.Length == 0)
            {
                reason = "the file has no extension, so nothing says what it is.";
                return false;
            }
            if (IsFlaxAssetExtension(ext))
            {
                reason = "a .flax asset is identified by the type it declares, not by its name.";
                return false;
            }
            if (ImageExtensions.Contains(ext))
            {
                decision = new Decision(FileAssetType.Texture, Basis.Extension, $"{ext} image");
                return true;
            }
            if (ByExtension.TryGetValue(ext, out var type))
            {
                decision = new Decision(type, Basis.Extension, $"{ext} source");
                return true;
            }

            reason = $"'{ext}' is not a Flax asset this plugin knows how to catalog.";
            return false;
        }

        /// <summary>
        /// The <see cref="FileAssetType.MaterialTextures"/> decision, asked per pack: a pack of loose
        /// texture sources whose names carry PBR roles, and no built Flax assets, is what "build me a
        /// material from these" means.
        /// </summary>
        /// <param name="fileNameOrPath">The file's name or path; the role is read from the file name.</param>
        /// <param name="decision">The type, with the detected role as the note.</param>
        /// <param name="reason">Null on success - the caller keeps the file as a plain Texture.</param>
        public static bool TryFromTextureRole(string fileNameOrPath, out Decision decision, out string reason)
        {
            decision = default;
            reason = null;

            var role = MaterialRoleDetector.Detect(fileNameOrPath);
            if (role == MaterialRole.None)
            {
                reason = "its name carries no PBR role.";
                return false;
            }
            decision = new Decision(FileAssetType.MaterialTextures, Basis.TextureRole, $"texture set member: {role}");
            return true;
        }
    }
}
