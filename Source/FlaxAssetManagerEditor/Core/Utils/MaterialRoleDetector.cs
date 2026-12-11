using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace FlaxAssetManager.Core.Utils
{
    /// <summary>
    /// PBR material texture role, inferred from a texture file's name.
    /// </summary>
    public enum MaterialRole
    {
        /// <summary>No recognizable role token in the file name.</summary>
        None,
        /// <summary>Base color / albedo / diffuse / color.</summary>
        BaseColor,
        /// <summary>Normal map.</summary>
        Normal,
        /// <summary>Metallic / metalness.</summary>
        Metallic,
        /// <summary>Roughness.</summary>
        Roughness,
        /// <summary>Ambient occlusion.</summary>
        AmbientOcclusion,
        /// <summary>Emissive / self-illumination.</summary>
        Emissive,
        /// <summary>Height / displacement.</summary>
        Height,
        /// <summary>Opacity / alpha / mask.</summary>
        Opacity,
        /// <summary>
        /// Combined ARM map (R = AmbientOcclusion, G = Roughness, B = Metallic).
        /// Wired to the AmbientOcclusion, Roughness and Metallic inputs at once, each from
        /// its own channel.
        /// </summary>
        Combined,
    }

    /// <summary>
    /// Detects the PBR role of a material texture from its file name.
    ///
    /// Matches common naming conventions: short tokens (diff / nor / arm / sso / disp) plus
    /// generic names (albedo / normal / metallic / roughness / ao / emissive / height /
    /// opacity). A token matches when it is delimited by anything
    /// other than a letter or digit, so "diff_8k" matches "diff" but "albedo" does not
    /// match "ao" and "sso" is not a substring of a longer word.
    /// </summary>
    public static class MaterialRoleDetector
    {
        // Role groups are checked in order; the first group whose token appears wins.
        // Combined (arm) is checked first because a combined map carries three roles.
        private static readonly (MaterialRole Role, Regex Pattern)[] RolePatterns =
        {
            (MaterialRole.Combined,          Pattern("arm")),
            (MaterialRole.BaseColor,         Pattern(@"base[_ -]?(?:color|colour)", "albedo", "diffuse", "diff", "color", "col")),
            (MaterialRole.Normal,            Pattern("normal", "nor", "nrm")),
            (MaterialRole.Metallic,          Pattern("metallic", "metalness", "metal", "met")),
            (MaterialRole.Roughness,         Pattern("roughness", "rough", "rgh")),
            (MaterialRole.AmbientOcclusion,  Pattern("ambientocclusion", @"ambient[_ -]?occlusion", "occlusion", "sso", "ao")),
            (MaterialRole.Emissive,          Pattern("emissive", "emission", "emis", "glow")),
            (MaterialRole.Height,            Pattern("displacement", "disp", "height", "hgt")),
            (MaterialRole.Opacity,           Pattern("opacity", "opa", "alpha", "mask")),
        };

        private static Regex Pattern(params string[] tokens)
        {
            string joined = string.Join("|", tokens);
            return new Regex($@"(?<![A-Za-z0-9])(?:(?:{joined})(?:[_ -]?map)?)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        /// <summary>
        /// Tokens that only qualify a role instead of naming a different asset: the same normal map written out
        /// once per graphics API (<c>nor_dx</c>, <c>nor_gl</c>, <c>normal_directx</c>) is still one material's
        /// normal map, so such a token goes with the role and must not survive as a stem of its own. Only the
        /// token <i>after</i> a role is trimmed, because that is where every convention that carries one puts it;
        /// a set genuinely named <c>wall_gl</c> keeps its name.
        /// </summary>
        private static readonly string[] RoleQualifiers = { "map", "dx", "gl", "d3d", "ogl", "opengl", "directx" };

        /// <summary>
        /// Finds the role token in a file name. The <b>rightmost</b> match wins: the conventions that name a
        /// texture set write <c>&lt;set&gt;_&lt;role&gt;_&lt;tier&gt;</c>, so the role sits at the end near the tier,
        /// while a set's own name can contain a role word anywhere - <c>metal_plate_roughness_4k</c> is a
        /// roughness map, and taking the first match would read it as a metalness one and wire the wrong box.
        /// </summary>
        private static (int Index, int Length, MaterialRole Role) FindRole(string name)
        {
            var best = (Index: -1, Length: 0, Role: MaterialRole.None);
            foreach (var (role, pattern) in RolePatterns)
            {
                for (var match = pattern.Match(name); match.Success; match = match.NextMatch())
                {
                    // ">" not ">=": two groups matching at the same position keep the earlier group's answer,
                    // which is the order Combined (an ARM map carries three roles) was listed in.
                    if (match.Index > best.Index)
                        best = (match.Index, match.Length, role);
                }
            }

            return best;
        }

        /// <summary>Removes a leading qualifier token (and its separator), and any that follow it, from the tail of a stem.</summary>
        private static string TrimQualifiers(string tail)
        {
            while (tail.Length > 1 && IsSeparator(tail[0]))
            {
                int end = 1;
                while (end < tail.Length && !IsSeparator(tail[end]))
                    end++;
                var token = tail.Substring(1, end - 1);
                bool qualifier = false;
                foreach (var candidate in RoleQualifiers)
                {
                    if (string.Equals(token, candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        qualifier = true;
                        break;
                    }
                }

                if (!qualifier)
                    break;
                tail = tail.Substring(end);
            }

            return tail;
        }

        private static bool IsSeparator(char c)
        {
            return c == '_' || c == '-' || c == ' ' || c == '.';
        }

        /// <summary>
        /// Detects the PBR role from a texture file name, or a path whose final segment is
        /// the file name. Returns <see cref="MaterialRole.None"/> when no role token matches.
        /// The rightmost role token wins, so a role word inside the set's own name cannot steal the role.
        /// </summary>
        public static MaterialRole Detect(string fileNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(fileNameOrPath))
                return MaterialRole.None;

            string fileName = Path.GetFileName(fileNameOrPath);
            string name = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrEmpty(name))
                name = fileName;

            return FindRole(name).Role;
        }

        /// <summary>
        /// The part of a texture's name that identifies the <b>material it belongs to</b> rather than the
        /// role it plays: the file name with its role token taken out (the rightmost one, so a role word inside
        /// the set's own name is left alone) and everything else left as the author wrote it.
        /// <para>
        /// Two files with the same stem in the same folder are maps of one material
        /// (<c>brick_albedo_4k</c> and <c>brick_rough_4k</c> both give <c>brick_4k</c>), which is what makes a
        /// The role token and any qualifier hanging off it (<c>nor_dx</c>, <c>normal_directx</c>: the same map
        /// per graphics API) go, so a resolution tag survives and each tier stays its own set —
        /// <c>brick_albedo_2k</c> gives <c>brick_2k</c>, not <c>brick_4k</c>.
        /// </para>
        /// <para>
        /// A name that is nothing but a role (<c>normal.png</c>) has no stem of its own and returns
        /// <see cref="string.Empty"/>, meaning "every roleless-token map in this folder is one set" - which is
        /// the only reading that keeps such a folder's maps together. A name with no role token at all returns
        /// its name unchanged, so a plain texture is a set of one.
        /// </para>
        /// </summary>
        public static string SetStemOf(string fileNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(fileNameOrPath))
                return string.Empty;

            string fileName = Path.GetFileName(fileNameOrPath);
            string name = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrEmpty(name))
                name = fileName;

            var found = FindRole(name);
            if (found.Role == MaterialRole.None)
                return name;

            // Drop the token, then the qualifier that hangs off it, then tidy the seam: "dirt_nor_dx_2k" ->
            // "dirt__2k" -> "dirt_2k". A tier is NOT a qualifier and stays, so each tier remains its own set.
            var head = name.Substring(0, found.Index);
            var tail = TrimQualifiers(name.Substring(found.Index + found.Length));
            return CollapseSeparators(head + tail);
        }

        /// <summary>
        /// Collapses runs of one separator to a single character and trims the ends, so removing a role token
        /// cannot leave <c>brick__4k</c> or <c>brick-</c> behind. Separators of a different kind are left alone:
        /// a name that really uses dots keeps them.
        /// </summary>
        private static string CollapseSeparators(string value)
        {
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool separator = c == '_' || c == '-' || c == ' ' || c == '.';
                if (separator && sb.Length > 0 && sb[sb.Length - 1] == c)
                    continue;
                sb.Append(c);
            }

            return sb.ToString().Trim('_', '-', ' ', '.');
        }

    }
}
