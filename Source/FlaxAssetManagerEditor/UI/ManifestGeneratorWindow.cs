using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using FlaxEditor;
using FlaxEditor.GUI;
using FlaxEditor.Windows;
using FlaxEngine;
using FlaxEngine.GUI;

using EKEditorUIKit;

using FlaxAssetManager.Core.Models;
using FlaxAssetManager.Core.Services;
using FlaxAssetManager.Core.Utils;

using StatusBar = EKEditorUIKit.StatusBar;

namespace FlaxAssetManager.UI
{
    /// <summary>
    /// The window that turns a GitHub repository into a manifest this plugin can install.
    /// <para>
    /// Everything else in the plugin reads manifests; this is the half that writes one, and it exists
    /// because hand-writing <c>files[]</c> is the part of publishing a pack that people skip. The work is
    /// the service's (<see cref="ManifestGeneratorService"/>): this window collects the request, shows what
    /// the scan found — including what it left out and why — and puts the JSON somewhere a user can act on.
    /// </para>
    /// <para>
    /// It is a separate window rather than a dialog over the browser because a scan takes tens of seconds
    /// and its answer needs room: per-type counts, the pack split, and the skipped list are the product,
    /// not decoration. A user decides whether a catalog is worth publishing by reading what was skipped.
    /// </para>
    /// <para>
    /// Threading is the plugin's rule 10: the scan runs on the thread pool, every report is queued, and the
    /// GUI only ever changes on the main thread. Progress cannot be handed to <see cref="Progress{T}"/>
    /// directly because the engine installs no <c>SynchronizationContext</c>, so the queue is drained from
    /// <see cref="OnUpdate"/>, exactly as the browser window does.
    /// </para>
    /// </summary>
    public sealed class ManifestGeneratorWindow : EditorWindow
    {
        private const float RowHeight = 22f;
        private const float LabelLeft = 8f;
        private const float LabelWidth = 88f;
        private const float FieldLeft = 100f;
        private const float FieldRight = 680f;      // right edge of the wide fields
        private const float ActionLeft = 692f;      // right-hand action column
        private const float ActionWidth = 174f;

        private readonly SettingsService _settings;
        private readonly AssetSourceManager _sourceManager;
        private readonly ManifestGeneratorService _generator;

        private Panel _root;
        private TextBox _repoBox;
        private TextBox _folderBox;
        private LabeledCheckBox _includeSources;
        private Dropdown _grouping;
        private TextBox _nameBox;
        private TextBox _idBox;
        private TextBox _versionBox;

        private Button _scanButton;
        private Button _writeButton;
        private Button _addSourceButton;
        private Button _copyButton;
        private Button _openButton;
        private Button _repoLinkButton;

        private StatusBar _statusBar;
        private TextLabel _summaryLabel;
        private SectionHeader _skippedHeader;
        private Panel _skippedScroll;
        private VerticalPanel _skippedPanel;
        private TextLabel _hintLabel;

        // Reports arrive from the scan's worker threads; Progress<T> cannot marshal them (no
        // SynchronizationContext), so they are queued and applied by the next main-thread OnUpdate.
        private readonly ConcurrentQueue<Action> _mainThreadCalls = new ConcurrentQueue<Action>();

        private CancellationTokenSource _scanCts;
        private bool _scanning;

        // What the last scan produced. Cleared when a new scan starts, so a stale manifest can never be
        // written or added under the name of a repository the box no longer shows.
        private AssetSourceManifest _manifest;
        private string _json;
        private string _writtenPath;

        /// <summary>
        /// How many distinct skip reasons get a row. The reasons are what a publisher reads, and a real
        /// repository produces a handful of them, not thousands - so this is room, not a truncation policy.
        /// </summary>
        private const int MaxSummaryRows = 14;

        /// <summary>Text lengths written to a skip row, trimmed here because a clipped label cuts a path at its folder.</summary>
        private const int MaxReasonChars = 92;
        private const int MaxExampleChars = 118;

        // Skip rows are one line each, at the height the toolkit gives a caption label — see AddSkippedRow.

        public ManifestGeneratorWindow(global::FlaxEditor.Editor editor, SettingsService settings, AssetSourceManager sourceManager)
            : base(editor, true, ScrollBars.None)
        {
            Title = "Flax Manifest Generator";
            _settings = settings;
            _sourceManager = sourceManager;
            _generator = new ManifestGeneratorService();
            CreateUI();
            _statusBar.SetStatus("Paste a GitHub repository URL, or type owner/repo, then Scan.");
        }

        // ------------------------------------------------------------------ UI

        private void CreateUI()
        {
            _root = new Panel
            {
                AnchorPreset = AnchorPresets.StretchAll,
                // NOTE, and it bit hard: Flax's Margin ctor is (left, RIGHT, top, bottom) — Margin.cs:89 —
                // not (left, top, right, bottom). Passing a y into the second slot lays the control out with
                // that value as its RIGHT inset: the empty skip-list panel below then covered the whole
                // client area from y=6, which is exactly what "a blank window" was. Every Offsets here with a
                // y puts that y in the THIRD slot.
                Offsets = Margin.Zero,
                BackgroundColor = Theme.Bg,
                Parent = this,
            };

            float y = 8f;

            var title = new SectionHeader("Catalog a GitHub repository")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Offsets = new Margin(8, 6, y, 0),   // left, right, top
                Height = 20,
            };
            y += 28f;

            _repoBox = AddField("Repository", y, "owner/repo, or a github.com URL (a /tree/branch/folder URL works too)");
            _repoLinkButton = new FlatButton("Open repository")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(ActionLeft, y, ActionWidth, RowHeight),
                TooltipText = "Open the repository's GitHub page in a browser, so you can check what you are about to publish from. Needs a repository in the field beside it.",
                Enabled = false,
            };
            _repoLinkButton.Clicked += OnOpenRepositoryClicked;
            // The button follows this field, not the scan (see RefreshRepoLink): TextChanged is already what the
            // browser window's search box uses, so both build gates and a live editor have proven it.
            _repoBox.TextChanged += RefreshRepoLink;
            y += RowHeight + 6f;

            _folderBox = AddField("Folder", y, "optional: only this folder of the repository, e.g. Content or Content/MyPack");
            y += RowHeight + 6f;

            _includeSources = new LabeledCheckBox("Include asset sources")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(FieldLeft, y, 240, RowHeight),
                TooltipText = "Also catalog the sources a repository ships beside its built assets - textures, models, audio, shaders and .cs scripts. Off by default: a .cs file is installed as code, and built assets are what a pack is normally for.",
            };
            _includeSources.CheckedChanged += _ => UpdateHint();

            var groupLabel = new TextLabel("Group packs by:", TextLabelStyle.Body, dim: true)
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(414f, y + 2f, 100f, 18f),
            };
            _grouping = new Dropdown
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(516f, y, 164f, RowHeight),
                TooltipText = "How the cataloged files become packs. By folder keeps the repository's own grouping - the shape an author chose. By type puts every material in one pack, every model in another, useful for a dump of loose assets and useless for a themed pack. Each asset makes every asset its own installable entry, so a user takes one thing and leaves the rest; the maps of one material stay together in one entry (a lone roughness map is neither installable nor a material), while 2k and 4k stay separate downloads. One pack is a single all-or-nothing entry for the whole scan.",
            };
            _grouping.AddItem("Repository folder");
            _grouping.AddItem("Asset type");
            _grouping.AddItem("One pack");
            _grouping.AddItem("Each asset");
            _grouping.SelectedIndex = 0;
            y += RowHeight + 6f;

            _nameBox = AddField("Pack name", y, "optional: the source name shown to users (defaults to the repository name)");
            y += RowHeight + 6f;
            _idBox = AddField("Source id", y, "optional: keys the install records of anyone who installs this (defaults to owner/repo)");
            y += RowHeight + 6f;
            _versionBox = AddField("Version", y, "written to every pack; raise it when you republish, so installs show an update");
            _versionBox.Text = "1.0.0";
            y += RowHeight + 10f;

            _scanButton = new FlatButton("Scan repository")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(FieldLeft, y, 120f, RowHeight),
                TooltipText = "List the repository's files, read the head of each asset to learn what it is, and check that its download URL answers. GitHub's rate limit applies to the listing; a second scan within the same hour may be refused.",
            };
            _scanButton.Clicked += OnScanClicked;

            _writeButton = new FlatButton("Write manifest file")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(228f, y, 150f, RowHeight),   // after Scan (100..220)
                Enabled = false,
                TooltipText = "Write the manifest into this project at Content/FlaxAssetManager/manifests, beside the plugin's own settings, and print the path. Upload that file anywhere a URL can reach it.",
            };
            _writeButton.Clicked += OnWriteClicked;

            _addSourceButton = new FlatButton("Add as local source")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(386f, y, 150f, RowHeight),   // after Write (228..378)
                Enabled = false,
                TooltipText = "Add the file just written to this project's source list and fetch it, so you can install your own pack and see whether it works before publishing it.",
            };
            _addSourceButton.Clicked += OnAddAsSourceClicked;

            _copyButton = new FlatButton("Copy JSON")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(544f, y, 120f, RowHeight),   // after Add-as-source (386..536)
                Enabled = false,
                TooltipText = "Copy the manifest to the clipboard, for a commit, an issue, or a chat.",
            };
            _copyButton.Clicked += OnCopyClicked;

            _openButton = new FlatButton("Open file")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(ActionLeft, y, 80f, RowHeight),
                Enabled = false,
                TooltipText = "Open the written manifest in your system's text editor.",
            };
            _openButton.Clicked += OnOpenFileClicked;
            y += RowHeight + 12f;

            var catalogHeader = new SectionHeader("Catalog")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Offsets = new Margin(8, 6, y, 0),   // left, right, top
                Height = 20,
            };
            y += 26f;

            _summaryLabel = new TextLabel("Nothing scanned yet.", TextLabelStyle.Body)
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Offsets = new Margin(FieldLeft, 12, y, 0),   // left, right, top
                TextColor = Theme.FgDim,
                ClipText = false,   // the summary wraps; a clipped label would show one line and look broken
                Height = 56f,
            };
            y += 60f;

            _skippedHeader = new SectionHeader("Not cataloged (0)")
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Offsets = new Margin(8, 6, y, 0),   // left, right, top
                Height = 20,
            };
            y += 24f;

            _skippedScroll = new Panel(ScrollBars.Vertical)
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.StretchAll,
                Offsets = new Margin(8, 6, y, 96),  // left, right, top, bottom (96 clears the hint and the bar)
                BackgroundColor = Theme.BgAlt,
            };
            _skippedPanel = new VerticalPanel
            {
                Parent = _skippedScroll,
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Offsets = new Margin(0, 0, 0, 0),
                Height = 0,
                // Rows are stacked by Height + Spacing and the child's own Margin is NOT a gap between rows
                // (VerticalPanel.cs:65 positions with _margin + _spacing only), so the gap between them belongs
                // here. AutoSize makes the panel as tall as its rows, which is what the scroll bar needs.
                //
                // Two engine facts this panel has to opt out of, both learned the hard way (the skip list
                // rendered cut off at the panel edge with no scrollbar able to reveal the rest):
                // - SetAnchorPreset forces IsScrollable=false on any anchored control (Control.Bounds.cs:624),
                //   and Panel.ArrangeAndGetBounds only measures IsScrollable children, so the vertical scroll
                //   bar could never enable and content taller than the panel was unreachable. Restore it after
                //   the anchor, same as the browser window's list panels.
                // - The default pivot is (0.5, 0.5) (Control.cs:75), so AutoSize growing this panel from 0
                //   kept its centre fixed and slid it up (measured Y=-20), clipping the first row at the top.
                //   Pin the pivot to the top-left; the browser window's scroll panels do the same.
                Pivot = Float2.Zero,
                IsScrollable = true,
                Spacing = 3f,
                AutoSize = true,
            };

            _hintLabel = new TextLabel(string.Empty, TextLabelStyle.Caption)
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.HorizontalStretchBottom,
                // A BOTTOM-anchored control sits at parentHeight + Offsets.Top (negative = up from the bottom
                // edge); unlike StretchAll, its Bottom offset is not a margin. Measured, not assumed.
                Offsets = new Margin(8, 8, -58, 0),
                TextColor = Theme.FgDim,
                ClipText = false,
                Height = 34f,
            };

            _statusBar = new StatusBar
            {
                AnchorPreset = AnchorPresets.HorizontalStretchBottom,
                Offsets = new Margin(0, 0, -24, 0),   // 24px up from the bottom edge, which is its own height
                Height = 24f, // re-asserted after Offsets: that setter squashes a bottom-anchored control's height
                Parent = _root,
            };

            _root.UnlockChildrenRecursive();
            _skippedScroll.UnlockChildrenRecursive();

            // Wide enough that the action row fits without overlapping the action column, and the two-line
            // skip rows read as sentences (rule 17: a row laid out in a scroll panel's content area is wider
            // than the visible pane by the scrollbar, so nothing here is right-anchored).
            Size = new Float2(900f, 660f);
            UpdateHint();
            RefreshRepoLink();   // a field that already holds a repository means the button is live on frame one
        }

        private TextBox AddField(string label, float y, string tooltip)
        {
            var l = new TextLabel(label + ":", TextLabelStyle.Body, dim: true)
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(LabelLeft, y + 2f, LabelWidth, 18f),
            };
            var box = new TextBox
            {
                Parent = _root,
                AnchorPreset = AnchorPresets.TopLeft,
                Bounds = new Rectangle(FieldLeft, y, FieldRight - FieldLeft, RowHeight),
                WatermarkText = tooltip,
                TooltipText = tooltip,
            };
            return box;
        }

        /// <summary>
        /// The one sentence that tells a user what happens next, because the point of the window is a
        /// document that has to leave this machine. It changes with what has been done: scan → write →
        /// publish, and a user who has written the file should not be told to scan.
        /// </summary>
        private void UpdateHint()
        {
            if (_hintLabel == null)
                return;
            if (!string.IsNullOrEmpty(_writtenPath))
            {
                _hintLabel.Text = $"Written to {_settings.RelativeToProject(_writtenPath)}. " +
                                  "Upload it anywhere a plain HTTPS URL reaches it (a raw.githubusercontent.com link is the usual choice), then add that URL as a source. " +
                                  "Publish a new version by scanning again and raising the version.";
                return;
            }
            if (_manifest != null)
            {
                _hintLabel.Text = "Write the manifest file, then either add it as a local source to try installing your own pack, or upload the file and share its URL. " +
                                  "The URLs inside it point at the repository, so the repository has to stay public.";
                return;
            }
            _hintLabel.Text = "A scan reads the first bytes of every asset through the URL the manifest will publish, so an entry is only written for a file that really downloads. " +
                              "That is also how a repository stored with Git LFS is detected: its content is published from GitHub's LFS host instead.";
        }

        // ------------------------------------------------------------- actions

        private async void OnScanClicked()
        {
            if (_scanning)
                return;

            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = new CancellationTokenSource();

            ClearResult();
            _scanning = true;
            SetButtonsBusy(true);
            _statusBar.SetBusy("Scanning...");

            var request = new ManifestGeneratorService.Request
            {
                RepoInput = _repoBox.Text,
                Folder = _folderBox.Text,
                IncludeAssetSources = _includeSources != null && _includeSources.Checked,
                Grouping = GroupingOf(_grouping.SelectedIndex),
                SourceName = _nameBox.Text,
                SourceId = _idBox.Text,
                Version = _versionBox.Text,
            };

            try
            {
                var catalog = await _generator.ScanAsync(request, new WindowProgress(this), _scanCts.Token);
                var manifest = _generator.BuildManifest(catalog, request);
                var json = ManifestGeneratorService.Serialize(manifest);
                await MainThreadDispatcher.RunOnMain(() =>
                {
                    if (IsDisposing)
                        return;
                    _manifest = manifest;
                    _json = json;
                    ShowCatalog(catalog, manifest);
                    _statusBar.SetIdle();
                    _statusBar.SetStatus($"Cataloged {catalog.Files.Count:N0} file(s) from {catalog.Repo.FullName}@{Short(catalog.CommitSha)}. " +
                                         $"{catalog.Skipped.Count:N0} file(s) were left out; the reasons are grouped below and every path is in the log.");
                    _scanning = false;
                    SetButtonsBusy(false);
                    UpdateHint();
                });
            }
            catch (OperationCanceledException)
            {
                QueueOnMain(() =>
                {
                    if (IsDisposing)
                        return;
                    _scanning = false;
                    SetButtonsBusy(false);
                    _statusBar.SetIdle();
                    _statusBar.SetStatus("Scan cancelled.");
                });
            }
            catch (ManifestGeneratorService.GeneratorException e)
            {
                QueueOnMain(() =>
                {
                    if (IsDisposing)
                        return;
                    _scanning = false;
                    SetButtonsBusy(false);
                    _statusBar.SetIdle();
                    _statusBar.SetStatus(e.Message);
                    _summaryLabel.Text = "Nothing to write.";
                    _summaryLabel.TextColor = Theme.Progress;
                });
            }
            catch (Exception e)
            {
                QueueOnMain(() =>
                {
                    if (IsDisposing)
                        return;
                    _scanning = false;
                    SetButtonsBusy(false);
                    _statusBar.SetIdle();
                    _statusBar.SetStatus($"The scan failed: {e.Message}");
                    FlaxEngine.Debug.LogError($"FlaxAssetManager: manifest scan failed: {e}");
                });
            }
        }

        private void OnWriteClicked()
        {
            if (_manifest == null || string.IsNullOrEmpty(_json))
                return;

            // The size comes back from the store, which has just read the file it wrote - not from a FileInfo
            // opened here, which is how a write that silently wrote nothing turned into an unhandled exception in
            // the button's OnMouseUp.
            if (!GeneratedManifestStore.TryWrite(Globals.ProjectFolder, _manifest.SourceId, _json,
                                                 out var fullPath, out var relative, out var writtenBytes, out var error))
            {
                _statusBar.SetStatus(error);
                return;
            }

            _writtenPath = fullPath;
            _addSourceButton.Enabled = true;
            _openButton.Enabled = true;
            _statusBar.SetStatus($"Manifest written to {relative} ({_manifest.Assets.Count} pack(s), {writtenBytes / 1024.0:0.#} KiB).");
            UpdateHint();
        }

        private void OnAddAsSourceClicked()
        {
            if (string.IsNullOrEmpty(_writtenPath))
                return;

            var relative = _settings.RelativeToProject(_writtenPath);
            var already = _settings.SourceConfig.Sources.Exists(s => string.Equals(s.Url, relative, StringComparison.OrdinalIgnoreCase));
            _settings.AddSource(relative);

            // The browser window listens for Fetched and rebuilds itself, so fetching here is also what
            // makes the new source appear there. Force it: the file was just written, and a cached answer
            // for a URL that did not exist a moment ago would show a phantom error.
            _ = SafeFetchAsync();

            _statusBar.SetStatus(already
                ? $"{relative} was already a source; re-fetched."
                : $"Added {relative} as a source and fetched it. The browser window shows it now - install your own pack from it to check the manifest works.");
        }

        private async Task SafeFetchAsync()
        {
            try
            {
                await _sourceManager.FetchAllAsync(force: true);
            }
            catch (Exception e)
            {
                FlaxEngine.Debug.LogWarning($"FlaxAssetManager: fetching the generated source failed: {e.Message}");
            }
        }

        private void OnCopyClicked()
        {
            if (string.IsNullOrEmpty(_json))
                return;
            try
            {
                Clipboard.Text = _json;
                _statusBar.SetStatus($"Manifest copied to the clipboard ({_json.Length / 1024.0:0.#} KiB).");
            }
            catch
            {
                _statusBar.SetStatus("The clipboard could not be written.");
            }
        }

        private void OnOpenFileClicked()
        {
            if (string.IsNullOrEmpty(_writtenPath))
                return;
            if (!SystemFileOpener.TryOpenInEditor(_writtenPath, out var error))
                _statusBar.SetStatus(error);
        }

        private void OnOpenRepositoryClicked()
        {
            // Only ever an https URL this plugin assembled itself (GitHubRepo.HtmlUrl), which is what
            // rule 12 asks for before handing anything to the OS. The parse is the button's own predicate
            // (RepoLinkAvailable), so a click can only arrive here for a field that would open.
            if (!GitHubRepo.TryParse(_repoBox.Text, out var repo, out _))
            {
                _statusBar.SetStatus("That is not a GitHub repository yet, so there is no page to open.");
                return;
            }
            if (Platform.CanOpenUrl(repo.HtmlUrl))
                Platform.OpenUrl(repo.HtmlUrl);
            else
                _statusBar.SetStatus("No browser is registered for https links.");
        }

        // -------------------------------------------------------------- reports

        private void ClearResult()
        {
            _manifest = null;
            _json = null;
            _writtenPath = null;
            _writeButton.Enabled = false;
            _addSourceButton.Enabled = false;
            _copyButton.Enabled = false;
            _openButton.Enabled = false;
            // _repoLinkButton is NOT part of the result: it belongs to the Repository field, which a scan
            // does not change (it used to be cleared here, which left it dead grey until a scan finished).
            _summaryLabel.Text = "Scanning...";
            _summaryLabel.TextColor = Theme.FgDim;
            _skippedHeader.Text = "Not cataloged";
            ClearSkippedRows();
            UpdateHint();
        }

        private void ShowCatalog(ManifestGeneratorService.Catalog catalog, AssetSourceManifest manifest)
        {
            var types = string.Join("  ", catalog.TypeCounts.OrderByDescending(kv => kv.Value)
                .Select(kv => $"{kv.Key} {kv.Value}"));
            _summaryLabel.TextColor = Theme.Fg;
            _summaryLabel.Text =
                $"{catalog.Files.Count:N0} file(s) into {manifest.Assets.Count} pack(s)  ·  {types}\n" +
                $"{catalog.Repo.FullName}@{Short(catalog.CommitSha)}  ·  every URL pinned to that commit" +
                (catalog.HasLfsFiles ? "  ·  some files serve Git LFS content" : string.Empty) +
                (catalog.InstallsCode ? "  ·  includes .cs scripts, which install as code" : string.Empty) +
                (catalog.ReachedFileLimit ? $"  ·  stopped at the {ManifestGeneratorService.MaxCatalogFiles:N0}-file limit" : string.Empty);

            // Every path and reason the scan produced, so the summary below is a reading aid and not a
            // filter: anything the list runs out of room for is still in the log.
            foreach (var group in catalog.Skipped.GroupBy(s => s.Reason).OrderByDescending(g => g.Count()))
            {
                var paths = group.Select(s => s.RepoPath).ToList();
                FlaxEngine.Debug.Log($"FlaxAssetManager: skipped x{paths.Count:N0} \"{group.Key}\": " +
                                     string.Join(", ", paths.Take(25)) +
                                     (paths.Count > 25 ? $", ... ({paths.Count - 25:N0} more)" : string.Empty));
            }

            var summaries = ManifestGeneratorService.SkipSummary.Summarize(catalog.Skipped);
            _skippedHeader.Text = catalog.Skipped.Count == 0
                ? "Not cataloged (0)"
                : $"Not cataloged ({catalog.Skipped.Count:N0} file(s), {summaries.Count} reason(s))";
            RebuildSkippedRows(summaries);
        }

        /// <summary>
        /// One row per reason a file was left out, most frequent first, with a few of the paths it covers.
        /// <para>
        /// A repository can skip thousands of files and every one of them has a reason, but what this list
        /// decides is whether the catalog is complete - a question about reasons, not about the
        /// four-thousandth <c>.json</c>. The full list goes to the log, so nothing the scan saw is lost here.
        /// </para>
        /// <para>
        /// Filled unlocked, unlike the browser's 1,000-row list (rule 18): this list is capped at
        /// <see cref="MaxSummaryRows"/> so the quadratic fill cost is not worth dodging, and dodging it would break
        /// the rows — each one measures its own height during the layout pass at the width that pass gives it
        /// (Label.cs:326), so locking the subtree would have them measure at a stale width. The text is trimmed by
        /// hand rather than left to clipping: a clipped label cuts a path at its folder, which is the half a
        /// user needs in order to recognise it.
        /// </para>
        /// </summary>
        private void RebuildSkippedRows(List<ManifestGeneratorService.SkipSummary> summaries)
        {
            ClearSkippedRows();

            var shown = Math.Min(summaries.Count, MaxSummaryRows);
            for (int i = 0; i < shown; i++)
            {
                var row = summaries[i];
                // Two labels per reason, not one label holding both lines: the reason reads at full colour and
                // its path samples sit under it, dimmed and indented.
                AddSkippedRow($"{row.Count:N0} × {Head(row.Reason, MaxReasonChars)}", Theme.Fg);
                AddSkippedRow($"          {Tail(row.Examples, MaxExampleChars)}", Theme.FgDim);
            }

            if (summaries.Count > shown)
                AddSkippedRow($"...and {summaries.Count - shown:N0} further reason(s); every path and reason is in the log.", Theme.FgDim);
        }

        /// <summary>
        /// One line of the skip list, at the height the toolkit gives a caption label (TextLabelStyle.Caption
        /// sets it) — a height this window already uses for every other caption line.
        /// <para>
        /// A row used to be ONE label holding a reason and its path samples on two lines, with a hand-written height
        /// of 30f that was shorter than the two lines the label actually drew: with <c>ClipText</c> off, each row
        /// printed over the one below it. One line per label makes that structurally impossible, and <c>ClipText</c>
        /// keeps it impossible for a line that is too wide (rule 17).
        /// </para>
        /// <para>
        /// Sizing the row by measuring its text was tried and does not work from here: <c>Font.MeasureText</c>
        /// answers with an unbounded size while the editor's font has not been drawn with yet — it returns <c>∞</c>
        /// for a single "Ag" in a session that has not rendered the GUI — and <see cref="Label.AutoHeight"/>, which
        /// measures at layout time, gave these rows <c>∞</c> heights and <c>NaN</c> positions inside a scrolling
        /// panel. A height measured from an uninitialized font is a guess with an infinity in it, so the toolkit's
        /// own caption height is used instead.
        /// </para>
        /// </summary>
        private void AddSkippedRow(string text, FlaxEngine.Color color)
        {
            var row = new TextLabel(text, TextLabelStyle.Caption)
            {
                Parent = _skippedPanel,
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                // Rule 17: text must not bleed over a neighbour. Head/Tail trim first, so this is the net, not the
                // mechanism — a line that still does not fit is cut instead of overlapping the row under it.
                ClipText = true,
                TextColor = color,
            };
        }

        /// <summary>Cut the end off a sentence: a reason reads sensibly up to the cut.</summary>
        private static string Head(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max)
                return text;
            return text.Substring(0, max - 1) + "…";
        }

        /// <summary>Cut the front off a path: the file name and its folder are what identify it.</summary>
        private static string Tail(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max)
                return text;
            return "…" + text.Substring(text.Length - (max - 1));
        }

        private void ClearSkippedRows()
        {
            if (_skippedPanel == null)
                return;
            for (int i = _skippedPanel.ChildrenCount - 1; i >= 0; i--)
            {
                try { _skippedPanel.Children[i]?.Dispose(); } catch { }
            }
            _skippedPanel.Height = 0;
        }

        // ------------------------------------------------------------- plumbing

        private void SetButtonsBusy(bool busy)
        {
            _scanButton.Enabled = !busy;
            _writeButton.Enabled = !busy && _manifest != null;
            _copyButton.Enabled = !busy && _manifest != null;
            _addSourceButton.Enabled = !busy && !string.IsNullOrEmpty(_writtenPath);
            _openButton.Enabled = !busy && !string.IsNullOrEmpty(_writtenPath);
            // Not gated on `busy`: opening a browser cannot disturb a scan, and the field decides. See
            // RefreshRepoLink.
            RefreshRepoLink();
        }

        /// <summary>
        /// The one predicate behind "Open repository": the Repository field currently names a GitHub repository.
        /// It is the same parse <see cref="OnOpenRepositoryClicked"/> runs, so the button never sits enabled over a
        /// field the click would refuse, nor greyed over one it would open.
        /// </summary>
        private bool RepoLinkAvailable => _repoBox != null && GitHubRepo.TryParse(_repoBox.Text, out _, out _);

        /// <summary>
        /// "Open repository" follows the Repository field and nothing else. It used to be tied to the scan —
        /// disabled until one had finished — which left it dead grey on the window's first frame, exactly when you
        /// most want to look at the repository you are about to publish from.
        /// </summary>
        private void RefreshRepoLink()
        {
            if (_repoLinkButton != null)
                _repoLinkButton.Enabled = RepoLinkAvailable;
        }

        // Read by Core/Tests/GeneratorWindowLayoutTest.cs (FLAX_AM_GEN_LAYOUT=1), which asserts this pairing in a
        // live editor: typing owner/repo must enable the button without a scan.
        internal TextBox RepoBoxForCheck => _repoBox;
        internal Button RepoLinkButtonForCheck => _repoLinkButton;
        internal VerticalPanel SkippedPanelForCheck => _skippedPanel;
        internal Panel SkippedScrollForCheck => _skippedScroll;
        internal Dropdown GroupingForCheck => _grouping;
        internal static ManifestGeneratorService.PackGrouping GroupingAtForCheck(int index) => GroupingOf(index);

        // The skip rows are sized by the engine from their text, so the check has to fill them with the real
        // shapes to know they stack.
        internal void RebuildSkippedRowsForCheck(List<ManifestGeneratorService.SkipSummary> summaries) =>
            RebuildSkippedRows(summaries);

        private static ManifestGeneratorService.PackGrouping GroupingOf(int index)
        {
            switch (index)
            {
                case 1: return ManifestGeneratorService.PackGrouping.PerFileType;
                case 2: return ManifestGeneratorService.PackGrouping.SinglePack;
                case 3: return ManifestGeneratorService.PackGrouping.PerAsset;
                default: return ManifestGeneratorService.PackGrouping.PerTopLevelFolder;
            }
        }

        private static string Short(string sha) =>
            string.IsNullOrEmpty(sha) ? string.Empty : (sha.Length <= 8 ? sha : sha.Substring(0, 8));

        internal void QueueOnMain(Action action)
        {
            if (action == null)
                return;
            _mainThreadCalls.Enqueue(action);
        }

        public override void OnUpdate()
        {
            base.OnUpdate();
            while (_mainThreadCalls.TryDequeue(out var call))
            {
                if (IsDisposing)
                    return;
                try { call(); }
                catch (Exception e) { FlaxEngine.Debug.LogWarning($"FlaxAssetManager: generator update failed: {e.Message}"); }
            }
        }

        /// <summary>Progress comes from the scan's worker threads and is applied on the main thread.</summary>
        private sealed class WindowProgress : IProgress<(float, string)>
        {
            private readonly ManifestGeneratorWindow _window;
            public WindowProgress(ManifestGeneratorWindow window) => _window = window;
            public void Report((float, string) value) => _window.QueueOnMain(() =>
            {
                if (_window.IsDisposing || _window._statusBar == null)
                    return;
                _window._statusBar.SetProgress(value.Item1);
                _window._statusBar.SetBusy(value.Item2);
            });
        }

        public override void OnDestroy()
        {
            try { _scanCts?.Cancel(); } catch { }
            try { _scanCts?.Dispose(); } catch { }
            _scanCts = null;
            try { _generator?.Dispose(); } catch { }
            base.OnDestroy();
        }
    }
}
