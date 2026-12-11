using System;
using System.Collections.Generic;
using System.Linq;
using FlaxEngine;
using FlaxEngine.GUI;

using FlaxAssetManager.Core.Services;
using FlaxAssetManager.Core.Utils;
using FlaxAssetManager.UI;

namespace FlaxAssetManager.Core.Tests
{
    /// <summary>
    /// Layout and usability check for the manifest generator window (dev gate: <c>FLAX_AM_GEN_LAYOUT=1</c>).
    /// <para>
    /// A window whose controls are all "visible" can still render as a blank rectangle: the first version of
    /// the generator laid its skip-list panel out at <c>Top = 6</c> because <see cref="Margin"/>'s constructor
    /// is <c>(left, right, top, bottom)</c> and the y had been passed into the second slot — an opaque, empty
    /// panel covered the client area and nothing was wrong with any single control. No screenshot of that
    /// would say so; the control tree does. So this builds the window and asserts the invariants that make a
    /// window usable: nothing off-screen, nothing zero-height, and the fields, the actions, the summary and
    /// the list in non-overlapping bands with the status bar last.
    /// </para>
    /// <para>
    /// It runs headless (<c>-headless -SkipCompile</c>): the assertions read bounds, not pixels.
    /// </para>
    /// </summary>
    internal static class GeneratorWindowLayoutTest
    {
        private static int _passed;
        private static int _failed;
        private static float _measuredLineHeight;

        public static void Run(global::FlaxEditor.Editor editor, SettingsService settings, AssetSourceManager sourceManager)
        {
            try
            {
                var window = new ManifestGeneratorWindow(editor, settings, sourceManager);
                window.Show();

                // One main-thread hop: the window has been through an update by now, so its sizes have settled.
                _ = MainThreadDispatcher.RunOnMain(() => Check(window));
            }
            catch (Exception e)
            {
                FlaxEngine.Debug.LogError($"FlaxAssetManager: generator layout check threw: {e}");
            }
        }

        private static void Check(ManifestGeneratorWindow window)
        {
            _passed = 0;
            _failed = 0;

            var root = FindRoot(window);
            Check(root != null, "the window has a content panel");
            if (root == null)
            {
                Report(window);
                return;
            }

            var bands = new List<(string Name, Rectangle Rect)>();
            foreach (var child in root.Children)
            {
                if (child == null)
                    continue;
                bands.Add((child.GetType().Name, new Rectangle(child.X, child.Y, child.Width, child.Height)));
            }

            Check(bands.Count >= 14, $"the content panel holds every control (found {bands.Count})");
            Check(window.Width > 200f && window.Height > 200f, $"the window has a real size ({window.Width:0}x{window.Height:0})");

            foreach (var band in bands)
            {
                Check(band.Rect.Width > 0f && band.Rect.Height > 0f, $"{band.Name} has a non-empty rect ({band.Rect.Width:0}x{band.Rect.Height:0})");
                Check(band.Rect.Bottom <= window.Height + 1f, $"{band.Name} is inside the window (bottom {band.Rect.Bottom:0} of {window.Height:0})");
                Check(band.Rect.Top >= -1f, $"{band.Name} is not above the client area ({band.Rect.Top:0})");
            }

            // The band order is the product: fields, then actions, then the catalog, then the list, then the
            // bar. A panel that covers the fields is exactly the blank-window shape, so assert the bands do not
            // overlap rather than asserting exact pixels.
            var scroll = ScrollPanelOf(root);
            var statusBar = StatusBarOf(root);
            Check(scroll != null, "the skip-list scroll panel exists");
            Check(statusBar != null, "the status bar exists");
            if (scroll != null && statusBar != null)
            {
                Check(scroll.Top > 200f, $"the skip list starts below the input fields (top {scroll.Top:0})");
                Check(scroll.Bottom <= statusBar.Top + 1f, $"the skip list ends above the status bar ({scroll.Bottom:0} vs {statusBar.Top:0})");
                Check(Math.Abs(statusBar.Bottom - window.Height) <= 1f, $"the status bar sits on the bottom edge ({statusBar.Bottom:0} of {window.Height:0})");
            }

            // Nothing may sit on top of the fields row: that is what a covered window looks like.
            if (scroll != null)
            {
                foreach (var band in bands)
                {
                    if (band.Name == scroll.GetType().Name)
                        continue;
                    if (band.Rect.Height <= 0f || band.Rect.Width <= 0f)
                        continue;
                    var overlap = Overlap(band.Rect, new Rectangle(scroll.X, scroll.Y, scroll.Width, scroll.Height));
                    Check(overlap.Width <= 0f || overlap.Height <= 0f,
                          $"the skip list does not cover the {band.Name} at y={band.Rect.Top:0} (overlap {overlap.Height:0}px)");
                }
            }

            // A window that draws correctly can still be unusable: "Open repository" was disabled until a scan
            // had finished, i.e. dead grey on the frame the user first sees. The button belongs to the Repository
            // field, so assert the field drives it — with no scan, no network, no catalog.
            var repoBox = window.RepoBoxForCheck;
            var repoLink = window.RepoLinkButtonForCheck;
            Check(repoBox != null && repoLink != null, "the repository field and its Open repository button exist");
            if (repoBox != null && repoLink != null)
            {
                repoBox.Text = "open a repo please";
                Check(!repoLink.Enabled, "a field that is not a repository leaves Open repository disabled");

                repoBox.Text = "octocat/example-repo";
                Check(repoLink.Enabled, "typing owner/repo enables Open repository without scanning");

                repoBox.Text = "https://github.com/octocat/example-repo/tree/main/Content/Wood";
                Check(repoLink.Enabled, "a /tree/<ref>/<folder> URL also enables it");

                repoBox.Text = string.Empty;
                Check(!repoLink.Enabled, "clearing the field disables it again");
            }

            // The grouping picker maps a dropdown index onto a service enum, and a switch with a default arm
            // degrades quietly: an index nobody added becomes "Repository folder", so a user picking "Each
            // asset" gets folder packs and nothing on screen says so. Assert the items and the mapping line up.
            var grouping = window.GroupingForCheck;
            Check(grouping != null, "the grouping dropdown exists");
            if (grouping != null)
            {
                var labels = new List<string>();
                for (int i = 0; i < grouping.Items.Count; i++)
                    labels.Add(grouping.Items[i].ToString());
                var expected = new[] { "Repository folder", "Asset type", "One pack", "Each asset" };
                Check(labels.Count == expected.Length,
                      $"the picker offers every grouping (got {labels.Count}: {string.Join(", ", labels)})");
                for (int i = 0; i < expected.Length && i < labels.Count; i++)
                {
                    Check(string.Equals(labels[i], expected[i], StringComparison.Ordinal),
                          $"grouping {i} is labelled {expected[i]} (got {labels[i]})");
                    var mapping = ManifestGeneratorWindow.GroupingAtForCheck(i);
                    var others = Enumerable.Range(0, expected.Length).Where(j => j != i).Select(ManifestGeneratorWindow.GroupingAtForCheck);
                    Check(!others.Contains(mapping),
                          $"{expected[i]} maps to its own grouping, not another's ({mapping})");
                }

                Check(ManifestGeneratorWindow.GroupingAtForCheck(expected.Length) == ManifestGeneratorService.PackGrouping.PerTopLevelFolder,
                      "an index past the last item falls back to the default, as the picker can never select it");
            }

            // The "Not cataloged" rows overlap-proof: their height comes from the text the engine measures, so
            // fill them with the real shapes (a long reason, a long path list) and assert they stack.
            CheckSkippedRows(window);

            Report(window);
        }

        /// <summary>
        /// Fills the skip list with the widest shapes a scan emits and asserts the rows are stacked rather than
        /// printed on top of each other. The first version hand-wrote the row height as 30f, which was shorter
        /// than the two lines those rows actually draw, so every row bled into the next one.
        /// </summary>
        private static void CheckSkippedRows(ManifestGeneratorWindow window)
        {
            var panel = window.SkippedPanelForCheck;
            Check(panel != null, "the skip list exists");
            if (panel == null)
                return;

            var reason = "derived import data (FlaxEngine.RawDataAsset) - the engine rebuilds it from the file it came from, so there is nothing to download";
            var examples = "Imported/Ground/Wall_4k_Normal.flax, Imported/Ground/Wall_4k_Roughness.flax, Imported/Terrain/Ground_2k_CollisionData.flax";
            var summaries = new List<ManifestGeneratorService.SkipSummary>();
            for (int i = 0; i < 5; i++)
            {
                summaries.Add(new ManifestGeneratorService.SkipSummary
                {
                    Reason = reason,
                    Count = 1234 - i,
                    Examples = examples,
                });
            }

            window.RebuildSkippedRowsForCheck(summaries);

            var rows = new List<Control>();
            foreach (var child in panel.Children)
            {
                if (child != null && child.Visible && child.Height > 0f)
                    rows.Add(child);
            }

            // One row per LINE: each reason is its own label and its path samples another under it.
            Check(rows.Count == summaries.Count * 2, $"every skip reason got its two lines (found {rows.Count} of {summaries.Count * 2})");
            if (rows.Count < 2)
                return;

            // An independent yardstick: measure one line of the same font, then require every row to be tall
            // enough for all the lines of its own text. Asserting only that the boxes do not overlap would have
            // passed the original bug — the rows were too short for the text they drew, so the text bled out of
            // the box and into the row below (ClipText was off, so nothing cut it).
            var style = global::FlaxEngine.GUI.Style.Current;
            var captionFont = style != null ? style.FontSmall : null;
            float lineHeight = 0f;
            if (captionFont != null)
            {
                var one = new TextLayoutOptions
                {
                    Bounds = new Rectangle(0, 0, 600f, 200f),
                    HorizontalAlignment = TextAlignment.Near,
                    VerticalAlignment = TextAlignment.Near,
                    TextWrapping = TextWrapping.NoWrap,
                    Scale = 1.0f,
                    BaseLinesGapScale = 1.0f,
                };
                lineHeight = captionFont.MeasureText("Ag", ref one).Y;
            }
            // An uninitialized editor font measures as unbounded rather than failing, and a session that has not
            // drawn the GUI yet has not initialized it. Say so instead of passing it off as verified.
            if (lineHeight > 4f && !float.IsInfinity(lineHeight))
            {
                _measuredLineHeight = lineHeight;
            }
            else
            {
                _measuredLineHeight = 0f;
                FlaxEngine.Debug.Log($"FlaxAssetManager: caption line height is not measurable in this session ({lineHeight:0}px) - the fits check below is skipped; it needs a session that has rendered the GUI.");
            }

            rows.Sort((a, b) => a.Y.CompareTo(b.Y));
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                Check(row.Width > 200f, $"skip row {i} spans the panel's width ({row.Width:0}px)");
                var label = row as Label;
                // Label.Text is a LocalizedString, so go through ToString() rather than treating it as a string.
                var rowText = label != null ? label.Text.ToString() : null;
                int lines = string.IsNullOrEmpty(rowText) ? 1 : rowText.Split('\n').Length;
                Check(lines == 1, $"skip row {i} is one line, not {lines} — a label holding two lines needs a height nobody can verify here");
                if (_measuredLineHeight > 4f)
                {
                    Check(row.Height >= lines * _measuredLineHeight - 0.5f,
                          $"skip row {i} is tall enough for its {lines} line(s) ({row.Height:0}px, needs {lines} × {_measuredLineHeight:1}px)");
                }
                // Plain comparisons: Flax's script build does not take C# relational patterns here.
                Check(row.Height >= 8f && row.Height <= 40f, $"skip row {i} is one caption line tall ({row.Height:0}px)");
                if (i > 0)
                {
                    var previous = rows[i - 1];
                    Check(row.Y >= previous.Bottom - 0.5f,
                          $"skip row {i} starts below the row above it ({row.Y:0} vs {previous.Bottom:0})");
                }
            }

            var last = rows[rows.Count - 1];
            Check(panel.Height >= last.Bottom - 1f, $"the skip list is as tall as its rows ({panel.Height:0} vs {last.Bottom:0})");

            // The two invariants the cut-off skip list violated, both engine defaults working against us:
            // - SetAnchorPreset forces IsScrollable=false on anchored controls (Control.Bounds.cs:624), and the
            //   scroll panel only measures IsScrollable children, so the scrollbar could never enable and rows
            //   below the panel's edge were unreachable.
            // - The default pivot (0.5, 0.5) makes AutoSize's 0→N growth keep the centre fixed, sliding the
            //   panel up (measured Y=-20) so the first row was clipped at the panel's top edge.
            Check(panel.IsScrollable, "the skip list is marked scrollable, or its scroll bar can never enable");
            Check(panel.Y >= -0.5f, $"the skip list is not slid above its viewport (top {panel.Y:0})");

            // Both directions of the scroll bar, not just the flag: shrink the viewport below the rows and the
            // vertical bar must actually enable (this is what makes hidden rows reachable), then restore it.
            var scroll = window.SkippedScrollForCheck;
            if (scroll != null && scroll.VScrollBar != null)
            {
                var oldHeight = scroll.Height;
                scroll.Height = 20f;
                Check(scroll.VScrollBar.Enabled, "the scroll bar enables when the rows are taller than the viewport");
                scroll.Height = oldHeight;
            }
        }

        private static Panel FindRoot(Control window)
        {
            if (!(window is ContainerControl container))
                return null;
            foreach (var child in container.Children)
            {
                if (child is Panel panel && panel.Width >= window.Width * 0.5f)
                    return panel;
            }
            return null;
        }

        private static Panel ScrollPanelOf(Panel root)
        {
            foreach (var child in root.Children)
            {
                if (child is Panel panel && panel.ScrollBars != ScrollBars.None && !ReferenceEquals(panel, root) && panel.Height > 100f)
                    return panel;
            }
            return null;
        }

        private static Control StatusBarOf(Panel root)
        {
            foreach (var child in root.Children)
            {
                if (child != null && child.GetType().Name == "StatusBar")
                    return child;
            }
            return null;
        }

        /// <summary>Intersection of two rects, empty when they miss (Flax has Intersects, no Intersect).</summary>
        private static Rectangle Overlap(Rectangle a, Rectangle b)
        {
            var left = Math.Max(a.X, b.X);
            var top = Math.Max(a.Y, b.Y);
            var right = Math.Min(a.X + a.Width, b.X + b.Width);
            var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
            return right > left && bottom > top ? new Rectangle(left, top, right - left, bottom - top) : Rectangle.Empty;
        }

        private static void Report(ManifestGeneratorWindow window)
        {
            FlaxEngine.Debug.Log($"FlaxAssetManager: generator layout check on a {window.Width:0}x{window.Height:0} window: {_passed} passed, {_failed} failed");
            if (_failed > 0)
                FlaxEngine.Debug.LogError($"FlaxAssetManager: the manifest generator window would not render correctly ({_failed} layout problems).");
        }

        private static void Check(bool ok, string what)
        {
            if (ok)
            {
                _passed++;
                return;
            }
            _failed++;
            FlaxEngine.Debug.LogWarning($"FlaxAssetManager: layout FAIL: {what}");
        }
    }
}
